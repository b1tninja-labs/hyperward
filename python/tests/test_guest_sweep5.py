"""hyperward.guest against a fake native library (fifth mutation sweep).

test_guest.py needs the built DLL and a Windows agent, and skips without them, so the logic of
guest.py itself (timeouts, the slicing of waits, the finished flag, empty writes, the shape of a start
request) had no test on a machine without either. These tests give the module a library that records
every call and plays back a script, so they run anywhere.
"""

from __future__ import annotations

import uuid
from typing import Any

import pytest

from hyperward import ErrorCode, HyperWardError, guest


class FakeLib:
    """Records every guest call; guest_read plays back a script, then returns None (nothing yet)."""

    def __init__(self, script: list[dict[str, Any] | None] | None = None) -> None:
        self.script = list(script or [])
        self.calls: list[tuple[Any, ...]] = []
        self.read_timeouts: list[int] = []

    def guest_hello(self, session: int) -> dict[str, Any]:
        self.calls.append(("hello", session))
        return {"agent": "fake", "version": 2, "os": "test"}

    def guest_open(self, vm_id: str, timeout_ms: int) -> int:
        self.calls.append(("open", vm_id, timeout_ms))
        return 7

    def guest_start(self, session: int, request: dict[str, Any]) -> int:
        self.calls.append(("start", session, request))
        return 3

    def guest_read(
        self, session: int, channel: int, timeout_ms: int
    ) -> dict[str, Any] | None:
        self.calls.append(("read", session, channel, timeout_ms))
        self.read_timeouts.append(timeout_ms)
        return self.script.pop(0) if self.script else None

    def guest_write(self, session: int, channel: int, data: bytes) -> None:
        self.calls.append(("write", session, channel, data))

    def guest_resize(self, session: int, channel: int, cols: int, rows: int) -> None:
        self.calls.append(("resize", session, channel, cols, rows))

    def guest_kill(self, session: int, channel: int) -> None:
        self.calls.append(("kill", session, channel))

    def guest_close(self, session: int) -> None:
        self.calls.append(("close", session))

    def of(self, name: str) -> list[tuple[Any, ...]]:
        return [c for c in self.calls if c[0] == name]


def _guest(lib: FakeLib) -> guest.Guest:
    return guest.Guest(lib, 7)  # type: ignore[arg-type]


def _process(lib: FakeLib) -> guest.GuestProcess:
    return _guest(lib).start(["prog"])


def test_hello_is_read_at_construction() -> None:
    lib = FakeLib()
    g = _guest(lib)
    assert g.agent == guest.AgentInfo("fake", 2, "test")
    assert lib.of("hello") == [("hello", 7)]


def test_start_sends_argv_cwd_and_pty_as_columns_then_rows() -> None:
    lib = FakeLib()
    g = _guest(lib)
    p = g.start(["a", "b c"], cwd="C:\\w", pty=(120, 30))
    assert lib.of("start") == [
        (
            "start",
            7,
            {"argv": ["a", "b c"], "cwd": "C:\\w", "pty": {"cols": 120, "rows": 30}},
        )
    ]
    assert p._channel == 3


def test_start_without_cwd_or_pty_sends_nulls() -> None:
    lib = FakeLib()
    _guest(lib).start(["a"])
    assert lib.of("start")[0][2] == {"argv": ["a"], "cwd": None, "pty": None}


def test_start_copies_argv_and_refuses_an_empty_one() -> None:
    lib = FakeLib()
    g = _guest(lib)
    argv = ["a", "b"]
    g.start(argv)
    argv.append("later")
    assert lib.of("start")[0][2]["argv"] == ["a", "b"]
    with pytest.raises(ValueError):
        g.start([])
    assert len(lib.of("start")) == 1


def test_a_closed_guest_refuses_everything_with_disconnected() -> None:
    lib = FakeLib()
    g = _guest(lib)
    p = g.start(["a"])
    g.close()
    for act in (
        lambda: g.start(["a"]),
        lambda: p.read(0.01),
        lambda: p.write(b"x"),
        lambda: p.close_stdin(),
        lambda: p.resize(1, 1),
        lambda: p.kill(),
    ):
        with pytest.raises(HyperWardError) as err:
            act()
        assert err.value.code is ErrorCode.DISCONNECTED


def test_close_is_idempotent_and_forgets_the_session_even_if_the_library_fails() -> (
    None
):
    lib = FakeLib()
    g = _guest(lib)
    g.close()
    g.close()
    assert lib.of("close") == [("close", 7)]

    class Failing(FakeLib):
        def guest_close(self, session: int) -> None:
            super().guest_close(session)
            raise HyperWardError(ErrorCode.BACKEND_FAILURE, "boom")

    bad = Failing()
    g2 = _guest(bad)
    with pytest.raises(HyperWardError):
        g2.close()
    g2.close()  # the session was dropped first, so a second close does nothing
    assert len(bad.of("close")) == 1


def test_the_context_manager_closes() -> None:
    lib = FakeLib()
    with _guest(lib) as g:
        assert isinstance(g, guest.Guest)
        assert lib.of("close") == []
    assert lib.of("close") == [("close", 7)]


def test_write_sends_bytes_but_an_empty_write_sends_nothing() -> None:
    lib = FakeLib()
    p = _process(lib)
    p.write(b"")
    assert lib.of("write") == []  # an empty write would close stdin
    p.write(b"abc")
    assert lib.of("write") == [("write", 7, 3, b"abc")]


def test_close_stdin_is_an_empty_write_and_resize_and_kill_pass_their_arguments() -> (
    None
):
    lib = FakeLib()
    p = _process(lib)
    p.close_stdin()
    p.resize(100, 40)
    p.kill()
    assert lib.of("write") == [("write", 7, 3, b"")]
    assert lib.of("resize") == [("resize", 7, 3, 100, 40)]
    assert lib.of("kill") == [("kill", 7, 3)]


def test_read_decodes_each_kind_of_event() -> None:
    lib = FakeLib(
        [
            {"kind": "stdout", "data": "aGk="},
            {"kind": "stderr", "data": "ZXJy"},
            {"kind": "stdout"},
            {"kind": "exit", "exit_code": 5},
        ]
    )
    p = _process(lib)
    assert p.read(1) == guest.GuestEvent("stdout", b"hi")
    assert p.read(1) == guest.GuestEvent("stderr", b"err")
    assert not p.finished
    assert p.read(1) == guest.GuestEvent("stdout", b"")
    assert not p.finished
    assert p.read(1) == guest.GuestEvent("exit", b"", exit_code=5)
    assert p.finished


def test_an_error_event_finishes_the_process_and_carries_its_message() -> None:
    lib = FakeLib([{"kind": "error", "message": "gone"}])
    p = _process(lib)
    assert p.read(1) == guest.GuestEvent("error", b"", message="gone")
    assert p.finished
    before = len(lib.calls)
    assert p.read(1) is None
    assert len(lib.calls) == before  # a finished process asks the library nothing


def test_read_waits_in_slices_of_at_most_a_second_and_never_negative() -> None:
    lib = FakeLib()
    p = _process(lib)
    assert p.read(0.05) is None
    assert lib.read_timeouts and all(0 <= t <= 50 for t in lib.read_timeouts)
    lib2 = FakeLib()
    p2 = _process(lib2)
    assert p2.read(0) is None
    assert lib2.read_timeouts and all(t == 0 for t in lib2.read_timeouts)


def test_a_long_wait_is_asked_of_the_library_a_second_at_a_time() -> None:
    lib = FakeLib()
    p = _process(lib)
    assert p.read(1.2) is None
    assert lib.read_timeouts[0] == 1000
    assert max(lib.read_timeouts) <= 1000


def test_a_wait_that_has_run_out_is_never_asked_of_the_library_as_a_negative_time(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    clock = iter([100.0, 100.5, 101.0, 101.5])
    monkeypatch.setattr(guest.time, "monotonic", lambda: next(clock))
    lib = FakeLib()
    p = _process(lib)
    assert p.read(0) is None
    assert lib.read_timeouts == [0]


def test_read_with_no_timeout_polls_in_one_second_slices_until_an_event() -> None:
    lib = FakeLib([None, None, {"kind": "stdout", "data": "eA=="}])
    p = _process(lib)
    assert p.read(None) == guest.GuestEvent("stdout", b"x")
    assert lib.read_timeouts == [1000, 1000, 1000]


def test_read_returns_none_only_once_the_timeout_has_passed() -> None:
    import time

    lib = FakeLib()
    p = _process(lib)
    t0 = time.monotonic()
    assert p.read(0.3) is None
    assert 0.25 <= time.monotonic() - t0 < 1.5


def test_wait_collects_both_streams_and_returns_the_exit_code() -> None:
    lib = FakeLib(
        [
            {"kind": "stdout", "data": "YQ=="},
            {"kind": "stderr", "data": "Yg=="},
            {"kind": "stdout", "data": "Yw=="},
            {"kind": "exit", "exit_code": 9},
        ]
    )
    assert _process(lib).wait(5) == guest.RunResult(b"ac", b"b", 9)


def test_wait_times_out_with_the_timeout_code_and_says_how_long() -> None:
    import time

    p = _process(FakeLib())
    t0 = time.monotonic()
    with pytest.raises(HyperWardError) as err:
        p.wait(0.05)
    assert time.monotonic() - t0 < 2
    assert err.value.code is ErrorCode.TIMEOUT
    assert "0.05" in str(err.value)


def test_wait_raises_disconnected_for_an_error_event_with_the_agents_message() -> None:
    with pytest.raises(HyperWardError) as err:
        _process(FakeLib([{"kind": "error", "message": "agent died"}])).wait(5)
    assert err.value.code is ErrorCode.DISCONNECTED
    assert "agent died" in str(err.value)
    with pytest.raises(HyperWardError) as err2:
        _process(FakeLib([{"kind": "error"}])).wait(5)
    assert "guest process failed" in str(err2.value)


def test_read_until_finds_a_marker_split_across_events_and_returns_what_was_read() -> (
    None
):
    lib = FakeLib(
        [
            {"kind": "stdout", "data": base64(b"hel")},
            {"kind": "stdout", "data": base64(b"lo wor")},
            {"kind": "stdout", "data": base64(b"ld")},
        ]
    )
    assert _process(lib).read_until(b"lo wor", 5) == b"hello wor"


def test_read_until_times_out_with_the_tail_of_what_it_saw() -> None:
    import time

    lib = FakeLib([{"kind": "stdout", "data": base64(b"x" * 300 + b"END")}])
    t0 = time.monotonic()
    with pytest.raises(HyperWardError) as err:
        _process(lib).read_until(b"nope", 0.05)
    assert time.monotonic() - t0 < 2
    assert err.value.code is ErrorCode.TIMEOUT
    text = str(err.value)
    assert "b'nope'" in text
    assert "x" * 197 + "END" in text
    assert "x" * 198 + "END" not in text  # exactly the last 200 bytes


def test_read_until_stops_with_disconnected_when_the_process_ends_first() -> None:
    for end in ({"kind": "exit", "exit_code": 0}, {"kind": "error", "message": "m"}):
        lib = FakeLib([{"kind": "stdout", "data": base64(b"abc")}, end])
        with pytest.raises(HyperWardError) as err:
            _process(lib).read_until(b"zzz", 5)
        assert err.value.code is ErrorCode.DISCONNECTED
        assert "b'abc'" in str(err.value)


def test_run_writes_stdin_then_closes_it_then_waits() -> None:
    lib = FakeLib([{"kind": "exit", "exit_code": 0}])
    r = _guest(lib).run(["prog", "x"], stdin=b"in", cwd="D:\\")
    assert r.exit_code == 0
    assert lib.of("start")[0][2]["cwd"] == "D:\\"
    order = [c[0] for c in lib.calls if c[0] in ("start", "write", "read")]
    assert order == ["start", "write", "write", "read"]
    assert [c[3] for c in lib.of("write")] == [b"in", b""]


def test_run_without_stdin_only_closes_it() -> None:
    lib = FakeLib([{"kind": "exit", "exit_code": 0}])
    _guest(lib).run(["prog"])
    assert [c[3] for c in lib.of("write")] == [b""]


def test_run_passes_its_timeout_to_wait() -> None:
    import time

    lib = FakeLib()
    t0 = time.monotonic()
    with pytest.raises(HyperWardError) as err:
        _guest(lib).run(["prog"], timeout=0.05)
    assert time.monotonic() - t0 < 2
    assert err.value.code is ErrorCode.TIMEOUT


def test_connect_resolves_the_vm_and_opens_with_milliseconds() -> None:
    lib = FakeLib()
    vm = uuid.UUID("00000000-0000-0000-0000-00000000000a")
    g = guest.connect(vm, timeout=2.5, lib=lib)  # type: ignore[arg-type]
    assert lib.of("open") == [("open", str(vm), 2500)]
    assert g.agent.version == 2


def test_the_default_waits_are_thirty_seconds() -> None:
    import inspect

    for fn in (guest.GuestProcess.wait, guest.GuestProcess.read_until, guest.Guest.run):
        assert inspect.signature(fn).parameters["timeout"].default == 30


def test_connect_defaults_to_ten_seconds() -> None:
    lib = FakeLib()
    guest.connect(str(uuid.UUID(int=1)), lib=lib)  # type: ignore[arg-type]
    assert lib.of("open")[0][2] == 10_000


def base64(data: bytes) -> str:
    import base64 as b

    return b.b64encode(data).decode("ascii")
