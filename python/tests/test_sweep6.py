"""Sixth mutation sweep (docs/mutation-sweep.md): the broker client's reply timeout, its reply-error and reply-shape handling.

Most cases drive BrokerLibrary through a fake transport that returns a scripted reply, so they run without a pipe; the ones
that need the polling reader use the fake pipe broker of test_fuzz_broker (Windows only, no native library).
"""

from __future__ import annotations

import sys
import threading
import time
from types import SimpleNamespace
from typing import Any

import pytest

from hyperward import broker as broker_module
from hyperward.broker import BrokerLibrary, PipeTransport, _handle, _parse_line
from hyperward.errors import ErrorCode, HyperWardError
from test_fuzz_broker import FakeBroker, line, vm_json

needs_pipe = pytest.mark.skipif(
    sys.platform != "win32", reason="named pipes are Windows-only"
)


class FakeTransport:
    """Answers every call with `reply`, recording the requests, the wait it was given and whether it was closed."""

    def __init__(
        self,
        reply: Any = None,
        read_timeout: float | None = None,
        gate: threading.Event | None = None,
    ) -> None:
        self.reply = {"ok": True, "result": {}} if reply is None else reply
        self.read_timeout = read_timeout
        self.gate = gate
        self.requests: list[dict[str, Any]] = []
        self.waits: list[float] = []
        self.closed = False

    def call(self, request: dict[str, Any], wait: float = 0.0) -> dict[str, Any]:
        self.requests.append(request)
        self.waits.append(wait)
        if self.gate is not None:
            self.gate.wait(10)
        return self.reply  # type: ignore[no-any-return]

    def close(self) -> None:
        self.closed = True


def lib_with(reply: Any, read_timeout: float | None = None) -> BrokerLibrary:
    return BrokerLibrary(lambda: FakeTransport(reply, read_timeout))  # type: ignore[arg-type,return-value]


def code_of(fn: Any) -> HyperWardError:
    with pytest.raises(HyperWardError) as err:
        fn()
    return err.value


# ---- _parse_line ---------------------------------------------------------------------------------------------


@pytest.mark.parametrize("text", [b"NaN", b"Infinity", b"-Infinity", b'{"a":NaN}'])
def test_nan_and_infinity_are_not_json(text: bytes) -> None:
    err = code_of(lambda: _parse_line(text))
    assert err.code is ErrorCode.INTERNAL
    assert err.message == "the broker sent a line that is not JSON"


def test_a_line_nested_too_deep_for_the_parser_is_not_json() -> None:
    err = code_of(lambda: _parse_line(b"[" * 100000 + b"]" * 100000))
    assert err.code is ErrorCode.INTERNAL


# ---- _reply_error --------------------------------------------------------------------------------------------


@pytest.mark.parametrize("raw", [True, False, "7", 7.0, None, [7], {}])
def test_only_a_json_integer_is_an_error_code(raw: Any) -> None:
    err = code_of(lib_with({"ok": False, "code": raw, "error": "x"}).whoami)
    assert err.code is ErrorCode.INTERNAL


def test_a_missing_code_is_internal_and_a_known_one_is_kept() -> None:
    assert (
        code_of(lib_with({"ok": False, "error": "x"}).whoami).code is ErrorCode.INTERNAL
    )
    assert (
        code_of(lib_with({"ok": False, "code": 7, "error": "x"}).whoami).code
        is ErrorCode.TIMEOUT
    )
    assert (
        code_of(lib_with({"ok": False, "code": 12345, "error": "x"}).whoami).code
        is ErrorCode.INTERNAL
    )


def test_the_approval_id_belongs_to_approval_required_and_must_be_a_string() -> None:
    other = code_of(
        lib_with({"ok": False, "code": 3, "error": "x", "approval_id": "A-1"}).whoami
    )
    assert other.approval_id is None
    number = code_of(
        lib_with({"ok": False, "code": 11, "error": "x", "approval_id": 5}).whoami
    )
    assert number.code is ErrorCode.APPROVAL_REQUIRED and number.approval_id is None
    text = code_of(
        lib_with({"ok": False, "code": 11, "error": "x", "approval_id": "A-1"}).whoami
    )
    assert text.approval_id == "A-1"


def test_the_message_is_text_and_a_missing_one_is_empty() -> None:
    assert code_of(lib_with({"ok": False, "code": 2, "error": 5}).whoami).message == "5"
    missing = code_of(lib_with({"ok": False, "code": 2}).whoami)
    assert missing.message == ""
    assert str(missing) == "NOT_FOUND"


@pytest.mark.parametrize("ok", [1, "yes", [1], {"a": 1}])
def test_only_a_json_true_is_success(ok: Any) -> None:
    err = code_of(lib_with({"ok": ok, "result": {}}).whoami)
    assert err.code is ErrorCode.INTERNAL


def test_a_reply_that_is_the_wrong_shape_says_it_cannot_be_read() -> None:
    err = code_of(lib_with({"ok": True, "result": [{"bad": 1}]}).list_vms)
    assert err.code is ErrorCode.INTERNAL
    assert err.message == "the broker sent a reply this client cannot read"


# ---- reply shapes --------------------------------------------------------------------------------------------


def test_a_dict_method_refuses_null_and_a_string() -> None:
    for bad in (None, "x", [1], 5):
        err = code_of(lib_with({"ok": True, "result": bad}).whoami)
        assert err.code is ErrorCode.INTERNAL
        err = code_of(lambda bad=bad: lib_with({"ok": True, "result": bad}).vm_get("v"))
        assert err.code is ErrorCode.INTERNAL


def test_a_list_method_refuses_a_string_and_a_dict() -> None:
    bads: list[Any] = [None, "x", {}, 5]
    for bad in bads:
        err = code_of(
            lambda bad=bad: lib_with({"ok": True, "result": bad}).vm_disks("v")
        )
        assert err.code is ErrorCode.INTERNAL
    assert lib_with({"ok": True, "result": []}).vm_disks("v") == []


def test_a_nullable_dict_method_accepts_null_and_refuses_the_rest() -> None:
    assert lib_with({"ok": True, "result": None}).guest_read(1, 2, 0) is None
    assert lib_with({"ok": True, "result": {"kind": "exit"}}).guest_read(1, 2, 0) == {
        "kind": "exit"
    }
    err = code_of(lambda: lib_with({"ok": True, "result": "x"}).guest_read(1, 2, 0))
    assert err.code is ErrorCode.INTERNAL


def test_the_tiers_of_a_policy_must_be_a_list() -> None:
    err = code_of(
        lib_with({"ok": True, "result": {"tiers": "read", "vms": None}}).policy_get
    )
    assert err.code is ErrorCode.INTERNAL


def test_a_handle_is_an_integer_and_not_a_boolean() -> None:
    assert _handle({"session": 4}, "session") == 4
    for bad in ({"session": True}, {"session": "4"}, {"session": None}, {}, [4], 4):
        assert (
            code_of(lambda bad=bad: _handle(bad, "session")).code is ErrorCode.INTERNAL
        )
    err = code_of(
        lambda: lib_with({"ok": True, "result": {"session": True}}).guest_open("v", 1)
    )
    assert err.code is ErrorCode.INTERNAL


# ---- the connection pool -------------------------------------------------------------------------------------


def _clocked(monkeypatch: pytest.MonkeyPatch, now: list[float]) -> None:
    monkeypatch.setattr(
        broker_module,
        "time",
        SimpleNamespace(monotonic=lambda: now[0], sleep=time.sleep),
    )


def test_a_connection_idle_exactly_the_limit_is_still_used(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    now = [1000.0]
    _clocked(monkeypatch, now)
    made: list[FakeTransport] = []

    def connect() -> FakeTransport:
        made.append(FakeTransport())
        return made[-1]

    lib = BrokerLibrary(connect)  # type: ignore[arg-type]
    pooled = FakeTransport()
    lib._idle = [(pooled, 1000.0 - broker_module._MAX_IDLE_SECONDS)]  # type: ignore[list-item]
    lib.whoami()
    assert made == [] and len(pooled.requests) == 1 and not pooled.closed
    assert broker_module._MAX_IDLE_SECONDS == 240.0

    pooled2 = FakeTransport()
    lib._idle = [(pooled2, 1000.0 - broker_module._MAX_IDLE_SECONDS - 0.5)]  # type: ignore[list-item]
    lib.whoami()
    assert pooled2.closed and pooled2.requests == [] and len(made) == 1


def test_the_most_recently_used_connection_is_used_first() -> None:
    lib = BrokerLibrary(lambda: pytest.fail("no new connection expected"))  # type: ignore[arg-type,return-value]
    old, recent = FakeTransport(), FakeTransport()
    now = time.monotonic()
    lib._idle = [(old, now), (recent, now)]  # type: ignore[list-item]
    lib.whoami()
    assert len(recent.requests) == 1 and old.requests == []


def test_the_pool_keeps_four_idle_connections_and_closes_the_rest() -> None:
    gate = threading.Event()
    made: list[FakeTransport] = []
    lock = threading.Lock()

    def connect() -> FakeTransport:
        with lock:
            made.append(FakeTransport(gate=gate))
            return made[-1]

    lib = BrokerLibrary(connect)  # type: ignore[arg-type]
    assert broker_module._IDLE_POOL == 4
    threads = [threading.Thread(target=lib.whoami) for _ in range(5)]
    for t in threads:
        t.start()
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline and sum(len(t.requests) for t in made) < 5:
        time.sleep(0.01)
    gate.set()
    for t in threads:
        t.join(10)
    assert len(made) == 5
    assert len(lib._idle) == 4
    assert sum(t.closed for t in made) == 1


def test_a_guest_read_asks_for_its_timeout_in_seconds_and_never_a_negative_one() -> (
    None
):
    transports: list[FakeTransport] = []

    def connect() -> FakeTransport:
        transports.append(FakeTransport({"ok": True, "result": None}, read_timeout=1.0))
        return transports[-1]

    lib = BrokerLibrary(connect)  # type: ignore[arg-type]
    lib.guest_read(1, 2, 1500)
    lib.guest_read(1, 2, -5)
    lib.guest_read(1, 2, 0)
    waits = transports[0].waits
    assert waits == [1.5, 0.0, 0.0]


# ---- connect and the environment -----------------------------------------------------------------------------


@pytest.mark.parametrize("bad", [0, 0.0, -1, -0.5, float("nan")])
def test_connect_refuses_a_read_timeout_that_is_not_positive(bad: float) -> None:
    err = code_of(lambda: broker_module.connect("p", read_timeout=bad))
    assert err.code is ErrorCode.INVALID_ARGUMENT
    assert err.message == "read_timeout must be positive"


def test_connect_passes_its_timeouts_on_in_the_right_places(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    seen: list[tuple[Any, ...]] = []

    class Spy:
        def __init__(self, *args: Any) -> None:
            seen.append(args)

    monkeypatch.setattr(broker_module, "PipeTransport", Spy)
    broker_module.connect("pipe-a", timeout=7.0, read_timeout=2.5)._connect()
    broker_module.connect("pipe-b")._connect()
    assert seen == [("pipe-a", 7.0, 2.5), ("pipe-b", 3.0, None)]


def test_the_environment_names_and_strips_its_values(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    seen: list[tuple[Any, ...]] = []

    class Spy:
        def __init__(self, *args: Any) -> None:
            seen.append(args)

    monkeypatch.setattr(broker_module, "PipeTransport", Spy)
    monkeypatch.setenv("HYPERWARD_BROKER_PIPE", "  mypipe  ")
    monkeypatch.setenv("HYPERWARD_BROKER_TIMEOUT", "2.5")
    lib = broker_module.from_environment()
    assert lib is not None
    lib._connect()
    assert seen == [("mypipe", 3.0, 2.5)]
    # a value of nothing but blanks is no value
    monkeypatch.setenv("HYPERWARD_BROKER_TIMEOUT", "   ")
    lib = broker_module.from_environment()
    assert lib is not None
    lib._connect()
    assert seen[-1] == ("mypipe", 3.0, None)
    monkeypatch.setenv("HYPERWARD_BROKER_PIPE", "   ")
    assert broker_module.from_environment() is None


@pytest.mark.parametrize("bad", ["abc", "0", "-1", "nan", "inf", "-inf", "1e999"])
def test_a_bad_environment_timeout_is_refused_by_name(
    monkeypatch: pytest.MonkeyPatch, bad: str
) -> None:
    monkeypatch.setenv("HYPERWARD_BROKER_PIPE", "p")
    monkeypatch.setenv("HYPERWARD_BROKER_TIMEOUT", bad)
    err = code_of(broker_module.from_environment)
    assert err.code is ErrorCode.INVALID_ARGUMENT
    assert (
        err.message == "HYPERWARD_BROKER_TIMEOUT must be a positive number of seconds"
    )


# ---- the polling reader (fake pipe broker) -------------------------------------------------------------------

OK = line({"ok": True, "result": [vm_json()]})


def _lib(server: FakeBroker, read_timeout: float | None) -> BrokerLibrary:
    return BrokerLibrary(lambda: PipeTransport(server.name, 5.0, read_timeout))


@needs_pipe
def test_a_broker_that_closes_while_the_reply_is_awaited_is_disconnected() -> None:
    with FakeBroker(lambda r: ["close"]) as server:
        err = code_of(_lib(server, 5.0).list_vms)
        assert err.code is ErrorCode.DISCONNECTED
        assert err.message == "the broker closed the connection"


@needs_pipe
def test_the_reply_length_limit_applies_while_waiting_with_a_timeout(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(broker_module, "_MAX_REPLY", 2000)
    with FakeBroker(lambda r: [b"x" * 5000, 4.0]) as server:
        start = time.monotonic()
        err = code_of(_lib(server, 3.0).list_vms)
        assert err.code is ErrorCode.DISCONNECTED
        assert err.message == "the broker's reply is too long"
        assert time.monotonic() - start < 2.5


@needs_pipe
def test_the_timeout_message_says_how_long_it_waited_including_the_asked_wait() -> None:
    with FakeBroker(lambda r: [4.0]) as server:
        err = code_of(lambda: _lib(server, 0.3).guest_read(1, 2, 1500))
        assert err.code is ErrorCode.TIMEOUT
        assert isinstance(err, broker_module.BrokerTimeout)
        assert "within 1.8 seconds" in err.message
        assert err.message.endswith("the connection was closed")
    with FakeBroker(lambda r: [4.0]) as server:
        err = code_of(_lib(server, 0.4).list_vms)
        assert "within 0.4 seconds" in err.message


@needs_pipe
def test_waiting_for_a_reply_does_not_spin_and_notices_it_promptly() -> None:
    with FakeBroker(lambda r: [1.0, OK]) as server:
        lib = _lib(server, 5.0)
        cpu = time.process_time()
        assert len(lib.list_vms()) == 1
        assert time.process_time() - cpu < 0.6
    with FakeBroker(lambda r: [0.1, OK]) as server:
        lib = _lib(server, 5.0)
        start = time.monotonic()
        assert len(lib.list_vms()) == 1
        assert time.monotonic() - start < 0.45


@needs_pipe
def test_a_timed_out_transport_holds_none_of_the_late_reply() -> None:
    with FakeBroker(lambda r: [OK[:10], 3.0]) as server:
        transport = PipeTransport(server.name, 5.0, 0.3)
        with pytest.raises(HyperWardError):
            transport.call({"op": "list_vms"})
        assert transport._buffer == b""
        assert transport._closed
