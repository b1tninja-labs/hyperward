"""Agent checks against a real guest over a Hyper-V socket. No guest credentials.

Needs Hyper-V Administrators membership and a guest running the agent (new-guest-vm.ps1, or
install-agent.ps1). Set HYPERWARD_GUEST_VM to the VM name; skipped otherwise. Only built-in
Windows programs are used, since the guest has no Python.
"""

from __future__ import annotations

import os
import statistics
import time
from collections.abc import Iterator

import pytest

from client import AgentClient, _vm_id

_VM = os.environ.get("HYPERWARD_GUEST_VM")
pytestmark = pytest.mark.skipif(not _VM, reason="set HYPERWARD_GUEST_VM to a VM running hyperward-agent")


@pytest.fixture(scope="module")
def vm_id() -> str:
    assert _VM
    return _vm_id(_VM)


@pytest.fixture
def client(vm_id: str) -> Iterator[AgentClient]:
    with AgentClient.connect_hv(vm_id) as c:
        yield c


def test_hello_is_the_guest(client: AgentClient) -> None:
    assert client.hello["agent"] == "hyperward-agent"
    assert "10.0.26100" in client.hello["os"]


def test_runs_as_system_in_the_guest(client: AgentClient) -> None:
    r = client.run(["whoami.exe"])
    assert r.stdout.strip().lower() == b"nt authority\\system"


def test_streams_and_exit_code(client: AgentClient) -> None:
    r = client.run(["cmd.exe", "/c", "echo out & echo err 1>&2 & exit /b 3"])
    assert (r.stdout.strip(), r.stderr.strip(), r.exit_code) == (b"out", b"err", 3)


def test_stdin(client: AgentClient) -> None:
    r = client.run(["findstr.exe", "x"], stdin=b"axb\r\nnope\r\nxx\r\n")
    assert r.stdout.split() == [b"axb", b"xx"]


def test_powershell_error_and_exit(client: AgentClient) -> None:
    r = client.run(["powershell.exe", "-NoProfile", "-Command", "Write-Error boom; exit 7"])
    assert r.exit_code == 7
    assert b"boom" in r.stderr


def test_large_output(client: AgentClient) -> None:
    # About 4.9 MB: many frames, and more than any single buffer.
    r = client.run(["powershell.exe", "-NoProfile", "-Command", "[Console]::Out.Write('x' * 5000000)"], timeout=60)
    assert r.stdout == b"x" * 5_000_000


def test_pty_console_program(client: AgentClient) -> None:
    # Under ConPTY, choice gets a real console and reads a typed keystroke.
    channel = client.start(["choice.exe", "/c", "yn", "/m", "go"], pty=(80, 25))
    channel.read_until(b"[Y,N]?")
    channel.write(b"y")
    assert channel.collect().exit_code == 1


def test_pty_interactive_powershell(client: AgentClient) -> None:
    channel = client.start(["powershell.exe", "-NoLogo", "-NoProfile"], pty=(120, 30))
    channel.read_until(b"PS ")
    channel.write(b"'mark-' + (6*7)\r")
    channel.read_until(b"mark-42")
    channel.write(b"exit 9\r")
    assert channel.collect().exit_code == 9


def test_latency(vm_id: str, capsys: pytest.CaptureFixture[str]) -> None:
    connects, runs = [], []
    for _ in range(5):
        t = time.perf_counter()
        with AgentClient.connect_hv(vm_id) as c:
            connects.append(time.perf_counter() - t)
            for _ in range(5):
                t = time.perf_counter()
                assert c.run(["cmd.exe", "/c", "ver"]).exit_code == 0
                runs.append(time.perf_counter() - t)
    with capsys.disabled():
        print(
            f"\nconnect+hello median {statistics.median(connects) * 1000:.1f} ms, "
            f"run 'cmd /c ver' median {statistics.median(runs) * 1000:.1f} ms (n={len(runs)})"
        )
