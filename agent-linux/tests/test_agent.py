"""Tests for agent-linux/hyperward-agent.c over real AF_VSOCK sockets (loopback CID).

Run inside WSL (or any Linux with vsock_loopback loaded), standard library only:

    python3 agent-linux/tests/test_agent.py            # builds the agent with gcc into a temp dir, runs the tests
    python3 agent-linux/tests/test_agent.py --dump-frames [file]   # write reference frames as hex (for the C# cross-check)

The frame helpers below are the Python side of the protocol written in docs/research/linux-agent-protocol.md.
"""
from __future__ import annotations

import fcntl
import json
import os
import shutil
import signal
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
AGENT_SRC = HERE.parent / "hyperward-agent.c"

AF_VSOCK = 40
VMADDR_CID_LOCAL = 1  # loopback: a connect to it is delivered to a listener in the same kernel
MAX_PAYLOAD = 1 << 20
# Under `make asan` the sanitizer's own allocations dominate VmHWM, so the tests that read the queue's memory from it only run
# against the plain build (`make check`).
SANITIZED = bool(os.environ.get("ASAN_OPTIONS"))

HELLO, START, STARTED, STDIN, STDOUT, STDERR, EXIT, RESIZE, KILL, ERROR = (
    0x01, 0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17, 0x1F)


def encode(ftype: int, channel: int, payload: bytes = b"") -> bytes:
    if len(payload) > MAX_PAYLOAD:
        raise ValueError("payload too large")
    return struct.pack("<IBI", 5 + len(payload), ftype, channel) + payload


def encode_json(ftype: int, channel: int, obj) -> bytes:
    # Compact separators, key order as given: the shape System.Text.Json writes.
    return encode(ftype, channel, json.dumps(obj, separators=(",", ":"), ensure_ascii=False).encode("utf-8"))


def start_payload(file, argv=None, args=None, cwd=None, pty=None) -> dict:
    # The same members, in the same order, as StartMessage (File, Args, Cwd, Pty) plus the proposed v2 Argv.
    d = {"file": file, "args": args, "cwd": cwd, "pty": pty}
    if argv is not None:
        d["argv"] = argv
    return d


class Closed(Exception):
    pass


class Client:
    def __init__(self, port: int, cid: int = VMADDR_CID_LOCAL, timeout: float = 10.0):
        self.sock = socket.socket(AF_VSOCK, socket.SOCK_STREAM)
        self.sock.settimeout(timeout)
        self.sock.connect((cid, port))
        self.buf = b""
        self.pending = []  # frames read while waiting for a different one

    def send(self, data: bytes) -> None:
        self.sock.sendall(data)

    def recv_frame(self, timeout: float | None = None):
        if timeout is not None:
            self.sock.settimeout(timeout)
        while True:
            if len(self.buf) >= 4:
                (length,) = struct.unpack_from("<I", self.buf)
                if len(self.buf) >= 4 + length:
                    ftype = self.buf[4]
                    (channel,) = struct.unpack_from("<I", self.buf, 5)
                    payload = self.buf[9:4 + length]
                    self.buf = self.buf[4 + length:]
                    return ftype, channel, payload
            try:
                chunk = self.sock.recv(1 << 16)
            except ConnectionResetError:
                raise Closed("reset")
            if not chunk:
                raise Closed("eof")
            self.buf += chunk

    def hello(self):
        t, ch, p = self.recv_frame()
        assert t == HELLO and ch == 0, (t, ch)
        return json.loads(p)

    def start(self, ch: int, argv, **kw):
        self.send(encode_json(START, ch, start_payload(argv[0], argv=argv, **kw)))
        t, c, p = self.recv_frame()
        assert c == ch, (c, ch)
        if t == STARTED:
            return json.loads(p)["pid"]
        if t == ERROR:
            raise RuntimeError(json.loads(p)["message"])
        raise AssertionError(f"unexpected {t:#x}")

    def collect(self, ch: int, limit_bytes: int | None = None):
        """Reads frames until Exit for ch. Returns (stdout, stderr, exit_code)."""
        out, err = bytearray(), bytearray()
        while True:
            mine = next((f for f in self.pending if f[1] == ch), None)
            if mine is not None:
                self.pending.remove(mine)  # frames set aside while waiting on another channel come first
                t, c, p = mine
            else:
                t, c, p = self.recv_frame()
            if c != ch:
                self.pending.append((t, c, p))
                continue
            if t == STDOUT:
                out += p
            elif t == STDERR:
                err += p
            elif t == EXIT:
                return bytes(out), bytes(err), json.loads(p)["exit_code"]
            elif t == ERROR:
                raise RuntimeError(json.loads(p)["message"])

    def start_pty(self, ch: int, argv, cols: int = 80, rows: int = 24, **kw):
        return self.start(ch, argv, pty={"cols": cols, "rows": rows}, **kw)

    def read_until(self, ch: int, needle: bytes, timeout: float = 10.0) -> bytes:
        """Reads Stdout for ch until the accumulated bytes contain needle; returns everything read so far."""
        got = bytearray()
        deadline = time.time() + timeout
        while needle not in got:
            left = deadline - time.time()
            if left <= 0:
                raise AssertionError(f"timed out waiting for {needle!r}; got {bytes(got)!r}")
            t, c, p = self.recv_frame(timeout=left)
            if c != ch:
                self.pending.append((t, c, p))
            elif t == STDOUT:
                got += p
            elif t == EXIT:
                raise AssertionError(f"exited ({json.loads(p)['exit_code']}) before {needle!r}; got {bytes(got)!r}")
            elif t == ERROR:
                raise RuntimeError(json.loads(p)["message"])
        return bytes(got)

    def close(self):
        try:
            self.sock.close()
        except OSError:
            pass


class Agent:
    def __init__(self, binary: str, *extra: str, env: dict | None = None):
        self.log = tempfile.NamedTemporaryFile("w+", suffix=".log", delete=False)
        try:
            self.proc = subprocess.Popen([binary, "any", *extra], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                         stderr=self.log, text=True, env=env)
            line = self.proc.stdout.readline()
            assert line.startswith("LISTENING "), line
            self.port = int(line.split()[1])
        except BaseException:
            # A constructor that fails never reaches stop(), so the log (delete=False) would be left in the temp directory.
            proc = getattr(self, "proc", None)
            if proc is not None:
                proc.kill()
                proc.wait()
            self.log.close()
            os.unlink(self.log.name)
            raise

    def log_text(self) -> str:
        self.log.flush()
        return Path(self.log.name).read_text()

    def stop(self):
        self.proc.kill()
        self.proc.wait()
        self.proc.stdout.close()
        self.log.close()
        os.unlink(self.log.name)


def pid_gone(pid: int, timeout: float = 5.0) -> bool:
    end = time.time() + timeout
    while time.time() < end:
        try:
            os.kill(pid, 0)
        except ProcessLookupError:
            return True
        time.sleep(0.05)
    return False


def proc_stat(pid: int) -> list[str]:
    """Fields of /proc/<pid>/stat from the state onwards (index 0 is the state, 1 ppid, 2 pgrp, 3 session, 4 tty_nr, 5 tpgid)."""
    text = Path(f"/proc/{pid}/stat").read_text()
    return text[text.rindex(")") + 2:].split()


def children_of(pid: int) -> list[int]:
    out = []
    for d in os.listdir("/proc"):
        if d.isdigit():
            try:
                if int(proc_stat(int(d))[1]) == pid:
                    out.append(int(d))
            except (OSError, ValueError, IndexError):
                pass
    return out


def fd_count(pid: int) -> int:
    return len(os.listdir(f"/proc/{pid}/fd"))


class AgentTests(unittest.TestCase):
    binary: str
    tmp: str

    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.mkdtemp(prefix="hwagent")
        cls.binary = os.environ.get("HW_AGENT") or os.path.join(cls.tmp, "hyperward-agent")
        if not os.environ.get("HW_AGENT"):
            subprocess.run(["gcc", "-O2", "-Wall", "-Wextra", "-o", cls.binary, str(AGENT_SRC)], check=True)
        cls.agent = Agent(cls.binary, "--allow-peer-cid", "1")

    @classmethod
    def tearDownClass(cls):
        cls.agent.stop()
        shutil.rmtree(cls.tmp, ignore_errors=True)

    def connect(self) -> Client:
        c = Client(self.agent.port)
        self.addCleanup(c.close)
        return c

    # -- handshake ------------------------------------------------------------

    def test_hello(self):
        h = self.connect().hello()
        self.assertEqual(h["agent"], "hyperward-agent-linux")
        self.assertEqual(h["version"], 2)
        self.assertTrue(h["os"].startswith("Linux "), h)

    def test_peer_cid_seen_by_agent_is_loopback(self):
        self.connect().hello()
        self.assertIn("accepted peer cid 1 ", self.agent.log_text())

    # -- running commands -----------------------------------------------------

    def test_echo(self):
        c = self.connect(); c.hello()
        pid = c.start(1, ["echo", "hello"])
        self.assertGreater(pid, 0)
        self.assertEqual(c.collect(1), (b"hello\n", b"", 0))

    def test_exit_code(self):
        c = self.connect(); c.hello()
        c.start(1, ["sh", "-c", "exit 7"])
        self.assertEqual(c.collect(1), (b"", b"", 7))

    def test_stdout_stderr_separate(self):
        c = self.connect(); c.hello()
        c.start(1, ["sh", "-c", "echo out; echo err 1>&2"])
        self.assertEqual(c.collect(1), (b"out\n", b"err\n", 0))

    def test_stdin_round_trip_and_close(self):
        c = self.connect(); c.hello()
        c.start(1, ["cat"])
        c.send(encode(STDIN, 1, b"hello "))
        c.send(encode(STDIN, 1, b"world"))
        c.send(encode(STDIN, 1, b""))  # empty = close stdin; cat then exits
        self.assertEqual(c.collect(1), (b"hello world", b"", 0))

    def test_stdin_not_closed_keeps_process_alive(self):
        c = self.connect(); c.hello()
        c.start(1, ["cat"])
        c.send(encode(STDIN, 1, b"abc"))
        t, ch, p = c.recv_frame()
        self.assertEqual((t, ch, p), (STDOUT, 1, b"abc"))
        c.sock.settimeout(0.3)
        with self.assertRaises(socket.timeout):
            c.recv_frame()  # no Exit while stdin is open
        c.send(encode(KILL, 1))
        self.assertEqual(c.collect(1)[2], 137)

    def test_kill(self):
        c = self.connect(); c.hello()
        pid = c.start(1, ["sleep", "300"])
        c.send(encode(KILL, 1))
        self.assertEqual(c.collect(1), (b"", b"", 128 + signal.SIGKILL))
        self.assertTrue(pid_gone(pid))

    def test_kill_takes_the_process_group(self):
        c = self.connect(); c.hello()
        c.start(1, ["sh", "-c", "sleep 300 & echo $!; wait"])
        t, ch, p = c.recv_frame()
        self.assertEqual((t, ch), (STDOUT, 1))
        grandchild = int(p)
        c.send(encode(KILL, 1))
        c.collect(1)
        self.assertTrue(pid_gone(grandchild))

    def test_large_output_64k_and_more(self):
        for size in (65536, 65537, 5 * 1024 * 1024):
            with self.subTest(size=size):
                c = self.connect(); c.hello()
                c.start(1, ["head", "-c", str(size), "/dev/zero"])
                out, err, code = c.collect(1)
                self.assertEqual((len(out), err, code), (size, b"", 0))
                self.assertEqual(out.count(0), size)

    def test_large_stdin_through_cat_does_not_deadlock(self):
        c = self.connect(); c.hello()
        c.start(1, ["cat"])
        data = os.urandom(3 * 1024 * 1024)
        result = []
        reader = threading.Thread(target=lambda: result.append(c.collect(1)))  # the host must read while it writes
        reader.start()
        for off in range(0, len(data), MAX_PAYLOAD):
            c.send(encode(STDIN, 1, data[off:off + MAX_PAYLOAD]))
        c.send(encode(STDIN, 1, b""))
        reader.join(30)
        out, err, code = result[0]
        self.assertEqual((out == data, err, code), (True, b"", 0))

    def test_two_channels_at_once(self):
        c = self.connect(); c.hello()
        c.start(1, ["sh", "-c", "sleep 0.3; echo one"])
        c.start(2, ["echo", "two"])
        self.assertEqual(c.collect(2), (b"two\n", b"", 0))
        self.assertEqual(c.collect(1), (b"one\n", b"", 0))

    # -- argv, no shell ---------------------------------------------------------

    def test_argv_is_passed_verbatim_no_shell(self):
        c = self.connect(); c.hello()
        weird = ["a b", "$(id)", "x;y", "`id`", 'q"uote', "back\\slash", "ünï\U0001F600", "", "*"]
        c.start(1, ["printf", "%s\\n"] + weird)
        out, _, code = c.collect(1)
        self.assertEqual(code, 0)
        self.assertEqual(out.decode("utf-8").split("\n")[:-1], weird)

    def test_cwd(self):
        c = self.connect(); c.hello()
        c.start(1, ["pwd"], cwd="/tmp")
        self.assertEqual(c.collect(1)[0], b"/tmp\n")

    def test_v1_args_string_is_refused(self):
        c = self.connect(); c.hello()
        c.send(encode_json(START, 1, start_payload("echo", args="hello world")))
        t, ch, p = c.recv_frame()
        self.assertEqual((t, ch), (ERROR, 1))
        self.assertIn("argv", json.loads(p)["message"])

    def test_v1_file_only_runs_with_empty_args(self):
        c = self.connect(); c.hello()
        c.send(encode_json(START, 1, start_payload("true")))
        t, ch, p = c.recv_frame()
        self.assertEqual((t, ch), (STARTED, 1))
        self.assertEqual(c.collect(1)[2], 0)

    def test_missing_program_is_an_error_not_a_started(self):
        c = self.connect(); c.hello()
        with self.assertRaises(RuntimeError) as cm:
            c.start(1, ["/nonexistent/prog"])
        self.assertIn("could not start", str(cm.exception))

    def test_channel_in_use_and_channel_zero(self):
        c = self.connect(); c.hello()
        c.start(1, ["sleep", "300"])
        with self.assertRaises(RuntimeError):
            c.start(1, ["true"])
        with self.assertRaises(RuntimeError):
            c.start(0, ["true"])
        c.send(encode(KILL, 1))
        c.collect(1)

    # -- protocol robustness ----------------------------------------------------

    def test_unknown_frame_type_is_an_error_and_connection_survives(self):
        c = self.connect(); c.hello()
        c.send(encode(0x42, 9, b"x"))
        t, ch, p = c.recv_frame()
        self.assertEqual((t, ch), (ERROR, 9))
        self.assertIn("0x42", json.loads(p)["message"])
        c.start(1, ["echo", "still alive"])
        self.assertEqual(c.collect(1)[0], b"still alive\n")

    def test_late_input_for_unknown_channel_is_ignored(self):
        c = self.connect(); c.hello()
        c.send(encode(STDIN, 77, b"x"))
        c.send(encode(KILL, 77))
        c.send(encode_json(RESIZE, 77, {"cols": 1, "rows": 1}))
        c.start(1, ["echo", "ok"])
        self.assertEqual(c.collect(1)[0], b"ok\n")

    def test_bad_start_json_is_an_error(self):
        c = self.connect(); c.hello()
        c.send(encode(START, 1, b"{not json"))
        t, ch, _ = c.recv_frame()
        self.assertEqual((t, ch), (ERROR, 1))

    def test_invalid_utf8_in_start_is_refused_and_every_error_is_valid_json(self):
        # Found by fuzz_agent.py: a program name that was not UTF-8 was echoed raw into the Error, which is then not JSON.
        c = self.connect(); c.hello()
        for i, raw in enumerate((b'{"file":"\xff"}', b'{"file":"echo","argv":["echo","\xc0\xaf"]}',
                                 b'{"file":"echo","argv":["\xed\xa0\x80"]}', b'{"file":"echo","argv":["\xe2\x82"]}'), 1):
            c.send(encode(START, i, raw))
            t, ch, p = c.recv_frame()
            self.assertEqual((t, ch), (ERROR, i))
            json.loads(p.decode("utf-8"))
        # well-formed multi-byte text is still passed through verbatim
        c.start(9, ["echo", "café \U0001f600"])
        self.assertEqual(c.collect(9)[0], "café \U0001f600\n".encode())
        # a name that cannot start is echoed back with the offending bytes replaced, still valid JSON
        c.send(encode(START, 10, b'{"file":"/nonexistent/\xe2\x82\xac\\u00e9"}'))
        t, ch, p = c.recv_frame()
        self.assertEqual((t, ch), (ERROR, 10))
        self.assertIn("€é", json.loads(p.decode("utf-8"))["message"])

    def test_repeated_argv_member_replaces_the_first(self):
        c = self.connect(); c.hello()
        c.send(encode(START, 1, b'{"file":"echo","argv":["echo","first"],"argv":["echo","second"]}'))
        t, ch, _ = c.recv_frame()
        self.assertEqual((t, ch), (STARTED, 1))
        self.assertEqual(c.collect(1)[0], b"second\n")

    def test_stdin_overflow_kills_once_and_later_input_is_dropped(self):
        c = self.connect(); c.hello()
        c.start(1, ["sleep", "300"])
        chunk = b"z" * MAX_PAYLOAD
        for _ in range(8):
            c.send(encode(STDIN, 1, chunk))
        errors, code = 0, None
        while code is None:
            t, ch, p = c.recv_frame()
            if t == ERROR:
                errors += 1
            elif t == EXIT:
                code = json.loads(p)["exit_code"]
        self.assertEqual((errors, code), (1, 137))
        c.send(encode(START, 2, json.dumps(start_payload("echo", argv=["echo", "alive"])).encode()))
        t, ch, p = c.recv_frame()
        self.assertEqual((t, ch), (STARTED, 2))
        self.assertEqual(c.collect(2)[0], b"alive\n")

    # -- a host that stops reading -------------------------------------------------
    # The agent queues at most OUT_SOFT_CAP (1 MiB) of child output for a host that does not read, then stops reading
    # the children; it must keep reading host frames meanwhile. A host that takes nothing for the stall timeout loses
    # the connection. See "Outbound queue" in hyperward-agent.c.

    @staticmethod
    def _serve_pid(agent: Agent, timeout: float = 5.0) -> int:
        end = time.time() + timeout
        while time.time() < end:
            kids = children_of(agent.proc.pid)
            if kids:
                return kids[0]
            time.sleep(0.02)
        raise AssertionError("no connection process found")

    def _unread_flood_then_kill(self, pty: bool) -> None:
        agent = Agent(self.binary, "--allow-peer-cid", "1")
        try:
            c = Client(agent.port); c.hello()
            serve = self._serve_pid(agent)
            fds0 = fd_count(serve)
            pid = (c.start_pty if pty else c.start)(1, ["yes", "flood"])
            pid2 = c.start(2, ["sleep", "300"])
            time.sleep(1.0)  # the host does not read: the socket buffer and the agent's queue fill, then yes blocks
            self.assertTrue(Path(f"/proc/{pid}").exists())
            t0 = time.time()
            c.send(encode(KILL, 2))  # a Kill on another channel, and then the flooding one
            c.send(encode(KILL, 1))
            self.assertTrue(pid_gone(pid2, 3.0), "Kill was not processed while the host was not reading")
            self.assertTrue(pid_gone(pid, 3.0), "Kill of the flooding channel was not processed")
            self.assertLess(time.time() - t0, 3.0)
            hwm = int(next(l for l in Path(f"/proc/{serve}/status").read_text().splitlines() if l.startswith("VmHWM")).split()[1])
            self.assertLess(hwm, 400 * 1024, f"connection process peaked at {hwm} KiB")  # bounded queue, not the whole flood
            exits = {}
            while len(exits) < 2:  # everything queued is still delivered, in order, then both Exits
                t, ch, p = c.recv_frame(timeout=10)
                if t == EXIT:
                    exits[ch] = json.loads(p)["exit_code"]
            self.assertEqual(exits, {1: 137, 2: 137})
            deadline = time.time() + 5
            while (children_of(serve) or fd_count(serve) != fds0) and time.time() < deadline:
                time.sleep(0.05)
            self.assertEqual(children_of(serve), [])
            self.assertEqual(fd_count(serve), fds0)
            c.send(encode_json(START, 3, start_payload("echo", argv=["echo", "alive"])))
            self.assertEqual(c.collect(3)[0], b"alive\n")
            c.close()
            deadline = time.time() + 5
            while Path(f"/proc/{serve}").exists() and time.time() < deadline:
                time.sleep(0.05)
            self.assertFalse(Path(f"/proc/{serve}").exists())
        finally:
            agent.stop()

    def test_unread_output_flood_does_not_block_kill_pipe(self):
        self._unread_flood_then_kill(pty=False)

    def test_unread_output_flood_does_not_block_kill_pty(self):
        self._unread_flood_then_kill(pty=True)

    def test_backed_up_output_is_delivered_in_full_and_in_order_once_the_host_reads(self):
        c = self.connect(); c.hello()
        c.start(1, ["sh", "-c", "head -c 6000000 /dev/zero | tr '\\0' x; echo done >&2; exit 3"])
        time.sleep(1.0)  # about 1 MiB is queued, the rest waits in the pipe
        out, err, code = c.collect(1)
        self.assertEqual((len(out), set(out), err, code), (6000000, {ord("x")}, b"done\n", 3))

    def test_stdin_still_works_while_output_is_backed_up(self):
        agent = Agent(self.binary, "--allow-peer-cid", "1")
        try:
            c = Client(agent.port); c.hello()
            serve = self._serve_pid(agent)
            c.start_pty(1, ["yes", "flood"])
            time.sleep(1.0)
            c.send(encode_json(RESIZE, 1, {"cols": 91, "rows": 33}))
            c.send(encode(STDIN, 1, b"\x03"))  # Ctrl-C through the tty: SIGINT for the foreground group
            deadline = time.time() + 5
            while children_of(serve) and time.time() < deadline:
                time.sleep(0.05)
            self.assertEqual(children_of(serve), [], "the child did not see Stdin while the host was not reading")
            c.close()
        finally:
            agent.stop()

    def test_wedged_host_is_disconnected_after_the_stall_timeout(self):
        agent = Agent(self.binary, "--allow-peer-cid", "1", "--stall-ms", "1500")
        try:
            c = Client(agent.port); c.hello()
            serve = self._serve_pid(agent)
            pid = c.start(1, ["yes", "flood"])
            t0 = time.time()
            deadline = t0 + 10
            while Path(f"/proc/{serve}").exists() and time.time() < deadline:
                time.sleep(0.05)
            took = time.time() - t0
            self.assertFalse(Path(f"/proc/{serve}").exists(), "connection process still running with a wedged host")
            self.assertLess(took, 8.0)
            self.assertTrue(pid_gone(pid, 3.0), "child survived the torn-down connection")
            self.assertIn("peer has not read", agent.log_text())
            c.close()
        finally:
            agent.stop()

    def test_too_many_unanswered_requests_close_the_connection(self):
        # Errors are control frames and are not subject to backpressure; 8 MiB of them closes the connection.
        agent = Agent(self.binary, "--allow-peer-cid", "1", "--stall-ms", "600000")
        try:
            c = Client(agent.port); c.hello()
            serve = self._serve_pid(agent)
            c.sock.settimeout(0.5)
            bad = encode(0x42, 1)  # unknown frame type: answered with an Error of about 60 bytes
            try:
                for _ in range(400000):
                    c.sock.sendall(bad)
            except OSError:  # includes socket.timeout
                pass
            deadline = time.time() + 10
            while Path(f"/proc/{serve}").exists() and time.time() < deadline:
                time.sleep(0.05)
            self.assertFalse(Path(f"/proc/{serve}").exists())
            self.assertIn("outbound queue over 8388608 bytes", agent.log_text())
            c.close()
        finally:
            agent.stop()

    def test_oversized_frame_is_refused_and_connection_closed(self):
        c = self.connect(); c.hello()
        c.send(struct.pack("<IBI", 5 + MAX_PAYLOAD + 1, STDIN, 1))  # header only; the agent must not wait for the body
        t, ch, p = c.recv_frame()
        self.assertEqual((t, ch), (ERROR, 0))
        with self.assertRaises(Closed):
            c.recv_frame()

    def test_exactly_max_payload_is_accepted(self):
        c = self.connect(); c.hello()
        c.start(1, ["wc", "-c"])
        c.send(encode(STDIN, 1, b"x" * MAX_PAYLOAD))
        c.send(encode(STDIN, 1, b""))
        self.assertEqual(c.collect(1)[0].strip(), str(MAX_PAYLOAD).encode())

    def test_too_small_frame_length_closes(self):
        c = self.connect(); c.hello()
        c.send(struct.pack("<I", 4) + b"\0" * 4)
        t, ch, _ = c.recv_frame()
        self.assertEqual((t, ch), (ERROR, 0))
        with self.assertRaises(Closed):
            c.recv_frame()

    def test_too_many_channels(self):
        c = self.connect(); c.hello()
        for ch in range(1, 65):
            c.start(ch, ["sleep", "300"])
        with self.assertRaises(RuntimeError) as cm:
            c.start(65, ["sleep", "300"])
        self.assertIn("too many channels", str(cm.exception))
        # Still serving: kill one, then a new channel works.
        c.send(encode(KILL, 1))
        c.collect(1)
        c.start(66, ["echo", "room again"])
        self.assertEqual(c.collect(66)[0], b"room again\n")
        for ch in range(2, 65):
            c.send(encode(KILL, ch))

    def test_split_and_coalesced_writes(self):
        c = self.connect(); c.hello()
        frames = encode_json(START, 1, start_payload("echo", argv=["echo", "x"]))
        for i in range(len(frames)):  # one byte at a time
            c.send(frames[i:i + 1])
        self.assertEqual(c.collect(1)[0], b"x\n")
        c.send(encode_json(START, 2, start_payload("echo", argv=["echo", "a"])) +
               encode_json(START, 3, start_payload("echo", argv=["echo", "b"])))
        self.assertEqual(c.collect(2)[0], b"a\n")
        self.assertEqual(c.collect(3)[0], b"b\n")

    # -- connection lifetime ------------------------------------------------------

    def test_connection_close_kills_children(self):
        c = Client(self.agent.port); c.hello()
        pids = [c.start(1, ["sleep", "300"]), c.start(2, ["sleep", "300"])]
        c.start(3, ["sh", "-c", "sleep 300 & echo $!; wait"])
        t, ch, p = c.recv_frame()
        while not (t == STDOUT and ch == 3):
            t, ch, p = c.recv_frame()
        pids.append(int(p))
        for pid in pids:
            os.kill(pid, 0)  # alive
        c.close()
        for pid in pids:
            self.assertTrue(pid_gone(pid), f"pid {pid} survived the connection")

    def test_agent_serves_a_second_connection_after_the_first_closes(self):
        c1 = Client(self.agent.port); c1.hello(); c1.close()
        c2 = self.connect(); c2.hello()
        c2.start(1, ["echo", "second"])
        self.assertEqual(c2.collect(1)[0], b"second\n")


    # -- pty mode -----------------------------------------------------------------

    def test_pty_echo_through_the_tty(self):
        c = self.connect(); c.hello()
        c.start_pty(1, ["sh", "-c", "read x; echo got:$x"])
        c.send(encode(STDIN, 1, b"abc\n"))
        out, err, code = c.collect(1)
        # The line discipline echoes the typed line (with CR LF), then the program's own output (ONLCR).
        self.assertEqual(out, b"abc\r\ngot:abc\r\n")
        self.assertEqual((err, code), (b"", 0))

    def test_pty_stderr_is_merged_into_stdout(self):
        c = self.connect(); c.hello()
        c.start_pty(1, ["sh", "-c", "echo out; echo err >&2"])
        seen = []
        out = bytearray()
        while True:
            t, ch, p = c.recv_frame()
            seen.append(t)
            if t == STDOUT:
                out += p
            elif t == EXIT:
                break
        self.assertNotIn(STDERR, seen)
        self.assertEqual(bytes(out), b"out\r\nerr\r\n")

    def test_pty_child_has_a_session_and_a_controlling_terminal(self):
        c = self.connect(); c.hello()
        pid = c.start_pty(1, ["sh", "-c", "[ -t 0 ] && [ -t 1 ] && [ -t 2 ] && echo ttys; cat /proc/self/stat"])
        out, _, code = c.collect(1)
        self.assertEqual(code, 0)
        self.assertIn(b"ttys\r\n", out)
        stat = out.split(b"ttys\r\n", 1)[1].decode()
        f = stat[stat.rindex(")") + 2:].split()
        pgrp, session, tty_nr, tpgid = int(f[2]), int(f[3]), int(f[4]), int(f[5])
        self.assertEqual(session, pid)  # setsid: the child leads its own session
        self.assertEqual(pgrp, pid)
        self.assertNotEqual(tty_nr, 0)
        self.assertEqual(tpgid, pid)  # the controlling terminal's foreground group is the child's

    def test_pty_initial_window_size(self):
        c = self.connect(); c.hello()
        c.start_pty(1, ["stty", "size"], cols=100, rows=30)
        out, _, code = c.collect(1)
        self.assertEqual((out, code), (b"30 100\r\n", 0))

    def test_pty_resize_is_seen_by_stty_size(self):
        c = self.connect(); c.hello()
        c.start_pty(1, ["sh", "-c", "read x; stty size"], cols=80, rows=24)
        c.send(encode_json(RESIZE, 1, {"cols": 132, "rows": 43}))
        c.send(encode(STDIN, 1, b"\n"))
        out, _, code = c.collect(1)
        self.assertIn(b"43 132\r\n", out)
        self.assertEqual(code, 0)

    def test_pty_resize_delivers_sigwinch(self):
        c = self.connect(); c.hello()
        c.start_pty(1, ["sh", "-c", "trap 'stty size; exit 0' WINCH; echo ready; while :; do sleep 0.05; done"])
        c.read_until(1, b"ready\r\n")
        c.send(encode_json(RESIZE, 1, {"cols": 70, "rows": 20}))
        out, _, code = c.collect(1)
        self.assertIn(b"20 70\r\n", out)
        self.assertEqual(code, 0)

    def test_pty_bad_resize_is_ignored_and_pipe_resize_is_ignored(self):
        c = self.connect(); c.hello()
        c.start_pty(1, ["sh", "-c", "read x; stty size"], cols=90, rows=25)
        c.send(encode(RESIZE, 1, b"not json"))
        c.send(encode_json(RESIZE, 1, {"cols": 0, "rows": 5}))
        c.send(encode_json(RESIZE, 1, {"cols": 70000, "rows": 5}))
        c.send(encode_json(RESIZE, 9, {"cols": 10, "rows": 10}))  # unknown channel
        c.start(2, ["echo", "pipe"])
        c.send(encode_json(RESIZE, 2, {"cols": 10, "rows": 10}))
        c.send(encode(STDIN, 1, b"\n"))
        out, _, code = c.collect(1)
        self.assertIn(b"25 90\r\n", out)
        self.assertEqual(code, 0)
        self.assertEqual(c.collect(2)[0], b"pipe\n")

    def test_pty_ctrl_c_byte_is_sigint_for_the_foreground_group(self):
        c = self.connect(); c.hello()
        c.start_pty(1, ["sleep", "300"])
        time.sleep(0.2)
        c.send(encode(STDIN, 1, b"\x03"))
        out, _, code = c.collect(1)
        self.assertEqual(code, 128 + signal.SIGINT)
        self.assertIn(b"^C", out)  # ECHOCTL echoes the control character

    def test_pty_ctrl_c_runs_a_sigint_trap(self):
        c = self.connect(); c.hello()
        c.start_pty(1, ["sh", "-c", "trap 'echo got-int; exit 3' INT; echo ready; while :; do sleep 0.05; done"])
        c.read_until(1, b"ready\r\n")
        c.send(encode(STDIN, 1, b"\x03"))
        out, _, code = c.collect(1)
        self.assertIn(b"got-int\r\n", out)
        self.assertEqual(code, 3)

    def test_pty_interactive_cat(self):
        c = self.connect(); c.hello()
        c.start_pty(1, ["cat"])
        for word in (b"one", b"two", b"three"):
            c.send(encode(STDIN, 1, word + b"\n"))
            # echo, then cat's copy of the line
            got = c.read_until(1, word + b"\r\n" + word + b"\r\n")
            self.assertTrue(got.endswith(word + b"\r\n" + word + b"\r\n"), got)
        c.send(encode(STDIN, 1, b""))  # an empty Stdin cannot close a pty: ignored
        c.send(encode(STDIN, 1, b"four\n"))
        c.read_until(1, b"four\r\nfour\r\n")
        c.send(encode(STDIN, 1, b"\x04"))  # Ctrl-D at the start of a line is end of file for cat
        out, _, code = c.collect(1)
        self.assertEqual(code, 0)

    def test_pty_exit_with_output_still_queued(self):
        c = self.connect(); c.hello()
        c.start_pty(1, ["sh", "-c", "printf queued-marker; exit 5"])
        time.sleep(0.5)  # the child has exited and been reaped; its output sits in the pty
        out, _, code = c.collect(1)
        self.assertEqual((out, code), (b"queued-marker", 5))

    def test_pty_exit_while_a_lot_of_output_is_unread(self):
        c = self.connect(); c.hello()
        c.start_pty(1, ["sh", "-c", "head -c 300000 /dev/zero | tr '\\0' x; exit 7"])
        time.sleep(0.5)  # the writer is blocked on a full pty until we read
        out, _, code = c.collect(1)
        self.assertEqual((len(out), set(out), code), (300000, {ord("x")}, 7))

    @unittest.skipUnless(shutil.which("setsid"), "needs setsid(1)")
    def test_pty_exit_is_not_held_up_by_a_background_process_keeping_the_tty(self):
        c = self.connect(); c.hello()
        t0 = time.time()
        c.start_pty(1, ["sh", "-c", "setsid sleep 6 & echo bg; exit 4"])
        out, _, code = c.collect(1)
        self.assertLess(time.time() - t0, 3.0)
        self.assertIn(b"bg\r\n", out)
        self.assertEqual(code, 4)

    def test_pty_kill_and_group(self):
        c = self.connect(); c.hello()
        c.start_pty(1, ["sh", "-c", "sleep 300 & echo $!; wait"])
        grandchild = int(c.read_until(1, b"\r\n").strip())
        os.kill(grandchild, 0)
        c.send(encode(KILL, 1))
        _, _, code = c.collect(1)
        self.assertEqual(code, 137)
        self.assertTrue(pid_gone(grandchild), "the pty child's group survived Kill")
        c.send(encode(KILL, 1))  # late Kill for a finished channel is ignored
        c.start(2, ["echo", "still-alive"])
        self.assertEqual(c.collect(2)[0], b"still-alive\n")

    def test_pty_connection_close_kills_children(self):
        c = Client(self.agent.port); c.hello()
        pid = c.start_pty(1, ["sleep", "300"])
        os.kill(pid, 0)
        c.close()
        self.assertTrue(pid_gone(pid), "the pty child survived the connection")

    def test_pty_bad_size_is_an_error(self):
        c = self.connect(); c.hello()
        for pty in ({"cols": 0, "rows": 24}, {"cols": 80}, {"cols": "80", "rows": 24}, {"cols": 1.5, "rows": 24},
                    {"cols": 40000, "rows": 24}, {}, 5):
            c.send(encode_json(START, 1, start_payload("echo", argv=["echo"], pty=pty)))
            t, ch, p = c.recv_frame()
            self.assertEqual((t, ch), (ERROR, 1), pty)
            self.assertIn("bad start", json.loads(p)["message"])

    def test_pty_missing_program_is_an_error(self):
        c = self.connect(); c.hello()
        with self.assertRaises(RuntimeError) as cm:
            c.start_pty(1, ["/nonexistent/prog"])
        self.assertIn("could not start", str(cm.exception))
        c.start_pty(1, ["echo", "after"])  # the channel id is free again
        self.assertEqual(c.collect(1)[0], b"after\r\n")

    def test_pty_and_pipe_channels_side_by_side(self):
        c = self.connect(); c.hello()
        c.start_pty(1, ["cat"])
        c.start(2, ["cat"])
        c.send(encode(STDIN, 2, b"pipe\n")); c.send(encode(STDIN, 2, b""))
        self.assertEqual(c.collect(2)[0], b"pipe\n")
        c.send(encode(STDIN, 1, b"tty\n"))
        c.read_until(1, b"tty\r\ntty\r\n")
        c.send(encode(KILL, 1))
        self.assertEqual(c.collect(1)[2], 137)

    def test_pty_open_close_cycles_leak_no_fd_and_no_zombie(self):
        agent = Agent(self.binary, "--allow-peer-cid", "1")
        try:
            c = Client(agent.port); c.hello()
            serve = None
            deadline = time.time() + 5
            while serve is None and time.time() < deadline:
                kids = children_of(agent.proc.pid)
                serve = kids[0] if kids else None
                time.sleep(0.02)
            self.assertIsNotNone(serve, "no connection process found")

            def cycle(i: int) -> None:
                ch = i + 1
                if i % 3 == 0:
                    c.start_pty(ch, ["true"])
                    self.assertEqual(c.collect(ch)[2], 0)
                elif i % 3 == 1:
                    c.start_pty(ch, ["cat"])
                    c.send(encode(KILL, ch))
                    self.assertEqual(c.collect(ch)[2], 137)
                else:
                    c.start_pty(ch, ["sh", "-c", "echo hi; exit 2"])
                    self.assertEqual(c.collect(ch)[2], 2)

            for i in range(5):  # warm up: the first cycles may allocate lazily
                cycle(i)
            base = fd_count(serve)
            for i in range(5, 105):
                cycle(i)
            self.assertEqual(fd_count(serve), base, "descriptors leaked by 100 pty open/close cycles")
            zombies = [k for k in children_of(serve) if proc_stat(k)[0] == "Z"]
            self.assertEqual(zombies, [])
            self.assertEqual(children_of(serve), [], "children left after every channel exited")
            # the same, with the connection ending while ptys are open
            for ch in range(200, 210):
                c.start_pty(ch, ["cat"])
            c.close()
            deadline = time.time() + 5
            while Path(f"/proc/{serve}").exists() and time.time() < deadline:
                time.sleep(0.05)
            self.assertFalse(Path(f"/proc/{serve}").exists())
        finally:
            agent.stop()

    # -- added by the mutation sweep of hyperward-agent.c (docs/mutation-sweep-agent-linux.md) ---------------------------

    def _raw_start(self, c: Client, ch: int, raw: bytes):
        """Sends a raw Start payload; returns ('started', None) or ('error', message) and leaves the channel answered."""
        c.send(encode(START, ch, raw))
        t, got, p = c.recv_frame()
        self.assertEqual(got, ch)
        if t == STARTED:
            return "started", None
        self.assertEqual(t, ERROR, raw)
        return "error", json.loads(p.decode("utf-8"))["message"]

    def _start_accepted(self, c: Client, ch: int, raw: bytes) -> bytes:
        self.assertEqual(self._raw_start(c, ch, raw)[0], "started", raw)
        return c.collect(ch)[0]

    def test_utf8_acceptance_table(self):
        c = self.connect(); c.hello()
        valid = ["c280", "dfbf", "e0a080", "e18080", "ecbfbf", "ed8080", "ed9fbf", "ee8080", "efbfbf",
                 "f0908080", "f1808080", "f3bfbfbf", "f4808080", "f48fbfbf"]
        invalid = ["80", "bf", "c080", "c1bf", "c2", "c241", "c2c0", "dfc0", "df7f", "e080", "e08080", "e09fbf", "e0a0",
                   "e0a041", "e0a0c0", "e18041", "e180c0", "eda080", "edbfbf", "f0", "f08080", "f08fbfbf", "f09080",
                   "f0908041", "f09080c0", "f090c080", "f0c08080", "f4908080", "f5808080", "f8808080", "fe", "ff"]
        ch = 1
        for h in valid:
            raw = bytes.fromhex(h)
            out = self._start_accepted(c, ch, b'{"file":"echo","argv":["echo","' + raw + b'"]}')
            self.assertEqual(out, raw + b"\n", h)
            ch += 1
        for h in invalid:
            raw = bytes.fromhex(h)
            kind, msg = self._raw_start(c, ch, b'{"file":"echo","argv":["echo","' + raw + b'"]}')
            self.assertEqual((kind, msg), ("error", "bad start message"), h)
            ch += 1
        # a sequence cut off by the end of the whole payload is refused too
        self.assertEqual(self._raw_start(c, ch, b'{"file":"\xe2\x82')[0], "error")

    def test_error_message_is_escaped_and_always_valid_json(self):
        c = self.connect(); c.hello()
        name = '/nonexistent/a"b\\c\x01\x1f \x7f\n\t'
        c.send(encode_json(START, 1, {"file": name}))
        t, ch, raw = c.recv_frame()
        self.assertEqual((t, ch), (ERROR, 1))
        self.assertEqual(json.loads(raw.decode("utf-8"))["message"], f"could not start {name}: No such file or directory")
        for piece in (b'a\\"b', b'\\\\c', b'\\u0001\\u001f \\u007f\\u000a\\u0009'):
            self.assertIn(piece, raw)
        # a message cut by the 512-byte buffer in the middle of a character: the half character becomes U+FFFD each
        c.send(encode_json(START, 2, {"file": "/nonexistent/" + "\u20ac" * 400}))
        t, ch, raw = c.recv_frame()
        self.assertEqual((t, ch), (ERROR, 2))
        self.assertEqual(json.loads(raw.decode("utf-8"))["message"],
                         "could not start /nonexistent/" + "\u20ac" * 160 + "\ufffd\ufffd")
        # the cut can leave a lone continuation byte (U+2000 is E2 80 80, cut after E2 80), and a message that ends exactly
        # on a character boundary keeps its last character
        c.send(encode_json(START, 5, {"file": "/nonexistent/" + " " * 400}))
        t, ch, raw = c.recv_frame()
        self.assertEqual(json.loads(raw.decode("utf-8"))["message"],
                         "could not start /nonexistent/" + " " * 160 + "��")
        c.send(encode_json(START, 6, {"file": "/nonexistent/" + "é" * 300}))
        t, ch, raw = c.recv_frame()
        self.assertEqual(json.loads(raw.decode("utf-8"))["message"], "could not start /nonexistent/" + "é" * 241)
        # control characters grow six-fold when escaped: the message is cut to fit and the JSON still closes its string
        c.send(encode_json(START, 3, {"file": "/n/" + "\x01" * 500}))
        t, ch, raw = c.recv_frame()
        self.assertEqual((t, ch), (ERROR, 3))
        self.assertLessEqual(len(raw), 2048)
        msg = json.loads(raw.decode("utf-8"))["message"]
        self.assertTrue(msg.startswith("could not start /n/\x01\x01"), msg[:40])
        c.start(4, ["echo", "still alive"])
        self.assertEqual(c.collect(4)[0], b"still alive\n")

    def test_json_string_escapes_in_argv(self):
        c = self.connect(); c.hello()
        lit = (r'a\bb\fc\nd\re\tf\/g\"h\\i\u0041\u00e9\u00E9\u0123\u4567\u89ab\ucdef\u89AB\uCDEF\u007f\u0080\u07ff\u0800'
               r'\uffff\ud800\udc00\udbff\udfff\uD83D\uDE00 end')
        expected = json.loads('"' + lit + '"')
        out = self._start_accepted(c, 1, b'{"file":"printf","argv":["printf","%s|","' + lit.encode() + b'"]}')
        self.assertEqual(out, expected.encode("utf-8") + b"|")
        ch = 2
        for bad in (r'\ud800', r'\ud800x', r'\ud800\u0041', r'\ud800\ud800', r'\ud800\udbff', r'\ud800\ue000', r'\ud800\udc',
                    r'\udc00\udc00', r'\udc00', r'\udc01', r'\udfff', r'\u0000', r'\q', r'\u12', r'\u12"', r'\u12g4', r'\uzzzz', r'\u00G0', r'\u000g'):
            kind, msg = self._raw_start(c, ch, b'{"file":"echo","argv":["echo","' + bad.encode() + b'"]}')
            self.assertEqual((kind, msg), ("error", "bad start message"), bad)
            ch += 1
        # a literal control character inside a string is not JSON; a space is
        for raw in (b"\x00", b"\x0a", b"\x1f"):
            self.assertEqual(self._raw_start(c, ch, b'{"file":"echo","argv":["echo","a' + raw + b'b"]}')[0], "error", raw)
            ch += 1
        self.assertEqual(self._start_accepted(c, ch, b'{"file":"echo","argv":["echo","a b"]}'), b"a b\n")
        # an unterminated string at the end of the payload
        self.assertEqual(self._raw_start(c, ch + 1, b'{"file":"echo","argv":["echo","abc')[0], "error")

    def test_json_structure_edge_cases(self):
        c = self.connect(); c.hello()
        ws = b'{ \t\r\n"file" \t: \r\n"echo" ,\r"argv"\n:\t[ "echo" ,\r\n "x" ] \r\n}'
        self.assertEqual(self._start_accepted(c, 1, ws), b"x\n")
        self.assertEqual(self._start_accepted(c, 2, b'{"file":"echo","cwd":null,"args":null,"argv":null,"pty":null}'), b"\n")
        self.assertEqual(self._start_accepted(c, 3, b'{"file":"echo","argv":["echo","y"],"x":[null,true,false,-1.5e+3,+2,{"a":[],"b":{}}]}'), b"y\n")
        self.assertEqual(self._start_accepted(c, 4, b'{"file":"echo","argv":["echo"],"a":{},"b":[],"c":[[]],"d":"s\\\\"}'), b"\n")
        ch = 5
        for bad in (b'{"file":"echo","cwd":nulx}', b'{"file":"echo","cwd":nul}', b'{"file":"echo","cwd":nu}', b'{}', b'{ }',
                    b'{"file":"echo","x":{"a" 1}}', b'{"file":"echo","x":{1:2}}', b'{"file":"echo","x":[1 2]}',
                    b'{"file":"echo","x":[1,]}', b'{"file":"echo","x":{"a":1}', b'{"file":"echo","x":[1}',
                    b'{"file":"echo","x":}', b'{"file":"echo","x":tru!}', b'{"file":"echo"} trailing', b'{"file":"echo"',
                    b'{"file":"echo",}', b'["echo"]', b'{"file":"echo","argv":"echo"}', b'{"file":"echo","argv":["echo",1]}',
                    b'{"file":"echo","argv":["echo" "x"]}', b'{"file":"echo","argv":["echo",]}', b'{"file":"echo","argv":["echo"}',
                    b'{"file":"echo" "argv":["echo"]}', b'{"file":5}', b'{"file":"echo","cwd":5}', b'{"file":"echo","pty":5}',
                    b'{"file":"echo","pty":[]}', b'{"file"x"echo"}', b'{"file":"echo","argv"x["echo"]}', b'{"file"',
                    b'x"file":"echo"}', b'{xfile":"echo"}', b'{"file":xecho"}', b'{"file":"echo","x":{ya":1}}',
                    b'{"file":"echo","x":{"a"x1}}', b'{"file":"echo","argv":x"echo"]}', b'{"file":"echo","argv":["echo",xa"]}'):
            kind, msg = self._raw_start(c, ch, bad)
            self.assertEqual((kind, msg), ("error", "bad start message"), bad)
            ch += 1
        # nesting: 17 levels are skipped, 18 are refused, and a million cannot crash the agent
        for depth, ok in ((17, True), (18, False), (600000, False)):
            raw = b'{"file":"echo","argv":["echo","d"],"x":' + b"[" * depth + b"]" * (depth if depth < 1000 else 0) + b"}"
            kind, _ = self._raw_start(c, ch, raw)
            self.assertEqual(kind, "started" if ok else "error", depth)
            if ok:
                self.assertEqual(c.collect(ch)[0], b"d\n")
            ch += 1
        c.start(ch, ["echo", "alive"])
        self.assertEqual(c.collect(ch)[0], b"alive\n")

    def test_pty_size_member_rules(self):
        c = self.connect(); c.hello()
        P = b'{"file":"sh","argv":["sh","-c","read x; stty size"],"pty":'
        ch = 1
        for size, want in ((b'{"cols":80,"rows":24,"x":[1,{"y":null}]}', b"24 80"), (b'{"rows":1,"cols":1}', b"1 1"),
                           (b'{"cols":32767,"rows":32767}', b"32767 32767"), (b' {\r\n"cols" : 7 ,\t"rows":9 }', b"9 7")):
            self.assertEqual(self._raw_start(c, ch, P + size + b"}")[0], "started", size)
            c.send(encode(STDIN, ch, b"\n"))
            self.assertIn(want + b"\r\n", c.collect(ch)[0], size)
            ch += 1
        for size in (b'{"cols":32768,"rows":24}', b'{"cols":80,"rows":32768}', b'{"cols":0,"rows":24}', b'{"cols":80,"rows":0}',
                     b'{"cols":-1,"rows":24}', b'{"cols":8.0,"rows":24}', b'{"cols":8e1,"rows":24}', b'{"cols":8E1,"rows":24}',
                     b'{"cols":"80","rows":24}', b'{"cols":80}', b'{"rows":24}', b'{}', b'{"cols":5,"rows":5,"cols":0}',
                     b'{"cols":80,"rows":24,"x":}', b'{"cols":80,"rows":24', b'{"cols":80,"rows":24,}', b'{"cols":80 "rows":24}',
                     b'{"cols" 80,"rows":24}', b'[80,24]', b'{"cols"x80,"rows":24}', b'x"cols":80,"rows":24}'):
            self.assertEqual(self._raw_start(c, ch, P + size + b"}"), ("error", "bad start message"), size)
            ch += 1
        # Resize: every refused size leaves the window as it was
        for size in (b'{"cols":32768,"rows":5}', b'{"cols":5,"rows":32768}', b'{"cols":1,"rows":5}x', b'{"cols":50,"rows":20',
                     b'{"rows":20}', b'{"cols":50}', b'{"cols":5,"rows":5,"cols":0}', b'{"cols":50,"rows":20,"x":}',
                     b'{"cols":50,"rows":20,}', b'{"cols":50,"rows":20} {}', b'{"cols":5.5,"rows":5}', b'', b'x"cols":50,"rows":20}', b'{"cols"x50,"rows":20}'):
            c.start_pty(ch, ["sh", "-c", "read x; stty size"], cols=90, rows=25)
            c.send(encode(RESIZE, ch, size))
            c.send(encode(STDIN, ch, b"\n"))
            self.assertIn(b"25 90\r\n", c.collect(ch)[0], size)
            ch += 1
        c.start_pty(ch, ["sh", "-c", "read x; stty size"], cols=90, rows=25)
        c.send(encode(RESIZE, ch, b'{"cols":50,"rows":20,"x":[1,{"y":null}]}'))
        c.send(encode(STDIN, ch, b"\n"))
        self.assertIn(b"20 50\r\n", c.collect(ch)[0])

    def test_argv_limit_is_1024_entries(self):
        c = self.connect(); c.hello()
        c.start(1, ["true"] + ["x"] * 1023)
        self.assertEqual(c.collect(1)[2], 0)
        c.send(encode_json(START, 2, start_payload("true", argv=["true"] + ["x"] * 1024)))
        t, ch, p = c.recv_frame()
        self.assertEqual((t, ch, json.loads(p)["message"]), (ERROR, 2, "bad start message"))
        c.send(encode_json(START, 3, start_payload("true", argv=["true"] + ["x"] * 1023)))
        self.assertEqual(c.recv_frame()[0], STARTED)

    def test_stdin_queue_limit_is_4_mib_beyond_the_pipe(self):
        r, w = os.pipe()
        pipe_size = fcntl.fcntl(w, 1032)  # F_GETPIPE_SZ: what the child's stdin pipe holds before the agent queues
        os.close(r); os.close(w)
        c = self.connect(); c.hello()
        c.start(1, ["sleep", "300"])
        c.send(encode(STDIN, 1, b"p" * pipe_size))
        time.sleep(0.3)
        for _ in range(4):  # exactly 4 MiB queued: allowed
            c.send(encode(STDIN, 1, b"q" * (1 << 20)))
        with self.assertRaises(socket.timeout):
            c.recv_frame(timeout=1.0)
        c.send(encode(STDIN, 1, b"r"))  # one byte more: refused, the process is killed
        t, ch, p = c.recv_frame(timeout=5)
        self.assertEqual((t, ch), (ERROR, 1))
        self.assertIn("too much input", json.loads(p)["message"])
        self.assertEqual(c.collect(1)[2], 137)

    def test_output_queue_stops_at_the_soft_cap(self):
        agent = Agent(self.binary, "--allow-peer-cid", "1")
        try:
            c = Client(agent.port); c.hello()
            serve = self._serve_pid(agent)

            def hwm_kib() -> int:
                return int(next(l for l in Path(f"/proc/{serve}/status").read_text().splitlines() if l.startswith("VmHWM")).split()[1])

            base = hwm_kib()
            c.start(1, ["yes", "flood"])
            time.sleep(1.5)  # the socket buffer fills, then the queue, then yes blocks on its pipe
            grown = hwm_kib() - base
            if not SANITIZED:
                self.assertGreater(grown, 900, "the queue stopped far below 1 MiB")
                self.assertLess(grown, 1300, f"the queue grew to {grown} KiB: more than the 1 MiB soft cap")
            c.close()
        finally:
            agent.stop()

    def test_bad_frame_length_says_which_limit(self):
        c = self.connect(); c.hello()
        c.send(struct.pack("<I", 4))
        t, ch, p = c.recv_frame()
        self.assertEqual((t, ch), (ERROR, 0))
        self.assertIn("too small", json.loads(p)["message"])
        with self.assertRaises(Closed):
            c.recv_frame()
        c = self.connect(); c.hello()
        c.send(struct.pack("<I", 5 + MAX_PAYLOAD + 1))
        t, ch, p = c.recv_frame()
        self.assertEqual((t, ch), (ERROR, 0))
        self.assertIn("1 MiB", json.loads(p)["message"])
        with self.assertRaises(Closed):
            c.recv_frame()
        c = self.connect(); c.hello()  # a length of exactly 5 is an empty frame, not a bad length
        c.send(struct.pack("<IBI", 5, 0x42, 3))
        self.assertEqual(c.recv_frame()[:2], (ERROR, 3))
        c.start(1, ["echo", "ok"])
        self.assertEqual(c.collect(1)[0], b"ok\n")

    def test_connection_with_a_full_queue_ends_at_once_when_the_peer_is_gone(self):
        agent = Agent(self.binary, "--allow-peer-cid", "1")
        try:
            c = Client(agent.port); c.hello()
            serve = self._serve_pid(agent)
            c.start(1, ["yes", "flood"])
            time.sleep(1.0)  # queue full, nothing read
            t0 = time.time()
            c.close()  # with unread data pending, so the peer sees a reset
            while Path(f"/proc/{serve}").exists() and time.time() - t0 < 5:
                time.sleep(0.01)
            took = time.time() - t0
            self.assertFalse(Path(f"/proc/{serve}").exists())
            self.assertLess(took, 0.4, "the final flush kept trying against a peer that is gone")
        finally:
            agent.stop()

    def _env_agent(self, **env) -> Agent:
        agent = Agent(self.binary, "--allow-peer-cid", "1", env=env)
        self.addCleanup(agent.stop)
        return agent

    def test_program_lookup_without_path_and_with_odd_path_entries(self):
        # no PATH at all: the built-in default is searched
        c = Client(self._env_agent().port); self.addCleanup(c.close); c.hello()
        c.start(1, ["echo", "default path"])
        self.assertEqual(c.collect(1)[0], b"default path\n")
        script = Path(self.tmp) / "hwprog"
        script.write_text("#!/bin/sh\necho ran\n")
        script.chmod(0o755)
        # an empty PATH entry is the current directory
        c = Client(self._env_agent(PATH="/nonexistent:").port); self.addCleanup(c.close); c.hello()
        c.start(1, ["hwprog"], cwd=self.tmp)
        self.assertEqual(c.collect(1)[0], b"ran\n")
        # a PATH entry too long for the agent's buffer is skipped, not overrun
        c = Client(self._env_agent(PATH="/" + "a" * 5000 + ":/usr/bin").port); self.addCleanup(c.close); c.hello()
        c.start(1, ["echo", "long entry"])
        self.assertEqual(c.collect(1)[0], b"long entry\n")
        # not found anywhere, with an entry that is a file (ENOTDIR): still "No such file or directory"
        c = Client(self._env_agent(PATH="/etc/passwd:/nonexistent").port); self.addCleanup(c.close); c.hello()
        with self.assertRaises(RuntimeError) as cm:
            c.start(1, ["hwnosuchprog"])
        self.assertTrue(str(cm.exception).endswith("No such file or directory"), str(cm.exception))
        # the first error that is not "not found" is the one reported: the first directory holds a file that is
        # executable but not a program (ENOEXEC), the second one that is not executable (EACCES)
        a, b = Path(self.tmp) / "pa", Path(self.tmp) / "pb"
        a.mkdir(); b.mkdir()
        (a / "hwbad").write_text("not a program\n"); (a / "hwbad").chmod(0o755)
        (b / "hwbad").write_text("not a program\n"); (b / "hwbad").chmod(0o644)
        c = Client(self._env_agent(PATH=f"{a}:{b}").port); self.addCleanup(c.close); c.hello()
        with self.assertRaises(RuntimeError) as cm:
            c.start(1, ["hwbad"])
        self.assertTrue(str(cm.exception).endswith("Exec format error"), str(cm.exception))
        c = Client(self._env_agent(PATH=f"/nonexistent:{b}").port); self.addCleanup(c.close); c.hello()
        with self.assertRaises(RuntimeError) as cm:
            c.start(1, ["hwbad"])
        self.assertTrue(str(cm.exception).endswith("Permission denied"), str(cm.exception))

    def test_which_member_names_the_program(self):
        c = self.connect(); c.hello()
        # an empty file falls back to argv[0]; so does a missing one; argv wins over a v1 args string
        self.assertEqual(self._start_accepted(c, 1, b'{"file":"","argv":["echo","a"]}'), b"a\n")
        self.assertEqual(self._start_accepted(c, 2, b'{"argv":["echo","b"]}'), b"b\n")
        self.assertEqual(self._start_accepted(c, 3, b'{"file":"echo","args":"ignored","argv":["echo","c"]}'), b"c\n")
        self.assertEqual(self._start_accepted(c, 9, b'{"file":"echo","args":""}'), b"\n")  # an empty v1 args string is no args
        self.assertEqual(self._start_accepted(c, 10, b'{"file":"/nonexistent","file":"echo","argv":["echo","r"]}'), b"r\n")  # last member wins
        self.assertEqual(self._raw_start(c, 4, b'{"file":"","argv":[]}'), ("error", "no program named"))
        self.assertEqual(self._raw_start(c, 5, b'{"file":"","argv":[""]}'), ("error", "no program named"))
        self.assertEqual(self._raw_start(c, 6, b'{"cwd":"/tmp"}'), ("error", "no program named"))
        # no argv: the program is started with itself as argv[0]
        script = Path(self.tmp) / "hwargv0"
        script.write_text('#!/bin/sh\nprintf "%s\\n" "$0"\n')
        script.chmod(0o755)
        c.send(encode_json(START, 7, {"file": str(script)}))
        self.assertEqual(c.recv_frame()[:2], (STARTED, 7))
        self.assertEqual(c.collect(7)[0], f"{script}\n".encode())
        # a working directory that does not exist is an error, not a program run somewhere else
        kind, msg = self._raw_start(c, 8, b'{"file":"echo","argv":["echo","x"],"cwd":"/nonexistent/dir"}')
        self.assertEqual(kind, "error")
        self.assertIn("could not start echo", msg)

    def test_children_inherit_only_stdio_and_term_is_defaulted(self):
        c = Client(self._env_agent(PATH="/usr/local/bin:/usr/bin:/bin").port); self.addCleanup(c.close); c.hello()
        c.start(1, ["sleep", "300"])  # another channel's descriptors must not leak into later children
        c.start_pty(2, ["sleep", "300"])
        c.start(3, ["ls", "-1", "/proc/self/fd"])
        self.assertEqual(sorted(c.collect(3)[0].split()), [b"0", b"1", b"2", b"3"])  # 3 is ls reading the directory
        c.start_pty(4, ["ls", "-1", "/proc/self/fd"])
        self.assertEqual(sorted(c.collect(4)[0].split()), [b"0", b"1", b"2", b"3"])
        c.start_pty(5, ["printenv", "TERM"])
        self.assertEqual(c.collect(5)[0], b"xterm-256color\r\n")  # no TERM in the agent's environment
        c.start(6, ["printenv", "TERM"])
        self.assertEqual(c.collect(6)[2:], (1,))  # a pipe channel gets none
        c = Client(self._env_agent(PATH="/usr/bin:/bin", TERM="vt100").port); self.addCleanup(c.close); c.hello()
        c.start_pty(1, ["printenv", "TERM"])
        self.assertEqual(c.collect(1)[0], b"vt100\r\n")  # the agent's own TERM is kept

    def test_kill_reaches_a_child_that_left_its_process_group(self):
        c = self.connect(); c.hello()
        prog = ("import os,sys,time\n"
                "r=os.fork()\n"
                "if r==0:\n    os.setpgid(0,0); time.sleep(300)\n"
                "time.sleep(0.3); os.setpgid(0,r); print(r, flush=True); time.sleep(300)\n")
        pid = c.start(1, ["python3", "-c", prog])
        grandchild = int(c.read_until(1, b"\n").split()[0])
        try:
            c.send(encode(KILL, 1))
            self.assertTrue(pid_gone(pid, 3.0), "Kill did not reach the process itself")
            os.kill(grandchild, signal.SIGKILL)  # it holds the output pipe, so the Exit waits for it
            self.assertEqual(c.collect(1)[2], 137)
        finally:
            try:
                os.kill(grandchild, signal.SIGKILL)
            except ProcessLookupError:
                pass

    def test_stdin_to_a_child_that_closed_it_does_not_kill_the_connection(self):
        c = self.connect(); c.hello()
        c.start(1, ["sh", "-c", "exec 0<&-; sleep 300"])
        time.sleep(0.3)
        c.send(encode(STDIN, 1, b"nobody listens"))  # EPIPE inside the agent: SIGPIPE must be ignored
        time.sleep(0.2)
        c.start(2, ["echo", "still here"])
        self.assertEqual(c.collect(2)[0], b"still here\n")
        c.send(encode(KILL, 1))
        c.collect(1)

    def test_stdin_close_and_kill_for_channel_zero_touch_nothing(self):
        agent = Agent(self.binary, "--allow-peer-cid", "1")
        try:
            c = Client(agent.port); c.hello()
            serve = self._serve_pid(agent)
            before = sorted(os.listdir(f"/proc/{serve}/fd"))
            for frame in (encode(STDIN, 0, b""), encode(STDIN, 0, b"x"), encode(KILL, 0), encode_json(RESIZE, 0, {"cols": 5, "rows": 5})):
                c.send(frame)
            c.start(1, ["echo", "ok"])
            self.assertEqual(c.collect(1)[0], b"ok\n")
            self.assertEqual(sorted(os.listdir(f"/proc/{serve}/fd")), before)
            c.close()
        finally:
            agent.stop()

    def test_exit_waits_for_stderr_held_open_by_a_background_process(self):
        c = self.connect(); c.hello()
        c.start(1, ["sh", "-c", "(sleep 1; echo late >&2) >/dev/null & exit 0"])
        out, err, code = c.collect(1)
        self.assertEqual((out, err, code), (b"", b"late\n", 0))

    def test_a_frame_one_byte_short_is_not_handled_yet(self):
        c = self.connect(); c.hello()
        frame = encode_json(START, 1, start_payload("echo", argv=["echo", "whole"]))
        c.send(frame[:-1])
        time.sleep(0.4)
        c.send(frame[-1:])
        self.assertEqual(c.recv_frame()[:2], (STARTED, 1))
        self.assertEqual(c.collect(1)[0], b"whole\n")
        # header alone, then the rest
        frame = encode_json(START, 2, start_payload("echo", argv=["echo", "again"]))
        c.send(frame[:3]); time.sleep(0.2); c.send(frame[3:9]); time.sleep(0.2); c.send(frame[9:])
        self.assertEqual(c.collect(2)[0], b"again\n")

    def test_every_channel_with_pending_stdin_and_output_at_once(self):
        c = self.connect(); c.hello()
        for ch in range(1, 65):
            c.send(encode_json(START, ch, start_payload("sh", argv=["sh", "-c", "echo out; echo err >&2; sleep 300"])))
        started = 0
        while started < 64:
            started += c.recv_frame(timeout=10)[0] == STARTED
        for ch in range(1, 65):
            c.send(encode(STDIN, ch, b"i" * 200000))  # the pipe holds 64 KiB, the rest is pending: three descriptors per channel
        time.sleep(0.5)
        for ch in range(1, 65):
            c.send(encode(KILL, ch))
        codes = {}
        while len(codes) < 64:
            t, ch, p = c.recv_frame(timeout=10)
            if t == EXIT:
                codes[ch] = json.loads(p)["exit_code"]
        self.assertEqual(set(codes.values()), {137})
        c.start(70, ["echo", "after"])
        self.assertEqual(c.collect(70)[0], b"after\n")

    def test_listener_descriptor_is_not_inherited_by_connection_processes(self):
        agent = Agent(self.binary, "--allow-peer-cid", "1")
        try:
            c = Client(agent.port); c.hello()
            serve = self._serve_pid(agent)
            socks = [fd for fd in os.listdir(f"/proc/{serve}/fd") if os.readlink(f"/proc/{serve}/fd/{fd}").startswith("socket:")]
            self.assertEqual(len(socks), 1, "only the connection's own socket")
            c.close()
        finally:
            agent.stop()

    def test_hello_version_option(self):
        agent = Agent(self.binary, "--allow-peer-cid", "1", "--hello-version", "1")
        try:
            c = Client(agent.port)
            self.assertEqual(c.hello()["version"], 1)
            c.close()
        finally:
            agent.stop()

    def test_child_gets_default_signal_dispositions_and_its_own_argv0(self):
        c = self.connect(); c.hello()
        c.start(1, ["grep", "SigIgn", "/proc/self/status"])
        ignored = int(c.collect(1)[0].split()[1], 16)
        self.assertEqual(ignored & (1 << 12), 0, "the agent ignores SIGPIPE; its children must not (SIGPIPE is signal 13)")
        c.send(encode_json(START, 2, {"file": "/bin/sh"}))  # no argv: the program name is argv[0]
        self.assertEqual(c.recv_frame()[:2], (STARTED, 2))
        c.send(encode(STDIN, 2, b'echo "[$0]"\nexit\n'))
        self.assertEqual(c.collect(2)[0], b"[/bin/sh]\n")

    def test_agent_log_lines(self):
        agent = Agent(self.binary, "--allow-peer-cid", "1")
        try:
            c = Client(agent.port); c.hello()
            pid = c.start(1, ["sh", "-c", "exit 3"])
            self.assertEqual(c.collect(1)[2], 3)
            c.send(struct.pack("<I", 4))
            with self.assertRaises(Closed):
                while True:
                    c.recv_frame()
            deadline = time.time() + 3
            while "connection closed" not in agent.log_text() and time.time() < deadline:
                time.sleep(0.05)
            log = agent.log_text()
            for line in ("accepted peer cid 1", f"channel 1: started pid {pid}", "channel 1: exit 3", "bad frame length 4; closing",
                         "connection closed"):
                self.assertIn(line, log)
            c.close()
        finally:
            agent.stop()

    def test_exit_is_noticed_without_any_descriptor_event(self):
        c = self.connect(); c.hello()
        t0 = time.time()
        c.start(1, ["sh", "-c", "exec >&- 2>&-; sleep 0.4"])  # output closed at once, the exit comes 0.4 s later with no event
        self.assertEqual(c.collect(1)[2], 0)
        took = time.time() - t0
        self.assertGreater(took, 0.35)
        self.assertLess(took, 1.2, "the exit of a child with its output closed was noticed late")

    def test_exit_waits_for_stdout_held_open_by_a_background_process(self):
        c = self.connect(); c.hello()
        c.start(1, ["sh", "-c", "(sleep 1; echo late) & exit 0"])
        self.assertEqual(c.collect(1), (b"late\n", b"", 0))

    # -- the output queue under a host that reads slowly, or not at all ----------------------------------------------

    @staticmethod
    def _cpu_ticks(pid: int) -> int:
        f = proc_stat(pid)
        return int(f[11]) + int(f[12])  # utime + stime

    @staticmethod
    def _hwm_kib(pid: int) -> int:
        return int(next(l for l in Path(f"/proc/{pid}/status").read_text().splitlines() if l.startswith("VmHWM")).split()[1])

    def test_a_host_that_reads_slowly_but_steadily_is_served_in_bounded_memory(self):
        agent = Agent(self.binary, "--allow-peer-cid", "1", "--stall-ms", "600")
        try:
            c = Client(agent.port); c.hello()
            serve = self._serve_pid(agent)
            base = self._hwm_kib(serve)
            c.start(1, ["yes", "flood"])
            c.sock.settimeout(5)
            total, end = 0, time.time() + 3
            while time.time() < end:
                chunk = c.sock.recv(16384)
                if not chunk:
                    break
                total += len(chunk)
                time.sleep(0.004)  # slower than yes, so the queue never empties; but never 600 ms without a byte taken
            self.assertGreater(total, 4_000_000, "the connection was dropped although the host kept reading")
            if not SANITIZED:
                self.assertLess(self._hwm_kib(serve) - base, 4000, "the queue's memory grew with the bytes that went through it")
            c.close()
        finally:
            agent.stop()

    def test_a_wedged_host_that_keeps_sending_requests_is_still_disconnected(self):
        agent = Agent(self.binary, "--allow-peer-cid", "1", "--stall-ms", "800")
        try:
            c = Client(agent.port); c.hello()
            serve = self._serve_pid(agent)
            c.start(1, ["yes", "flood"])
            time.sleep(0.5)
            c.sock.settimeout(1)
            end = time.time() + 6
            try:
                while Path(f"/proc/{serve}").exists() and time.time() < end:
                    c.sock.sendall(encode(0x42, 1))  # each one adds an Error to the queue the host is not reading
                    time.sleep(0.1)
            except OSError:
                pass
            self.assertFalse(Path(f"/proc/{serve}").exists(), "new frames in the queue restarted the stall clock")
            c.close()
        finally:
            agent.stop()

    def test_the_final_flush_to_a_wedged_peer_is_bounded(self):
        agent = Agent(self.binary, "--allow-peer-cid", "1", "--stall-ms", "500")
        try:
            c = Client(agent.port); c.hello()
            serve = self._serve_pid(agent)
            c.start(1, ["yes", "flood"])
            t0 = time.time()
            while Path(f"/proc/{serve}").exists() and time.time() - t0 < 10:
                time.sleep(0.02)
            took = time.time() - t0
            self.assertFalse(Path(f"/proc/{serve}").exists())
            self.assertLess(took, 2.5, "stall timeout plus the 500 ms final flush; the flush must not run longer")
            c.close()
        finally:
            agent.stop()

    def test_a_paused_connection_does_not_spin_and_never_queues_past_the_cap(self):
        agent = Agent(self.binary, "--allow-peer-cid", "1")
        try:
            c = Client(agent.port); c.hello()
            serve = self._serve_pid(agent)
            base = self._hwm_kib(serve)
            c.start(1, ["yes", "flood"])
            time.sleep(1.0)
            t0 = self._cpu_ticks(serve)
            time.sleep(1.0)
            self.assertLess(self._cpu_ticks(serve) - t0, 25, "the loop kept running with nothing to do while the queue was full")
            c.close()
            deadline = time.time() + 5
            while children_of(agent.proc.pid) and time.time() < deadline:
                time.sleep(0.05)
            # many flooding channels in one poll round: the cap is checked after every read, not once per round
            c = Client(agent.port); c.hello()
            serve = self._serve_pid(agent)
            for ch in range(1, 41):
                c.send(encode_json(START, ch, start_payload("yes", argv=["yes", "flood"])))
            base = self._hwm_kib(serve)
            time.sleep(1.5)
            if not SANITIZED:
                self.assertLess(self._hwm_kib(serve) - base, 1100, "40 flooding channels pushed the queue well past 1 MiB")
            c.close()
        finally:
            agent.stop()

    def test_stdin_still_reaches_a_child_while_output_is_backed_up(self):
        out = Path(self.tmp) / "hwcount"
        out.unlink(missing_ok=True)
        agent = Agent(self.binary, "--allow-peer-cid", "1")
        try:
            c = Client(agent.port); c.hello()
            c.start(1, ["yes", "flood"])
            c.start(2, ["sh", "-c", f"sleep 1; wc -c > {out}"])
            c.send(encode(STDIN, 2, b"s" * 300000))  # 64 KiB fit in the pipe, the rest waits in the agent
            c.send(encode(STDIN, 2, b""))
            deadline = time.time() + 6
            while (not out.exists() or not out.read_text().strip()) and time.time() < deadline:
                time.sleep(0.1)  # the host reads nothing meanwhile: the queue stays full and output is paused
            self.assertEqual(out.read_text().strip() if out.exists() else "", "300000")
            c.close()
        finally:
            agent.stop()

    def test_command_line_is_checked(self):
        for args, text in (([], "usage"), (["any", "--bogus"], "unknown argument --bogus"), (["any", "--stall-ms"], "unknown argument"),
                           (["any", "--hello-version"], "unknown argument"), (["any", "--allow-peer-cid"], "unknown argument")):
            r = subprocess.run([self.binary, *args], capture_output=True, text=True, timeout=10, stdin=subprocess.DEVNULL)
            self.assertEqual(r.returncode, 2, (args, r.stderr))
            self.assertIn(text, r.stderr)
        # a port that is taken cannot be bound a second time
        r = subprocess.run([self.binary, str(self.agent.port)], capture_output=True, text=True, timeout=10, stdin=subprocess.DEVNULL)
        self.assertEqual(r.returncode, 1, r.stderr)
        self.assertIn("bind", r.stderr)


class PeerCidTests(unittest.TestCase):
    """An agent started without --allow-peer-cid serves only CID 2 (the host); loopback shows up as CID 1."""

    def test_connection_from_unexpected_cid_is_refused(self):
        tmp = tempfile.mkdtemp(prefix="hwagent")
        self.addCleanup(shutil.rmtree, tmp, ignore_errors=True)
        binary = os.environ.get("HW_AGENT") or os.path.join(tmp, "hyperward-agent")
        if not os.environ.get("HW_AGENT"):
            subprocess.run(["gcc", "-O2", "-o", binary, str(AGENT_SRC)], check=True)
        agent = Agent(binary)  # no --allow-peer-cid
        self.addCleanup(agent.stop)
        c = Client(agent.port)  # the vsock connect itself succeeds; the agent closes after accept
        self.addCleanup(c.close)
        with self.assertRaises(Closed):
            c.recv_frame()  # no Hello is ever sent
        deadline = time.time() + 3
        while "refused connection from peer cid 1" not in agent.log_text() and time.time() < deadline:
            time.sleep(0.05)
        self.assertIn("refused connection from peer cid 1", agent.log_text())
        time.sleep(0.3)
        self.assertNotIn("accepted peer cid", agent.log_text())  # a refused peer is not then served on the closed descriptor


def dump_frames() -> None:
    """Reference frames for the C# cross-check: one 'name hex' line each (see FrameDump)."""
    big = bytes(range(256)) * 5
    frames = {
        "hello": encode_json(HELLO, 0, {"agent": "hyperward-agent-linux", "version": 2, "os": "Linux 6.6"}),
        "start_v1": encode_json(START, 1, start_payload("cmd.exe", args="/c echo hi", cwd=None)),
        # Quotes make System.Text.Json write \u0022, so this frame is compared after parsing, not byte for byte.
        "start_quoted": encode_json(START, 1, start_payload("cmd.exe", args='/c "echo hi"', cwd="C:\\x")),
        "start_pty": encode_json(START, 2, start_payload("sh", args=None, pty={"cols": 80, "rows": 24})),
        "started": encode_json(STARTED, 1, {"pid": 4242}),
        "stdin": encode(STDIN, 1, b"hello"),
        "stdin_close": encode(STDIN, 1, b""),
        "stdout": encode(STDOUT, 3, big),
        "stderr": encode(STDERR, 4, b"err\n"),
        "exit": encode_json(EXIT, 1, {"exit_code": 137}),
        "resize": encode_json(RESIZE, 2, {"cols": 120, "rows": 40}),
        "kill": encode(KILL, 7),
        "error": encode_json(ERROR, 9, {"message": "Unexpected frame type 0x42."}),
        "max_channel": encode(STDOUT, 0xFFFFFFFF, b"x"),
        "max_payload": encode(STDOUT, 5, b"\xab" * MAX_PAYLOAD),
    }
    text = "".join(f"{name} {data.hex()}\n" for name, data in frames.items())
    i = sys.argv.index("--dump-frames")
    if len(sys.argv) > i + 1:
        Path(sys.argv[i + 1]).write_text(text)
    else:
        sys.stdout.write(text)


if __name__ == "__main__":
    if "--dump-frames" in sys.argv:
        dump_frames()
    else:
        unittest.main(verbosity=2)
