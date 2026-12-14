"""Shared test setup.

The native library reads its policy from the environment the first time it is used, so it is set
here, before any test loads the DLL. In-process tests get the grants they need; tests of other
policies (test_policy.py) run a child process with its own environment.
"""

from __future__ import annotations

import os
import pathlib
import subprocess
from collections.abc import Iterator

import pytest

os.environ["HYPERWARD_POLICY"] = "read,guest-exec"
os.environ.pop("HYPERWARD_POLICY_VMS", None)

_ROOT = pathlib.Path(__file__).resolve().parents[2]
AGENT = pathlib.Path(
    os.environ.get("HYPERWARD_AGENT_EXE")
    or _ROOT
    / "src"
    / "HyperWard.Agent"
    / "bin"
    / "Debug"
    / "net10.0-windows"
    / "hyperward-agent.exe"
)


@pytest.fixture(autouse=True)
def _allow_the_test_dll(monkeypatch: pytest.MonkeyPatch) -> None:
    """The test DLL is a build output in a user-writable folder, which load() refuses without this escape hatch.

    Only the DLL check is relaxed here. The test-hooks opt-in is never set for the whole suite: a case that needs a
    hook sets it itself (see test_hooks.py and the child helpers).
    """
    monkeypatch.setenv("HYPERWARD_ALLOW_UNSAFE_DLL", "1")


@pytest.fixture(scope="session")
def agent_port() -> Iterator[str]:
    """hyperward-agent in --tcp-loopback mode, so the whole path runs without a VM."""
    if not AGENT.exists():
        pytest.skip(f"agent not built: {AGENT}")
    proc = subprocess.Popen(
        [str(AGENT), "--tcp-loopback", "0"],
        stdout=subprocess.PIPE,
        stderr=subprocess.DEVNULL,
        text=True,
    )
    try:
        line = proc.stdout.readline() if proc.stdout else ""
        assert line.startswith("LISTENING 127.0.0.1:"), line
        yield line.rsplit(":", 1)[1].strip()
    finally:
        proc.kill()
        proc.wait()
