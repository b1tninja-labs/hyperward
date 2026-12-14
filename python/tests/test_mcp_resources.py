"""The MCP server's resources, driven by an in-memory MCP client through the real DLL."""

from __future__ import annotations

from test_mcp import FAKE, run_server_case
from test_mcp import pytestmark as _mcp_marks

pytestmark = _mcp_marks


def test_the_reads_are_resources_and_agree_with_the_tools() -> None:
    out = run_server_case(
        f"""
        print(sorted(str(r.uri) for r in (await c.list_resources()).resources))
        print(sorted(t.uri_template for t in (await c.list_resource_templates()).resource_templates))
        vms = json.loads((await c.read_resource("hyperward://vms")).contents[0].text)
        print(vms == await call(c, "list_vms"))
        settings = json.loads((await c.read_resource("hyperward://vm/{FAKE}/settings")).contents[0].text)
        print(settings == await call(c, "get_vm_settings", {{"vm": "{FAKE}"}}))
        print(json.loads((await c.read_resource("hyperward://vm/fake-vm/checkpoints")).contents[0].text))
        shot = (await c.read_resource("hyperward://vm/fake-vm/screen.png")).contents[0]
        print(shot.mime_type, shot.blob[:8])
        try:
            await c.read_resource("hyperward://vm/no-such-vm/settings")
        except Exception as ex:
            print(str(ex))
        """,
        HYPERWARD_BACKEND="fake",
    )
    assert out[0] == "['hyperward://policy', 'hyperward://vms']"
    assert out[1] == (
        "['hyperward://vm/{vm}/checkpoints', 'hyperward://vm/{vm}/screen.png', 'hyperward://vm/{vm}/settings']"
    )
    assert out[2:5] == ["True", "True", "[]"]
    assert out[5] == "image/png iVBORw0K"  # the PNG signature, base64
    assert "NOT_FOUND" in out[6]


def test_a_policy_without_the_read_tier_offers_only_the_policy() -> None:
    out = run_server_case(
        """
        print(sorted(str(r.uri) for r in (await c.list_resources()).resources))
        print((await c.list_resource_templates()).resource_templates)
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="operate",
    )
    assert out == ["['hyperward://policy']", "[]"]
