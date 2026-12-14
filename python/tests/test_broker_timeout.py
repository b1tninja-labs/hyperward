"""The optional reply timeout of the broker client, against the fake pipe broker of test_fuzz_broker."""

from __future__ import annotations

import sys
import time
from typing import Any

import pytest

from hyperward import broker as broker_module
from hyperward.broker import BrokerLibrary, PipeTransport
from hyperward.errors import ErrorCode, HyperWardError
from test_fuzz_broker import FakeBroker, line, vm_json

pytestmark = pytest.mark.skipif(
    sys.platform != "win32", reason="named pipes are Windows-only"
)

OK = line({"ok": True, "result": [vm_json()]})


def _lib(server: FakeBroker, read_timeout: float | None) -> BrokerLibrary:
    return BrokerLibrary(lambda: PipeTransport(server.name, 5.0, read_timeout))


def test_partial_line_then_stall_times_out() -> None:
    with FakeBroker(lambda r: [OK[:10], 3.0]) as server:
        lib = _lib(server, 0.3)
        start = time.monotonic()
        with pytest.raises(HyperWardError) as err:
            lib.list_vms()
        assert err.value.code is ErrorCode.TIMEOUT
        assert time.monotonic() - start < 2.5


def test_slow_but_finishing_reply_within_timeout_succeeds() -> None:
    with FakeBroker(lambda r: [OK[:10], 0.4, OK[10:]]) as server:
        assert len(_lib(server, 3.0).list_vms()) == 1


def test_timeout_discards_the_connection_so_the_late_reply_is_never_read() -> None:
    def script(request: dict[str, Any]) -> list[Any]:
        if len(server.requests) == 1:
            return [1.0, line({"ok": True, "result": "STALE"})]
        return [OK]

    with FakeBroker(script) as server:
        lib = _lib(server, 0.3)
        with pytest.raises(HyperWardError) as err:
            lib.list_vms()
        assert err.value.code is ErrorCode.TIMEOUT
        assert lib._idle == []
        time.sleep(1.2)  # the stale reply is now sent into a closed connection
        assert len(lib.list_vms()) == 1  # fresh connection, right answer
        assert len(server.requests) == 2


def test_transport_is_unusable_after_a_timeout() -> None:
    with FakeBroker(lambda r: [2.0]) as server:
        transport = PipeTransport(server.name, 5.0, 0.2)
        with pytest.raises(HyperWardError) as err:
            transport.call({"op": "list_vms"})
        assert err.value.code is ErrorCode.TIMEOUT
        with pytest.raises(HyperWardError) as again:
            transport.call({"op": "list_vms"})
        assert again.value.code is ErrorCode.DISCONNECTED


def test_no_timeout_by_default_waits_for_a_slow_reply() -> None:
    with FakeBroker(lambda r: [0.6, OK]) as server:
        assert len(_lib(server, None).list_vms()) == 1


def test_guest_read_wait_is_added_to_the_timeout() -> None:
    # timeout_ms 1500 > read_timeout 0.3: the broker legitimately holds the reply 0.8 s, then says TIMEOUT = no event.
    quiet = line({"ok": False, "code": 7, "error": "no event"})
    with FakeBroker(lambda r: [0.8, quiet]) as server:
        assert _lib(server, 0.3).guest_read(1, 2, 1500) is None


def test_guest_read_client_timeout_is_not_mistaken_for_no_event() -> None:
    with FakeBroker(lambda r: [3.0]) as server:
        with pytest.raises(HyperWardError) as err:
            _lib(server, 0.3).guest_read(1, 2, 100)
        assert err.value.code is ErrorCode.TIMEOUT


def test_idle_subscription_is_not_killed_by_the_read_timeout() -> None:
    snapshot = line({"ok": True, "result": {"vms": [], "poll_ms": 100, "queue": 8}})
    event = line(
        {
            "event": "vm",
            "seq": 1,
            "change": "added",
            "vm": vm_json()["id"],
            "name": "late",
            "state": "Running",
        }
    )
    with FakeBroker(lambda r: [snapshot, 1.0, event]) as server:
        lib = _lib(server, 0.2)
        with lib.subscribe(open_timeout=5.0) as sub:
            got = sub.get(5.0)
            assert got is not None and got.name == "late"


def test_environment_variable(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv(broker_module.PIPE_ENV, "p")
    monkeypatch.setenv(broker_module.TIMEOUT_ENV, "2.5")
    assert broker_module.from_environment() is not None
    monkeypatch.setenv(broker_module.TIMEOUT_ENV, "")
    assert broker_module.from_environment() is not None
    for bad in ("abc", "0", "-1", "nan", "inf"):
        monkeypatch.setenv(broker_module.TIMEOUT_ENV, bad)
        with pytest.raises(HyperWardError) as err:
            broker_module.from_environment()
        assert err.value.code is ErrorCode.INVALID_ARGUMENT
