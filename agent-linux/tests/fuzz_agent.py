"""Protocol fuzzer for agent-linux/hyperward-agent.c, driven over the AF_VSOCK loopback like test_agent.py.

    make -C agent-linux fuzz                       # builds the ASan/UBSan agent and runs this
    HW_AGENT=/path/to/agent python3 agent-linux/tests/fuzz_agent.py

Environment:
    HW_FUZZ_ITERATIONS   number of malformed-input scenarios (default 300)
    HW_FUZZ_SEED         integer seed (default: random, printed first so a failure can be replayed)
    HW_AGENT             the binary to test (default: built here with gcc -fsanitize=address,undefined)

Every scenario opens a connection, sends something hostile and then checks, in this order:
  1. the agent process (the listener) is alive, and so is the connection process unless the scenario is one that is
     allowed to end the connection (a bad frame length, raw garbage);
  2. a still-open connection answers a probe (Start of `echo`), so a bad frame did not wedge it;
  3. once every channel has exited, the connection process has the descriptors it started with and no child;
  4. after our side closes, the connection process exits and every pid it announced is gone (no orphans, no zombies);
  5. the listener's own descriptor count did not grow;
  6. the agent's stderr holds no AddressSanitizer / UndefinedBehaviorSanitizer / LeakSanitizer report.
Exit status 0 on success, 1 with the seed, the scenario and the reason otherwise.
"""
from __future__ import annotations

import json
import os
import random
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import test_agent as ta  # noqa: E402
from test_agent import (  # noqa: E402
    ERROR, EXIT, HELLO, KILL, RESIZE, START, STARTED, STDERR, STDIN, STDOUT, Agent, Client, Closed, children_of,
    encode, encode_json, pid_gone, proc_stat,
)

MAX_PAYLOAD = ta.MAX_PAYLOAD
SANITIZER_MARKERS = ("AddressSanitizer", "UndefinedBehaviorSanitizer", "LeakSanitizer", "runtime error:", "SUMMARY:")


class Failure(Exception):
    pass


class Conn:
    """A client plus the bookkeeping the checks need: channels that are running, pids ever announced."""

    def __init__(self, agent: Agent):
        self.c = Client(agent.port)
        self.c.hello()
        self.active: set[int] = set()
        self.pids: set[int] = set()
        self.closed = False
        self.frames: list[tuple[int, int, bytes]] = []

    def send(self, data: bytes) -> bool:
        try:
            self.c.send(data)
            return True
        except OSError:
            self.closed = True
            return False

    def drain(self, quiet: float = 0.25, limit: float = 8.0) -> None:
        """Reads until the line is quiet for `quiet` seconds, the peer closes, or `limit` elapses."""
        end = time.time() + limit
        while time.time() < end:
            try:
                t, ch, p = self.c.recv_frame(timeout=quiet)
            except socket.timeout:
                return
            except (Closed, OSError):
                self.closed = True
                return
            self.frames.append((t, ch, p))
            if t == STARTED:
                self.active.add(ch)
                try:
                    self.pids.add(int(json.loads(p)["pid"]))
                except (ValueError, KeyError, TypeError):
                    raise Failure(f"Started with an unparseable payload {p!r}")
            elif t == EXIT:
                self.active.discard(ch)
            if t in (ERROR, STARTED, EXIT):
                self._check_json(t, p)

    @staticmethod
    def _check_json(t: int, p: bytes) -> None:
        try:
            json.loads(p.decode("utf-8"))
        except ValueError:
            raise Failure(f"frame type {t:#x} carries invalid UTF-8/JSON: {p!r}")

    def kill_all_and_wait(self, limit: float = 10.0) -> None:
        end = time.time() + limit
        while self.active and not self.closed and time.time() < end:
            for ch in sorted(self.active):
                self.send(encode(KILL, ch))
            self.drain(quiet=0.2, limit=1.5)
        if self.active and not self.closed:
            raise Failure(f"channels {sorted(self.active)} did not exit after Kill")

    def probe(self) -> None:
        """An open connection must still answer: run echo on a fresh channel and see its output and exit."""
        ch = 0x7FFF0000 + random.randrange(1000)
        before = len(self.frames)
        if not self.send(encode_json(START, ch, ta.start_payload("echo", argv=["echo", "probe"]))):
            raise Failure("connection closed while sending the probe")
        deadline = time.time() + 8
        out = b""
        while time.time() < deadline:
            self.drain(quiet=0.2, limit=1.0)
            mine = [f for f in self.frames[before:] if f[1] == ch]
            out = b"".join(p for t, c, p in mine if t == STDOUT)
            if any(t == EXIT for t, c, p in mine):
                if out != b"probe\n":
                    raise Failure(f"probe answered {out!r}")
                return
            if self.closed:
                raise Failure("connection closed unexpectedly (probe)")
        raise Failure("no answer to the probe within 8 s")

    def close(self) -> None:
        self.c.close()
        self.closed = True


# -- generators -------------------------------------------------------------

def junk_bytes(rng: random.Random, n: int | None = None) -> bytes:
    return bytes(rng.randrange(256) for _ in range(n if n is not None else rng.randrange(0, 200)))


def junk_text(rng: random.Random) -> str:
    pool = ["", "a", "echo", "/bin/echo", "\u0000", "é", "\ud800", "\U0001f600", "x" * rng.randrange(1, 5000),
            "\n", "\"", "\\", "../../..", "-" * 3, " ", "sh -c id"]
    return rng.choice(pool)


def junk_value(rng: random.Random, depth: int = 0):
    r = rng.randrange(12)
    if r == 0: return None
    if r == 1: return rng.choice([0, -1, 1, 2**15, 2**15 - 1, 2**31, 2**63, -2**63, 2**64 + 5, 10**30])
    if r == 2: return rng.choice([0.5, 1e308, -1e308, 1.0, 1e-9, float("1e400") if False else 1e300])
    if r == 3: return rng.choice([True, False])
    if r == 4: return junk_text(rng)
    if r == 5 and depth < 6: return [junk_value(rng, depth + 1) for _ in range(rng.randrange(0, 5))]
    if r == 6 and depth < 6: return {junk_text(rng)[:8]: junk_value(rng, depth + 1) for _ in range(rng.randrange(0, 4))}
    if r == 7: return [junk_text(rng) for _ in range(rng.randrange(0, 40))]
    if r == 8:
        v: object = []
        for _ in range(rng.randrange(1, 40)):
            v = [v]
        return v
    return junk_text(rng)


def junk_size(rng: random.Random):
    pool = [{"cols": 80, "rows": 24}, {"cols": 0, "rows": 0}, {"cols": -1, "rows": 5}, {"cols": 99999, "rows": 99999},
            {"cols": 32767, "rows": 32767}, {"cols": 32768, "rows": 1}, {"cols": 1.5, "rows": 2},
            {"cols": "80", "rows": 24}, {"cols": 1e308, "rows": 1e308}, {"cols": 80}, {"rows": 24}, {}, [], None,
            {"cols": 2**64, "rows": 2**64}, {"cols": 80, "rows": 24, "cols": 5}, {"cols": [80], "rows": {"a": 1}},
            {"cols": 1, "rows": 1, "x": junk_value(rng)}]
    return rng.choice(pool)


def good_start(rng: random.Random, **over) -> dict:
    d = ta.start_payload("echo", argv=["echo", "fuzz"], cwd=None, pty=None)
    d.update(over)
    return d


def structured_start(rng: random.Random) -> bytes:
    d: dict = {}
    for key in ("file", "args", "argv", "cwd", "pty"):
        if rng.random() < 0.8:
            if key == "pty": d[key] = junk_size(rng) if rng.random() < 0.7 else junk_value(rng)
            elif key == "file": d[key] = rng.choice(["echo", "/bin/echo", "/nonexistent/x", "", None, junk_value(rng)])
            elif key == "argv": d[key] = rng.choice([["echo", "a"], ["echo"], [], None, junk_value(rng), ["echo", "a\u0000b"],
                                                      ["echo"] + ["x"] * rng.choice([5, 1023, 1024, 1025, 3000])])
            elif key == "cwd": d[key] = rng.choice([None, "/", "/nonexistent", "", "/proc", junk_value(rng)])
            else: d[key] = rng.choice([None, "", "a b", junk_value(rng)])
    s = json.dumps(d, separators=(",", ":"), ensure_ascii=rng.random() < 0.5, allow_nan=False)
    return s.encode("utf-8", "surrogatepass")


def mutate(rng: random.Random, data: bytes) -> bytes:
    b = bytearray(data)
    for _ in range(rng.randrange(1, 6)):
        op = rng.randrange(6)
        if not b: b += b"{"
        i = rng.randrange(len(b))
        if op == 0: b[i] = rng.randrange(256)
        elif op == 1: del b[i:i + rng.randrange(1, 8)]
        elif op == 2: b[i:i] = junk_bytes(rng, rng.randrange(1, 6))
        elif op == 3: b[i:i] = rng.choice([b"\x00", b"\xff", b"\xc0\x80", b"\xed\xa0\x80", b"\\u0000", b"\\ud800", b"\\udc00\\ud800", b"\\"])
        elif op == 4: b = b[:i]
        else: b[i:i] = bytes(b[i:i + 6])
    return bytes(b)


# -- scenarios ----------------------------------------------------------------
# Each takes (rng, conn) and sends hostile input. `may_close` scenarios are allowed to end the connection.

def sc_bad_length(rng, cn):
    n = rng.choice([0, 1, 4, 5 - 1, 2**32 - 1, 2**31, MAX_PAYLOAD + 6, MAX_PAYLOAD + 5 + 1, 2**24, rng.randrange(2**32)])
    cn.send(struct.pack("<I", n) + junk_bytes(rng, rng.randrange(0, 40)))


def sc_truncated(rng, cn):
    f = encode_json(START, 3, good_start(rng))
    cn.send(f[:rng.randrange(1, len(f))])
    cn.close()


def sc_raw_garbage(rng, cn):
    cn.send(junk_bytes(rng, rng.randrange(1, 3000)))


def sc_unknown_type(rng, cn):
    t = rng.choice([0x00, 0x02, 0x0F, 0x18, 0x20, 0x7F, 0xFF, HELLO, STARTED, EXIT, STDOUT, STDERR, ERROR])
    cn.send(encode(t, rng.choice([0, 1, 2**32 - 1]), junk_bytes(rng, rng.randrange(0, 50))))


def sc_bad_json(rng, cn):
    base = encode_json(START, 1, good_start(rng))[9:]
    for _ in range(rng.randrange(1, 6)):
        cn.send(encode(START, rng.randrange(1, 5), mutate(rng, base)))


def sc_structured_start(rng, cn):
    for _ in range(rng.randrange(1, 5)):
        cn.send(encode(START, rng.choice([0, 1, 2, 3, 2**32 - 1]), structured_start(rng)))


def sc_invalid_utf8(rng, cn):
    for raw in (b'{"file":"\xff","argv":["\xff"]}', b'{"file":"echo","argv":["echo","\xc0\xaf"]}',
                b'{"file":"echo","argv":["echo","\xed\xa0\x80"]}', b'{"file":"echo","argv":["echo","\xf4\x90\x80\x80"]}',
                b'{"file":"echo","argv":["echo","\xe2\x82"]}', b'{"file":"\xff/x"}', b'{"file":"echo","argv":["a\x00b"]}',
                b'{"file":"echo","argv":["a\\u0000b"]}', b'\xef\xbb\xbf{"file":"echo"}'):
        cn.send(encode(START, rng.randrange(1, 9), raw))


def sc_resize(rng, cn):
    pty = rng.random() < 0.7
    cn.send(encode_json(START, 1, good_start(rng, file="cat", argv=["cat"], pty={"cols": 80, "rows": 24} if pty else None)))
    cn.drain(quiet=0.3, limit=3)
    for _ in range(rng.randrange(1, 12)):
        body = rng.choice([lambda: json.dumps(junk_size(rng)).encode(), lambda: mutate(rng, b'{"cols":100,"rows":30}'),
                           lambda: junk_bytes(rng, rng.randrange(0, 60)), lambda: b""])()
        cn.send(encode(RESIZE, rng.choice([1, 1, 1, 2, 0]), body))
    cn.drain(quiet=0.3, limit=3)


def sc_kill_unknown(rng, cn):
    for _ in range(rng.randrange(1, 10)):
        cn.send(encode(KILL, rng.choice([0, 1, 7, 2**32 - 1]), junk_bytes(rng, rng.randrange(0, 9))))
        cn.send(encode(STDIN, rng.choice([0, 1, 7, 2**32 - 1]), junk_bytes(rng, rng.randrange(0, 90))))
        cn.send(encode(RESIZE, rng.choice([0, 1, 7]), junk_bytes(rng, rng.randrange(0, 20))))


def sc_duplicate_start(rng, cn):
    pty = {"cols": 80, "rows": 24} if rng.random() < 0.5 else None
    for i in range(rng.randrange(2, 8)):
        cn.send(encode_json(START, 1 if i < 2 else rng.choice([1, 1, 2]), good_start(rng, file="sleep", argv=["sleep", "300"], pty=pty)))
    cn.drain(quiet=0.3, limit=4)
    errors = [f for f in cn.frames if f[0] == ERROR]
    if not errors:
        raise Failure("a duplicate Start id was not refused")


def sc_double_kill(rng, cn):
    cn.send(encode_json(START, 1, good_start(rng, file="sleep", argv=["sleep", "300"])))
    cn.drain(quiet=0.3, limit=4)
    for _ in range(rng.randrange(2, 6)):
        cn.send(encode(KILL, 1))
    cn.send(encode(STDIN, 1, b"late"))
    cn.send(encode(RESIZE, 1, b'{"cols":5,"rows":5}'))


def sc_big_frames(rng, cn):
    n = rng.choice([MAX_PAYLOAD, MAX_PAYLOAD - 1, MAX_PAYLOAD - 100])
    kind = rng.randrange(4)
    if kind == 0: body = b'{"file":"echo","argv":["echo","' + b"A" * (n - 40) + b'"]}'
    elif kind == 1: body = b'{"file":"' + b"B" * (n - 20) + b'"}'
    elif kind == 2: body = b'{"argv":[' + b",".join([b'"x"'] * ((n - 20) // 4)) + b"]}"
    else: body = b'{"x":' + b"[" * (n - 20) + b"}"
    cn.send(encode(START, 1, body[:n]))


def sc_stdin_flood(rng, cn):
    cn.send(encode_json(START, 1, good_start(rng, file="sleep", argv=["sleep", "300"])))
    cn.drain(quiet=0.3, limit=4)
    chunk = b"z" * MAX_PAYLOAD
    for _ in range(rng.choice([5, 6, 8])):
        if not cn.send(encode(STDIN, 1, chunk)): break
    cn.drain(quiet=0.5, limit=15)


def sc_unread_flood(rng, cn):
    """A child floods output while the client reads nothing; Kill, Resize and Stdin must still be handled."""
    pty = {"cols": 20, "rows": 5} if rng.random() < 0.5 else None
    cn.send(encode_json(START, 1, good_start(rng, file="yes", argv=["yes", "flood"], pty=pty)))
    cn.send(encode_json(START, 2, good_start(rng, file="sleep", argv=["sleep", "300"])))
    time.sleep(rng.choice([0.1, 0.4, 1.0]))  # no reading
    for _ in range(rng.randrange(0, 4)):
        r = rng.randrange(3)
        if r == 0: cn.send(encode(RESIZE, 1, b'{"cols":40,"rows":9}'))
        elif r == 1: cn.send(encode(STDIN, 1, junk_bytes(rng, rng.randrange(0, 3000))))
        else: cn.send(encode(START, 99, b"junk"))
    cn.send(encode(KILL, 2))
    cn.send(encode(KILL, 1))
    cn.drain(quiet=0.5, limit=15)


def sc_many_channels(rng, cn):
    top = rng.choice([60, 64, 65, 70])
    for i in range(1, top):
        cn.send(encode_json(START, i, good_start(rng, file="sleep", argv=["sleep", "300"], pty={"cols": 5, "rows": 5} if i % 2 else None)))
    cn.drain(quiet=0.5, limit=15)
    if len(cn.active) != min(top - 1, 64):
        raise Failure(f"{len(cn.active)} channels running after {top - 1} Starts (expected {min(top - 1, 64)})")
    cn.kill_all_and_wait()  # the table is full: free it so the probe has a slot


def sc_interleaved_noise(rng, cn):
    for _ in range(rng.randrange(5, 30)):
        r = rng.randrange(5)
        if r == 0: cn.send(encode_json(START, rng.randrange(1, 6), good_start(rng, file="cat", argv=["cat"])))
        elif r == 1: cn.send(encode(STDIN, rng.randrange(1, 6), junk_bytes(rng, rng.randrange(0, 5000))))
        elif r == 2: cn.send(encode(STDIN, rng.randrange(1, 6)))
        elif r == 3: cn.send(encode(KILL, rng.randrange(1, 6)))
        else: cn.send(encode(START, rng.randrange(1, 6), mutate(rng, structured_start(rng))))
    cn.drain(quiet=0.3, limit=6)


# (function, may_close)
SCENARIOS = [
    (sc_bad_length, True), (sc_truncated, True), (sc_raw_garbage, True), (sc_unknown_type, False), (sc_bad_json, False),
    (sc_structured_start, False), (sc_invalid_utf8, False), (sc_resize, False), (sc_kill_unknown, False),
    (sc_duplicate_start, False), (sc_double_kill, False), (sc_big_frames, False), (sc_stdin_flood, False),
    (sc_many_channels, False), (sc_interleaved_noise, False), (sc_unread_flood, False),
]
HEAVY = {sc_stdin_flood, sc_many_channels, sc_big_frames, sc_unread_flood}


def fd_count(pid: int) -> int:
    """ta.fd_count, retried: /proc/<pid>/fd is briefly unreadable while a process is being created or torn down."""
    for _ in range(100):
        try:
            return ta.fd_count(pid)
        except (PermissionError, FileNotFoundError):
            time.sleep(0.02)
    return ta.fd_count(pid)


def find_serve(agent: Agent, known: set[int]) -> int:
    end = time.time() + 5
    while time.time() < end:
        kids = [k for k in children_of(agent.proc.pid) if k not in known]
        if kids:
            return kids[0]
        time.sleep(0.01)
    raise Failure("no connection process found")


def run_scenario(agent: Agent, rng: random.Random, fn, may_close: bool, base_agent_fds: int) -> None:
    before = set(children_of(agent.proc.pid))
    cn = Conn(agent)
    try:
        serve = find_serve(agent, before)
        fds0 = fd_count(serve)
        fn(rng, cn)
        cn.drain(quiet=0.25, limit=6)
        if agent.proc.poll() is not None:
            raise Failure(f"agent exited with {agent.proc.returncode}")
        if not cn.closed and not may_close:
            cn.probe()
        elif cn.closed and not may_close and fn is not sc_truncated:
            raise Failure("the connection was closed by the agent for a scenario that must keep it open")
        if not cn.closed:
            cn.kill_all_and_wait()
            if not cn.closed and fn is not sc_truncated:
                # everything exited: descriptors back to the starting count, no child, no zombie
                deadline = time.time() + 5
                while time.time() < deadline and (children_of(serve) or fd_count(serve) != fds0):
                    time.sleep(0.05)
                if children_of(serve):
                    raise Failure(f"children left in the connection process: {children_of(serve)}")
                if fd_count(serve) != fds0:
                    raise Failure(f"connection process descriptors {fds0} -> {fd_count(serve)} after all channels exited")
    finally:
        cn.close()
    # our side is closed: the connection process must go and take every announced pid with it
    deadline = time.time() + 8
    while Path(f"/proc/{serve}").exists() and time.time() < deadline:
        time.sleep(0.02)
    if Path(f"/proc/{serve}").exists():
        raise Failure(f"connection process {serve} still running after the client closed")
    for pid in cn.pids:
        if not pid_gone(pid, 5):
            state = proc_stat(pid)[0] if Path(f"/proc/{pid}").exists() else "?"
            raise Failure(f"child {pid} survived its connection (state {state})")
    if fd_count(agent.proc.pid) != base_agent_fds:
        raise Failure(f"listener descriptors {base_agent_fds} -> {fd_count(agent.proc.pid)}")
    bad = [m for m in SANITIZER_MARKERS if m in agent.log_text()]
    if bad:
        raise Failure(f"sanitizer report in the agent log: {bad}\n{agent.log_text()[-3000:]}")


def main() -> int:
    iterations = int(os.environ.get("HW_FUZZ_ITERATIONS", "300"))
    seed = int(os.environ["HW_FUZZ_SEED"]) if "HW_FUZZ_SEED" in os.environ else random.SystemRandom().randrange(2**32)
    print(f"fuzz: seed={seed} iterations={iterations}", flush=True)
    rng = random.Random(seed)
    random.seed(seed)
    tmp = tempfile.mkdtemp(prefix="hwfuzz")
    binary = os.environ.get("HW_AGENT")
    try:
        if not binary:
            binary = os.path.join(tmp, "hyperward-agent-asan")
            subprocess.run(["gcc", "-O1", "-g", "-fsanitize=address,undefined", "-fno-sanitize-recover=undefined",
                            "-DHW_SANITIZE", "-o", binary, str(ta.AGENT_SRC)], check=True)
            os.environ.setdefault("ASAN_OPTIONS", "detect_leaks=1")
        agent = Agent(binary, "--allow-peer-cid", "1")
        try:
            Conn(agent).close()  # warm up so lazily opened descriptors are in the baseline
            time.sleep(0.3)
            base = fd_count(agent.proc.pid)
            counts: dict[str, int] = {}
            for i in range(iterations):
                fn, may_close = rng.choice(SCENARIOS)
                if fn in HEAVY and rng.random() < 0.7:
                    fn, may_close = rng.choice([s for s in SCENARIOS if s[0] not in HEAVY])
                counts[fn.__name__] = counts.get(fn.__name__, 0) + 1
                try:
                    run_scenario(agent, rng, fn, may_close, base)
                except (Failure, Closed, AssertionError, OSError, socket.timeout) as e:
                    print(f"FAIL iteration {i} scenario {fn.__name__} (seed {seed}): {type(e).__name__}: {e}")
                    print("agent log tail:\n" + agent.log_text()[-1500:])
                    return 1
            # the listener must still serve a clean connection at the end
            cn = Conn(agent)
            cn.probe()
            cn.close()
            bad = [m for m in SANITIZER_MARKERS if m in agent.log_text()]
            if bad:
                print(f"FAIL sanitizer report in the agent log: {bad}\n{agent.log_text()[-3000:]}")
                return 1
            print("fuzz: ok " + ", ".join(f"{k}={v}" for k, v in sorted(counts.items())))
            return 0
        finally:
            agent.stop()
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
