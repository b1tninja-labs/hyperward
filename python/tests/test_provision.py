"""Creating VMs and reading their settings through the real NativeAOT DLL.

The fake-backend cases run a child process (policy is read from the environment when the DLL is
first used). Nothing here talks to Hyper-V: the WMI sequence is still to be checked on a host
whose account is in Hyper-V Administrators (see docs/provision-design.md).
"""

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

ATTEMPT = """
from hyperward import HyperWardError, create_vm, get_vm_settings
def attempt(label, call):
    try:
        print(label, call())
    except HyperWardError as e:
        print(label, e.code.name)
"""


def case(body: str, **env: str) -> list[str]:
    """Runs the body in a child process after the attempt() helper, dedenting it first."""
    return child(ATTEMPT + textwrap.dedent(body), **env)


def test_creating_needs_the_provision_tier_but_reading_settings_needs_only_read() -> (
    None
):
    out = case(
        f"""
        attempt("create", lambda: create_vm("x").name)
        s = get_vm_settings("{FAKE}")
        print(s.generation, s.state.value)
        """,
        HYPERWARD_BACKEND="fake",
    )
    assert out == ["create POLICY_DENIED", "2 Off"]


def test_a_created_vm_reads_back_what_was_asked_for() -> None:
    out = case(
        """
        vm = create_vm("scratch", generation=2, memory_mb=4096, processors=4, secure_boot=False)
        s = get_vm_settings(vm.id)
        print(vm.name, s.memory_mb, s.processor_count, s.secure_boot, s.generation)
        print(get_vm_settings("scratch").id == vm.id)
        gen1 = get_vm_settings(create_vm("legacy", generation=1).id)
        print(gen1.generation, gen1.secure_boot)
        attempt("twin", lambda: create_vm("scratch").name)
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
    )
    assert out == [
        "scratch 4096 4 False 2",
        "True",
        "1 None",
        "twin ALREADY_EXISTS",
    ]


def test_bad_requests_are_invalid_arguments_and_limits_are_policy_denials() -> None:
    out = case(
        """
        attempt("gen3", lambda: create_vm("a", generation=3).name)
        attempt("gen1-secure", lambda: create_vm("b", generation=1, secure_boot=True).name)
        attempt("empty", lambda: create_vm("").name)
        attempt("long", lambda: create_vm("n" * 101).name)
        attempt("control", lambda: create_vm("tab\there").name)
        attempt("memory", lambda: create_vm("c", memory_mb=999999).name)
        attempt("cpus", lambda: create_vm("d", processors=64).name)
        attempt("fits", lambda: create_vm("e", memory_mb=8192, processors=4).name)
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
    )
    assert out == [
        "gen3 INVALID_ARGUMENT",
        "gen1-secure INVALID_ARGUMENT",
        "empty INVALID_ARGUMENT",
        "long INVALID_ARGUMENT",
        "control INVALID_ARGUMENT",
        "memory POLICY_DENIED",
        "cpus POLICY_DENIED",
        "fits e",
    ]


def test_the_limits_variable_raises_the_caps_and_a_bad_value_fails_closed() -> None:
    out = case(
        """
        attempt("big", lambda: create_vm("big", memory_mb=32768, processors=16).name)
        attempt("third", lambda: create_vm("third").name)
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_LIMITS="memory_mb=65536,processors=32,vms=2",
    )
    # The fake host starts with one VM, so the cap of two allows exactly one more.
    assert out == ["big big", "third POLICY_DENIED"]

    out = case(
        'attempt("create", lambda: create_vm("x").name)',
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_LIMITS="memory_mb=lots",
    )
    assert out == ["create INVALID_ARGUMENT"]


def test_a_vm_scope_refuses_creating() -> None:
    out = case(
        """
        attempt("create", lambda: create_vm("x").name)
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_VMS=FAKE,
    )
    assert out == ["create POLICY_DENIED"]


def test_the_native_layer_refuses_unknown_fields_and_a_tpm_without_the_policy_flag() -> (
    None
):
    out = case(
        """
        from hyperward import load
        lib = load()
        attempt("unknown", lambda: lib.vm_create({"name": "x", "secureboot": True}))
        attempt("nameless", lambda: lib.vm_create({"memory_mb": 512}))
        attempt("tpm", lambda: lib.vm_create({"name": "x", "tpm": True}))
        attempt("template", lambda: lib.vm_create({"name": "x", "secure_boot_template": "bogus"}))
        print(len(lib.list_vms()))
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
    )
    assert out == [
        "unknown INVALID_ARGUMENT",
        "nameless INVALID_ARGUMENT",
        "tpm POLICY_DENIED",
        "template INVALID_ARGUMENT",
        "1",
    ]


@needs_mcp
def test_the_mcp_server_offers_create_vm_only_to_an_unscoped_provision_policy() -> None:
    def tools(**env: str) -> str:
        return run_server_case(
            "print(sorted(t.name for t in (await c.list_tools()).tools if t.name in "
            "('create_vm', 'get_vm_settings')))",
            HYPERWARD_BACKEND="fake",
            **env,
        )[0]

    assert tools() == "['get_vm_settings']"
    assert tools(HYPERWARD_POLICY="read,operate") == "['get_vm_settings']"
    assert (
        tools(HYPERWARD_POLICY="read,provision") == "['create_vm', 'get_vm_settings']"
    )
    assert (
        tools(HYPERWARD_POLICY="read,provision", HYPERWARD_POLICY_VMS=FAKE)
        == "['get_vm_settings']"
    )


@needs_mcp
def test_the_mcp_tools_create_and_report_errors_readably() -> None:
    out = run_server_case(
        """
        made = await call(c, "create_vm", {"name": "from-agent", "memory_mb": 1024, "processors": 1})
        print(made["name"], made["state"])
        s = await call(c, "get_vm_settings", {"vm": "from-agent"})
        print(s["memory_mb"], s["processor_count"], s["secure_boot"])
        print(await call(c, "create_vm", {"name": "from-agent"}))
        print(await call(c, "create_vm", {"name": "huge", "memory_mb": 999999}))
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
    )
    assert out[0] == "from-agent Off"
    assert out[1] == "1024 1 True"
    assert out[2].startswith("ERROR ALREADY_EXISTS")
    assert out[3].startswith("ERROR POLICY_DENIED")
