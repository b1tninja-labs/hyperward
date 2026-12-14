"""Seeded randomised tests of the broker client against a fake broker that sends malformed replies.

The fake broker is a real named pipe served by a thread in this process, so the client's own open, framing and
polling code runs unchanged (PeekNamedPipe included). Each connection reads one request line and then plays one
scripted misbehaviour: truncated or invalid JSON, a line over the size limit, repeated members, wrong types, an
abrupt close, a slow drip. The client must answer with a HyperWardError (or a result), never another exception, must
not hold more than its reply limit, and must not hang.

The seed is fixed and printed in every failure: HYPERWARD_FUZZ_SEED=<seed> replays it, and HYPERWARD_FUZZ_ITERATIONS
raises the count. Nothing here needs the native library or Hyper-V; the pipe needs Windows, like the client.
"""

from __future__ import annotations

import ctypes
import json
import os
import random
import sys
import threading
import time
import tracemalloc
import uuid
from collections.abc import Callable
from ctypes import wintypes
from typing import Any

import pytest

from hyperward import broker as broker_module
from hyperward.broker import BrokerLibrary, PipeTransport
from hyperward.errors import ErrorCode, HyperWardError

pytestmark = pytest.mark.skipif(
    sys.platform != "win32", reason="named pipes are Windows-only"
)

DEFAULT_ITERATIONS = 120
ITERATIONS = int(os.environ.get("HYPERWARD_FUZZ_ITERATIONS") or DEFAULT_ITERATIONS)
SEED = int(os.environ.get("HYPERWARD_FUZZ_SEED") or 0x48595045)
#: The reply limit the oversize cases run under (the real one is 64 MiB; a smaller one keeps the cases fast).
SMALL_LIMIT = 1024 * 1024
#: Generous: a call that has not ended by now is hung, however slow the machine.
HANG_SECONDS = 60.0

VM = "00000000-0000-0000-0000-00000000000a"
_PIPE_ACCESS_DUPLEX = 3
_PIPE_UNLIMITED = 255
_INVALID = ctypes.c_void_p(-1).value


def _kernel() -> Any:
    k = ctypes.WinDLL("kernel32", use_last_error=True)
    k.CreateNamedPipeW.restype = wintypes.HANDLE
    k.CreateNamedPipeW.argtypes = [
        wintypes.LPCWSTR,
        wintypes.DWORD,
        wintypes.DWORD,
        wintypes.DWORD,
        wintypes.DWORD,
        wintypes.DWORD,
        wintypes.DWORD,
        wintypes.LPVOID,
    ]
    k.ConnectNamedPipe.argtypes = [wintypes.HANDLE, wintypes.LPVOID]
    k.ConnectNamedPipe.restype = wintypes.BOOL
    k.ReadFile.argtypes = [
        wintypes.HANDLE,
        wintypes.LPVOID,
        wintypes.DWORD,
        ctypes.POINTER(wintypes.DWORD),
        wintypes.LPVOID,
    ]
    k.ReadFile.restype = wintypes.BOOL
    k.WriteFile.argtypes = [
        wintypes.HANDLE,
        wintypes.LPCVOID,
        wintypes.DWORD,
        ctypes.POINTER(wintypes.DWORD),
        wintypes.LPVOID,
    ]
    k.WriteFile.restype = wintypes.BOOL
    k.FlushFileBuffers.argtypes = [wintypes.HANDLE]
    k.DisconnectNamedPipe.argtypes = [wintypes.HANDLE]
    k.CloseHandle.argtypes = [wintypes.HANDLE]
    return k


class FakeBroker:
    """A named-pipe server. `script(request)` returns the steps to play for each connection.

    A step is bytes to write, a float to sleep that many seconds, or the string "close" to end the connection. The
    server reads a request line first, so the client has sent before it answers. A connection whose script is
    exhausted is closed.
    """

    def __init__(self, script: Callable[[dict[str, Any]], list[Any]]) -> None:
        self.name = f"hyperward-fuzz-{uuid.uuid4().hex[:12]}"
        self.script = script
        self.requests: list[dict[str, Any]] = []
        self._k = _kernel()
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._serve, daemon=True)
        self._first = self._make_instance()
        self._thread.start()

    def _make_instance(self) -> Any:
        handle = self._k.CreateNamedPipeW(
            "\\\\.\\pipe\\" + self.name,
            _PIPE_ACCESS_DUPLEX,
            0,  # byte type, byte read mode, blocking
            _PIPE_UNLIMITED,
            65536,
            65536,
            0,
            None,
        )
        if handle is None or handle == _INVALID:
            raise ctypes.WinError(ctypes.get_last_error())
        return handle

    def _serve(self) -> None:
        k = self._k
        handle = self._first
        while not self._stop.is_set():
            connected = (
                k.ConnectNamedPipe(handle, None) or ctypes.get_last_error() == 535
            )
            if self._stop.is_set():
                k.CloseHandle(handle)
                return
            nxt = self._make_instance()  # the next client finds an instance waiting
            if connected:
                try:
                    self._serve_one(handle)
                except Exception:  # a client that went away mid-script is not the fake broker's failure
                    pass
            k.FlushFileBuffers(handle)
            k.DisconnectNamedPipe(handle)
            k.CloseHandle(handle)
            handle = nxt
        k.CloseHandle(handle)

    def _read_line(self, handle: Any) -> bytes:
        k = self._k
        data = b""
        buf = ctypes.create_string_buffer(65536)
        got = wintypes.DWORD(0)
        while b"\n" not in data:
            if (
                not k.ReadFile(handle, buf, 65536, ctypes.byref(got), None)
                or not got.value
            ):
                break
            data += buf.raw[: got.value]
        return data

    def _write(self, handle: Any, data: bytes) -> bool:
        k = self._k
        view = memoryview(data)
        written = wintypes.DWORD(0)
        while view:
            piece = bytes(view[:65536])
            if not k.WriteFile(handle, piece, len(piece), ctypes.byref(written), None):
                return False
            view = view[written.value :]
        return True

    def _serve_one(self, handle: Any) -> None:
        raw = self._read_line(handle)
        try:
            request = json.loads(raw)
        except ValueError:
            request = {}
        self.requests.append(request)
        for step in self.script(request):
            if step == "close":
                return
            if isinstance(step, float):
                time.sleep(step)
            elif not self._write(handle, step):
                return

    def close(self) -> None:
        self._stop.set()
        # Wake the accepting thread: a connection to the pipe returns ConnectNamedPipe.
        try:
            transport = PipeTransport(self.name, timeout=1.0)
            transport.close()
        except HyperWardError:
            pass
        self._thread.join(timeout=5)

    def __enter__(self) -> FakeBroker:
        return self

    def __exit__(self, *exc: object) -> None:
        self.close()


def line(obj: Any) -> bytes:
    return json.dumps(obj).encode("utf-8") + b"\n"


def vm_json(name: str = "a") -> dict[str, Any]:
    return {
        "id": VM,
        "name": name,
        "state": "Off",
        "generation": 2,
        "memory_assigned_mb": 0,
        "uptime_seconds": 0,
    }


class Case:
    def __init__(self, area: str, iteration: int) -> None:
        self.rng = random.Random(f"{SEED}:{area}:{iteration}")
        self.area = area
        self.iteration = iteration
        self.what = ""

    def note(self, what: object) -> None:
        self.what = repr(what)[:300]

    def fail(self, why: str) -> None:
        pytest.fail(
            f"[fuzz {self.area} seed={SEED} iteration={self.iteration}] {why}\ncase: {self.what}",
            pytrace=False,
        )


def within(
    seconds: float, fn: Callable[[], Any]
) -> tuple[bool, Any, BaseException | None]:
    """Runs fn on a thread. Returns (finished, result, exception); finished is False if it was still running after `seconds`."""
    box: dict[str, Any] = {}

    def run() -> None:
        try:
            box["result"] = fn()
        except BaseException as exc:  # noqa: BLE001 - the point is to see what escaped
            box["error"] = exc

    thread = threading.Thread(target=run, daemon=True)
    thread.start()
    thread.join(seconds)
    return (not thread.is_alive(), box.get("result"), box.get("error"))


def _plays(steps: list[Any]) -> Callable[[dict[str, Any]], list[Any]]:
    """A FakeBroker script that plays `steps` for every connection."""
    return lambda request: steps


# ---- reply generators ----------------------------------------------------------------------------------

WEIRD: list[Any] = [
    None,
    True,
    False,
    0,
    -1,
    2**63,
    10**30,
    1.5,
    "",
    "x",
    "\x00",
    "‮",
    "A" * 5000,
    [],
    [1, 2],
    {},
    {"a": {"b": {}}},
    [[[[]]]],
]


def good_reply(rng: random.Random) -> dict[str, Any]:
    return rng.choice(
        [
            {"ok": True, "result": [vm_json()]},
            {"ok": True, "result": {"tiers": ["read"], "vms": None}},
            {"ok": True, "result": {}},
            {"ok": False, "code": 2, "error": "No VM is named 'x'."},
            {"ok": False, "code": 11, "error": "waiting", "approval_id": "ABCD-2345"},
        ]
    )


def malformed(rng: random.Random, limit: int) -> tuple[str, list[Any]]:
    """One scripted misbehaviour as (label, steps)."""
    base = good_reply(rng)
    encoded = line(base)
    kind = rng.choice(
        [
            "truncated_then_close",
            "truncated_with_newline",
            "garbage_line",
            "invalid_utf8",
            "nul_bytes",
            "empty_line",
            "oversize_line",
            "oversize_then_newline",
            "repeated_members",
            "wrong_types",
            "wrong_top_level",
            "abrupt_close",
            "partial_then_close",
            "slow_drip",
            "deep_nesting",
            "huge_number",
            "nan_code",
            "bad_code",
            "two_lines",
            "bare_cr",
        ]
    )
    if kind == "truncated_then_close":
        return kind, [encoded[: rng.randrange(1, len(encoded) - 1)], "close"]
    if kind == "truncated_with_newline":
        return kind, [encoded[: rng.randrange(1, len(encoded) - 2)] + b"\n"]
    if kind == "garbage_line":
        return kind, [
            bytes(rng.randrange(256) for _ in range(rng.randrange(1, 200))).replace(
                b"\n", b"x"
            )
            + b"\n"
        ]
    if kind == "invalid_utf8":
        return kind, [b'{"ok":true,"result":"\xff\xfe\xc3("}\n']
    if kind == "nul_bytes":
        return kind, [b'{"ok":\x00true}\n']
    if kind == "empty_line":
        return kind, [b"\n"]
    if kind == "oversize_line":
        return kind, [b'{"ok":true,"result":"' + b"A" * (limit + 70000), "close"]
    if kind == "oversize_then_newline":
        return kind, [b'{"ok":true,"result":"' + b"A" * (limit + 70000) + b'"}\n']
    if kind == "repeated_members":
        text = (
            '{"ok":false,"code":2,"error":"first","ok":true,"result":[],"code":3,"error":"second"}'
            if rng.random() < 0.5
            else '{"ok":true,"ok":false,"code":"x","code":9,"result":1,"result":[1]}'
        )
        return kind, [text.encode() + b"\n"]
    if kind == "wrong_types":
        reply = {
            "ok": rng.choice(WEIRD),
            "result": rng.choice(WEIRD),
            "code": rng.choice(WEIRD),
            "error": rng.choice(WEIRD),
            "approval_id": rng.choice(WEIRD),
        }
        for key in list(reply):
            if rng.random() < 0.3:
                del reply[key]
        return kind, [line(reply)]
    if kind == "wrong_top_level":
        return kind, [line(rng.choice([[], [1], "str", 5, None, True, [{"ok": True}]]))]
    if kind == "abrupt_close":
        return kind, ["close"]
    if kind == "partial_then_close":
        return kind, [encoded[: len(encoded) // 2], 0.05, "close"]
    if kind == "slow_drip":
        steps: list[Any] = []
        for i in range(len(encoded)):
            steps.append(encoded[i : i + 1])
            if i % 7 == 0:
                steps.append(0.002)
        return kind, steps
    if kind == "deep_nesting":
        depth = rng.choice([100, 1000, 100000])
        return kind, [b'{"ok":true,"result":' + b"[" * depth + b"]" * depth + b"}\n"]
    if kind == "huge_number":
        return kind, [
            b'{"ok":false,"code":' + b"9" * rng.choice([30, 5000]) + b',"error":"x"}\n'
        ]
    if kind == "nan_code":
        return kind, [
            rng.choice(
                [
                    b'{"ok":false,"code":NaN}\n',
                    b'{"ok":false,"code":Infinity}\n',
                    b'{"ok":false,"code":-Infinity,"error":"e"}\n',
                    b'{"ok":false,"code":1e999}\n',
                ]
            )
        ]
    if kind == "bad_code":
        return kind, [
            line(
                {
                    "ok": False,
                    "code": rng.choice(["abc", [1], {}, None, "7", 7.9, True]),
                    "error": "e",
                }
            )
        ]
    if kind == "two_lines":
        return kind, [encoded + line(good_reply(rng))]
    return kind, [encoded[:-1] + b"\r"]


CALLS: list[tuple[str, Callable[[BrokerLibrary], Any]]] = [
    ("list_vms", lambda lib: lib.list_vms()),
    ("whoami", lambda lib: lib.whoami()),
    ("policy_get", lambda lib: lib.policy_get()),
    ("capabilities", lambda lib: lib.capabilities()),
    ("vm_get", lambda lib: lib.vm_get(VM)),
    ("checkpoint_list", lambda lib: lib.checkpoint_list(VM)),
    ("vm_power", lambda lib: lib.vm_power(VM, "start")),
    ("host_get", lambda lib: lib.host_get()),
    ("guest_open", lambda lib: lib.guest_open(VM, 1000)),
    ("guest_start", lambda lib: lib.guest_start(1, {"argv": ["a"]})),
    ("guest_read", lambda lib: lib.guest_read(1, 1, 10)),
    ("subscribe", lambda lib: lib.subscribe(open_timeout=5.0).close()),
]


def _patched_limit(monkeypatch: pytest.MonkeyPatch, limit: int) -> None:
    monkeypatch.setattr(broker_module, "_MAX_REPLY", limit)


def test_malformed_replies_always_end_as_a_hyperward_error(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    _patched_limit(monkeypatch, SMALL_LIMIT)
    kinds: dict[str, int] = {}
    for i in range(ITERATIONS):
        case = Case("replies", i)
        label, steps = malformed(case.rng, SMALL_LIMIT)
        name, call = case.rng.choice(CALLS)
        case.note((label, name, steps if label != "oversize_line" else "..."))
        kinds[label] = kinds.get(label, 0) + 1
        with FakeBroker(_plays(steps)) as server:
            lib = BrokerLibrary(lambda: PipeTransport(server.name, timeout=5.0))
            finished, _, error = within(HANG_SECONDS, lambda: call(lib))
            lib.close()
        if not finished:
            case.fail("the call did not finish")
        if error is not None and not isinstance(error, HyperWardError):
            case.fail(f"{type(error).__name__} escaped the client: {str(error)[:200]}")
    assert len(kinds) > 5, kinds


@pytest.mark.parametrize("limit_over", [1, 64 * 1024, 4 * 1024 * 1024])
def test_an_oversize_reply_is_cut_off_with_bounded_memory(
    monkeypatch: pytest.MonkeyPatch, limit_over: int
) -> None:
    _patched_limit(monkeypatch, SMALL_LIMIT)
    payload = b'{"ok":true,"result":"' + b"A" * (
        SMALL_LIMIT + limit_over
    )  # no newline, ever
    with FakeBroker(lambda request: [payload, "close"]) as server:
        transport = PipeTransport(server.name, timeout=5.0)
        tracemalloc.start()
        try:
            finished, _, error = within(
                HANG_SECONDS, lambda: transport.call({"op": "list_vms"})
            )
            _, peak = tracemalloc.get_traced_memory()
        finally:
            tracemalloc.stop()
            transport.close()
    assert finished
    assert isinstance(error, HyperWardError)
    assert error.code is ErrorCode.DISCONNECTED
    # The reply limit plus one read, and the copy made by appending to it: nowhere near the 4 MiB sent.
    assert peak < 4 * SMALL_LIMIT, peak


def test_a_reply_dripped_one_byte_at_a_time_is_assembled() -> None:
    encoded = line({"ok": True, "result": [vm_json("slow")]})
    steps: list[Any] = []
    for i in range(len(encoded)):
        steps += [encoded[i : i + 1], 0.001]
    with FakeBroker(lambda request: steps) as server:
        lib = BrokerLibrary(lambda: PipeTransport(server.name, timeout=5.0))
        finished, result, error = within(HANG_SECONDS, lib.list_vms)
        lib.close()
    assert finished and error is None
    assert [vm.name for vm in result] == ["slow"]


def test_a_broker_that_closes_mid_reply_is_disconnected_not_a_parse_error() -> None:
    with FakeBroker(
        lambda request: [b'{"ok":true,"result":[{"id":', "close"]
    ) as server:
        lib = BrokerLibrary(lambda: PipeTransport(server.name, timeout=5.0))
        finished, _, error = within(HANG_SECONDS, lib.list_vms)
        lib.close()
    assert finished
    assert isinstance(error, HyperWardError)
    assert error.code is ErrorCode.DISCONNECTED


@pytest.mark.parametrize(
    "bad",
    [
        b'{"ok":true,"result":[\n',
        b"not json at all\n",
        b'{"ok":true,"result":"\xff"}\n',
        b'{"ok":true,"result":' + b"[" * 100000 + b"]" * 100000 + b"}\n",
        b'{"ok":false,"code":"abc"}\n',
        b'{"ok":false,"code":NaN}\n',
        b'{"ok":false,"code":' + b"9" * 5000 + b"}\n",
        b'{"ok":false,"code":[1]}\n',
    ],
    ids=[
        "truncated",
        "not-json",
        "bad-utf8",
        "deep-nesting",
        "string-code",
        "nan-code",
        "huge-int-code",
        "list-code",
    ],
)
def test_each_known_bad_reply_is_a_hyperward_error(bad: bytes) -> None:
    with FakeBroker(lambda request: [bad]) as server:
        lib = BrokerLibrary(lambda: PipeTransport(server.name, timeout=5.0))
        finished, _, error = within(HANG_SECONDS, lambda: lib.vm_get(VM))
        lib.close()
    assert finished
    assert isinstance(error, HyperWardError), repr(error)


def test_a_bad_snapshot_or_event_stream_ends_as_a_hyperward_error_or_quietly() -> None:
    replies: list[bytes] = [
        b'{"ok":true,"result":{"vms":"nope"}}\n',
        b'{"ok":true,"result":{"vms":[1]}}\n',
        b'{"ok":true,"result":{"vms":[{"id":"x"}]}}\n',
        b'{"ok":true,"result":[]}\n',
        b'{"ok":true,"result":{"poll_ms":"x"}}\n',
        b'{"ok":true,"result":{"vms":[],"queue":[]}}\n',
        b"{truncated\n",
    ]
    for bad in replies:
        with FakeBroker(_plays([bad])) as server:
            lib = BrokerLibrary(lambda: PipeTransport(server.name, timeout=5.0))
            finished, _, error = within(
                HANG_SECONDS, lambda: lib.subscribe(open_timeout=5.0).close()
            )
            lib.close()
        assert finished, bad
        assert error is None or isinstance(error, HyperWardError), (bad, repr(error))


def test_event_lines_of_any_shape_never_escape_the_stream() -> None:
    for i in range(ITERATIONS):
        case = Case("events", i)
        lines: list[Any] = [
            line(
                {"ok": True, "result": {"vms": [vm_json()], "poll_ms": 100, "queue": 8}}
            )
        ]
        for _ in range(case.rng.randrange(1, 6)):
            event = case.rng.choice(
                [
                    {
                        "event": "vm",
                        "change": "changed",
                        "vm_id": VM,
                        "name": "n",
                        "state": "Running",
                    },
                    {"event": "vm", "vm_id": 5},
                    {"event": "vm", "change": [], "vm_id": VM, "name": 3, "state": {}},
                    {"event": "closed", "reason": case.rng.choice(WEIRD)},
                    {"event": case.rng.choice(WEIRD)},
                    {
                        "ok": False,
                        "code": case.rng.choice(WEIRD),
                        "error": case.rng.choice(WEIRD),
                    },
                    [1, 2],
                    "text",
                    None,
                ]
            )
            blob = line(event)
            lines.append(
                blob
                if case.rng.random() < 0.7
                else blob[: case.rng.randrange(1, len(blob))] + b"\n"
            )
        case.note(lines[1:])
        lines.append("close")
        with FakeBroker(_plays(lines)) as server:
            lib = BrokerLibrary(lambda: PipeTransport(server.name, timeout=5.0))

            def drain() -> int:
                with lib.subscribe(open_timeout=5.0) as sub:
                    count = 0
                    while count < 50:
                        if sub.get(5.0) is None and sub.ended:
                            break
                        count += 1
                    return count

            finished, _, error = within(HANG_SECONDS, drain)
            lib.close()
        if not finished:
            case.fail("the stream did not end")
        if error is not None and not isinstance(error, HyperWardError):
            case.fail(f"{type(error).__name__} escaped the stream: {str(error)[:200]}")


def test_a_trickle_of_events_over_the_limit_ends_the_stream_with_bounded_memory(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    _patched_limit(monkeypatch, SMALL_LIMIT)
    head = line({"ok": True, "result": {"vms": [], "poll_ms": 100, "queue": 8}})
    junk = b"A" * 65536  # never a newline
    steps: list[Any] = [head] + [junk] * 40 + ["close"]
    with FakeBroker(lambda request: steps) as server:
        lib = BrokerLibrary(lambda: PipeTransport(server.name, timeout=5.0))
        tracemalloc.start()
        try:
            finished, _, error = within(
                HANG_SECONDS, lambda: lib.subscribe(open_timeout=5.0).get(10.0)
            )
            _, peak = tracemalloc.get_traced_memory()
        finally:
            tracemalloc.stop()
            lib.close()
    assert finished
    assert error is None or isinstance(error, HyperWardError)
    assert peak < 4 * SMALL_LIMIT, peak
