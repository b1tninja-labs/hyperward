"""Virtual disks through the real NativeAOT DLL, on the fake backend.

Paths are checked against the real file system by the C# core, so the directories here are real
temporary ones; the fake backend then only records what it was asked to do. The WMI side of
attaching and detaching is not implemented yet (see docs/provision-design.md).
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
from hyperward import HyperWardError, attach_disk, create_vhd, create_vm, detach_disk, list_disks
ROOT = os.environ.get("HYPERWARD_POLICY_PATHS", "C:\\\\nowhere")
def attempt(label, call):
    try:
        print(label, call())
    except HyperWardError as e:
        print(label, e.code.name)
"""


def case(body: str, root: pathlib.Path | None, **env: str) -> list[str]:
    if root is not None:
        env["HYPERWARD_POLICY_PATHS"] = str(root)
    return child(PRELUDE + textwrap.dedent(body), HYPERWARD_BACKEND="fake", **env)


def test_with_no_directories_every_disk_call_is_refused() -> None:
    out = case(
        """
        attempt("create", lambda: create_vhd(r"C:\\vm\\a.vhdx", 1).path)
        attempt("attach", lambda: attach_disk("fake-vm", r"C:\\vm\\a.vhdx", create_size_gb=1).path)
        print(list_disks("fake-vm"))
        """,
        None,
        HYPERWARD_POLICY="read,provision",
    )
    assert out == ["create POLICY_DENIED", "attach POLICY_DENIED", "[]"]


def test_paths_are_confined_to_the_directories(tmp_path: pathlib.Path) -> None:
    root = tmp_path / "vms"
    root.mkdir()
    (tmp_path / "vms2").mkdir()
    (root / "there.vhdx").write_bytes(b"x")
    out = case(
        """
        attempt("inside", lambda: create_vhd(ROOT + "\\\\a.vhdx", 1).kind)
        attempt("again", lambda: create_vhd(ROOT + "\\\\a.vhdx", 1).kind)
        attempt("exists", lambda: create_vhd(ROOT + "\\\\there.vhdx", 1).kind)
        attempt("outside", lambda: create_vhd(ROOT + "2\\\\a.vhdx", 1).kind)
        attempt("dotdot", lambda: create_vhd(ROOT + "\\\\..\\\\a.vhdx", 1).kind)
        attempt("unc", lambda: create_vhd("\\\\\\\\server\\\\share\\\\a.vhdx", 1).kind)
        attempt("ext", lambda: create_vhd(ROOT + "\\\\a.vhd", 1).kind)
        attempt("stream", lambda: create_vhd(ROOT + "\\\\b.vhdx:s", 1).kind)
        attempt("kind", lambda: create_vhd(ROOT + "\\\\c.vhdx", 1, kind="odd").kind)
        attempt("diff", lambda: create_vhd(ROOT + "\\\\c.vhdx", 1, kind="differencing").kind)
        attempt("fixed", lambda: create_vhd(ROOT + "\\\\d.vhdx", 1, kind="fixed").kind)
        attempt("big", lambda: create_vhd(ROOT + "\\\\e.vhdx", 4096).kind)
        """,
        root,
        HYPERWARD_POLICY="read,provision",
    )
    assert out == [
        "inside dynamic",
        "again ALREADY_EXISTS",
        "exists ALREADY_EXISTS",
        "outside POLICY_DENIED",
        "dotdot INVALID_ARGUMENT",
        "unc INVALID_ARGUMENT",
        "ext INVALID_ARGUMENT",
        "stream INVALID_ARGUMENT",
        "kind INVALID_ARGUMENT",
        "diff INVALID_ARGUMENT",
        "fixed POLICY_DENIED",
        "big POLICY_DENIED",
    ]


def test_a_disk_cap_in_the_limits_allows_fixed_disks(tmp_path: pathlib.Path) -> None:
    out = case(
        """
        attempt("fixed", lambda: create_vhd(ROOT + "\\\\f.vhdx", 2, kind="fixed").kind)
        attempt("over", lambda: create_vhd(ROOT + "\\\\g.vhdx", 3, kind="fixed").kind)
        """,
        tmp_path,
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_LIMITS="disk_gb=2",
    )
    assert out == ["fixed fixed", "over POLICY_DENIED"]


def test_attach_list_and_detach(tmp_path: pathlib.Path) -> None:
    (tmp_path / "have.vhdx").write_bytes(b"x")
    out = case(
        """
        vm = create_vm("disky")
        d1 = attach_disk(vm.id, ROOT + "\\\\have.vhdx", read_only=True)
        print(d1.controller, d1.location, d1.read_only)
        d2 = attach_disk("disky", ROOT + "\\\\new.vhdx", create_size_gb=2)
        print(d2.location, d2.size_gb)
        print(len(list_disks(vm.id)))
        attempt("missing", lambda: attach_disk(vm.id, ROOT + "\\\\nope.vhdx").path)
        attempt("twice", lambda: attach_disk(vm.id, ROOT + "\\\\have.vhdx").path)
        attempt("ctl", lambda: attach_disk(vm.id, ROOT + "\\\\have.vhdx", controller="nvme").path)
        detach_disk(vm.id, d1)
        print(len(list_disks(vm.id)), os.path.exists(ROOT + "\\\\have.vhdx"))
        attempt("gone", lambda: detach_disk(vm.id, d1))
        """,
        tmp_path,
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_TRUST_EXISTING_DISKS="1",
    )
    assert out == [
        "scsi 0 True",
        "1 2",
        "2",
        "missing NOT_FOUND",
        "twice INVALID_STATE",
        "ctl INVALID_ARGUMENT",
        "1 True",
        "gone NOT_FOUND",
    ]


def test_an_existing_disk_is_refused_without_an_inspector_unless_trusted(
    tmp_path: pathlib.Path,
) -> None:
    (tmp_path / "have.vhdx").write_bytes(b"x")
    out = case(
        """
        vm = create_vm("untrusted")
        attempt("foreign", lambda: attach_disk(vm.id, ROOT + "\\\\have.vhdx").path)
        """,
        tmp_path,
        HYPERWARD_POLICY="read,provision",
    )
    assert out == ["foreign POLICY_DENIED"]


def test_a_vm_scope_allows_adding_a_disk_to_a_scoped_vm_only(
    tmp_path: pathlib.Path,
) -> None:
    out = case(
        f"""
        attempt("bare", lambda: create_vhd(ROOT + "\\\\a.vhdx", 1).path)
        d = attach_disk("{FAKE}", ROOT + "\\\\mine.vhdx", create_size_gb=1)
        print(d.vm_id)
        print(len(list_disks("{FAKE}")))
        """,
        tmp_path,
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_VMS=FAKE,
    )
    assert out == ["bare POLICY_DENIED", FAKE, "1"]


def test_read_is_enough_to_list_and_provision_is_needed_to_attach(
    tmp_path: pathlib.Path,
) -> None:
    out = case(
        f"""
        print(list_disks("{FAKE}"))
        attempt("attach", lambda: attach_disk("{FAKE}", ROOT + "\\\\a.vhdx", create_size_gb=1).path)
        attempt("detach", lambda: detach_disk("{FAKE}", "x"))
        """,
        tmp_path,
    )
    assert out == ["[]", "attach POLICY_DENIED", "detach POLICY_DENIED"]


@needs_mcp
def test_the_mcp_server_offers_disk_tools_by_tier_and_scope() -> None:
    def tools(**env: str) -> str:
        return run_server_case(
            "print(sorted(t.name for t in (await c.list_tools()).tools if 'disk' in t.name or t.name == 'create_vhd'))",
            HYPERWARD_BACKEND="fake",
            **env,
        )[0]

    assert tools() == "['list_vm_disks']"
    assert tools(HYPERWARD_POLICY="read,provision") == (
        "['attach_vm_disk', 'create_vhd', 'detach_vm_disk', 'list_vm_disks']"
    )
    assert tools(HYPERWARD_POLICY="read,provision", HYPERWARD_POLICY_VMS=FAKE) == (
        "['attach_vm_disk', 'detach_vm_disk', 'list_vm_disks']"
    )


@needs_mcp
def test_the_mcp_tools_attach_and_report_refusals_readably(
    tmp_path: pathlib.Path,
) -> None:
    out = run_server_case(
        """
        import os
        root = os.environ["HYPERWARD_POLICY_PATHS"]
        d = await call(c, "attach_vm_disk", {"vm": "fake-vm", "path": root + "\\\\a.vhdx", "create_size_gb": 1})
        print(d["controller"], d["location"])
        print((await call(c, "list_vm_disks", {"vm": "fake-vm"}))[0]["path"].endswith("a.vhdx"))
        print(await call(c, "attach_vm_disk", {"vm": "fake-vm", "path": "C:\\\\elsewhere\\\\x.vhdx", "create_size_gb": 1}))
        r = await call(c, "detach_vm_disk", {"vm": "fake-vm", "disk": d["id"]})
        print(r)
        print(r["vm_id"] == (await call(c, "list_vms"))[0]["id"])
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_PATHS=str(tmp_path),
    )
    assert out[0] == "scsi 0"
    assert out[1] == "True"
    assert out[2].startswith("ERROR POLICY_DENIED")
    assert "'detached': True" in out[3]
    assert out[4] == "True"
