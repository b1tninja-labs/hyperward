"""VM power operations through the real NativeAOT DLL.

The fake-backend cases run a child process (policy is read from the environment when the DLL is
first used). The real-Hyper-V case needs HYPERWARD_REAL_HYPERV=1 and Hyper-V rights: it creates a
scratch VM with no disk (it sits in firmware), drives it through every power action, and removes it.
"""

from __future__ import annotations

import os
import pathlib
import shutil
import subprocess
import sys
import textwrap
import uuid
from collections.abc import Iterator

import pytest

pytestmark = pytest.mark.skipif(
    not os.environ.get("HYPERWARD_NATIVE_DLL"),
    reason="set HYPERWARD_NATIVE_DLL to the built DLL",
)

FAKE = "00000000-0000-0000-0000-000000000001"  # the fake backend's one VM, which starts Off
_PACKAGE_DIR = pathlib.Path(__file__).resolve().parents[1]


def hook_env(env: dict[str, str]) -> dict[str, str]:
    """The environment a test child gets: the caller's, plus the opt-ins the test needs.

    The test DLL lives in a user-writable build folder, so the unsafe-DLL escape hatch is always set. The
    test-hooks opt-in is set only when the child asks for a hook (HYPERWARD_BACKEND or
    HYPERWARD_GUEST_LOOPBACK_TCP), and a case can override either by passing its own value.
    """
    out = {"HYPERWARD_ALLOW_UNSAFE_DLL": "1"}
    if "HYPERWARD_BACKEND" in env or "HYPERWARD_GUEST_LOOPBACK_TCP" in env:
        out["HYPERWARD_TEST_HOOKS"] = "1"
    out.update(env)
    return out


def child(code: str, **env: str) -> list[str]:
    environ = {
        k: v
        for k, v in os.environ.items()
        if not k.startswith("HYPERWARD_")
        or k in ("HYPERWARD_NATIVE_DLL", "HYPERWARD_AGENT_EXE")
    }
    environ.update(hook_env(env))
    result = subprocess.run(
        [sys.executable, "-c", textwrap.dedent(code)],
        env=environ,
        cwd=_PACKAGE_DIR,
        capture_output=True,
        text=True,
        check=False,
    )
    assert result.returncode == 0, result.stderr
    return result.stdout.strip().splitlines()


def test_default_policy_denies_power_and_changes_nothing() -> None:
    out = child(
        f"""
        import hyperward
        from hyperward import HyperWardError, power
        try:
            power("{FAKE}", "start")
        except HyperWardError as e:
            print(e.code.name, "|", e.message)
        print(hyperward.list_vms()[0].state.value)
        """,
        HYPERWARD_BACKEND="fake",
    )
    assert out[0].startswith("POLICY_DENIED | Policy denies start")
    assert "operate" in out[0]
    assert out[1] == "Off"


def test_operate_tier_drives_state_and_reports_invalid_state() -> None:
    out = child(
        f"""
        import hyperward
        from hyperward import HyperWardError, PowerAction, power
        def state(): return hyperward.list_vms()[0].state.value
        power("fake-vm", PowerAction.START)       # by name: resolved to the id first
        print(state())
        power("{FAKE}", "pause")
        print(state())
        for action in ("start", "bogus"):
            try:
                power("{FAKE}", action)
            except (HyperWardError, ValueError) as e:
                print(type(e).__name__, getattr(e, "code", None) and e.code.name)
        power("{FAKE}", "resume")
        power("{FAKE}", PowerAction.TURN_OFF)
        print(state())
        try:
            power("00000000-0000-0000-0000-0000000000ff", "start")
        except HyperWardError as e:
            print(e.code.name)
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate",
    )
    assert out == [
        "Running",
        "Paused",
        "HyperWardError INVALID_STATE",
        "ValueError None",
        "Off",
        "NOT_FOUND",
    ]


def test_vm_scope_limits_power() -> None:
    out = child(
        f"""
        import hyperward
        from hyperward import HyperWardError, power
        try:
            power("{FAKE}", "start")
        except HyperWardError as e:
            print(e.code.name)
        print(hyperward.list_vms()[0].state.value)
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate",
        HYPERWARD_POLICY_VMS="00000000-0000-0000-0000-00000000000a",
    )
    assert out == ["POLICY_DENIED", "Off"]


# Real Hyper-V ----------------------------------------------------------------------------------

_SCRATCH_ROOT = pathlib.Path(
    os.environ.get("HYPERWARD_SCRATCH_DIR", r"M:\hw\power-test")
)


def _ps(script: str) -> str:
    result = subprocess.run(
        ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script],
        capture_output=True,
        text=True,
        check=False,
    )
    assert result.returncode == 0, result.stdout + result.stderr
    return result.stdout.strip()


@pytest.fixture
def scratch_vm() -> Iterator[tuple[str, str]]:
    name = f"hw-power-{uuid.uuid4().hex[:8]}"
    folder = _SCRATCH_ROOT / name
    folder.mkdir(parents=True)
    vm_id = _ps(
        f"(New-VM -Name '{name}' -Generation 2 -MemoryStartupBytes 256MB -NoVHD -Path '{folder}').Id.Guid"
    )
    try:
        yield name, vm_id
    finally:
        _ps(
            f"Stop-VM -Name '{name}' -TurnOff -Force -ErrorAction SilentlyContinue; Remove-VM -Name '{name}' -Force -ErrorAction SilentlyContinue"
        )
        shutil.rmtree(folder, ignore_errors=True)


@pytest.mark.skipif(
    not os.environ.get("HYPERWARD_REAL_HYPERV"),
    reason="set HYPERWARD_REAL_HYPERV=1 (needs Hyper-V rights)",
)
def test_real_hyperv_power_cycle(scratch_vm: tuple[str, str]) -> None:
    name, vm_id = scratch_vm
    out = child(
        f"""
        import hyperward
        from hyperward import HyperWardError, power
        def state(): return next(v for v in hyperward.list_vms() if str(v.id) == "{vm_id}").state.value
        print(state())
        for action in ("start", "pause", "resume", "save", "start", "reset", "turn_off"):
            power("{name}", action)
            print(action, state())
        for action in ("pause", "turn_off"):
            try:
                power("{name}", action)
            except HyperWardError as e:
                print(action, e.code.name)
        try:
            power("00000000-0000-0000-0000-0000000000ff", "start")
        except HyperWardError as e:
            print(e.code.name)
        """,
        HYPERWARD_POLICY="read,operate",
    )
    assert out == [
        "Off",
        "start Running",
        "pause Paused",
        "resume Running",
        "save Saved",
        "start Running",
        "reset Running",
        "turn_off Off",
        "pause INVALID_STATE",
        "turn_off INVALID_STATE",
        "NOT_FOUND",
    ], out
