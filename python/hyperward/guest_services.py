"""Reaching a guest through Hyper-V's integration services: no agent, no password and no guest network.

`get_guest_info` needs the read tier and returns what the guest publishes about itself; all of it is the guest's own text.
`copy_file_to_guest` needs the guest-exec tier, a source inside the policy's copy directories and the VM's Guest Service
Interface turned on. The host does the checks; this module only carries the request.
"""

from __future__ import annotations

import os
import uuid

from ._native import NativeLibrary, load
from .models import GuestCopy, GuestInfo
from .power import resolve


def get_guest_info(
    vm: str | uuid.UUID, *, lib: NativeLibrary | None = None
) -> GuestInfo:
    """What a running VM's guest reports: OS name and version, computer name and published items. Untrusted text.

    `reporting` is False, with empty maps, for a VM that is off or whose data exchange service does not answer.
    Raises HyperWardError: POLICY_DENIED without the read tier on the VM, NOT_FOUND.
    """
    lib = lib or load()
    return GuestInfo.from_json(lib.vm_guest_info(str(resolve(vm, lib))))


def copy_file_to_guest(
    vm: str | uuid.UUID,
    source: str | os.PathLike[str],
    destination: str,
    *,
    overwrite: bool = False,
    create_directories: bool = False,
    lib: NativeLibrary | None = None,
) -> GuestCopy:
    """Copies a host file into a running VM.

    Raises HyperWardError: POLICY_DENIED without the guest-exec tier on the VM or for a source outside the copy
    directories (HYPERWARD_POLICY_COPY_PATHS), INVALID_STATE if the VM is not running or its Guest Service Interface
    is off, NOT_FOUND, INVALID_ARGUMENT, BACKEND_FAILURE.
    """
    lib = lib or load()
    request = {
        "source": os.fspath(source),
        "destination": destination,
        "overwrite": overwrite,
        "create_directories": create_directories,
    }
    return GuestCopy.from_json(
        lib.vm_copy_file_to_guest(str(resolve(vm, lib)), request)
    )
