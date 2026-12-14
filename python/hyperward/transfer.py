"""Exporting and importing VMs. Both need the provision tier.

Every path must be inside the directories in HYPERWARD_POLICY_PATHS (separated by ';'), and with
that unset every call here is refused. Exporting copies a disk's whole contents into the export, so
those directories should be ones the caller cannot read back out of. An import gives the VM a new
id (there is no way to keep the old one), and it is refused, leaving nothing behind, if the
definition would attach a file outside those directories.
"""

from __future__ import annotations

from typing import Any

from ._native import NativeLibrary, load
from .models import ExportInfo, VmInfo, VmState, expect_kwargs
from .power import resolve


def export_vm(
    vm: str | Any,
    directory: str,
    *,
    copy_storage: bool = True,
    include_checkpoints: bool = False,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> ExportInfo:
    """Exports a VM that is Off or Saved to a new directory and returns what was written.

    The result's definition_path is what import_vm takes; it is None when the definition file could
    not be identified for certain (the export itself still happened).

    Raises HyperWardError: POLICY_DENIED (tier, VM scope, or a directory outside the policy's),
    INVALID_ARGUMENT (a malformed path), INVALID_STATE (the VM is running or paused),
    ALREADY_EXISTS (the directory exists), NOT_FOUND, TIMEOUT (a large export can outlast the wait;
    it may still be running on the host), ACCESS_DENIED, BACKEND_FAILURE. expect_state: see hyperward.power.power.
    """
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    request = {
        "directory": directory,
        "copy_storage": copy_storage,
        "include_checkpoints": include_checkpoints,
    }
    return ExportInfo.from_json(lib.vm_export(str(resolve(vm, lib)), request, **guard))


def import_vm(
    definition_path: str,
    *,
    snapshot_folder: str | None = None,
    lib: NativeLibrary | None = None,
) -> VmInfo:
    """Imports a VM from an exported .vmcx, .xml or .exp definition and returns it, powered off, under a new id.

    It names no VM, so it needs the provision tier with no VM scope. Raises HyperWardError:
    POLICY_DENIED (tier, scope, a path outside the policy's directories, the VM-count limit, or a
    definition that would attach a file outside them), INVALID_ARGUMENT, NOT_FOUND (no such
    definition), ALREADY_EXISTS, BACKEND_FAILURE. On a real host import is written from Microsoft's pages
    and has not run.
    """
    lib = lib or load()
    request: dict[str, Any] = {
        "definition_path": definition_path,
        "snapshot_folder": snapshot_folder,
    }
    return VmInfo.from_json(lib.vm_import(request))
