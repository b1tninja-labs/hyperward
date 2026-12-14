"""Exporting and importing VMs through the real NativeAOT DLL, on the fake backend.

Paths are checked against the real file system by the C# core, so the directories are real temporary
ones. The fake backend's definitions list no storage, so the refusal of a definition that points
outside the roots is covered in the C# tests, where the planned storage can be set.
"""

from __future__ import annotations

import importlib.util
import os
import pathlib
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
import os
from hyperward import HyperWardError, export_vm, import_vm, power
ROOT = os.environ.get("HYPERWARD_POLICY_PATHS", "C:\\\\nowhere")
EXP = os.environ.get("HYPERWARD_POLICY_EXPORT_PATHS", "C:\\\\nowhere-export")
def attempt(label, call):
    try:
        print(label, call())
    except HyperWardError as e:
        print(label, e.code.name)
"""


def case(body: str, root: pathlib.Path | None, **env: str) -> list[str]:
    if root is not None:
        env["HYPERWARD_POLICY_PATHS"] = str(root)
        if "HYPERWARD_POLICY_EXPORT_PATHS" not in env:
            exports = root.parent / (root.name + "-exports")
            exports.mkdir(exist_ok=True)
            env["HYPERWARD_POLICY_EXPORT_PATHS"] = str(exports)
    return child(PRELUDE + textwrap.dedent(body), HYPERWARD_BACKEND="fake", **env)


def test_with_no_directories_both_calls_are_refused() -> None:
    out = case(
        """
        attempt("export", lambda: export_vm("fake-vm", r"C:\\x\\out").directory)
        attempt("import", lambda: import_vm(r"C:\\x\\def.xml").name)
        """,
        None,
        HYPERWARD_POLICY="read,provision",
    )
    assert out == ["export POLICY_DENIED", "import POLICY_DENIED"]


def test_an_export_round_trips_into_a_new_vm(tmp_path: pathlib.Path) -> None:
    root = tmp_path / "x"
    root.mkdir()
    (root / "def.xml").write_text("<x/>")
    out = case(
        """
        e = export_vm("fake-vm", EXP + "\\\\out", include_checkpoints=True)
        print(e.directory == EXP + "\\\\out", e.copied_storage, e.included_checkpoints)
        attempt("again", lambda: export_vm("fake-vm", EXP + "\\\\out"))
        v = import_vm(ROOT + "\\\\def.xml")
        print(v.name, str(v.id) != "00000000-0000-0000-0000-000000000001", v.state.name)
        """,
        root,
        HYPERWARD_POLICY="read,provision",
    )
    assert out[0] == "True True True"
    assert out[2] == "def True OFF"


def test_a_running_vm_and_bad_paths_are_refused(tmp_path: pathlib.Path) -> None:
    root = tmp_path / "x"
    root.mkdir()
    out = case(
        """
        power("fake-vm", "start")
        attempt("running", lambda: export_vm("fake-vm", EXP + "\\\\out"))
        attempt("outside", lambda: export_vm("fake-vm", r"C:\\Windows\\hw-out"))
        attempt("dots", lambda: export_vm("fake-vm", EXP + "\\\\..\\\\y"))
        attempt("missing", lambda: import_vm(ROOT + "\\\\none.xml"))
        attempt("ext", lambda: import_vm(ROOT + "\\\\none.txt"))
        """,
        root,
        HYPERWARD_POLICY="read,operate,provision",
    )
    assert out == [
        "running INVALID_STATE",
        "outside POLICY_DENIED",
        "dots INVALID_ARGUMENT",
        "missing NOT_FOUND",
        "ext INVALID_ARGUMENT",
    ]


def test_tiers_and_the_vm_scope(tmp_path: pathlib.Path) -> None:
    root = tmp_path / "x"
    root.mkdir()
    (root / "def.xml").write_text("<x/>")
    denied = case(
        """
        attempt("export", lambda: export_vm("fake-vm", EXP + "\\\\out"))
        attempt("import", lambda: import_vm(ROOT + "\\\\def.xml"))
        """,
        root,
        HYPERWARD_POLICY="read",
    )
    assert denied == ["export POLICY_DENIED", "import POLICY_DENIED"]

    scoped = case(
        f"""
        print(export_vm("{FAKE}", EXP + "\\\\out").directory == EXP + "\\\\out")
        attempt("import", lambda: import_vm(ROOT + "\\\\def.xml"))
        """,
        root,
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_VMS=FAKE,
    )
    assert scoped == ["True", "import POLICY_DENIED"]


@needs_mcp
def test_the_mcp_server_offers_export_by_scope_and_import_only_unscoped() -> None:
    def tools(**env: str) -> str:
        return run_server_case(
            "print(sorted(t.name for t in (await c.list_tools()).tools if t.name in ('export_vm', 'import_vm')))",
            HYPERWARD_BACKEND="fake",
            **env,
        )[0]

    assert tools() == "[]"
    assert tools(HYPERWARD_POLICY="read,provision") == "['export_vm', 'import_vm']"
    assert (
        tools(HYPERWARD_POLICY="read,provision", HYPERWARD_POLICY_VMS=FAKE)
        == "['export_vm']"
    )


@needs_mcp
def test_the_mcp_tools_export_and_import(tmp_path: pathlib.Path) -> None:
    root = tmp_path / "x"
    root.mkdir()
    exports = tmp_path / "exports"
    exports.mkdir()
    (root / "def.xml").write_text("<x/>")
    out = run_server_case(
        f"""
        root = {str(root)!r}
        exports = {str(exports)!r}
        e = await call(c, "export_vm", {{"vm": "fake-vm", "directory": exports + "\\\\out"}})
        print(e["copied_storage"], e["included_checkpoints"])
        v = await call(c, "import_vm", {{"definition_path": root + "\\\\def.xml"}})
        print(v["name"], v["state"])
        print(await call(c, "export_vm", {{"vm": "fake-vm", "directory": exports + "\\\\out"}}))
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_PATHS=str(root),
        HYPERWARD_POLICY_EXPORT_PATHS=str(exports),
    )
    assert out[0] == "True False"
    assert out[1] == "def Off"
    assert out[2].startswith("ERROR ALREADY_EXISTS")


def test_export_is_refused_without_export_roots_and_inside_the_attach_roots(
    tmp_path: pathlib.Path,
) -> None:
    root = tmp_path / "x"
    root.mkdir()
    body = """
        attempt("export", lambda: export_vm("fake-vm", ROOT + "\\\\out"))
        """
    # Attach roots alone are not export roots.
    out = child(
        PRELUDE + textwrap.dedent(body),
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_PATHS=str(root),
    )
    assert out == ["export POLICY_DENIED"]


def test_overlapping_export_and_attach_roots_fail_the_configuration_closed(
    tmp_path: pathlib.Path,
) -> None:
    root = tmp_path / "x"
    (root / "inside").mkdir(parents=True)
    body = """
        import hyperward
        attempt("export", lambda: export_vm("fake-vm", EXP + "\\\\out"))
        attempt("list", lambda: len(hyperward.list_vms()))
        """
    out = child(
        PRELUDE + textwrap.dedent(body),
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_PATHS=str(root),
        HYPERWARD_POLICY_EXPORT_PATHS=str(root / "inside"),
    )
    assert out == ["export INVALID_ARGUMENT", "list INVALID_ARGUMENT"]
