"""Policy enforcement through the real NativeAOT DLL.

Policy is read from the environment when the DLL is first used, so each case runs a child
process with exactly the environment it needs. Needs HYPERWARD_NATIVE_DLL; the cases that
reach an agent need a built agent (see conftest.py).
"""

from __future__ import annotations

import os
import pathlib
import subprocess
import sys
import textwrap

import pytest
from test_power import hook_env

pytestmark = pytest.mark.skipif(
    not os.environ.get("HYPERWARD_NATIVE_DLL"),
    reason="set HYPERWARD_NATIVE_DLL to the built DLL",
)

VM_A = "00000000-0000-0000-0000-00000000000a"
VM_B = "00000000-0000-0000-0000-00000000000b"
_PACKAGE_DIR = pathlib.Path(__file__).resolve().parents[1]


def child(code: str, **env: str) -> str:
    """Runs code in a fresh interpreter whose HYPERWARD_* variables are exactly the given ones."""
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
    return result.stdout.strip()


def test_default_policy_is_read_only() -> None:
    out = child(
        """
        import hyperward
        p = hyperward.policy.get()
        print(sorted(t.value for t in p.tiers), p.vms)
        """
    )
    assert out == "['read'] None"


def test_default_lists_vms_but_denies_guest_access_before_connecting() -> None:
    # The guest address is a port nothing listens on: if the check came after the connect, this
    # would be a connection error instead of a policy denial.
    out = child(
        f"""
        import hyperward
        from hyperward import HyperWardError, guest
        print([v.name for v in hyperward.list_vms()])
        try:
            guest.connect("{VM_A}", timeout=1)
        except HyperWardError as e:
            print(e.code.name, "|", e.message)
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_GUEST_LOOPBACK_TCP="1",
    )
    first, second = out.splitlines()
    assert first == "['fake-vm']"
    assert second.startswith("POLICY_DENIED | Policy denies guest_open")
    assert "guest-exec" in second


def test_vm_scope_limits_guest_exec(agent_port: str) -> None:
    out = child(
        f"""
        from hyperward import HyperWardError, guest
        for vm in ("{VM_B}", "{VM_A}"):
            try:
                with guest.connect(vm) as g:
                    print("ok", g.run(["cmd.exe", "/c", "echo hi"]).stdout.strip())
            except HyperWardError as e:
                print(e.code.name)
        """,
        HYPERWARD_POLICY="read,guest-exec",
        HYPERWARD_POLICY_VMS=VM_A,
        HYPERWARD_GUEST_LOOPBACK_TCP=agent_port,
    )
    assert out.splitlines() == ["POLICY_DENIED", "ok b'hi'"]


def test_restrict_applies_to_a_session_already_open(agent_port: str) -> None:
    out = child(
        f"""
        from hyperward import HyperWardError, guest, policy
        g = guest.connect("{VM_A}")
        p = g.start(["cmd.exe", "/c", "ping -n 60 127.0.0.1 >nul"])
        print(sorted(t.value for t in policy.restrict(tiers=["read"]).tiers))
        for call in (lambda: g.start(["cmd.exe", "/c", "echo"]), lambda: p.write(b"x")):
            try:
                call()
            except HyperWardError as e:
                print(e.code.name)
        # Ending and observing what is already running stays possible.
        p.kill()
        print(p.wait(timeout=10).exit_code != 0)
        g.close()
        """,
        HYPERWARD_POLICY="read,guest-exec",
        HYPERWARD_GUEST_LOOPBACK_TCP=agent_port,
    )
    assert out.splitlines() == ["['read']", "POLICY_DENIED", "POLICY_DENIED", "True"]


def test_restrict_can_narrow_but_never_widen() -> None:
    out = child(
        f"""
        from hyperward import policy
        p = policy.restrict(tiers=["read", "guest-exec", "destructive"], vms=["{VM_A}"])
        print(sorted(t.value for t in p.tiers), sorted(map(str, p.vms)))
        p = policy.restrict(vms=["{VM_B}"])
        print(sorted(t.value for t in p.tiers), sorted(map(str, p.vms)))
        """
    )
    assert out.splitlines() == [f"['read'] ['{VM_A}']", "['read'] []"]


def test_restrict_rejects_unknown_tiers() -> None:
    out = child(
        """
        from hyperward import HyperWardError, load
        try:
            load().policy_restrict({"tiers": ["root"]})
        except HyperWardError as e:
            print(e.code.name, "|", e.message)
        """
    )
    assert out.startswith("INVALID_ARGUMENT | Unknown tier 'root'")


def test_malformed_policy_fails_closed() -> None:
    out = child(
        """
        import hyperward
        from hyperward import HyperWardError
        try:
            hyperward.list_vms()
        except HyperWardError as e:
            print(e.code.name, "|", e.message)
        """,
        HYPERWARD_POLICY="read,guest-exex",
        HYPERWARD_BACKEND="fake",
    )
    assert out.startswith(
        "INVALID_ARGUMENT | HYPERWARD_POLICY: unknown tier 'guest-exex'"
    )


def test_policy_without_read_denies_listing() -> None:
    out = child(
        """
        import hyperward
        from hyperward import HyperWardError
        try:
            hyperward.list_vms()
        except HyperWardError as e:
            print(e.code.name)
        """,
        HYPERWARD_POLICY="guest-exec",
        HYPERWARD_BACKEND="fake",
    )
    assert out == "POLICY_DENIED"
