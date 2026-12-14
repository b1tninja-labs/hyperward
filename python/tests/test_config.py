"""Changing a VM's settings and the host's enhanced session mode through the real NativeAOT DLL, on the fake backend."""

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
from hyperward import (
    HyperWardError, create_vm, get_host_settings, get_vm_settings, modify_vm,
    set_enhanced_session_mode, power,
)
def attempt(label, call):
    try:
        print(label, call())
    except HyperWardError as e:
        print(label, e.code.name)
"""


def case(body: str, **env: str) -> list[str]:
    return child(PRELUDE + textwrap.dedent(body), HYPERWARD_BACKEND="fake", **env)


def test_a_vm_changes_only_the_named_settings_and_reads_them_back() -> None:
    out = case(
        """
        vm = create_vm("cfg")
        s = modify_vm(vm.id, memory_mb=4096, enhanced_session_transport="hvsocket")
        print(s.memory_mb, s.processor_count, s.enhanced_session_transport)
        s = modify_vm("cfg", processors=1, secure_boot=False)
        print(s.memory_mb, s.processor_count, s.secure_boot)
        print(get_vm_settings(vm.id) == s)
        """,
        HYPERWARD_POLICY="read,provision",
    )
    assert out == ["4096 2 hvsocket", "4096 1 False", "True"]


def test_bad_patches_and_limits_are_refused() -> None:
    out = case(
        """
        vm = create_vm("cfg")
        attempt("empty", lambda: modify_vm(vm.id))
        attempt("small", lambda: modify_vm(vm.id, memory_mb=8))
        attempt("big", lambda: modify_vm(vm.id, memory_mb=999999))
        attempt("cpus", lambda: modify_vm(vm.id, processors=64))
        attempt("transport", lambda: modify_vm(vm.id, enhanced_session_transport="rdp"))
        attempt("template", lambda: modify_vm(vm.id, secure_boot_template="nope"))
        attempt("gen1", lambda: modify_vm(create_vm("old", generation=1).id, secure_boot=True))
        """,
        HYPERWARD_POLICY="read,provision",
    )
    assert out == [
        "empty INVALID_ARGUMENT",
        "small INVALID_ARGUMENT",
        "big POLICY_DENIED",
        "cpus POLICY_DENIED",
        "transport INVALID_ARGUMENT",
        "template INVALID_ARGUMENT",
        "gen1 INVALID_ARGUMENT",
    ]


def test_generation_one_boot_order_and_generation_two_network_protocol() -> None:
    out = case(
        """
        g1 = create_vm("old", generation=1)
        g2 = create_vm("new")
        print(get_vm_settings(g1.id).boot_order, get_vm_settings(g1.id).network_boot_protocol)
        print(get_vm_settings(g2.id).boot_order, get_vm_settings(g2.id).network_boot_protocol)
        print(modify_vm(g1.id, boot_order=["network"]).boot_order)
        print(modify_vm(g1.id, boot_order=("ide", "pxe")).boot_order)
        print(modify_vm(g2.id, network_boot_protocol="ipv6").network_boot_protocol)
        attempt("g1-protocol", lambda: modify_vm(g1.id, network_boot_protocol="ipv6"))
        attempt("g2-order", lambda: modify_vm(g2.id, boot_order=["pxe"]))
        attempt("dup", lambda: modify_vm(g1.id, boot_order=["pxe", "network"]))
        attempt("unknown", lambda: modify_vm(g1.id, boot_order=["usb"]))
        attempt("empty", lambda: modify_vm(g1.id, boot_order=[]))
        attempt("five", lambda: modify_vm(g1.id, boot_order=["floppy", "cd", "ide", "pxe", "scsi"]))
        attempt("protocol", lambda: modify_vm(g2.id, network_boot_protocol="ipv5"))
        print(get_vm_settings(g1.id).boot_order)
        """,
        HYPERWARD_POLICY="read,provision",
    )
    assert out == [
        "('floppy', 'cd', 'ide', 'pxe') None",
        "None ipv4",
        "('pxe', 'floppy', 'cd', 'ide')",
        "('ide', 'pxe', 'floppy', 'cd')",
        "ipv6",
        "g1-protocol INVALID_ARGUMENT",
        "g2-order NOT_IMPLEMENTED",
        "dup INVALID_ARGUMENT",
        "unknown INVALID_ARGUMENT",
        "empty INVALID_ARGUMENT",
        "five INVALID_ARGUMENT",
        "protocol INVALID_ARGUMENT",
        "('ide', 'pxe', 'floppy', 'cd')",
    ]


def test_boot_settings_need_an_off_vm_and_the_provision_tier() -> None:
    out = case(
        """
        g1 = create_vm("old", generation=1)
        power(g1.id, "start")
        attempt("running", lambda: modify_vm(g1.id, boot_order=["pxe"]))
        """,
        HYPERWARD_POLICY="read,operate,provision",
    )
    assert out == ["running INVALID_STATE"]

    denied = case(
        """
        attempt("read-only", lambda: modify_vm("fake-vm", boot_order=["pxe"]))
        """,
        HYPERWARD_POLICY="read",
    )
    assert denied == ["read-only POLICY_DENIED"]


def test_memory_needs_an_off_vm_but_the_transport_does_not() -> None:
    out = case(
        """
        power("fake-vm", "start")
        attempt("memory", lambda: modify_vm("fake-vm", memory_mb=1024))
        print(modify_vm("fake-vm", enhanced_session_transport="vmbus").enhanced_session_transport)
        """,
        HYPERWARD_POLICY="read,operate,provision",
    )
    assert out == ["memory INVALID_STATE", "vmbus"]


def test_the_host_setting_is_read_flipped_and_needs_no_vm_scope() -> None:
    out = case(
        """
        print(get_host_settings().enhanced_session_mode)
        print(set_enhanced_session_mode(True).enhanced_session_mode)
        print(get_host_settings().enhanced_session_mode)
        """,
        HYPERWARD_POLICY="read,provision",
    )
    assert out == ["False", "True", "True"]

    scoped = case(
        f"""
        print(get_host_settings().enhanced_session_mode)
        attempt("set", lambda: set_enhanced_session_mode(True))
        print(modify_vm("{FAKE}", processors=1).processor_count)
        """,
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_VMS=FAKE,
    )
    assert scoped == ["False", "set POLICY_DENIED", "1"]


def test_tiers_are_needed() -> None:
    out = case(
        f"""
        print(get_host_settings().default_vhd_path is not None)
        attempt("set", lambda: set_enhanced_session_mode(True))
        attempt("modify", lambda: modify_vm("{FAKE}", processors=1))
        """,
    )
    assert out == ["True", "set POLICY_DENIED", "modify POLICY_DENIED"]


@needs_mcp
def test_the_mcp_server_offers_settings_tools_by_tier_and_scope() -> None:
    def tools(**env: str) -> str:
        return run_server_case(
            "print(sorted(t.name for t in (await c.list_tools()).tools if 'host' in t.name or t.name == 'modify_vm'))",
            HYPERWARD_BACKEND="fake",
            **env,
        )[0]

    assert tools() == "['get_host_settings']"
    assert tools(HYPERWARD_POLICY="read,provision") == (
        "['get_host_settings', 'modify_vm', 'set_host_enhanced_session_mode']"
    )
    assert tools(HYPERWARD_POLICY="read,provision", HYPERWARD_POLICY_VMS=FAKE) == (
        "['get_host_settings', 'modify_vm']"
    )


@needs_mcp
def test_the_mcp_tools_change_settings_and_report_refusals_readably() -> None:
    out = run_server_case(
        """
        s = await call(c, "modify_vm", {"vm": "fake-vm", "processors": 3, "enhanced_session_transport": "hvsocket"})
        print(s["processor_count"], s["enhanced_session_transport"])
        print((await call(c, "get_vm_settings", {"vm": "fake-vm"}))["processor_count"])
        print(await call(c, "modify_vm", {"vm": "fake-vm", "processors": 1000}))
        print((await call(c, "set_host_enhanced_session_mode", {"enabled": True}))["enhanced_session_mode"])
        print((await call(c, "get_host_settings"))["enhanced_session_mode"])
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
    )
    assert out[0] == "3 hvsocket"
    assert out[1] == "3"
    assert out[2].startswith("ERROR")
    assert out[3] == "True"
    assert out[4] == "True"


@needs_mcp
def test_the_mcp_tool_sets_boot_fields_and_refuses_the_rest_readably() -> None:
    out = run_server_case(
        """
        g1 = await call(c, "create_vm", {"name": "old", "generation": 1})
        g2 = await call(c, "create_vm", {"name": "new"})
        s = await call(c, "modify_vm", {"vm": g1["id"], "boot_order": ["network", "cd"]})
        print(s["boot_order"], s["network_boot_protocol"])
        s = await call(c, "modify_vm", {"vm": g2["id"], "network_boot_protocol": "ipv6"})
        print(s["network_boot_protocol"], s["boot_order"])
        print(str(await call(c, "modify_vm", {"vm": g2["id"], "boot_order": ["pxe"]})).startswith("ERROR"))
        print(str(await call(c, "modify_vm", {"vm": g1["id"], "boot_order": ["usb"]})).startswith("ERROR"))
        print(str(await call(c, "modify_vm", {"vm": g1["id"], "network_boot_protocol": "ipv6"})).startswith("ERROR"))
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
    )
    assert out == [
        "['pxe', 'cd', 'floppy', 'ide'] None",
        "ipv6 None",
        "True",
        "True",
        "True",
    ]
