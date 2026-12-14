"""Deleting a VM through the real NativeAOT DLL, on the fake backend."""

from __future__ import annotations

import importlib.util
import os
import textwrap

import pytest
from test_mcp import run_server_case
from test_power import child

pytestmark = pytest.mark.skipif(
    not os.environ.get("HYPERWARD_NATIVE_DLL"),
    reason="set HYPERWARD_NATIVE_DLL to the built DLL",
)

needs_mcp = pytest.mark.skipif(
    importlib.util.find_spec("mcp") is None,
    reason="needs the mcp package (pip install mcp)",
)

FAKE = "00000000-0000-0000-0000-000000000001"

PRELUDE = """
from hyperward import HyperWardError, create_vm, delete_vm, list_vms, power
def attempt(label, call):
    try:
        print(label, call())
    except HyperWardError as e:
        print(label, e.code.name)
"""

ALL = "read,operate,provision,destructive"


def case(body: str, **env: str) -> list[str]:
    return child(PRELUDE + textwrap.dedent(body), HYPERWARD_BACKEND="fake", **env)


def test_a_vm_is_deleted_only_with_its_exact_name() -> None:
    out = case(
        """
        vm = create_vm("scratch")
        attempt("wrong", lambda: delete_vm(vm.id, confirm_name="Scratch"))
        attempt("empty", lambda: delete_vm(vm.id, confirm_name=""))
        print(len(list_vms()))
        delete_vm("scratch", confirm_name="scratch")
        print(len(list_vms()))
        attempt("gone", lambda: delete_vm(vm.id, confirm_name="scratch"))
        """,
        HYPERWARD_POLICY=ALL,
    )
    assert out == [
        "wrong INVALID_ARGUMENT",
        "empty INVALID_ARGUMENT",
        "2",
        "1",
        "gone NOT_FOUND",
    ]


def test_a_running_vm_must_be_turned_off_first() -> None:
    out = case(
        """
        power("fake-vm", "start")
        attempt("running", lambda: delete_vm("fake-vm", confirm_name="fake-vm"))
        power("fake-vm", "turn_off")
        delete_vm("fake-vm", confirm_name="fake-vm")
        print(len(list_vms()))
        """,
        HYPERWARD_POLICY=ALL,
    )
    assert out == ["running INVALID_STATE", "0"]


def test_the_destructive_tier_and_the_vm_scope_decide() -> None:
    out = case(
        """
        attempt("no tier", lambda: delete_vm("fake-vm", confirm_name="fake-vm"))
        """,
        HYPERWARD_POLICY="read,operate,provision",
    )
    assert out == ["no tier POLICY_DENIED"]

    scoped = case(
        f"""
        attempt("out of scope", lambda: delete_vm("11111111-1111-1111-1111-111111111111", confirm_name="other"))
        attempt("in scope", lambda: delete_vm("{FAKE}", confirm_name="fake-vm"))
        """,
        HYPERWARD_POLICY="read,provision,destructive",
        HYPERWARD_POLICY_VMS=FAKE,
    )
    assert scoped == ["out of scope POLICY_DENIED", "in scope None"]


@needs_mcp
def test_the_mcp_tool_needs_the_destructive_tier_and_reports_refusals() -> None:
    def names(policy: str) -> str:
        return run_server_case(
            "print('delete_vm' in {t.name for t in (await c.list_tools()).tools})",
            HYPERWARD_BACKEND="fake",
            HYPERWARD_POLICY=policy,
        )[0]

    assert names("read,operate,provision") == "False"
    assert names(ALL) == "True"

    out = run_server_case(
        """
        print(await call(c, "delete_vm", {"vm": "fake-vm", "confirm_name": "nope"}))
        print(await call(c, "delete_vm", {"vm": "fake-vm", "confirm_name": "fake-vm"}))
        print(len(await call(c, "list_vms")))
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY=ALL,
    )
    assert out[0].startswith("ERROR INVALID_ARGUMENT")
    assert (
        out[1]
        == "{'vm': 'fake-vm', 'vm_id': '00000000-0000-0000-0000-000000000001', 'deleted': True}"
    )
    assert out[2] == "0"


def test_a_confirmation_with_an_embedded_nul_is_refused_not_truncated() -> None:
    out = case(
        """
        attempt("nul", lambda: delete_vm("fake-vm", confirm_name="fake-vm\\x00tail"))
        print(len(list_vms()))
        """,
        HYPERWARD_POLICY=ALL,
    )
    assert out == ["nul INVALID_ARGUMENT", "1"]
