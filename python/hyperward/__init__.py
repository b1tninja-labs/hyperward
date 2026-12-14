"""Typed, policy-guarded Hyper-V control."""

from __future__ import annotations

from . import guest, policy
from .console import (
    click_mouse,
    get_screen_size,
    move_mouse,
    press_ctrl_alt_del,
    press_keys,
    scroll_mouse,
    type_scancodes,
    type_text,
)
from ._native import NativeLibrary, load
from .errors import ErrorCode, HyperWardError
from .checkpoints import (
    Checkpoint,
    apply_checkpoint,
    create_checkpoint,
    delete_checkpoint,
    list_checkpoints,
)
from .models import (
    Disk,
    DvdDrive,
    ExportInfo,
    HostSettings,
    Nic,
    ScreenSize,
    Switch,
    Thumbnail,
    VmEvent,
    VmInfo,
    VmSettings,
    VmState,
)
from .network import (
    add_nic,
    connect_nic,
    create_switch,
    delete_switch,
    disconnect_nic,
    list_nics,
    list_switches,
    remove_nic,
)
from .storage import (
    add_dvd_drive,
    attach_disk,
    create_vhd,
    detach_disk,
    eject_dvd,
    insert_dvd,
    list_disks,
    list_dvd_drives,
    remove_dvd_drive,
)
from .power import PowerAction, power
from .thumbnail import get_thumbnail
from .guest_services import copy_file_to_guest, get_guest_info
from .transfer import export_vm, import_vm
from .vmconfig import (
    create_vm,
    delete_vm,
    get_host_settings,
    get_vm_settings,
    modify_vm,
    set_enhanced_session_mode,
)

__all__ = [
    "Checkpoint",
    "Disk",
    "DvdDrive",
    "ExportInfo",
    "HostSettings",
    "ErrorCode",
    "HyperWardError",
    "NativeLibrary",
    "Nic",
    "PowerAction",
    "ScreenSize",
    "click_mouse",
    "get_screen_size",
    "move_mouse",
    "press_ctrl_alt_del",
    "press_keys",
    "scroll_mouse",
    "type_scancodes",
    "type_text",
    "Switch",
    "Thumbnail",
    "VmEvent",
    "VmInfo",
    "VmSettings",
    "VmState",
    "add_nic",
    "apply_checkpoint",
    "add_dvd_drive",
    "attach_disk",
    "eject_dvd",
    "insert_dvd",
    "list_dvd_drives",
    "remove_dvd_drive",
    "connect_nic",
    "create_checkpoint",
    "create_switch",
    "create_vhd",
    "create_vm",
    "delete_vm",
    "delete_checkpoint",
    "delete_switch",
    "detach_disk",
    "disconnect_nic",
    "export_vm",
    "get_host_settings",
    "get_thumbnail",
    "get_guest_info",
    "copy_file_to_guest",
    "import_vm",
    "get_vm_settings",
    "modify_vm",
    "set_enhanced_session_mode",
    "guest",
    "list_checkpoints",
    "list_disks",
    "list_nics",
    "list_switches",
    "list_vms",
    "load",
    "policy",
    "power",
    "remove_nic",
]


def list_vms() -> list[VmInfo]:
    """List VMs on the local host."""
    return load().list_vms()
