"""Runs hyperward-agent locally in --tcp-loopback mode and drives it with the client.

Build the agent first: dotnet build src/HyperWard.Agent (from the repo root). Set
HYPERWARD_AGENT_EXE to test another build, such as the NativeAOT publish.
"""

from __future__ import annotations

import os
import pathlib
import subprocess
import sys
import time
from collections.abc import Iterator

import pytest

from client import EXIT, STDOUT, AgentClient, AgentError

_ROOT = pathlib.Path(__file__).resolve().parents[2]
_EXE = pathlib.Path(
    os.environ.get("HYPERWARD_AGENT_EXE")
    or _ROOT / "src" / "HyperWard.Agent" / "bin" / "Debug" / "net10.0-windows" / "hyperward-agent.exe"
)


@pytest.fixture(scope="module")
def agent() -> Iterator[int]:
    if not _EXE.exists():
        pytest.skip(f"agent not built: {_EXE}")
    proc = subprocess.Popen([str(_EXE), "--tcp-loopback", "0"], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
    try:
        line = proc.stdout.readline() if proc.stdout else ""
        assert line.startswith("LISTENING 127.0.0.1:"), line
        yield int(line.rsplit(":", 1)[1])
    finally:
        proc.kill()
        proc.wait()


@pytest.fixture
def client(agent: int) -> Iterator[AgentClient]:
    with AgentClient.connect_tcp(agent) as c:
        yield c


def test_hello(client: AgentClient) -> None:
    assert client.hello["agent"] == "hyperward-agent"
    assert client.hello["version"] == 1


def test_pipes_keep_streams_and_exit_code_separate(client: AgentClient) -> None:
    r = client.run(["cmd.exe", "/c", "echo out & echo err 1>&2 & exit /b 3"])
    assert r.stdout.strip() == b"out"
    assert r.stderr.strip() == b"err"
    assert r.exit_code == 3


def test_stdin_and_quoting(client: AgentClient) -> None:
    code = "import sys; print(sys.argv[1:]); print(sys.stdin.read().upper(), end='')"
    r = client.run([sys.executable, "-c", code, "a b", 'q"uote', ""], stdin=b"hello\n")
    assert r.stdout.decode().splitlines() == ["['a b', 'q\"uote', '']", "HELLO"]


def test_binary_output_is_not_mangled(client: AgentClient) -> None:
    code = "import sys; sys.stdout.buffer.write(bytes(range(256)))"
    assert client.run([sys.executable, "-c", code]).stdout == bytes(range(256))


def test_output_streams_before_exit(client: AgentClient) -> None:
    code = "import sys, time; print('first', flush=True); time.sleep(2); print('second')"
    channel = client.start([sys.executable, "-c", code])
    started = time.monotonic()
    kind, payload = channel.next_event(timeout=10)
    assert kind == STDOUT and payload.strip() == b"first"
    assert time.monotonic() - started < 1.5
    assert channel.collect().exit_code == 0


def test_concurrent_channels(client: AgentClient) -> None:
    code = "import sys, time; time.sleep(1); print(sys.argv[1])"
    channels = [client.start([sys.executable, "-c", code, str(i)]) for i in range(4)]
    started = time.monotonic()
    outputs = [c.collect().stdout.strip() for c in channels]
    assert outputs == [b"0", b"1", b"2", b"3"]
    assert time.monotonic() - started < 3


def test_kill(client: AgentClient) -> None:
    channel = client.start([sys.executable, "-c", "import time; time.sleep(60)"])
    channel.kill()
    assert channel.collect(timeout=10).exit_code != 0


def test_bad_program_is_an_error_not_a_crash(client: AgentClient) -> None:
    with pytest.raises(AgentError):
        client.start(["no-such-program-hw.exe"])
    assert client.run(["cmd.exe", "/c", "echo still"]).stdout.strip() == b"still"


def test_pty_runs_a_command(client: AgentClient) -> None:
    channel = client.start(["cmd.exe", "/c", "echo pty-ok"], pty=(80, 25))
    r = channel.collect()
    assert b"pty-ok" in r.stdout
    assert r.exit_code == 0


def test_pty_interactive_shell(client: AgentClient) -> None:
    channel = client.start(["cmd.exe", "/q", "/k", "prompt $g"], pty=(120, 30))
    channel.write(b"echo mark-%COMSPEC:~0,1%-1\r\n")
    channel.read_until(b"mark-")
    channel.write(b"exit 5\r\n")
    assert channel.collect().exit_code == 5


def test_pty_console_reading_program(client: AgentClient) -> None:
    # Under ConPTY, choice gets a real console and reads a typed keystroke.
    channel = client.start(["choice.exe", "/c", "yn", "/m", "go"], pty=(80, 25))
    channel.read_until(b"[Y,N]?")
    channel.write(b"n")
    assert channel.collect().exit_code == 2


def test_pty_resize(client: AgentClient) -> None:
    code = "import os, time; time.sleep(1); print(os.get_terminal_size())"
    channel = client.start([sys.executable, "-c", code], pty=(80, 25))
    channel.resize(132, 40)
    r = channel.collect()
    assert b"columns=132" in r.stdout and b"lines=40" in r.stdout


def test_disconnect_kills_children(agent: int) -> None:
    marker = "hw-orphan-check"
    with AgentClient.connect_tcp(agent) as c:
        channel = c.start([sys.executable, "-c", "import time, sys; time.sleep(60)", marker])
        pid = channel.pid
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline:
        out = subprocess.run(["tasklist", "/fi", f"PID eq {pid}", "/nh"], capture_output=True, text=True).stdout
        if str(pid) not in out:
            return
        time.sleep(0.2)
    pytest.fail(f"pid {pid} still running after disconnect")


def test_events_end_with_exit(client: AgentClient) -> None:
    channel = client.start(["cmd.exe", "/c", "echo x"])
    kinds = []
    while True:
        kind, _ = channel.next_event(timeout=10)
        kinds.append(kind)
        if kind == EXIT:
            break
    assert kinds[-1] == EXIT and STDOUT in kinds
