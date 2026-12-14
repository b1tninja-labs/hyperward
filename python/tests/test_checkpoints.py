"""VM checkpoints through the real NativeAOT DLL.

The fake-backend cases run a child process (policy is read from the environment when the DLL is
first used). The real-Hyper-V case needs HYPERWARD_REAL_HYPERV=1 and Hyper-V rights.
"""

from __future__ import annotations

import os
import time

import pytest

from test_power import child, scratch_vm  # noqa: F401  (scratch_vm is a fixture)

pytestmark = pytest.mark.skipif(
    not os.environ.get("HYPERWARD_NATIVE_DLL"),
    reason="set HYPERWARD_NATIVE_DLL to the built DLL",
)

FAKE = "00000000-0000-0000-0000-000000000001"


def test_tiers_gate_each_checkpoint_operation() -> None:
    out = child(
        f"""
        from hyperward import HyperWardError, apply_checkpoint, create_checkpoint, delete_checkpoint, list_checkpoints
        def attempt(label, call):
            try:
                print(label, call())
            except HyperWardError as e:
                print(label, e.code.name)
        print("list", list_checkpoints("{FAKE}"))
        attempt("create", lambda: create_checkpoint("{FAKE}", "x").name)
        """,
        HYPERWARD_BACKEND="fake",
    )
    assert out == ["list []", "create POLICY_DENIED"]

    out = child(
        f"""
        from hyperward import HyperWardError, apply_checkpoint, create_checkpoint, delete_checkpoint, list_checkpoints
        cp = create_checkpoint("fake-vm", "before")
        print(cp.name, cp.parent_id)
        print(create_checkpoint("{FAKE}").parent_id == cp.id)
        apply_checkpoint("{FAKE}", cp)
        try:
            delete_checkpoint("{FAKE}", cp)
        except HyperWardError as e:
            print(e.code.name)
        print(len(list_checkpoints("{FAKE}")))
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate",
    )
    assert out == ["before None", "True", "POLICY_DENIED", "2"]

    out = child(
        f"""
        from hyperward import HyperWardError, create_checkpoint, delete_checkpoint, list_checkpoints
        cp = create_checkpoint("{FAKE}", "gone")
        delete_checkpoint("{FAKE}", str(cp.id))
        print(list_checkpoints("{FAKE}"))
        try:
            delete_checkpoint("{FAKE}", cp.id)
        except HyperWardError as e:
            print(e.code.name)
        try:
            create_checkpoint("{FAKE}", "x" * 101)
        except HyperWardError as e:
            print(e.code.name)
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate,destructive",
    )
    assert out == ["[]", "NOT_FOUND", "INVALID_ARGUMENT"]


def test_vm_scope_limits_checkpoint_changes() -> None:
    out = child(
        f"""
        from hyperward import HyperWardError, create_checkpoint, list_checkpoints
        try:
            create_checkpoint("{FAKE}", "x")
        except HyperWardError as e:
            print(e.code.name)
        print(list_checkpoints("{FAKE}"))
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate",
        HYPERWARD_POLICY_VMS="00000000-0000-0000-0000-00000000000a",
    )
    assert out == ["POLICY_DENIED", "[]"]


@pytest.mark.skipif(
    not os.environ.get("HYPERWARD_REAL_HYPERV"),
    reason="set HYPERWARD_REAL_HYPERV=1 (needs Hyper-V rights)",
)
def test_real_hyperv_checkpoint_cycle(scratch_vm: tuple[str, str]) -> None:  # noqa: F811
    name, vm_id = scratch_vm
    before = int(time.time())
    out = child(
        f"""
        import hyperward
        from hyperward import HyperWardError, PowerAction, apply_checkpoint, create_checkpoint, delete_checkpoint, list_checkpoints, power
        def state(): return next(v for v in hyperward.list_vms() if str(v.id) == "{vm_id}").state.value
        one = create_checkpoint("{name}", "one")
        two = create_checkpoint("{name}", "two")
        cps = list_checkpoints("{name}")
        print([c.name for c in cps], cps[0].parent_id is None, cps[1].parent_id == one.id, two.parent_id == one.id)
        print(all(abs(c.created.timestamp() - {before}) < 120 for c in cps), all(str(c.vm_id) == "{vm_id}" for c in cps))
        power("{name}", "start")
        print(state())
        apply_checkpoint("{name}", one)
        print(state())
        delete_checkpoint("{name}", one)
        left = list_checkpoints("{name}")
        print([c.name for c in left], left[0].parent_id is None)
        for call in (lambda: delete_checkpoint("{name}", one), lambda: apply_checkpoint("{name}", "00000000-0000-0000-0000-0000000000ff")):
            try:
                call()
            except HyperWardError as e:
                print(e.code.name)
        print(create_checkpoint("{name}").name != "")
        """,
        HYPERWARD_POLICY="read,operate,destructive",
    )
    assert out == [
        "['one', 'two'] True True True",
        "True True",
        "Running",
        "Off",
        "['two'] True",
        "NOT_FOUND",
        "NOT_FOUND",
        "True",
    ], out
