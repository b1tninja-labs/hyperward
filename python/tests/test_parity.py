"""The Python surface against the C# sources: nothing the C ABI or the broker's operation table offers is missing here.

These read the C# files as text (they need no DLL), so a new `hw_*` export, a new row in `OpCatalog`, a new error code or a bumped
ABI version fails here until the binding, the broker client and the MCP server follow.
"""

from __future__ import annotations

import asyncio
import json
import pathlib
import re
from typing import Any

import pytest
import test_broker
from test_broker import make, ok

from hyperward import ErrorCode, HyperWardError
from hyperward import policy as policy_module
from hyperward._native import ABI_VERSION, NativeLibrary, _declare

ROOT = pathlib.Path(__file__).resolve().parents[2]
PYTHON = ROOT / "python" / "hyperward"
VM = test_broker.VM


def source(path: str) -> str:
    return (ROOT / path).read_text(encoding="utf-8")


def catalog_ops() -> list[str]:
    return re.findall(r'new\("([a-z_]+)",', source("src/HyperWard.Core/OpCatalog.cs"))


def c_abi_exports() -> set[str]:
    names: set[str] = set()
    for path in (ROOT / "src" / "HyperWard.Native").glob("*.cs"):
        names |= set(
            re.findall(
                r'EntryPoint = "(hw_[a-z_0-9]+)"', path.read_text(encoding="utf-8")
            )
        )
    return names


# ---- the table of operations ---------------------------------------------------------------------------


def test_the_catalog_was_parsed() -> None:
    ops = catalog_ops()
    assert len(ops) >= 36 and len(set(ops)) == len(ops)
    assert {"whoami", "capabilities", "audit_tail", "guest_resize", "import_vm"} <= set(
        ops
    )


def streaming_ops() -> set[str]:
    """The operations the catalog marks `Streams = true`: they answer once and keep pushing, so they are not request/reply."""
    return set(
        re.findall(
            r'new\("([a-z_]+)",[^\n]*Streams = true',
            source("src/HyperWard.Core/OpCatalog.cs"),
        )
    )


def expect_state_ops() -> set[str]:
    """The operations the catalog marks `ExpectState = true`: the ones that change one VM and take a state precondition."""
    return set(
        re.findall(
            r'new\("([a-z_]+)",[^\n]*ExpectState = true',
            source("src/HyperWard.Core/OpCatalog.cs"),
        )
    )


def test_the_streaming_and_expect_state_ops_were_parsed() -> None:
    assert streaming_ops() == {"subscribe"}
    assert (
        len(expect_state_ops()) >= 12
        and {"vm_power", "delete_vm", "connect_vm_nic"} <= expect_state_ops()
    )


def test_every_catalog_op_is_a_request_the_broker_client_sends() -> None:
    text = (PYTHON / "broker.py").read_text(encoding="utf-8")
    sent = set(re.findall(r'self\._request\(\s*"([a-z_]+)"', text))
    # A streaming operation is sent on a connection of its own, by Subscription's opener, not through _request.
    sent |= set(re.findall(r'\.send\(\{"op": "([a-z_]+)"\}\)', text))
    assert sorted(set(catalog_ops()) - sent) == []
    assert streaming_ops() <= sent - set(
        re.findall(r'self\._request\(\s*"([a-z_]+)"', text)
    )
    assert sorted(sent - set(catalog_ops())) == [], (
        "the client sends an operation the broker's table does not have"
    )


# The one operation with no MCP tool of its own: guest_open returns what guest_hello reports (agent name and guest OS).
NO_TOOL_OF_ITS_OWN = {"guest_hello": "guest_open"}


def test_every_catalog_op_has_an_mcp_tool_or_a_stated_reason() -> None:
    from test_gui_ops import TOOL_OPS

    reached = {op for ops in TOOL_OPS.values() for op in ops}
    assert sorted(set(catalog_ops()) - reached - set(NO_TOOL_OF_ITS_OWN)) == []
    for op, tool in NO_TOOL_OF_ITS_OWN.items():
        assert op not in reached and tool in TOOL_OPS


# ---- the C ABI -----------------------------------------------------------------------------------------


class Recorder:
    """Stands in for the DLL: records which exports _declare gives a signature."""

    def __init__(self) -> None:
        self.names: list[str] = []

    def __getattr__(self, name: str) -> Any:
        if name.startswith("hw_"):
            self.names.append(name)
            return type("Fn", (), {})()
        raise AttributeError(name)


def test_every_c_abi_export_has_a_declared_signature_and_a_method() -> None:
    recorder = Recorder()
    _declare(recorder)  # type: ignore[arg-type]
    declared = set(recorder.names)
    assert sorted(c_abi_exports() - declared) == []
    assert sorted(declared - c_abi_exports()) == [], (
        "a signature for an export the DLL does not have"
    )
    used = (PYTHON / "_native.py").read_text(encoding="utf-8")
    assert (
        sorted(
            n
            for n in c_abi_exports()
            if f"_lib.{n}" not in used and f"lib.{n}" not in used
        )
        == []
    )


def test_the_abi_version_matches_the_dll_source() -> None:
    assert (
        int(
            re.search(
                r"AbiVersion = (\d+);", source("src/HyperWard.Native/Exports.cs")
            ).group(1)
        )
        == ABI_VERSION
    )  # type: ignore[union-attr]


def test_the_error_codes_are_the_cores() -> None:
    body = re.search(
        r"public enum ErrorCode\s*\{(.*?)\n\}",
        source("src/HyperWard.Core/Models.cs"),
        re.S,
    ).group(1)  # type: ignore[union-attr]
    core = {
        m.group(1): int(m.group(2))
        for m in re.finditer(r"^\s*([A-Z]\w+) = (\d+),", body, re.M)
    }
    python = {
        "".join(w.capitalize() for w in e.name.split("_")): int(e) for e in ErrorCode
    }
    assert python == core
    assert ErrorCode.APPROVAL_REQUIRED == 11


# ---- the direct path refuses what the broker path refuses ----------------------------------------------


class Untouched:
    """Exports that fail the test if reached: a malformed argument must be refused before the DLL sees it."""

    def hw_abi_version(self) -> int:
        return ABI_VERSION

    def __getattr__(self, name: str) -> Any:
        def reached(*args: Any) -> Any:
            raise AssertionError(f"{name} was reached")

        return reached


CALLS = [
    lambda lib, bad: lib.checkpoint_list(bad),
    lambda lib, bad: lib.checkpoint_create(bad, None),
    lambda lib, bad: lib.checkpoint_apply(bad, "c"),
    lambda lib, bad: lib.checkpoint_apply(VM, bad),
    lambda lib, bad: lib.checkpoint_delete(VM, bad),
    lambda lib, bad: lib.vm_get(bad),
    lambda lib, bad: lib.vm_disks(bad),
    lambda lib, bad: lib.vm_nics(bad),
    lambda lib, bad: lib.vm_modify(bad, {}),
    lambda lib, bad: lib.vm_export(bad, {}),
    lambda lib, bad: lib.vm_delete(bad, "n"),
    lambda lib, bad: lib.vm_power(bad, "start"),
    lambda lib, bad: lib.vm_power(VM, bad),
    lambda lib, bad: lib.vswitch_delete(bad),
    lambda lib, bad: lib.vm_nic_connect(VM, "n", bad),
    lambda lib, bad: lib.guest_open(bad, 1000),
]


@pytest.mark.parametrize("bad", ["café", "a\x00b"])
@pytest.mark.parametrize("call", CALLS)
def test_a_malformed_id_is_invalid_argument_not_a_unicode_error_or_a_truncation(
    call: Any, bad: str
) -> None:
    lib = NativeLibrary(Untouched())  # type: ignore[arg-type]
    with pytest.raises(HyperWardError) as caught:
        call(lib, bad)
    assert caught.value.code is ErrorCode.INVALID_ARGUMENT


# ---- whoami's extensions, through both paths -----------------------------------------------------------

WHOAMI = {
    "caller": "HOST\\agent",
    "server": "NT SERVICE\\hyperward",
    "tiers": ["read"],
    "vms": None,
    "matched": 2,
    "limits": {
        "memory_mb": 1,
        "processors": 1,
        "vms": 1,
        "disk_gb": 1,
        "fixed_disks": False,
    },
    "paths": [],
    "export_paths": [],
    "approval_ops": ["vm_power"],
    "switches": {"types": ["private"], "ids": []},
    "trust_existing_disks": False,
    "vhd_inspector": True,
    "broker_version": "1.2.3",
    "protocol_version": 1,
}


def test_policy_get_through_the_broker_carries_the_whoami_extensions() -> None:
    lib, _ = make(lambda r: ok(WHOAMI))
    info = policy_module.get(lib=lib)
    assert (info.caller, info.server, info.matched) == (
        "HOST\\agent",
        "NT SERVICE\\hyperward",
        2,
    )
    assert (info.vhd_inspector, info.broker_version, info.protocol_version) == (
        True,
        "1.2.3",
        1,
    )
    assert info.approval_ops == ("vm_power",)


def test_policy_from_the_dll_has_no_extensions_and_the_dll_has_no_whoami() -> None:
    info = policy_module.PolicyInfo.from_json(
        json.dumps({"tiers": ["read"], "vms": None})
    )
    assert (
        info.caller,
        info.server,
        info.matched,
        info.vhd_inspector,
        info.broker_version,
        info.protocol_version,
    ) == (None,) * 6
    with pytest.raises(HyperWardError) as caught:
        NativeLibrary.whoami(object.__new__(NativeLibrary))
    assert caught.value.code is ErrorCode.NOT_IMPLEMENTED


mcp = pytest.importorskip("mcp")

from hyperward.mcp_server import UNTRUSTED_TEXT, build_server  # noqa: E402

RLO = "‮"


def call_tool(lib: Any, tool: str, args: dict[str, Any] | None = None) -> Any:
    from mcp.client import Client

    async def go() -> Any:
        async with Client(build_server(lib)) as c:
            return await c.call_tool(tool, args or {})

    return asyncio.run(go())


def test_the_policy_tool_reports_the_extensions_cleaned_and_only_behind_a_broker() -> (
    None
):
    hostile = dict(WHOAMI, caller=f"evil{RLO}\nname", server="x" * 3000)
    lib, _ = make(lambda r: ok(hostile))
    data = call_tool(lib, "hyperward_policy").structured_content
    assert (
        RLO not in data["caller"]
        and "\n" not in data["caller"]
        and "\\u202e" in data["caller"]
    )
    assert "truncated" in data["server"]
    assert (
        data["matched_entries"],
        data["vhd_inspector"],
        data["broker_version"],
        data["protocol_version"],
    ) == (2, True, "1.2.3", 1)
    assert data["untrusted_text"] == UNTRUSTED_TEXT

    class DllLike:
        def policy_get(self) -> str:
            return json.dumps(
                dict(WHOAMI)
            )  # even if a DLL sent them, only a broker's answer is reported

    plain = call_tool(DllLike(), "hyperward_policy").structured_content
    assert not {
        "caller",
        "server",
        "matched_entries",
        "vhd_inspector",
        "broker_version",
        "protocol_version",
    } & set(plain)


# ---- the approval-required code, through the broker client and the MCP server --------------------------


def test_a_held_request_is_approval_required_with_its_id_through_the_client() -> None:
    lib, _ = make(
        lambda r: {"ok": False, "code": 11, "error": "held", "approval_id": "ABCD-2345"}
    )
    with pytest.raises(HyperWardError) as caught:
        lib.vm_power(VM, "start")
    assert (
        caught.value.code is ErrorCode.APPROVAL_REQUIRED
        and caught.value.approval_id == "ABCD-2345"
    )
    # an id on any other code is not carried
    lib, _ = make(
        lambda r: {"ok": False, "code": 3, "error": "no", "approval_id": "ABCD-2345"}
    )
    with pytest.raises(HyperWardError) as other:
        lib.vm_power(VM, "start")
    assert other.value.approval_id is None


def test_the_mcp_server_tells_the_agent_to_wait_for_an_operator_and_never_echoes_a_bad_id() -> (
    None
):
    def broker(approval_id: Any) -> Any:
        def handler(request: dict[str, Any]) -> dict[str, Any]:
            if request["op"] == "whoami":
                return ok(dict(WHOAMI, tiers=["read", "operate"]))
            if request["op"] == "list_vms":
                return ok(
                    [
                        {
                            "id": VM,
                            "name": "a",
                            "state": "Off",
                            "generation": 2,
                            "memory_assigned_mb": 0,
                            "uptime_seconds": 0,
                        }
                    ]
                )
            return {
                "ok": False,
                "code": 11,
                "error": "held",
                "approval_id": approval_id,
            }

        lib, _ = make(handler)
        return call_tool(lib, "vm_power", {"vm": VM, "action": "start"})

    good = broker("ABCD-2345")
    assert (
        good.is_error
        and "APPROVAL_REQUIRED" in good.content[0].text
        and "--approve ABCD-2345" in good.content[0].text
    )
    bad = broker(f"x{RLO}; rm -rf")
    assert (
        bad.is_error
        and "--approve" not in bad.content[0].text
        and RLO not in bad.content[0].text
    )


# ---- guest_resize --------------------------------------------------------------------------------------


class GuestStub:
    def __init__(self) -> None:
        self.resized: list[tuple[int, int, int, int]] = []

    def policy_get(self) -> str:
        return json.dumps({"tiers": ["guest-exec"], "vms": None})

    def guest_open(self, vm_id: str, timeout_ms: int) -> int:
        return 7

    def guest_hello(self, session: int) -> dict[str, Any]:
        return {"agent": "hyperward-agent", "version": 1, "os": "Windows"}

    def guest_start(self, session: int, request: dict[str, Any]) -> int:
        return 3

    def guest_resize(self, session: int, channel: int, cols: int, rows: int) -> None:
        self.resized.append((session, channel, cols, rows))

    def guest_close(self, session: int) -> None:
        pass


def test_guest_resize_reaches_the_library_and_rejects_sizes_before_it() -> None:
    from mcp.client import Client

    lib = GuestStub()

    async def go() -> list[Any]:
        async with Client(build_server(lib)) as c:  # type: ignore[arg-type]
            session = (await c.call_tool("guest_open", {"vm": VM})).structured_content[
                "session"
            ]
            process = (
                await c.call_tool(
                    "guest_start",
                    {"session": session, "argv": ["cmd"], "terminal": True},
                )
            ).structured_content["process"]
            return [
                await c.call_tool(
                    "guest_resize", {"process": process, "cols": 90, "rows": 40}
                ),
                await c.call_tool(
                    "guest_resize", {"process": process, "cols": 5, "rows": 40}
                ),
                await c.call_tool("guest_resize", {"process": "nope"}),
            ]

    good, too_small, unknown = asyncio.run(go())
    assert not good.is_error and good.structured_content["cols"] == 90
    assert lib.resized == [(7, 3, 90, 40)]
    assert too_small.is_error and unknown.is_error


# ---- expect_state: every operation the catalog marks, through the Python functions, the broker client and the MCP tools ---------------

CP = "00000000-0000-0000-0000-0000000000c1"
SW = "00000000-0000-0000-0000-0000000000d1"


def expect_state_calls() -> dict[str, Any]:
    """One call of the public Python function per catalog operation that takes expect_state. Keys must equal the catalog's set."""
    import hyperward as hw

    def call(fn: Any, *args: Any, **kwargs: Any) -> Any:
        return lambda lib, word: fn(*args, expect_state=word, lib=lib, **kwargs)

    return {
        "vm_power": call(hw.power, VM, "turn_off"),
        "create_checkpoint": call(hw.create_checkpoint, VM, "n"),
        "apply_checkpoint": call(hw.apply_checkpoint, VM, CP),
        "delete_checkpoint": call(hw.delete_checkpoint, VM, CP),
        "modify_vm": call(hw.modify_vm, VM, memory_mb=64),
        "export_vm": call(hw.export_vm, VM, "C:\\exports\\a"),
        "delete_vm": call(hw.delete_vm, VM, confirm_name="n"),
        "attach_vm_disk": call(hw.attach_disk, VM, "C:\\d\\a.vhdx"),
        "detach_vm_disk": call(hw.detach_disk, VM, "disk-1"),
        "add_vm_dvd_drive": call(hw.add_dvd_drive, VM),
        "insert_vm_dvd": call(hw.insert_dvd, VM, "drive-1", "C:\\d\\a.iso"),
        "eject_vm_dvd": call(hw.eject_dvd, VM, "drive-1"),
        "remove_vm_dvd_drive": call(hw.remove_dvd_drive, VM, "drive-1"),
        "add_vm_nic": call(hw.add_nic, VM),
        "connect_vm_nic": call(hw.connect_nic, VM, "nic-1", SW),
        "remove_vm_nic": call(hw.remove_nic, VM, "nic-1"),
    }


def test_the_python_functions_cover_exactly_the_ops_the_catalog_marks_expect_state() -> (
    None
):
    assert set(expect_state_calls()) == expect_state_ops()


def _sent_by(op: str, word: Any) -> list[dict[str, Any]]:
    lib, log = make(lambda r: ok({}))
    try:
        expect_state_calls()[op](lib, word)
    except Exception:  # noqa: BLE001 - the canned reply is not every operation's result shape; the request is what is checked
        pass
    return [r for r in log if r["op"] == op]


@pytest.mark.parametrize("op", sorted(expect_state_ops()))
def test_each_marked_op_sends_expect_state_through_its_python_function(op: str) -> None:
    sent = _sent_by(op, "Running")
    assert len(sent) == 1 and sent[0]["expect_state"] == "Running"
    # and the field is left out entirely when it is not asked for
    unguarded = _sent_by(op, None)
    assert len(unguarded) == 1 and "expect_state" not in unguarded[0]


def test_disconnect_nic_sends_expect_state_on_the_connect_op_with_a_null_switch() -> (
    None
):
    import hyperward as hw

    lib, log = make(lambda r: ok(None))
    hw.disconnect_nic(VM, "nic-1", expect_state="Off", lib=lib)
    assert log == [
        {
            "op": "connect_vm_nic",
            "vm": VM,
            "nic": "nic-1",
            "switch": None,
            "expect_state": "Off",
        }
    ]


@pytest.mark.parametrize(
    "bad", ["running", "RUNNING", "Unknown", "", "Off ", 3, ["Off"]]
)
@pytest.mark.parametrize("op", sorted(expect_state_ops()))
def test_a_bad_expect_state_is_refused_before_anything_is_sent(
    op: str, bad: Any
) -> None:
    lib, log = make(lambda r: ok({}))
    with pytest.raises(HyperWardError) as caught:
        expect_state_calls()[op](lib, bad)
    assert (
        caught.value.code is ErrorCode.INVALID_ARGUMENT
        and "Running, Off, Saved, Paused, Transitioning" in str(caught.value)
    )
    assert log == []


def test_a_vmstate_member_is_the_same_word_but_unknown_is_not() -> None:
    from hyperward import VmState, power

    lib, log = make(lambda r: ok(None))
    power(VM, "start", expect_state=VmState.OFF, lib=lib)
    assert log[-1]["expect_state"] == "Off"
    with pytest.raises(HyperWardError):
        power(VM, "start", expect_state=VmState.UNKNOWN, lib=lib)


@pytest.mark.parametrize("op", sorted(expect_state_ops()))
def test_the_direct_dll_path_refuses_expect_state_before_calling_the_dll(
    op: str,
) -> None:
    lib = NativeLibrary(Untouched())  # type: ignore[arg-type]
    with pytest.raises(HyperWardError) as caught:
        expect_state_calls()[op](lib, "Running")
    assert caught.value.code is ErrorCode.NOT_IMPLEMENTED
    assert "expect_state" in str(caught.value) and "HYPERWARD_BROKER_PIPE" in str(
        caught.value
    )


def test_the_broker_client_sends_expect_state_for_the_marked_ops_and_for_no_other() -> (
    None
):
    text = (PYTHON / "broker.py").read_text(encoding="utf-8")
    calls = {
        m.group(1): m.group(0)
        for m in re.finditer(
            r'self\._request\(\s*"([a-z_]+)".*?(?=\n    def |\Z)', text, re.DOTALL
        )
    }
    assert calls
    for op, call in calls.items():
        assert ("expect_state=expect_state" in call) == (op in expect_state_ops()), op


def mcp_tool_schemas() -> dict[str, dict[str, Any]]:
    from mcp.client import Client
    from test_gui_ops import StubLibrary

    async def go() -> dict[str, dict[str, Any]]:
        async with Client(
            build_server(
                StubLibrary(
                    ["read", "operate", "provision", "destructive", "guest-exec"]
                )
            )
        ) as c:  # type: ignore[arg-type]
            return {t.name: t.input_schema for t in (await c.list_tools()).tools}

    return asyncio.run(go())


def test_every_mcp_tool_over_a_marked_op_offers_expect_state_and_no_other_does() -> (
    None
):
    from test_gui_ops import TOOL_OPS

    schemas = mcp_tool_schemas()
    for tool, ops in TOOL_OPS.items():
        marked = bool(set(ops) & expect_state_ops())
        has = "expect_state" in schemas[tool]["properties"]
        assert has == marked, (
            f"{tool}: expect_state offered={has}, catalog marks its op={marked}"
        )
        if has:
            assert "expect_state" not in schemas[tool].get("required", [])
            assert "Running" in json.dumps(schemas[tool]["properties"]["expect_state"])


def test_the_wait_tool_is_built_on_the_streaming_op_and_has_a_hard_cap() -> None:
    from hyperward.mcp_server import MAX_WAIT_SECONDS

    props = mcp_tool_schemas()["wait_for_vm_state"]["properties"]
    assert (
        props["timeout_seconds"]["maximum"] == MAX_WAIT_SECONDS
        and MAX_WAIT_SECONDS <= 60
    )
    assert set(props) == {"vm", "state", "timeout_seconds"}
