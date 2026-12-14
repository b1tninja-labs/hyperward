"""Virtual DVD drives through the real NativeAOT DLL and the MCP server, on the fake backend."""

from __future__ import annotations

import os
import pathlib
import textwrap

import pytest
from test_mcp import run_server_case
from test_power import child
from test_storage import needs_mcp

pytestmark = pytest.mark.skipif(
    not os.environ.get("HYPERWARD_NATIVE_DLL"),
    reason="set HYPERWARD_NATIVE_DLL to the built DLL",
)


def test_a_drive_takes_an_iso_and_gives_it_back_through_the_dll(
    tmp_path: pathlib.Path,
) -> None:
    (tmp_path / "setup.iso").write_bytes(b"x")
    out = child(
        textwrap.dedent(
            """
            import os
            from hyperward import (HyperWardError, add_dvd_drive, eject_dvd, insert_dvd,
                                   list_dvd_drives, remove_dvd_drive)
            iso = os.environ["HYPERWARD_POLICY_PATHS"] + "\\\\setup.iso"
            drive = add_dvd_drive("fake-vm")
            print(drive.controller, drive.location, drive.iso_path)
            print(insert_dvd("fake-vm", drive, iso).iso_path == iso)
            try:
                insert_dvd("fake-vm", drive, "C:\\\\elsewhere\\\\x.iso")
            except HyperWardError as e:
                print(e.code.name)
            eject_dvd("fake-vm", drive)
            print([d.iso_path for d in list_dvd_drives("fake-vm")])
            remove_dvd_drive("fake-vm", drive)
            print(list_dvd_drives("fake-vm"))
            """
        ),
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_PATHS=str(tmp_path),
    )
    assert out == ["scsi 0 None", "True", "POLICY_DENIED", "[None]", "[]"]


@needs_mcp
def test_the_mcp_tools_insert_and_eject(tmp_path: pathlib.Path) -> None:
    (tmp_path / "setup.iso").write_bytes(b"x")
    out = run_server_case(
        """
        import os
        iso = os.environ["HYPERWARD_POLICY_PATHS"] + "\\\\setup.iso"
        d = await call(c, "add_vm_dvd_drive", {"vm": "fake-vm"})
        print((await call(c, "insert_vm_dvd", {"vm": "fake-vm", "drive": d["id"], "path": iso}))["iso_path"] == iso)
        print((await call(c, "list_vm_dvd_drives", {"vm": "fake-vm"}))[0]["iso_path"] == iso)
        print((await call(c, "eject_vm_dvd", {"vm": "fake-vm", "drive": d["id"]}))["ejected"])
        print((await call(c, "remove_vm_dvd_drive", {"vm": "fake-vm", "drive": d["id"]}))["removed"])
        """,
        HYPERWARD_BACKEND="fake",
        HYPERWARD_POLICY="read,provision",
        HYPERWARD_POLICY_PATHS=str(tmp_path),
    )
    assert out == ["True", "True", "True", "True"]
