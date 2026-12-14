"""hyperward.guest through the real NativeAOT DLL.

Loopback tests start hyperward-agent in --tcp-loopback mode and point the DLL at it with
HYPERWARD_GUEST_LOOPBACK_TCP, so the whole path (Python, C ABI, C# client, agent) runs without a
VM. They need HYPERWARD_NATIVE_DLL and a built agent (HYPERWARD_AGENT_EXE, or the debug build).

The guest tests need Hyper-V rights and HYPERWARD_GUEST_VM naming a VM that runs the agent.
"""

from __future__ import annotations

import os
import pathlib
import subprocess
import sys
import textwrap
from collections.abc import Iterator

import pytest

from hyperward import ErrorCode, HyperWardError, NativeLibrary, guest

_DLL = os.environ.get("HYPERWARD_NATIVE_DLL")
_VM = os.environ.get("HYPERWARD_GUEST_VM")

needs_dll = pytest.mark.skipif(
    not _DLL, reason="set HYPERWARD_NATIVE_DLL to the built DLL"
)


@pytest.fixture(scope="module")
def lib() -> NativeLibrary:
    assert _DLL
    return NativeLibrary.from_path(_DLL)


@pytest.fixture
def loopback(
    lib: NativeLibrary, agent_port: str, monkeypatch: pytest.MonkeyPatch
) -> Iterator[guest.Guest]:
    monkeypatch.setenv("HYPERWARD_GUEST_LOOPBACK_TCP", agent_port)
    monkeypatch.setenv("HYPERWARD_TEST_HOOKS", "1")
    with guest.connect("00000000-0000-0000-0000-000000000000", lib=lib) as g:
        yield g


@needs_dll
def test_hello(loopback: guest.Guest) -> None:
    assert loopback.agent.agent == "hyperward-agent"
    assert loopback.agent.version == 1


@needs_dll
def test_run_separates_streams(loopback: guest.Guest) -> None:
    r = loopback.run(["cmd.exe", "/c", "echo out & echo err 1>&2 & exit /b 3"])
    assert (r.stdout.strip(), r.stderr.strip(), r.exit_code) == (b"out", b"err", 3)


@needs_dll
def test_stdin_and_quoting(loopback: guest.Guest) -> None:
    code = "import sys; print(sys.argv[1:]); print(sys.stdin.read().upper(), end='')"
    r = loopback.run(
        [sys.executable, "-c", code, "a b", 'q"uote', ""], stdin=b"hello\n"
    )
    assert r.stdout.decode().splitlines() == ["['a b', 'q\"uote', '']", "HELLO"]


@needs_dll
def test_binary_output(loopback: guest.Guest) -> None:
    r = loopback.run(
        [sys.executable, "-c", "import sys; sys.stdout.buffer.write(bytes(range(256)))"]
    )
    assert r.stdout == bytes(range(256))


@needs_dll
def test_pty_and_resize(loopback: guest.Guest) -> None:
    p = loopback.start(["choice.exe", "/c", "yn", "/m", "go"], pty=(80, 25))
    p.resize(100, 30)
    p.read_until(b"[Y,N]?")
    p.write(b"y")
    assert p.wait().exit_code == 1


@needs_dll
def test_read_timeout_returns_none(loopback: guest.Guest) -> None:
    p = loopback.start(["cmd.exe", "/c", "ping -n 3 127.0.0.1 >nul & echo late"])
    assert p.read(timeout=0.2) is None
    assert p.wait().stdout.strip() == b"late"
    assert p.read(timeout=0.1) is None  # finished


@needs_dll
def test_kill(loopback: guest.Guest) -> None:
    p = loopback.start(["cmd.exe", "/c", "ping -n 60 127.0.0.1 >nul"])
    p.kill()
    assert p.wait(timeout=10).exit_code != 0


@needs_dll
def test_bad_program_and_closed_session(loopback: guest.Guest) -> None:
    with pytest.raises(HyperWardError) as info:
        loopback.start(["no-such-program-hw.exe"])
    assert info.value.code is ErrorCode.BACKEND_FAILURE
    assert loopback.run(["cmd.exe", "/c", "echo still"]).stdout.strip() == b"still"
    loopback.close()
    with pytest.raises(HyperWardError) as info:
        loopback.run(["cmd.exe", "/c", "echo"])
    assert info.value.code is ErrorCode.DISCONNECTED


@needs_dll
def test_bad_vm_id_is_invalid_argument(lib: NativeLibrary) -> None:
    with pytest.raises(HyperWardError) as info:
        lib.guest_open("not-a-guid", 1000)
    assert info.value.code is ErrorCode.INVALID_ARGUMENT


def _child(code: str, agent_port: str, **env: str) -> str:
    """Runs code in a fresh interpreter, so the DLL's session table and its idle setting start clean."""
    environ = {
        k: v
        for k, v in os.environ.items()
        if not k.startswith("HYPERWARD_")
        or k in ("HYPERWARD_NATIVE_DLL", "HYPERWARD_AGENT_EXE")
    }
    environ.update(
        HYPERWARD_POLICY="read,guest-exec",
        HYPERWARD_GUEST_LOOPBACK_TCP=agent_port,
        HYPERWARD_TEST_HOOKS="1",
        HYPERWARD_ALLOW_UNSAFE_DLL="1",
        **env,
    )
    result = subprocess.run(
        [sys.executable, "-c", textwrap.dedent(code)],
        env=environ,
        cwd=pathlib.Path(__file__).resolve().parents[1],
        capture_output=True,
        text=True,
        check=False,
    )
    assert result.returncode == 0, result.stderr
    return result.stdout.strip()


@needs_dll
def test_idle_session_expires(agent_port: str) -> None:
    out = _child(
        """
        import time
        from hyperward import HyperWardError, guest
        g = guest.connect("00000000-0000-0000-0000-000000000000")
        print(g.run(["cmd.exe", "/c", "echo alive"]).stdout.strip())
        time.sleep(3)
        try:
            g.run(["cmd.exe", "/c", "echo"])
        except HyperWardError as e:
            print(e.code.name)
        """,
        agent_port,
        HYPERWARD_GUEST_IDLE_SECONDS="1",
    )
    assert out.splitlines() == ["b'alive'", "NOT_FOUND"]


@needs_dll
def test_ninth_open_is_refused_and_a_close_frees_a_slot(agent_port: str) -> None:
    out = _child(
        """
        from hyperward import HyperWardError, guest
        vm = "00000000-0000-0000-0000-000000000000"
        sessions = [guest.connect(vm) for _ in range(8)]
        try:
            guest.connect(vm)
        except HyperWardError as e:
            print(e.code.name)
        sessions.pop().close()
        with guest.connect(vm) as g:
            print(g.run(["cmd.exe", "/c", "echo again"]).stdout.strip())
        """,
        agent_port,
    )
    assert out.splitlines() == ["INVALID_STATE", "b'again'"]


@needs_dll
@pytest.mark.skipif(
    not _VM, reason="set HYPERWARD_GUEST_VM to a VM running hyperward-agent"
)
def test_real_guest_by_name(lib: NativeLibrary) -> None:
    assert _VM
    with guest.connect(_VM, lib=lib) as g:
        assert "10.0." in g.agent.os
        assert g.run(["whoami.exe"]).stdout.strip().lower() == b"nt authority\\system"
        p = g.start(["powershell.exe", "-NoLogo", "-NoProfile"], pty=(120, 30))
        p.read_until(b"PS ")
        p.write(b"'mark-' + (6*7)\r")
        p.read_until(b"mark-42")
        p.write(b"exit 9\r")
        assert p.wait().exit_code == 9


@needs_dll
def test_read_until_times_out_naming_what_was_seen(loopback: guest.Guest) -> None:
    p = loopback.start(["cmd.exe", "/c", "echo first & ping -n 20 127.0.0.1 >nul"])
    with pytest.raises(HyperWardError) as info:
        p.read_until(b"never-printed", timeout=1)
    assert info.value.code is ErrorCode.TIMEOUT
    assert "never-printed" in str(info.value)
    p.kill()
    p.wait(timeout=10)


@needs_dll
def test_read_until_fails_when_the_process_ends_first(loopback: guest.Guest) -> None:
    p = loopback.start(["cmd.exe", "/c", "echo done"])
    with pytest.raises(HyperWardError) as info:
        p.read_until(b"never-printed")
    assert info.value.code is ErrorCode.DISCONNECTED
    assert "never-printed" in str(info.value)
    assert p.finished


@needs_dll
def test_start_refuses_an_empty_argv_and_a_cwd_that_does_not_exist(
    loopback: guest.Guest, tmp_path: pathlib.Path
) -> None:
    with pytest.raises(ValueError):
        loopback.start([])
    with pytest.raises(HyperWardError) as info:
        loopback.start(["cmd.exe", "/c", "echo x"], cwd=str(tmp_path / "nope"))
    assert info.value.code is ErrorCode.BACKEND_FAILURE
    here = loopback.run(["cmd.exe", "/c", "cd"], cwd=str(tmp_path))
    assert here.stdout.strip().decode().lower() == str(tmp_path).lower()


@needs_dll
def test_a_process_that_already_finished_reads_none_without_asking_the_session(
    loopback: guest.Guest,
) -> None:
    p = loopback.start(["cmd.exe", "/c", "exit /b 0"])
    assert p.wait().exit_code == 0
    loopback.close()
    assert p.read(timeout=0) is None
