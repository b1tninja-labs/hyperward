"""The MCP server, driven by an in-memory MCP client through the real NativeAOT DLL.

Policy is read from the environment when the DLL is first used, so each case runs a child process.
The guest cases use hyperward-agent on loopback TCP (see conftest.py), so no VM is needed.
"""

from __future__ import annotations

import importlib.util
import json
import os

import pytest
from test_power import child

pytestmark = [
    pytest.mark.skipif(
        not os.environ.get("HYPERWARD_NATIVE_DLL"),
        reason="set HYPERWARD_NATIVE_DLL to the built DLL",
    ),
    pytest.mark.skipif(
        importlib.util.find_spec("mcp") is None,
        reason="needs the mcp package (pip install mcp)",
    ),
]

FAKE = "00000000-0000-0000-0000-000000000001"

# Every case runs this prelude, then its own body inside `async def main(c)`.
PRELUDE = """
import asyncio, json
from mcp.client import Client
from hyperward.mcp_server import build_server

async def call(c, name, args=None):
    r = await c.call_tool(name, args or {})
    if r.is_error:
        return "ERROR " + r.content[0].text.split(": ", 1)[-1]
    return r.structured_content.get("result", r.structured_content)

async def run(body):
    async with Client(build_server()) as c:
        await body(c)
"""


def run_server_case(body: str, **env: str) -> list[str]:
    indented = "\n".join("    " + line for line in body.strip("\n").splitlines())
    return child(
        PRELUDE + "\nasync def body(c):\n" + indented + "\n\nasyncio.run(run(body))\n",
        **env,
    )


def test_read_only_policy_offers_only_read_tools() -> None:
    out = run_server_case(
        """
        tools = sorted(t.name for t in (await c.list_tools()).tools)
        print(tools)
        print([v["name"] for v in await call(c, "list_vms")])
        print(await call(c, "hyperward_policy"))
        """,
        HYPERWARD_BACKEND="fake",
    )
    assert out == [
        "['get_guest_info', 'get_host_settings', 'get_screen_size', 'get_thumbnail', 'get_vm_settings', 'hyperward_audit_tail', 'hyperward_capabilities', 'hyperward_policy', 'list_vm_checkpoints', 'list_vm_disks', 'list_vm_dvd_drives', 'list_vm_nics', 'list_vms', 'list_vswitches', 'wait_for_vm_state']",
        "['fake-vm']",
        out[2],
    ]
    # Beyond tiers and vms the policy also reports what the caller may do (limits, roots, switches).
    assert out[2].startswith("{'tiers': ['read'], 'vms': None, 'limits': {")


def test_each_tier_unlocks_only_its_tools() -> None:
    out = run_server_case(
        """
        print(sorted(t.name for t in (await c.list_tools()).tools))
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate",
    )
    assert json.loads(out[0].replace("'", '"')) == [
        "apply_vm_checkpoint",
        "create_vm_checkpoint",
        "get_guest_info",
        "get_host_settings",
        "get_screen_size",
        "get_thumbnail",
        "get_vm_settings",
        "hyperward_audit_tail",
        "hyperward_capabilities",
        "hyperward_policy",
        "list_vm_checkpoints",
        "list_vm_disks",
        "list_vm_dvd_drives",
        "list_vm_nics",
        "list_vms",
        "list_vswitches",
        "vm_power",
        "wait_for_vm_state",
    ]


def test_power_and_checkpoints_through_tools_and_errors_are_readable() -> None:
    out = run_server_case(
        f"""
        print(await call(c, "vm_power", {{"vm": "fake-vm", "action": "start"}}))
        print((await call(c, "list_vms"))[0]["state"])
        print(await call(c, "vm_power", {{"vm": "fake-vm", "action": "start"}}))
        cp = await call(c, "create_vm_checkpoint", {{"vm": "{FAKE}", "name": "before"}})
        print(cp["name"], cp["parent_id"])
        await call(c, "vm_power", {{"vm": "fake-vm", "action": "turn_off"}})
        await call(c, "apply_vm_checkpoint", {{"vm": "fake-vm", "checkpoint": cp["id"]}})
        print((await call(c, "list_vms"))[0]["state"])
        print(await call(c, "apply_vm_checkpoint", {{"vm": "fake-vm", "checkpoint": "{FAKE}"}}))
        vm_id = (await call(c, "list_vms"))[0]["id"]
        r = await call(c, "apply_vm_checkpoint", {{"vm": "fake-vm", "checkpoint": cp["id"]}})
        print(r["vm"], r["vm_id"] == vm_id, r["applied"])
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate",
    )
    assert out[0].startswith("{'vm': 'fake-vm', 'action': 'start'")
    assert out[1] == "Running"
    assert out[2].startswith(
        "ERROR INVALID_STATE: Cannot start a VM that is Running. ("
    )
    assert "untrusted data" in out[2]
    assert out[3] == "before None"
    assert out[4] == "Running"
    assert out[5].startswith("ERROR NOT_FOUND")
    assert out[6] == "fake-vm True True"


def test_delete_needs_the_destructive_tier() -> None:
    out = run_server_case(
        f"""
        names = {{t.name for t in (await c.list_tools()).tools}}
        print("delete_vm_checkpoint" in names)
        cp = await call(c, "create_vm_checkpoint", {{"vm": "{FAKE}"}})
        await call(c, "delete_vm_checkpoint", {{"vm": "{FAKE}", "checkpoint": cp["id"]}})
        print(await call(c, "list_vm_checkpoints", {{"vm": "{FAKE}"}}))
        cp = await call(c, "create_vm_checkpoint", {{"vm": "fake-vm"}})
        r = await call(c, "delete_vm_checkpoint", {{"vm": "fake-vm", "checkpoint": cp["id"]}})
        print(r["vm"], r["vm_id"] == "{FAKE}", r["deleted"])
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate,destructive",
    )
    assert out == ["True", "[]", "fake-vm True True"]


def test_a_tier_dropped_after_startup_is_enforced_on_the_next_call() -> None:
    out = run_server_case(
        f"""
        from hyperward import policy
        print("vm_power" in {{t.name for t in (await c.list_tools()).tools}})
        policy.restrict(tiers=["read"])
        # The tool is still registered, but the policy is checked on every call.
        print(await call(c, "vm_power", {{"vm": "{FAKE}", "action": "start"}}))
        print((await call(c, "list_vms"))[0]["state"])
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate",
    )
    assert out[0] == "True"
    assert out[1].startswith("ERROR POLICY_DENIED")
    assert out[2] == "Off"


def test_vm_scope_is_enforced_through_the_tools() -> None:
    out = run_server_case(
        f"""
        print(await call(c, "vm_power", {{"vm": "{FAKE}", "action": "start"}}))
        print((await call(c, "list_vms"))[0]["state"])
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate",
        HYPERWARD_POLICY_VMS="00000000-0000-0000-0000-00000000000a",
    )
    assert out[0].startswith("ERROR POLICY_DENIED")
    assert out[1] == "Off"


def test_bad_arguments_are_rejected_before_any_native_call() -> None:
    out = run_server_case(
        f"""
        for args in ({{"vm": "{FAKE}", "action": "explode"}}, {{"vm": "", "action": "start"}}, {{"action": "start"}}):
            r = await c.call_tool("vm_power", args)
            print(r.is_error)
        print((await call(c, "list_vms"))[0]["state"])
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate",
    )
    assert out == ["True", "True", "True", "Off"]


# Guest tools, against the agent on loopback -------------------------------------------------------


def test_guest_run_returns_output_marked_untrusted(agent_port: str) -> None:
    out = run_server_case(
        f"""
        r = await call(c, "guest_run", {{"vm": "{FAKE}", "argv": ["cmd.exe", "/c", "echo out & echo err 1>&2 & exit /b 3"]}})
        print(r["stdout"].strip(), r["stderr"].strip(), r["exit_code"], "untrusted" in r["untrusted_output"])
        print(await call(c, "guest_run", {{"vm": "{FAKE}", "argv": [""]}}))
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,guest-exec",
        HYPERWARD_GUEST_LOOPBACK_TCP=agent_port,
    )
    assert out[0] == "out err 3 True"
    assert out[1].startswith("ERROR INVALID_ARGUMENT")


def test_persistent_process_and_terminal(agent_port: str) -> None:
    out = run_server_case(
        f"""
        s = (await call(c, "guest_open", {{"vm": "{FAKE}"}}))["session"]
        p = (await call(c, "guest_start", {{"session": s, "argv": ["cmd.exe", "/c", "echo hello & exit /b 5"]}}))["process"]
        r = await call(c, "guest_read", {{"process": p, "wait_seconds": 10}})
        for _ in range(20):
            if r["finished"]:
                break
            r = await call(c, "guest_read", {{"process": p, "wait_seconds": 5}})
        print(r["stdout"].strip(), r["exit_code"], r["finished"])

        # A terminal: choice.exe prompts, we answer, it exits with the choice number.
        q = (await call(c, "guest_start", {{"session": s, "argv": ["choice.exe", "/c", "yn", "/m", "go"], "terminal": True}}))["process"]
        seen = ""
        for _ in range(10):
            seen += (await call(c, "guest_read", {{"process": q, "wait_seconds": 5}}))["stdout"]
            if "[Y,N]?" in seen:
                break
        await call(c, "guest_write", {{"process": q, "text": "y"}})
        r = await call(c, "guest_read", {{"process": q, "wait_seconds": 10}})
        for _ in range(20):
            if r["finished"]:
                break
            r = await call(c, "guest_read", {{"process": q, "wait_seconds": 5}})
        print(r["exit_code"], r["finished"])

        # Closing the session ends what it started, and its processes are forgotten.
        long = (await call(c, "guest_start", {{"session": s, "argv": ["cmd.exe", "/c", "ping -n 60 127.0.0.1 >nul"]}}))["process"]
        print((await call(c, "guest_close", {{"session": s}}))["processes_ended"])
        print((await call(c, "guest_read", {{"process": long}})).split(" ")[0:2])
        print((await call(c, "guest_close", {{"session": s}})).split(": ")[0])
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,guest-exec",
        HYPERWARD_GUEST_LOOPBACK_TCP=agent_port,
    )
    assert out[0] == "hello 5 True"
    assert out[1] == "1 True"
    assert out[2] == "3"
    assert out[3] == "['ERROR', 'NOT_FOUND:']"
    assert out[4].startswith("ERROR NOT_FOUND")


def test_session_limit_and_kill(agent_port: str) -> None:
    out = run_server_case(
        f"""
        sessions = []
        for _ in range(4):
            sessions.append((await call(c, "guest_open", {{"vm": "{FAKE}"}}))["session"])
        print(await call(c, "guest_open", {{"vm": "{FAKE}"}}))
        p = (await call(c, "guest_start", {{"session": sessions[0], "argv": ["cmd.exe", "/c", "ping -n 60 127.0.0.1 >nul"]}}))["process"]
        await call(c, "guest_kill", {{"process": p}})
        r = await call(c, "guest_read", {{"process": p, "wait_seconds": 10}})
        for _ in range(10):
            if r["finished"]:
                break
            r = await call(c, "guest_read", {{"process": p, "wait_seconds": 5}})
        print(r["finished"], r["exit_code"] != 0)
        for s in sessions:
            await call(c, "guest_close", {{"session": s}})
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,guest-exec",
        HYPERWARD_GUEST_LOOPBACK_TCP=agent_port,
    )
    assert out[0].startswith("ERROR INVALID_ARGUMENT")
    assert out[1] == "True True"


def test_guest_tools_are_not_offered_without_the_tier() -> None:
    out = run_server_case(
        """
        names = {t.name for t in (await c.list_tools()).tools}
        print(any(n.startswith("guest_") for n in names))
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,operate",
    )
    assert out == ["False"]


def test_runs_as_a_stdio_server_the_way_a_client_starts_it() -> None:
    out = child(
        """
        import asyncio, os, sys
        from mcp.client import Client
        from mcp.client.stdio import StdioServerParameters

        params = StdioServerParameters(
            command=sys.executable,
            args=["-m", "hyperward.mcp_server"],
            env=dict(os.environ),
            cwd=os.getcwd(),
        )

        async def main():
            async with Client(params) as c:
                print(sorted(t.name for t in (await c.list_tools()).tools))
                r = await c.call_tool("list_vms", {})
                print(r.is_error, r.structured_content["result"][0]["name"])

        asyncio.run(main())
        print("clean exit")
        """,
        HYPERWARD_BACKEND="fake",
    )
    assert out == [
        "['get_guest_info', 'get_host_settings', 'get_screen_size', 'get_thumbnail', 'get_vm_settings', 'hyperward_audit_tail', 'hyperward_capabilities', 'hyperward_policy', 'list_vm_checkpoints', 'list_vm_disks', 'list_vm_dvd_drives', 'list_vm_nics', 'list_vms', 'list_vswitches', 'wait_for_vm_state']",
        "False fake-vm",
        "clean exit",
    ]


def test_guest_open_and_guest_read_results_carry_the_untrusted_note(
    agent_port: str,
) -> None:
    # R6: every tool that returns guest-controlled text flags it, not only guest_run.
    out = run_server_case(
        f"""
        o = await call(c, "guest_open", {{"vm": "{FAKE}"}})
        print("untrusted" in o["untrusted_output"])
        p = await call(c, "guest_start", {{"session": o["session"], "argv": ["cmd.exe", "/c", "echo hi"]}})
        r = await call(c, "guest_read", {{"process": p["process"], "wait_seconds": 5}})
        print("untrusted" in r["untrusted_output"])
        await call(c, "guest_close", {{"session": o["session"]}})
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,guest-exec",
        HYPERWARD_GUEST_LOOPBACK_TCP=agent_port,
    )
    assert out == ["True", "True"]
