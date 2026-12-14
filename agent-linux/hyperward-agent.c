/*
 * hyperward-agent (Linux spike): speaks the hyperward frame protocol over AF_VSOCK.
 *
 *   gcc -O2 -Wall -Wextra -o hyperward-agent hyperward-agent.c
 *   hyperward-agent <port|any> [--allow-peer-cid N] [--hello-version 1|2]
 *
 * Frames, little-endian: u32 length (of everything after it) | u8 type | u32 channel | payload.
 * One child per channel: pipe mode, or pty mode (posix_openpt; the child gets its own session and the slave as
 * controlling terminal, stdout and stderr are merged on the pty, Resize is TIOCSWINSZ). Start carries an argv list (protocol version 2);
 * no shell is ever involved. The peer CID is checked on accept: only the host (CID 2) is served,
 * plus one extra CID given with --allow-peer-cid (the loopback test uses 1).
 * Each accepted connection is served by a forked process (single-threaded, poll() based), so a stuck
 * connection does not block the others and its children are killed when it ends.
 */
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <signal.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/socket.h>
#include <sys/types.h>
#include <sys/utsname.h>
#include <sys/wait.h>
#include <termios.h>
#include <time.h>
#include <unistd.h>

#ifndef AF_VSOCK
#define AF_VSOCK 40
#endif
#define VMADDR_CID_ANY 0xFFFFFFFFu
#define VMADDR_CID_HOST 2u
#define VMADDR_PORT_ANY 0xFFFFFFFFu

/* struct sockaddr_vm from linux/vm_sockets.h, written out so the file needs no extra header. */
struct sockaddr_vm_local {
    sa_family_t svm_family;
    unsigned short svm_reserved1;
    unsigned int svm_port;
    unsigned int svm_cid;
    unsigned char svm_flags;
    unsigned char svm_zero[3];
};

enum {
    T_HELLO = 0x01, T_START = 0x10, T_STARTED = 0x11, T_STDIN = 0x12, T_STDOUT = 0x13,
    T_STDERR = 0x14, T_EXIT = 0x15, T_RESIZE = 0x16, T_KILL = 0x17, T_ERROR = 0x1F
};

#define MAX_PAYLOAD (1u << 20)
#define MAX_CHANNELS 64
#define MAX_ARGV 1024
#define MAX_PENDING_STDIN (4u * 1024 * 1024)
#define PROTOCOL_VERSION 2

/* Outbound queue. All frames to the host are appended to one per-connection FIFO and written with non-blocking sends,
   so a host that stops reading never blocks the loop (Kill, Resize and Stdin frames keep being read and handled).
     OUT_SOFT_CAP  1 MiB  while at least this much is queued, child output is not read (poll leaves the pipes and ptys
                          alone), so the children block on their own full pipes: lossless backpressure, memory bounded.
     OUT_HARD_CAP  8 MiB  a frame that would take the queue past this closes the connection. Only small control frames
                          (Started, Exit, Error) can get there, and only from a host that sends requests but never reads
                          the answers.
     OUT_STALL_MS 30000   data is queued and not one byte was accepted by the socket for this long: the peer is wedged,
                          the connection is closed and its children are killed (as for any other end of the connection).
   Frames and their order are exactly as before; protocol version 2 is unchanged. */
#define OUT_SOFT_CAP (1u * 1024 * 1024)
#define OUT_HARD_CAP (8u * 1024 * 1024)
#define OUT_STALL_MS 30000
#define OUT_FINAL_FLUSH_MS 500

static int g_hello_version = PROTOCOL_VERSION;
static int g_conn = -1;
static long g_stall_ms = OUT_STALL_MS;
static uint8_t *g_out;
static size_t g_out_len, g_out_off, g_out_cap;
static long long g_out_progress; /* monotonic ms of the last accepted byte, or of the moment the queue became non-empty */

static long long now_ms(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (long long)ts.tv_sec * 1000 + ts.tv_nsec / 1000000;
}

struct chan {
    int active;
    uint32_t id;
    pid_t pid;
    int in_fd, out_fd, err_fd;
    int reaped, status;
    uint8_t *pend;
    size_t pend_len, pend_off;
    int close_after;
    int pty, got_data;
};
static struct chan g_chans[MAX_CHANNELS];

static void logf_(const char *fmt, ...) __attribute__((format(printf, 1, 2)));
static void logf_(const char *fmt, ...)
{
    va_list ap;
    va_start(ap, fmt);
    fputs("agent: ", stderr);
    vfprintf(stderr, fmt, ap);
    fputc('\n', stderr);
    va_end(ap);
}

/* ---------- output ---------- */

static size_t out_queued(void) { return g_out_len - g_out_off; }

/* Appends bytes to the queue. -1: over the hard cap or out of memory (the caller ends the connection). */
static int out_append(const void *src, size_t n)
{
    size_t queued = out_queued();
    if (n > OUT_HARD_CAP || queued + n > OUT_HARD_CAP) return -1;
    if (g_out_off && g_out_len + n > g_out_cap) { memmove(g_out, g_out + g_out_off, queued); g_out_len = queued; g_out_off = 0; }
    if (g_out_len + n > g_out_cap) {
        size_t nc = g_out_cap ? g_out_cap : 65536;
        while (nc < g_out_len + n) nc *= 2;
        uint8_t *nb = realloc(g_out, nc);
        if (!nb) return -1;
        g_out = nb;
        g_out_cap = nc;
    }
    if (!queued) g_out_progress = now_ms();
    memcpy(g_out + g_out_len, src, n);
    g_out_len += n;
    return 0;
}

/* Writes as much of the queue as the socket takes without blocking. -1: the peer is gone. */
static int out_flush(void)
{
    while (out_queued()) {
        ssize_t w = send(g_conn, g_out + g_out_off, out_queued(), MSG_NOSIGNAL | MSG_DONTWAIT);
        if (w < 0) {
            if (errno == EINTR) continue;
            if (errno == EAGAIN || errno == EWOULDBLOCK) return 0;
            return -1;
        }
        g_out_off += (size_t)w;
        g_out_progress = now_ms();
    }
    g_out_off = g_out_len = 0;
    return 0;
}

static int out_stalled(void) { return out_queued() && now_ms() - g_out_progress > g_stall_ms; }

static int send_frame(uint8_t type, uint32_t chan, const void *payload, size_t len)
{
    if (len > MAX_PAYLOAD) return -1;
    uint8_t hdr[9];
    uint32_t l = (uint32_t)(5 + len);
    memcpy(hdr, &l, 4); /* little-endian host assumed (x86-64, arm64) */
    hdr[4] = type;
    memcpy(hdr + 5, &chan, 4);
    if (out_queued() + 9 + len > OUT_HARD_CAP) { logf_("outbound queue over %u bytes; closing", OUT_HARD_CAP); return -1; }
    if (out_append(hdr, 9) || (len && out_append(payload, len))) return -1;
    return 0;
}

/* Length of the well-formed UTF-8 sequence at p (end bounds it), or 0: rejects stray continuation bytes, overlong forms,
   surrogates and anything above U+10FFFF. */
static size_t utf8_seq(const unsigned char *p, const unsigned char *end)
{
    unsigned char c = p[0];
    if (c < 0x80) return 1;
    size_t n = c >= 0xC2 && c <= 0xDF ? 2 : c >= 0xE0 && c <= 0xEF ? 3 : c >= 0xF0 && c <= 0xF4 ? 4 : 0;
    if (!n || (size_t)(end - p) < n) return 0;
    for (size_t i = 1; i < n; i++) if ((p[i] & 0xC0) != 0x80) return 0;
    if (c == 0xE0 && p[1] < 0xA0) return 0;
    if (c == 0xED && p[1] > 0x9F) return 0;
    if (c == 0xF0 && p[1] < 0x90) return 0;
    if (c == 0xF4 && p[1] > 0x8F) return 0;
    return n;
}

/* Appends a JSON string literal (with quotes) for a byte string. Bytes that are not well-formed UTF-8 (a program name
   echoed in an error, or a message cut short by snprintf) become U+FFFD so the frame is always valid JSON. */
static void json_str(char *out, size_t cap, size_t *n, const char *s)
{
#define PUT(c) do { if (*n + 8 < cap) out[(*n)++] = (c); } while (0)
    PUT('"');
    const unsigned char *end = (const unsigned char *)s + strlen(s);
    for (const unsigned char *p = (const unsigned char *)s; *p;) {
        if (*p >= 0x80) {
            size_t l = utf8_seq(p, end);
            if (!l) { if (*n + 8 < cap) { memcpy(out + *n, "\\ufffd", 6); *n += 6; } p++; continue; }
            if (*n + 8 + l < cap) { memcpy(out + *n, p, l); *n += l; }
            p += l;
            continue;
        }
        if (*p == '"' || *p == '\\') { PUT('\\'); PUT((char)*p); }
        else if (*p < 0x20 || *p == 0x7F) { if (*n + 8 < cap) *n += (size_t)snprintf(out + *n, 7, "\\u%04x", *p); }
        else PUT((char)*p);
        p++;
    }
    out[(*n)++] = '"'; /* never dropped: every PUT above stops 8 bytes short of cap, so there is room, and a missing quote is not JSON */
#undef PUT
}

static int send_error(uint32_t chan, const char *msg)
{
    char buf[2048];
    size_t n = (size_t)snprintf(buf, sizeof buf, "{\"message\":");
    json_str(buf, sizeof buf - 4, &n, msg);
    buf[n++] = '}';
    return send_frame(T_ERROR, chan, buf, n);
}

static int send_num_msg(uint8_t type, uint32_t chan, const char *key, long v)
{
    char buf[64];
    int n = snprintf(buf, sizeof buf, "{\"%s\":%ld}", key, v);
    return send_frame(type, chan, buf, (size_t)n);
}

static int send_hello(void)
{
    struct utsname u;
    char os[256] = "Linux";
    if (uname(&u) == 0) snprintf(os, sizeof os, "%s %s", u.sysname, u.release);
    char buf[512];
    size_t n = (size_t)snprintf(buf, sizeof buf, "{\"agent\":\"hyperward-agent-linux\",\"version\":%d,\"os\":", g_hello_version);
    json_str(buf, sizeof buf - 4, &n, os);
    buf[n++] = '}';
    return send_frame(T_HELLO, 0, buf, n);
}

/* ---------- minimal JSON reader (only what Start needs) ---------- */

struct jp { const char *p, *end; int err; };

static void jws(struct jp *j) { while (j->p < j->end && (*j->p == ' ' || *j->p == '\t' || *j->p == '\n' || *j->p == '\r')) j->p++; }

static int hexv(int c) { return c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1; }

static int hex4(struct jp *j, unsigned *out)
{
    if (j->end - j->p < 4) return -1;
    unsigned v = 0;
    for (int i = 0; i < 4; i++) { int h = hexv(j->p[i]); if (h < 0) return -1; v = v * 16 + (unsigned)h; }
    j->p += 4;
    *out = v;
    return 0;
}

static size_t put_utf8(char *d, unsigned cp)
{
    if (cp < 0x80) { d[0] = (char)cp; return 1; }
    if (cp < 0x800) { d[0] = (char)(0xC0 | cp >> 6); d[1] = (char)(0x80 | (cp & 0x3F)); return 2; }
    if (cp < 0x10000) { d[0] = (char)(0xE0 | cp >> 12); d[1] = (char)(0x80 | (cp >> 6 & 0x3F)); d[2] = (char)(0x80 | (cp & 0x3F)); return 3; }
    d[0] = (char)(0xF0 | cp >> 18); d[1] = (char)(0x80 | (cp >> 12 & 0x3F)); d[2] = (char)(0x80 | (cp >> 6 & 0x3F)); d[3] = (char)(0x80 | (cp & 0x3F));
    return 4;
}

/* Parses a JSON string at j->p (the opening quote). Returns malloc'd, NUL-free, NUL-terminated UTF-8, or NULL. */
static char *parse_string(struct jp *j)
{
    if (j->p >= j->end || *j->p != '"') { j->err = 1; return NULL; }
    j->p++;
    char *out = malloc((size_t)(j->end - j->p) + 1);
    if (!out) { j->err = 1; return NULL; }
    size_t n = 0;
    while (j->p < j->end && *j->p != '"') {
        unsigned char c = (unsigned char)*j->p++;
        if (c < 0x20) { j->err = 1; break; }
        if (c >= 0x80) {
            size_t l = utf8_seq((const unsigned char *)j->p - 1, (const unsigned char *)j->end);
            if (!l) { j->err = 1; break; } /* the frame is JSON, and JSON is UTF-8 */
            memcpy(out + n, j->p - 1, l);
            n += l;
            j->p += l - 1;
            continue;
        }
        if (c != '\\') { out[n++] = (char)c; continue; }
        if (j->p >= j->end) { j->err = 1; break; }
        char e = *j->p++;
        switch (e) {
        case '"': out[n++] = '"'; break;
        case '\\': out[n++] = '\\'; break;
        case '/': out[n++] = '/'; break;
        case 'b': out[n++] = '\b'; break;
        case 'f': out[n++] = '\f'; break;
        case 'n': out[n++] = '\n'; break;
        case 'r': out[n++] = '\r'; break;
        case 't': out[n++] = '\t'; break;
        case 'u': {
            unsigned cp;
            if (hex4(j, &cp)) { j->err = 1; break; }
            if (cp >= 0xD800 && cp < 0xDC00) {
                unsigned lo;
                if (j->end - j->p >= 6 && j->p[0] == '\\' && j->p[1] == 'u') {
                    j->p += 2;
                    if (hex4(j, &lo) || lo < 0xDC00 || lo > 0xDFFF) { j->err = 1; break; }
                    cp = 0x10000 + ((cp - 0xD800) << 10) + (lo - 0xDC00);
                } else { j->err = 1; break; }
            } else if (cp >= 0xDC00 && cp < 0xE000) { j->err = 1; break; }
            if (cp == 0) { j->err = 1; break; } /* a NUL cannot be in an argv string */
            n += put_utf8(out + n, cp);
            break;
        }
        default: j->err = 1;
        }
        if (j->err) break;
    }
    if (j->err || j->p >= j->end) { j->err = 1; free(out); return NULL; }
    j->p++; /* closing quote */
    out[n] = 0;
    char *shrunk = realloc(out, n + 1); /* the buffer was sized for the whole remaining payload */
    return shrunk ? shrunk : out;
}

static void skip_value(struct jp *j, int depth);

static void skip_container(struct jp *j, char close, int depth, int is_obj)
{
    j->p++;
    jws(j);
    if (j->p < j->end && *j->p == close) { j->p++; return; }
    for (;;) {
        jws(j);
        if (is_obj) {
            char *k = parse_string(j);
            if (!k) return;
            free(k);
            jws(j);
            if (j->p >= j->end || *j->p++ != ':') { j->err = 1; return; }
        }
        skip_value(j, depth + 1);
        if (j->err) return;
        jws(j);
        if (j->p >= j->end) { j->err = 1; return; }
        if (*j->p == ',') { j->p++; continue; }
        if (*j->p == close) { j->p++; return; }
        j->err = 1;
        return;
    }
}

static void skip_value(struct jp *j, int depth)
{
    jws(j);
    if (depth > 16 || j->p >= j->end) { j->err = 1; return; }
    char c = *j->p;
    if (c == '"') { free(parse_string(j)); }
    else if (c == '{') skip_container(j, '}', depth, 1);
    else if (c == '[') skip_container(j, ']', depth, 0);
    else {
        const char *s = j->p;
        while (j->p < j->end && strchr("+-.0123456789eEtrufalsn", *j->p)) j->p++;
        if (j->p == s) j->err = 1;
    }
}

static int is_null(struct jp *j)
{
    jws(j);
    if (j->end - j->p >= 4 && memcmp(j->p, "null", 4) == 0) { j->p += 4; return 1; }
    return 0;
}

/* Parses one JSON integer at j->p into 1..32767 (PtySize is a pair of 16-bit signed integers; 0 or less is no terminal). */
static int parse_dim(struct jp *j, int *out)
{
    long v = 0;
    const char *s = j->p;
    while (j->p < j->end && *j->p >= '0' && *j->p <= '9') {
        v = v * 10 + (*j->p++ - '0');
        if (v > 32767) return -1;
    }
    if (j->p == s || v < 1) return -1;
    if (j->p < j->end && strchr(".eE", *j->p)) return -1;
    *out = (int)v;
    return 0;
}

/* Parses {"cols":N,"rows":N} (other members ignored); both must be present. */
static int parse_pty_size(struct jp *j, int *cols, int *rows)
{
    int c = 0, r = 0;
    jws(j);
    if (j->p >= j->end || *j->p++ != '{') return -1;
    jws(j);
    if (j->p < j->end && *j->p == '}') return -1;
    for (;;) {
        jws(j);
        char *k = parse_string(j);
        if (!k) return -1;
        jws(j);
        if (j->p >= j->end || *j->p++ != ':') { free(k); return -1; }
        jws(j);
        int *dst = !strcmp(k, "cols") ? &c : !strcmp(k, "rows") ? &r : NULL;
        free(k);
        if (dst) { if (parse_dim(j, dst)) return -1; }
        else skip_value(j, 0);
        if (j->err) return -1;
        jws(j);
        if (j->p < j->end && *j->p == ',') { j->p++; continue; }
        if (j->p < j->end && *j->p == '}') { j->p++; break; }
        return -1;
    }
    jws(j);
    if (j->p != j->end || !c || !r) return -1;
    *cols = c; *rows = r;
    return 0;
}

struct start {
    char *file, *args, *cwd;
    char **argv; int argc;
    int has_pty, cols, rows;
};

static void start_free(struct start *s)
{
    free(s->file); free(s->args); free(s->cwd);
    for (int i = 0; i < s->argc; i++) free(s->argv[i]);
    free(s->argv);
    memset(s, 0, sizeof *s);
}

static int parse_start(const char *buf, size_t len, struct start *s)
{
    struct jp j = { buf, buf + len, 0 };
    memset(s, 0, sizeof *s);
    jws(&j);
    if (j.p >= j.end || *j.p++ != '{') return -1;
    jws(&j);
    if (j.p < j.end && *j.p == '}') return -1;
    for (;;) {
        jws(&j);
        char *key = parse_string(&j);
        if (!key) goto bad;
        jws(&j);
        if (j.p >= j.end || *j.p++ != ':') { free(key); goto bad; }
        jws(&j);
        char **strdst = !strcmp(key, "file") ? &s->file : !strcmp(key, "args") ? &s->args : !strcmp(key, "cwd") ? &s->cwd : NULL;
        if (strdst) {
            if (!is_null(&j)) { free(*strdst); *strdst = parse_string(&j); if (!*strdst) { free(key); goto bad; } }
        } else if (!strcmp(key, "argv")) {
            for (int i = 0; i < s->argc; i++) free(s->argv[i]); /* a repeated member replaces the earlier one */
            free(s->argv); s->argv = NULL; s->argc = 0;
            if (!is_null(&j)) {
                if (j.p >= j.end || *j.p++ != '[') { free(key); goto bad; }
                jws(&j);
                if (j.p < j.end && *j.p == ']') j.p++;
                else for (;;) {
                    jws(&j);
                    if (s->argc >= MAX_ARGV) { free(key); goto bad; }
                    char *a = parse_string(&j);
                    if (!a) { free(key); goto bad; }
                    char **n = realloc(s->argv, sizeof(char *) * (size_t)(s->argc + 1));
                    if (!n) { free(a); free(key); goto bad; }
                    s->argv = n;
                    s->argv[s->argc++] = a;
                    jws(&j);
                    if (j.p < j.end && *j.p == ',') { j.p++; continue; }
                    if (j.p < j.end && *j.p == ']') { j.p++; break; }
                    free(key); goto bad;
                }
            }
        } else if (!strcmp(key, "pty")) {
            if (!is_null(&j)) {
                /* the size object ends at its closing brace, not at the end of the message */
                const char *b = j.p;
                skip_value(&j, 0);
                if (j.err) { free(key); goto bad; }
                struct jp sub = { b, j.p, 0 };
                if (parse_pty_size(&sub, &s->cols, &s->rows)) { free(key); goto bad; }
                s->has_pty = 1;
            }
        } else skip_value(&j, 0);
        free(key);
        if (j.err) goto bad;
        jws(&j);
        if (j.p < j.end && *j.p == ',') { j.p++; continue; }
        if (j.p < j.end && *j.p == '}') { j.p++; break; }
        goto bad;
    }
    jws(&j);
    if (j.p != j.end) goto bad;
    return 0;
bad:
    start_free(s);
    return -1;
}

/* ---------- children ---------- */

static struct chan *find_chan(uint32_t id)
{
    for (int i = 0; i < MAX_CHANNELS; i++) if (g_chans[i].active && g_chans[i].id == id) return &g_chans[i];
    return NULL;
}

static void close_fd(int *fd) { if (*fd >= 0) { close(*fd); *fd = -1; } }

static void free_chan(struct chan *c)
{
    close_fd(&c->in_fd); close_fd(&c->out_fd); close_fd(&c->err_fd);
    free(c->pend);
    memset(c, 0, sizeof *c);
}

static void kill_chan(struct chan *c)
{
    if (c->pid > 0 && !c->reaped) { killpg(c->pid, SIGKILL); kill(c->pid, SIGKILL); }
}

/* execve without a shell: PATH search is done here, because execvp falls back to /bin/sh for a script with no #! line. */
static void exec_nosh(const char *file, char *const argv[])
{
    if (strchr(file, '/')) { execve(file, argv, environ); return; }
    const char *path = getenv("PATH");
    if (!path) path = "/usr/local/bin:/usr/bin:/bin";
    int first = 0;
    size_t flen = strlen(file);
    for (;;) {
        const char *colon = strchr(path, ':');
        size_t dl = colon ? (size_t)(colon - path) : strlen(path);
        char cand[4096];
        if (dl + flen + 2 < sizeof cand) {
            size_t o = 0;
            if (dl) { memcpy(cand, path, dl); o = dl; } else cand[o++] = '.';
            cand[o++] = '/';
            memcpy(cand + o, file, flen + 1);
            execve(cand, argv, environ);
            if (errno != ENOENT && errno != ENOTDIR && !first) first = errno;
        }
        if (!colon) break;
        path = colon + 1;
    }
    errno = first ? first : ENOENT;
}

/* Starts a child on a free slot. On failure returns -1 and sets *why. */
static int start_child(uint32_t id, struct start *s, const char **why, char *whybuf, size_t whylen)
{
    struct chan *c = NULL;
    for (int i = 0; i < MAX_CHANNELS; i++) if (!g_chans[i].active) { c = &g_chans[i]; break; }
    if (!c) { *why = "too many channels"; return -1; }

    const char *prog = s->file && *s->file ? s->file : (s->argc > 0 ? s->argv[0] : NULL);
    if (!prog || !*prog) { *why = "no program named"; return -1; }
    if (s->argc == 0 && s->args && *s->args) {
        *why = "args is a Windows command line; send argv (protocol version 2)";
        return -1;
    }
    char **av = calloc((size_t)(s->argc > 0 ? s->argc : 1) + 1, sizeof(char *));
    if (!av) { *why = "out of memory"; return -1; }
    if (s->argc > 0) for (int i = 0; i < s->argc; i++) av[i] = s->argv[i];
    else av[0] = (char *)prog;

    int pty = s->has_pty;
    int pin[2] = { -1, -1 }, pout[2] = { -1, -1 }, perr[2] = { -1, -1 }, pst[2] = { -1, -1 };
    int master = -1;
    char slave[128] = "";
    pid_t pid = -1;
    if (pty) {
        master = posix_openpt(O_RDWR | O_NOCTTY | O_CLOEXEC);
        if (master < 0 || grantpt(master) || unlockpt(master) || ptsname_r(master, slave, sizeof slave)) {
            snprintf(whybuf, whylen, "pty: %s", strerror(errno)); *why = whybuf; goto fail_parent;
        }
        struct winsize ws = { .ws_row = (unsigned short)s->rows, .ws_col = (unsigned short)s->cols };
        if (ioctl(master, TIOCSWINSZ, &ws)) {
            snprintf(whybuf, whylen, "pty size: %s", strerror(errno)); *why = whybuf; goto fail_parent;
        }
        if (pipe2(pst, O_CLOEXEC)) { snprintf(whybuf, whylen, "pipe: %s", strerror(errno)); *why = whybuf; goto fail_parent; }
    } else if (pipe2(pin, O_CLOEXEC) || pipe2(pout, O_CLOEXEC) || pipe2(perr, O_CLOEXEC) || pipe2(pst, O_CLOEXEC)) {
        snprintf(whybuf, whylen, "pipe: %s", strerror(errno)); *why = whybuf; goto fail_parent;
    }
    pid = fork();
    if (pid < 0) {
        snprintf(whybuf, whylen, "fork: %s", strerror(errno)); *why = whybuf;
        goto fail_parent;
    }
    if (pid == 0) {
        signal(SIGPIPE, SIG_DFL);
        if (pty) {
            /* A new session with no controlling terminal; opening the slave (and TIOCSCTTY, in case the open did not)
               makes it the controlling terminal, and the child's process group the terminal's foreground group,
               so Ctrl-C (0x03 written to the master) is a SIGINT for the child and what it started. */
            if (setsid() < 0) goto fail;
            int sfd = open(slave, O_RDWR | O_CLOEXEC);
            if (sfd < 0) goto fail;
            if (ioctl(sfd, TIOCSCTTY, 0) < 0 && tcgetsid(sfd) != getpid()) goto fail;
            if (dup2(sfd, 0) < 0 || dup2(sfd, 1) < 0 || dup2(sfd, 2) < 0) goto fail;
            if (sfd > 2) close(sfd);
            setenv("TERM", "xterm-256color", 0);
        } else {
            setpgid(0, 0);
            if (dup2(pin[0], 0) < 0 || dup2(pout[1], 1) < 0 || dup2(perr[1], 2) < 0) goto fail;
        }
        if (s->cwd && chdir(s->cwd) < 0) goto fail;
        exec_nosh(prog, av);
    fail:;
        int e = errno;
        ssize_t w = write(pst[1], &e, sizeof e);
        (void)w;
        _exit(127);
    }
    if (!pty) setpgid(pid, pid);
    close_fd(&pin[0]); close_fd(&pout[1]); close_fd(&perr[1]); close_fd(&pst[1]);
    free(av);
    int e = 0;
    ssize_t r;
    do r = read(pst[0], &e, sizeof e); while (r < 0 && errno == EINTR);
    close_fd(&pst[0]);
    if (r == (ssize_t)sizeof e) {
        waitpid(pid, NULL, 0);
        close_fd(&pin[1]); close_fd(&pout[0]); close_fd(&perr[0]); close_fd(&master);
        snprintf(whybuf, whylen, "could not start %s: %s", prog, strerror(e)); *why = whybuf;
        return -1;
    }
    memset(c, 0, sizeof *c);
    c->active = 1; c->id = id; c->pid = pid; c->pty = pty;
    if (pty) {
        /* One master, two descriptors: out_fd reads the child's output, in_fd writes its input. The file status
           flags are shared by the duplicate, so both are non-blocking; reads only happen after poll says ready. */
        c->out_fd = master;
        c->in_fd = fcntl(master, F_DUPFD_CLOEXEC, 3);
        c->err_fd = -1;
        if (c->in_fd < 0) {
            snprintf(whybuf, whylen, "dup: %s", strerror(errno)); *why = whybuf;
            kill_chan(c);
            waitpid(pid, NULL, 0);
            close_fd(&master);
            memset(c, 0, sizeof *c);
            return -1;
        }
        fcntl(c->out_fd, F_SETFL, O_NONBLOCK);
    } else {
        c->in_fd = pin[1]; c->out_fd = pout[0]; c->err_fd = perr[0];
    }
    fcntl(c->in_fd, F_SETFL, O_NONBLOCK);
    return 0;

fail_parent:
    close_fd(&pin[0]); close_fd(&pin[1]); close_fd(&pout[0]); close_fd(&pout[1]);
    close_fd(&perr[0]); close_fd(&perr[1]); close_fd(&pst[0]); close_fd(&pst[1]); close_fd(&master);
    free(av);
    return -1;
}

static void flush_stdin(struct chan *c)
{
    while (c->in_fd >= 0 && c->pend_off < c->pend_len) {
        ssize_t w = write(c->in_fd, c->pend + c->pend_off, c->pend_len - c->pend_off);
        if (w < 0) {
            if (errno == EINTR) continue;
            if (errno == EAGAIN) return;
            /* EPIPE: the process is not reading (or has gone). Drop input; the Windows agent sends an Error here. */
            close_fd(&c->in_fd);
            c->pend_off = c->pend_len = 0;
            return;
        }
        c->pend_off += (size_t)w;
    }
    c->pend_off = c->pend_len = 0;
    if (c->close_after) close_fd(&c->in_fd);
}

static int handle_stdin(struct chan *c, const uint8_t *p, size_t n)
{
    if (c->in_fd < 0) return 0; /* late input is not an error */
    if (n == 0) { if (!c->pty) { c->close_after = 1; flush_stdin(c); } return 0; } /* pty: there is no EOF to send; ignored, as on Windows */
    if (c->close_after) return 0;
    size_t pending = c->pend_len - c->pend_off;
    if (pending + n > MAX_PENDING_STDIN) {
        int r = send_error(c->id, "stdin: the process is not reading, and too much input is waiting; the process was killed.");
        kill_chan(c);
        close_fd(&c->in_fd); /* later input for the dying process is dropped, not answered with another Error each time */
        c->pend_off = c->pend_len = 0;
        return r;
    }
    if (c->pend_off) { memmove(c->pend, c->pend + c->pend_off, pending); c->pend_len = pending; c->pend_off = 0; }
    uint8_t *nb = realloc(c->pend, c->pend_len + n);
    if (!nb) { kill_chan(c); return 0; }
    c->pend = nb;
    memcpy(c->pend + c->pend_len, p, n);
    c->pend_len += n;
    flush_stdin(c);
    return 0;
}

/* ---------- connection ---------- */

/* Returns 0 to keep going, -1 to end the connection. */
static int handle_frame(uint8_t type, uint32_t chan, const uint8_t *p, size_t n)
{
    switch (type) {
    case T_START: {
        struct start s;
        if (chan == 0) return send_error(0, "channel 0 is reserved");
        if (find_chan(chan)) { char m[64]; snprintf(m, sizeof m, "Channel %u is in use.", chan); return send_error(chan, m); }
        if (parse_start((const char *)p, n, &s)) return send_error(chan, "bad start message");
        const char *why = NULL;
        char wb[512];
        int r = start_child(chan, &s, &why, wb, sizeof wb);
        int pid = r == 0 ? find_chan(chan)->pid : 0;
        start_free(&s);
        if (r) return send_error(chan, why);
        logf_("channel %u: started pid %d", chan, pid);
        return send_num_msg(T_STARTED, chan, "pid", pid);
    }
    case T_STDIN: { struct chan *c = find_chan(chan); return c ? handle_stdin(c, p, n) : 0; }
    case T_RESIZE: {
        struct chan *c = find_chan(chan);
        if (!c || !c->pty || c->out_fd < 0) return 0; /* pipe mode: ignored, as on Windows */
        struct jp j = { (const char *)p, (const char *)p + n, 0 };
        int cols, rows;
        if (parse_pty_size(&j, &cols, &rows)) { logf_("channel %u: bad resize ignored", chan); return 0; }
        struct winsize ws = { .ws_row = (unsigned short)rows, .ws_col = (unsigned short)cols };
        if (ioctl(c->out_fd, TIOCSWINSZ, &ws)) logf_("channel %u: resize: %s", chan, strerror(errno));
        return 0; /* the kernel sends SIGWINCH to the foreground group when the size changes */
    }
    case T_KILL: { struct chan *c = find_chan(chan); if (c) kill_chan(c); return 0; }
    default: {
        char m[64];
        snprintf(m, sizeof m, "Unexpected frame type 0x%02x.", type);
        return send_error(chan, m);
    }
    }
}

#define POLLMAX (1 + MAX_CHANNELS * 3)

static void serve(int conn)
{
    g_conn = conn;
    uint8_t *in = malloc(9 + MAX_PAYLOAD + 16);
    size_t have = 0;
    if (!in) return;
    if (fcntl(conn, F_SETFL, fcntl(conn, F_GETFL) | O_NONBLOCK) < 0 || send_hello()) goto done;
    for (;;) {
        struct pollfd pf[POLLMAX];
        struct chan *owner[POLLMAX];
        int kind[POLLMAX]; /* 0 conn, 1 out, 2 err, 3 in */
        int np = 0;
        if (out_flush()) goto done;
        if (out_stalled()) { logf_("peer has not read for %ld ms with %zu bytes queued; closing", g_stall_ms, out_queued()); goto done; }
        pf[np] = (struct pollfd){ conn, (short)(POLLIN | (out_queued() ? POLLOUT : 0)), 0 }; owner[np] = NULL; kind[np++] = 0;
        int paused = out_queued() >= OUT_SOFT_CAP; /* backpressure: leave the children's output where it is */
        for (int i = 0; i < MAX_CHANNELS; i++) {
            struct chan *c = &g_chans[i];
            if (!c->active) continue;
            c->got_data = paused; /* unread output is not "nothing to read" for the pty end-of-output rule below */
            if (paused) {
                if (c->in_fd >= 0 && c->pend_off < c->pend_len) { pf[np] = (struct pollfd){ c->in_fd, POLLOUT, 0 }; owner[np] = c; kind[np++] = 3; }
                continue;
            }
            if (c->out_fd >= 0) { pf[np] = (struct pollfd){ c->out_fd, POLLIN, 0 }; owner[np] = c; kind[np++] = 1; }
            if (c->err_fd >= 0) { pf[np] = (struct pollfd){ c->err_fd, POLLIN, 0 }; owner[np] = c; kind[np++] = 2; }
            if (c->in_fd >= 0 && c->pend_off < c->pend_len) { pf[np] = (struct pollfd){ c->in_fd, POLLOUT, 0 }; owner[np] = c; kind[np++] = 3; }
        }
        int pr = poll(pf, (nfds_t)np, 20);
        if (pr < 0 && errno != EINTR) break;
        for (int k = 0; k < np && pr > 0; k++) {
            if (!pf[k].revents) continue;
            if (kind[k] == 0) {
                if (!(pf[k].revents & (POLLIN | POLLHUP | POLLERR))) continue; /* POLLOUT only: flushed at the top of the loop */
                ssize_t r = recv(conn, in + have, 9 + MAX_PAYLOAD + 16 - have, 0);
                if (r <= 0) { if (r < 0 && (errno == EINTR || errno == EAGAIN)) continue; goto done; }
                have += (size_t)r;
                size_t off = 0;
                while (have - off >= 4) {
                    uint32_t len;
                    memcpy(&len, in + off, 4);
                    if (len < 5 || len - 5 > MAX_PAYLOAD) {
                        logf_("bad frame length %u; closing", len);
                        send_error(0, len < 5 ? "Bad frame length (too small)." : "Bad frame length (payload over the 1 MiB limit).");
                        goto done;
                    }
                    if (have - off < 4 + (size_t)len) break;
                    uint32_t ch;
                    memcpy(&ch, in + off + 5, 4);
                    if (handle_frame(in[off + 4], ch, in + off + 9, len - 5)) goto done;
                    off += 4 + (size_t)len;
                }
                if (off) { memmove(in, in + off, have - off); have -= off; }
            } else if (kind[k] == 3) {
                flush_stdin(owner[k]);
            } else if (pf[k].revents & (POLLIN | POLLHUP | POLLERR)) {
                struct chan *c = owner[k];
                if (out_queued() >= OUT_SOFT_CAP) { c->got_data = 1; continue; } /* filled up during this round */
                int *fd = kind[k] == 1 ? &c->out_fd : &c->err_fd;
                uint8_t buf[16384];
                ssize_t r = read(*fd, buf, sizeof buf);
                if (r > 0) { c->got_data = 1; if (send_frame(kind[k] == 1 ? T_STDOUT : T_STDERR, c->id, buf, (size_t)r)) goto done; }
                else if (r == 0 || errno != EINTR) close_fd(fd);
            }
        }
        for (int i = 0; i < MAX_CHANNELS; i++) {
            struct chan *c = &g_chans[i];
            if (!c->active) continue;
            int was_reaped = c->reaped;
            if (!c->reaped) {
                int st;
                pid_t w = waitpid(c->pid, &st, WNOHANG);
                if (w == c->pid) { c->reaped = 1; c->status = st; }
            }
            /* A pty master only reports end of file once every holder of the slave has gone. After the child is
               reaped and a whole poll round (started after the reap) found nothing to read, what is left is a
               background process that kept the terminal open; do not wait for it. */
            if (c->pty && was_reaped && c->out_fd >= 0 && !c->got_data) close_fd(&c->out_fd);
            if (c->reaped && c->out_fd < 0 && c->err_fd < 0) {
                int code = WIFEXITED(c->status) ? WEXITSTATUS(c->status) : 128 + WTERMSIG(c->status);
                uint32_t id = c->id;
                free_chan(c);
                logf_("channel %u: exit %d", id, code);
                if (send_num_msg(T_EXIT, id, "exit_code", code)) goto done;
            }
        }
    }
done:
    /* Best effort: an Error queued just before ending (bad frame length) should still reach a peer that is reading. */
    for (long long end = now_ms() + OUT_FINAL_FLUSH_MS; out_queued() && now_ms() < end;) {
        if (out_flush()) break;
        if (out_queued()) { struct pollfd o = { conn, POLLOUT, 0 }; poll(&o, 1, 20); }
    }
    free(g_out); g_out = NULL; g_out_len = g_out_off = g_out_cap = 0;
    for (int i = 0; i < MAX_CHANNELS; i++) {
        struct chan *c = &g_chans[i];
        if (!c->active) continue;
        kill_chan(c);
        if (!c->reaped) waitpid(c->pid, NULL, 0);
        free_chan(c);
    }
    free(in);
    g_conn = -1;
}

int main(int argc, char **argv)
{
    if (argc < 2) { fprintf(stderr, "usage: %s <port|any> [--allow-peer-cid N] [--hello-version 1|2] [--stall-ms N]\n", argv[0]); return 2; }
    unsigned port = !strcmp(argv[1], "any") ? VMADDR_PORT_ANY : (unsigned)strtoul(argv[1], NULL, 10);
    long extra_cid = -1;
    for (int i = 2; i < argc; i++) {
        if (!strcmp(argv[i], "--allow-peer-cid") && i + 1 < argc) extra_cid = strtol(argv[++i], NULL, 10);
        else if (!strcmp(argv[i], "--hello-version") && i + 1 < argc) g_hello_version = atoi(argv[++i]);
        else if (!strcmp(argv[i], "--stall-ms") && i + 1 < argc) g_stall_ms = atol(argv[++i]); /* for tests; default OUT_STALL_MS */
        else { fprintf(stderr, "unknown argument %s\n", argv[i]); return 2; }
    }
    signal(SIGPIPE, SIG_IGN);
    signal(SIGCHLD, SIG_IGN); /* connection processes are reaped automatically */

    int ls = socket(AF_VSOCK, SOCK_STREAM | SOCK_CLOEXEC, 0);
    if (ls < 0) { perror("socket(AF_VSOCK)"); return 1; }
    struct sockaddr_vm_local a = { .svm_family = AF_VSOCK, .svm_port = port, .svm_cid = VMADDR_CID_ANY };
    if (bind(ls, (struct sockaddr *)&a, sizeof a) < 0) { perror("bind"); return 1; }
    if (listen(ls, 8) < 0) { perror("listen"); return 1; }
    socklen_t al = sizeof a;
    getsockname(ls, (struct sockaddr *)&a, &al);
    printf("LISTENING %u\n", a.svm_port);
    fflush(stdout);

    for (;;) {
        struct sockaddr_vm_local peer;
        socklen_t pl = sizeof peer;
        int c = accept4(ls, (struct sockaddr *)&peer, &pl, SOCK_CLOEXEC);
        if (c < 0) { if (errno == EINTR) continue; perror("accept"); return 1; }
        if (pl < sizeof peer || peer.svm_family != AF_VSOCK ||
            !(peer.svm_cid == VMADDR_CID_HOST || (extra_cid >= 0 && peer.svm_cid == (unsigned)extra_cid))) {
            logf_("refused connection from peer cid %u", pl >= sizeof peer ? peer.svm_cid : 0u);
            close(c);
            continue;
        }
        logf_("accepted peer cid %u port %u", peer.svm_cid, peer.svm_port);
        pid_t f = fork();
        if (f == 0) {
            close(ls);
            signal(SIGCHLD, SIG_DFL); /* serve() waits for its own children */
            serve(c);
            logf_("connection closed");
#ifdef HW_SANITIZE
            exit(0); /* _exit skips the leak check of the sanitizer build */
#else
            _exit(0);
#endif
        }
        close(c);
    }
}
