"""Virtual disks. Making one and attaching one need the provision tier; listing needs read.

Every path must be inside the directories in HYPERWARD_POLICY_PATHS (separated by ';'), and with
that unset every call here is refused. Nothing deletes a disk file: detaching leaves it in place.
"""

from __future__ import annotations

import uuid
from typing import Any

from ._native import NativeLibrary, load
from .models import Disk, DvdDrive, VmState, expect_kwargs
from .power import resolve


def create_vhd(
    path: str,
    size_gb: int,
    *,
    kind: str = "dynamic",
    parent: str | None = None,
    lib: NativeLibrary | None = None,
) -> Disk:
    """Makes a .vhdx file that does not exist yet and returns it. kind="differencing" makes a child of
    the existing .vhdx at parent (inside the allowed directories, and held to the same rules as any
    existing disk); its size is the parent's, so size_gb is sent as 0 and what you pass is ignored. A scoped policy refuses this (it names
    no VM); use attach_disk with create_size_gb to add a disk to a VM in scope.

    Raises HyperWardError: POLICY_DENIED (tier, directories, size cap, or a fixed disk without a disk_gb
    cap), INVALID_ARGUMENT (a malformed path or kind, or a differencing disk with no parent), ALREADY_EXISTS,
    NOT_FOUND (the parent does not exist).
    """
    lib = lib or load()
    request: dict[str, Any] = {"path": path, "size_gb": size_gb, "kind": kind}
    if kind == "differencing":
        request["size_gb"] = 0
    if parent is not None:
        request["parent_path"] = parent
    return Disk.from_json(lib.vhd_create(request))


def list_disks(vm: str | uuid.UUID, *, lib: NativeLibrary | None = None) -> list[Disk]:
    """The virtual disks attached to a VM."""
    lib = lib or load()
    return [Disk.from_json(item) for item in lib.vm_disks(str(resolve(vm, lib)))]


def attach_disk(
    vm: str | uuid.UUID,
    path: str,
    *,
    create_size_gb: int | None = None,
    kind: str = "dynamic",
    controller: str | None = None,
    location: int | None = None,
    read_only: bool = False,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> Disk:
    """Attaches a .vhdx to a powered-off VM, making it first when create_size_gb is given.

    Raises HyperWardError: INVALID_STATE unless the VM is Off, NOT_FOUND if the file must exist and
    does not, ALREADY_EXISTS if it must not and does, plus the errors create_vhd raises.

    expect_state: see hyperward.power.power.
    """
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    request: dict[str, Any] = {"path": path, "read_only": read_only}
    if create_size_gb is not None:
        request["create"] = {"size_gb": create_size_gb, "kind": kind}
    if controller is not None:
        request["controller"] = controller
    if location is not None:
        request["location"] = location
    return Disk.from_json(lib.vm_disk_attach(str(resolve(vm, lib)), request, **guard))


def detach_disk(
    vm: str | uuid.UUID,
    disk: Disk | str,
    *,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> None:
    """Detaches a disk from a powered-off VM. The file stays where it is. expect_state: see hyperward.power.power."""
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    disk_id = disk.id if isinstance(disk, Disk) else disk
    if disk_id is None:
        raise ValueError("that disk is not attached to a VM, so it has no id")
    lib.vm_disk_detach(str(resolve(vm, lib)), disk_id, **guard)


def list_dvd_drives(
    vm: str | uuid.UUID, *, lib: NativeLibrary | None = None
) -> list[DvdDrive]:
    """A VM's virtual DVD drives and what is in them."""
    lib = lib or load()
    return [
        DvdDrive.from_json(item) for item in lib.vm_dvd_drives(str(resolve(vm, lib)))
    ]


def add_dvd_drive(
    vm: str | uuid.UUID,
    *,
    controller: str | None = None,
    location: int | None = None,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> DvdDrive:
    """Adds an empty DVD drive to a powered-off VM. expect_state: see hyperward.power.power."""
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    request: dict[str, Any] = {}
    if controller is not None:
        request["controller"] = controller
    if location is not None:
        request["location"] = location
    return DvdDrive.from_json(lib.vm_dvd_add(str(resolve(vm, lib)), request, **guard))


def insert_dvd(
    vm: str | uuid.UUID,
    drive: DvdDrive | str,
    path: str,
    *,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> DvdDrive:
    """Puts an existing .iso into an empty drive of a powered-off VM. The guest can read the whole file.

    Raises HyperWardError: POLICY_DENIED (tier or directories), INVALID_ARGUMENT (not a .iso path, or the
    ISO inspector, when the operator configured one, refused the file), NOT_FOUND (file or drive),
    INVALID_STATE (the VM is not Off, or the drive is not empty).
    """
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    drive_id = drive.id if isinstance(drive, DvdDrive) else drive
    return DvdDrive.from_json(
        lib.vm_dvd_insert(str(resolve(vm, lib)), drive_id, {"path": path}, **guard)
    )


def eject_dvd(
    vm: str | uuid.UUID,
    drive: DvdDrive | str,
    *,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> None:
    """Takes the ISO out of a drive of a powered-off VM. The drive and the file stay."""
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    drive_id = drive.id if isinstance(drive, DvdDrive) else drive
    lib.vm_dvd_eject(str(resolve(vm, lib)), drive_id, **guard)


def remove_dvd_drive(
    vm: str | uuid.UUID,
    drive: DvdDrive | str,
    *,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> None:
    """Removes a DVD drive, with anything in it, from a powered-off VM. The file stays."""
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    drive_id = drive.id if isinstance(drive, DvdDrive) else drive
    lib.vm_dvd_remove(str(resolve(vm, lib)), drive_id, **guard)
