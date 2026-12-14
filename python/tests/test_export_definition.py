"""export_vm's definition_path through the binding and the MCP tool."""

from __future__ import annotations

import asyncio
import importlib.util
import os
import pathlib
import uuid
from typing import Any

import pytest
from test_transfer import case
from test_untrusted_text import (
    HOSTILE,
    HOSTILE_ESCAPED,
    RLO,
    VM_ID,
    StubLibrary,
    payload,
)

from hyperward.models import ExportInfo

needs_dll = pytest.mark.skipif(
    not os.environ.get("HYPERWARD_NATIVE_DLL"),
    reason="set HYPERWARD_NATIVE_DLL to the built DLL",
)
needs_mcp = pytest.mark.skipif(
    importlib.util.find_spec("mcp") is None,
    reason="needs the mcp package (pip install mcp)",
)

REPLY = {
    "vm_id": VM_ID,
    "directory": "D:\\exports\\a",
    "copied_storage": True,
    "included_checkpoints": False,
}


class DefinitionLibrary(StubLibrary):
    def __init__(self, definition: str | None) -> None:
        super().__init__("x")
        self.definition = definition

    def vm_export(self, vm_id: str, request: dict[str, Any]) -> dict[str, Any]:
        return {**REPLY, "definition_path": self.definition}


def export_tool(definition: str | None) -> tuple[Any, str]:
    from mcp.client import Client

    from hyperward.mcp_server import build_server

    async def go() -> tuple[Any, str]:
        async with Client(build_server(DefinitionLibrary(definition))) as c:
            tools = {t.name: t.description or "" for t in (await c.list_tools()).tools}
            result = await c.call_tool(
                "export_vm", {"vm": VM_ID, "directory": "D:\\exports\\a"}
            )
            return result, tools["export_vm"]

    return asyncio.run(go())


def test_the_record_reads_the_member_and_tolerates_its_absence() -> None:
    path = "D:\\exports\\a\\Virtual Machines\\x.vmcx"
    assert ExportInfo.from_json({**REPLY, "definition_path": path}).definition_path == (
        path
    )
    assert ExportInfo.from_json({**REPLY, "definition_path": None}).definition_path is (
        None
    )
    assert ExportInfo.from_json(REPLY).definition_path is None
    # The member is last and optional, so code that built the record still does.
    assert ExportInfo(uuid.UUID(VM_ID), "D:\\e", True, False).definition_path is None


@needs_mcp
def test_the_tool_returns_the_path_escaped_and_describes_it() -> None:
    result, description = export_tool(f"D:\\exports\\a\\{HOSTILE}.vmcx")
    data = payload(result)
    assert HOSTILE_ESCAPED in data["definition_path"]
    assert RLO not in data["definition_path"]
    assert data["untrusted_text"]
    assert "definition_path" in description


@needs_mcp
def test_the_tool_says_null_when_the_file_is_unknown() -> None:
    data = payload(export_tool(None)[0])
    assert data["definition_path"] is None


@needs_dll
def test_the_exported_definition_path_imports_on_the_fake_backend(
    tmp_path: pathlib.Path,
) -> None:
    root = tmp_path / "x"
    root.mkdir()
    out = case(
        """
        import pathlib, uuid
        e = export_vm("fake-vm", EXP + "\\\\out")
        d = pathlib.Path(e.definition_path)
        print(d.relative_to(EXP).parts[:2], d.stem == str(e.vm_id), d.suffix)
        # The fake writes nothing, so the file is put there for the import.
        d.parent.mkdir(parents=True)
        d.write_text("x")
        print(import_vm(e.definition_path).state.name)
        """,
        root,
        HYPERWARD_POLICY="read,provision",
    )
    assert out == ["('out', 'Virtual Machines') True .vmcx", "OFF"]
