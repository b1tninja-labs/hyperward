"""Local tests for the spike harness: the protocol and the exec path, without a VM."""

from __future__ import annotations

import sys
from collections.abc import Iterator

import pytest

from psdirect import HostError, PsDirectHost


@pytest.fixture(scope="module")
def host() -> Iterator[PsDirectHost]:
    with PsDirectHost() as h:
        yield h


@pytest.fixture(scope="module")
def session(host: PsDirectHost) -> str:
    return host.open_local()


def test_streams_and_exit_code_are_separate(host: PsDirectHost, session: str) -> None:
    r = host.exec(session, ["cmd.exe", "/c", "echo out & echo err 1>&2 & exit /b 3"])
    assert r.stdout.strip() == "out"
    assert r.stderr.strip() == "err"
    assert r.exit_code == 3
    assert not r.timed_out


def test_stdin_and_argument_quoting(host: PsDirectHost, session: str) -> None:
    code = "import sys; print(sys.argv[1:]); print(sys.stdin.read().upper(), end='')"
    r = host.exec(session, [sys.executable, "-c", code, 'a b', 'q"uote', ""], stdin="hello\n")
    assert r.stdout.splitlines() == ["['a b', 'q\"uote', '']", "HELLO"]
    assert r.exit_code == 0


def test_unicode_round_trips(host: PsDirectHost, session: str) -> None:
    code = "import sys; sys.stdout.reconfigure(encoding='utf-8'); print('héllo ✓')"
    r = host.exec(session, [sys.executable, "-c", code])
    assert r.stdout.strip() == "héllo ✓"


def test_timeout_kills_the_process(host: PsDirectHost, session: str) -> None:
    r = host.exec(session, [sys.executable, "-c", "import time; time.sleep(30)"], timeout_ms=500)
    assert r.timed_out
    assert r.ms < 10000


def test_session_survives_many_calls(host: PsDirectHost, session: str) -> None:
    for i in range(5):
        assert host.exec(session, ["cmd.exe", "/c", f"echo {i}"]).stdout.strip() == str(i)


def test_errors_come_back_without_killing_the_host(host: PsDirectHost, session: str) -> None:
    with pytest.raises(HostError, match="no session"):
        host.exec("s999", ["cmd.exe", "/c", "echo"])
    with pytest.raises(HostError):
        host.exec(session, ["no-such-program-hw.exe"])
    assert host.exec(session, ["cmd.exe", "/c", "echo still"]).stdout.strip() == "still"
