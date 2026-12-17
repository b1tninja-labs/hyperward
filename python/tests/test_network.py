"""Virtual switches and adapters through the real NativeAOT DLL, on the fake backend.

The WMI side of adapters is not implemented yet (see docs/provision-design.md); the fake backend records
what it was asked to do, so these tests cover the policy, the ABI shape and the MCP tools.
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

PRELUDE = """
from hyperward import (
    HyperWardError, add_nic, connect_nic, create_switch, create_vm, delete_switch,
    disconnect_nic, list_nics, list_switches, remove_nic,
)
def attempt(label, call):
    try:
        print(label, call())
    except HyperWardError as e:
        print(label, e.code.name)
"""


def case(body: str, **env: str) -> list[str]:
    return child(PRELUDE + textwrap.dedent(body), HYPERWARD_BACKEND="fake", **env)


def test_a_switch_is_made_listed_and_deleted() -> None:
    out = case(
        """
        sw = create_switch("lab")
        print(sw.type, [s.name for s in list_switches()])
        attempt("twice", lambda: create_switch("LAB").name)
        attempt("type", lambda: create_switch("x", type="wifi").name)
        attempt("internal", lambda: create_switch("x", type="internal").name)
        delete_switch(sw)
        print(list_switches())
        attempt("gone", lambda: delete_switch(sw))
        """,
        HYPERWARD_POLICY="read,provision,destructive",
    )
    assert out == [
        "private ['lab']",
        "twice ALREADY_EXISTS",
        "type INVALID_ARGUMENT",
        "internal POLICY_DENIED",
        "[]",
        "gone NOT_FOUND",
    ]


def test_deleting_a_switch_needs_the_destructive_tier() -> None:
    out = case(
        """
        sw = create_switch("lab")
        attempt("delete", lambda: delete_switch(sw))
        """,
        HYPERWARD_POLICY="read,provision",
    )
    assert out == ["delete POLICY_DENIED"]


def test_an_adapter_is_added_connected_disconnected_and_removed() -> None:
    out = case(
        """
        vm = create_vm("nicky")
        sw = create_switch("lab")
        n = add_nic(vm.id, name="net0")
        print(n.name, n.switch_id)
        connect_nic("nicky", n, "lab")
        print(list_nics(vm.id)[0].switch_id == sw.id)
        attempt("delete", lambda: delete_switch("lab"))
        disconnect_nic(vm.id, n.id)
        print(list_nics(vm.id)[0].switch_id)
        remove_nic(vm.id, n)
        print(list_nics(vm.id))
        attempt("gone", lambda: remove_nic(vm.id, n))
        """,
        HYPERWARD_POLICY="read,provision,destructive",
    )
    assert out == [
        "net0 None",
        "True",
        "delete INVALID_STATE",
        "None",
        "[]",
        "gone NOT_FOUND",
    ]


def test_an_adapter_connects_only_to_switches_the_policy_allows() -> None:
    out = case(
        """
        vm = create_vm("nicky")
        n = add_nic(vm.id)
        attempt("default", lambda: connect_nic(vm.id, n, "00000000-0000-0000-0000-0000000000ff"))
        attempt("add", lambda: add_nic(vm.id, switch="00000000-0000-0000-0000-0000000000ff").name)
        """,
        HYPERWARD_POLICY="read,provision",
    )
    assert out == ["default NOT_FOUND", "add NOT_FOUND"]


def test_the_switch_list_is_parsed_and_malformed_values_fail_closed() -> None:
    out = case(
        """
        attempt("list", lambda: len(list_switches()))
        """,
        HYPERWARD_POLICY="read",
        HYPERWARD_POLICY_SWITCHES="lan",
    )
    assert out == ["list INVALID_ARGUMENT"]


def test_internal_switches_can_be_allowed_by_policy() -> None:
    out = case(
        """
        attempt("internal", lambda: create_switch("x", type="internal").name)
        """,
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_SWITCHES="private,internal",
    )
    assert out == ["internal x"]


def test_an_external_switch_needs_the_type_and_a_listed_adapter() -> None:
    out = case(
        """
        attempt("no adapter", lambda: create_switch("x", type="external").name)
        attempt("unlisted", lambda: create_switch("x", type="external", adapter="Ethernet").name)
        attempt("adapter on private", lambda: create_switch("x", adapter="Ethernet").name)
        """,
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_SWITCHES="private,external,adapter:Ethernet%202",
    )
    assert out == [
        "no adapter INVALID_ARGUMENT",
        "unlisted POLICY_DENIED",
        "adapter on private INVALID_ARGUMENT",
    ]


def test_a_vm_scope_allows_adapters_on_a_scoped_vm_only() -> None:
    out = case(
        f"""
        attempt("switch", lambda: create_switch("lab").name)
        n = add_nic("{FAKE}")
        print(n.vm_id)
        print(len(list_nics("{FAKE}")))
        """,
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_VMS=FAKE,
    )
    assert out == ["switch POLICY_DENIED", FAKE, "1"]


@needs_mcp
def test_the_mcp_server_offers_network_tools_by_tier_and_scope() -> None:
    def tools(**env: str) -> str:
        return run_server_case(
            "print(sorted(t.name for t in (await c.list_tools()).tools if 'nic' in t.name or 'vswitch' in t.name))",
            HYPERWARD_BACKEND="fake",
            **env,
        )[0]

    assert tools() == "['list_vm_nics', 'list_vswitches']"
    assert tools(HYPERWARD_POLICY="read,provision") == (
        "['add_vm_nic', 'connect_vm_nic', 'create_vswitch', 'disconnect_vm_nic', "
        "'list_vm_nics', 'list_vswitches', 'remove_vm_nic']"
    )
    assert tools(
        HYPERWARD_POLICY="read,provision,destructive", HYPERWARD_POLICY_VMS=FAKE
    ) == (
        "['add_vm_nic', 'connect_vm_nic', 'disconnect_vm_nic', "
        "'list_vm_nics', 'list_vswitches', 'remove_vm_nic']"
    )
    assert "delete_vswitch" in tools(HYPERWARD_POLICY="read,destructive")


@needs_mcp
def test_the_mcp_tools_work_and_report_refusals_readably() -> None:
    out = run_server_case(
        """
        sw = await call(c, "create_vswitch", {"name": "lab"})
        nic = await call(c, "add_vm_nic", {"vm": "fake-vm", "name": "net0", "switch": sw["id"]})
        print(nic["switch_id"] == sw["id"])
        print((await call(c, "list_vm_nics", {"vm": "fake-vm"}))[0]["name"])
        print((await call(c, "disconnect_vm_nic", {"vm": "fake-vm", "nic": nic["id"]}))["connected"])
        print(await call(c, "create_vswitch", {"name": "lan", "type": "internal"}))
        print((await call(c, "remove_vm_nic", {"vm": "fake-vm", "nic": nic["id"]}))["removed"])
        nic2 = await call(c, "add_vm_nic", {"vm": "fake-vm", "name": "net1"})
        vm_id = (await call(c, "list_vms"))[0]["id"]
        for name, args in (
            ("connect_vm_nic", {"switch": sw["id"]}),
            ("disconnect_vm_nic", {}),
            ("remove_vm_nic", {}),
        ):
            r = await call(c, name, {"vm": "fake-vm", "nic": nic2["id"], **args})
            print(r["vm"], r["vm_id"] == vm_id)
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
    )
    assert out[0] == "True"
    assert out[1] == "net0"
    assert out[2] == "False"
    assert out[3].startswith("ERROR POLICY_DENIED")
    assert out[4] == "True"
    # The typed name is echoed as before, and the resolved id is added.
    assert out[5:] == ["fake-vm True"] * 3


def test_an_adapter_kind_goes_through_the_dll_and_the_listing_shows_it() -> None:
    # The fake host's one VM is generation 2, which has no legacy adapter; the default and "synthetic" are accepted.
    out = case(
        """
        print(add_nic("fake-vm").kind)
        print(add_nic("fake-vm", adapter_kind="synthetic").kind)
        attempt("legacy", lambda: add_nic("fake-vm", adapter_kind="legacy").kind)
        attempt("other", lambda: add_nic("fake-vm", adapter_kind="emulated").kind)
        print([n.kind for n in list_nics("fake-vm")])
        """,
        HYPERWARD_POLICY="read,provision",
    )
    assert out == [
        "synthetic",
        "synthetic",
        "legacy INVALID_ARGUMENT",
        "other INVALID_ARGUMENT",
        "['synthetic', 'synthetic']",
    ]


def test_a_running_vms_connected_adapter_lists_the_guest_reported_addresses() -> None:
    # The fake guest reports one documentation address on a connected adapter of a running VM.
    out = case(
        """
        from hyperward import PowerAction, power
        add_nic("fake-vm", switch=create_switch("lab"))
        print(list_nics("fake-vm")[0].ip_addresses)
        power("fake-vm", PowerAction.START)
        print(list_nics("fake-vm")[0].ip_addresses)
        """,
        HYPERWARD_POLICY="read,operate,provision",
    )
    assert out == ["()", "('192.0.2.10',)"]


@needs_mcp
def test_the_mcp_listing_has_the_guest_reported_addresses() -> None:
    out = run_server_case(
        """
        sw = await call(c, "create_vswitch", {"name": "lab"})
        await call(c, "add_vm_nic", {"vm": "fake-vm", "switch": sw["id"]})
        await call(c, "vm_power", {"vm": "fake-vm", "action": "start"})
        print((await call(c, "list_vm_nics", {"vm": "fake-vm"}))[0]["ip_addresses"])
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate,provision",
    )
    assert out == ["['192.0.2.10']"]


@needs_mcp
def test_the_mcp_tool_takes_an_adapter_kind_and_lists_it() -> None:
    out = run_server_case(
        """
        nic = await call(c, "add_vm_nic", {"vm": "fake-vm"})
        print(nic["kind"])
        print(await call(c, "add_vm_nic", {"vm": "fake-vm", "adapter_kind": "legacy"}))
        print(await call(c, "add_vm_nic", {"vm": "fake-vm", "adapter_kind": "emulated"}))
        print([n["kind"] for n in await call(c, "list_vm_nics", {"vm": "fake-vm"})])
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
    )
    assert out[0] == "synthetic"
    assert out[1].startswith("ERROR INVALID_ARGUMENT")
    assert out[2].startswith("ERROR")
    assert "adapter_kind" in "\n".join(out)
    assert out[-1] == "['synthetic']"


@needs_mcp
def test_the_mcp_listing_reports_default_port_features_for_each_of_two_adapters() -> (
    None
):
    out = run_server_case(
        """
        sw = await call(c, "create_vswitch", {"name": "lab"})
        await call(c, "add_vm_nic", {"vm": "fake-vm", "switch": sw["id"]})
        await call(c, "add_vm_nic", {"vm": "fake-vm", "switch": sw["id"]})
        nics = await call(c, "list_vm_nics", {"vm": "fake-vm"})
        print(len(nics))
        print(sorted(nics[0]["port_features"].items()))
        print(nics[0]["port_features"] == nics[1]["port_features"])
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate,provision",
    )
    assert out == [
        "2",
        "[('access_vlan_id', None), ('allow_mac_spoofing', False), ('enable_dhcp_guard', False),"
        " ('enable_router_guard', False), ('native_vlan_id', None), ('vlan_mode', 'untagged')]",
        "True",
    ]


@needs_mcp
def test_the_mcp_listing_reports_no_port_features_for_an_adapter_with_no_switch() -> (
    None
):
    out = run_server_case(
        """
        await call(c, "add_vm_nic", {"vm": "fake-vm"})
        print((await call(c, "list_vm_nics", {"vm": "fake-vm"}))[0]["port_features"])
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
    )
    assert out == ["None"]
