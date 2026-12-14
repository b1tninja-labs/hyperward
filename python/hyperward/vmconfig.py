"""Creating VMs and reading their settings. Creating needs the provision tier and names no VM, so a
VM scope refuses it; reading settings needs read (see hyperward.policy)."""

from __future__ import annotations

import uuid
from collections.abc import Sequence
from typing import Any

from ._native import NativeLibrary, load
from .models import HostSettings, VmInfo, VmSettings, VmState, expect_kwargs
from .power import resolve


def create_vm(
    name: str,
    *,
    generation: int = 2,
    memory_mb: int = 2048,
    processors: int = 2,
    secure_boot: bool | None = None,
    lib: NativeLibrary | None = None,
) -> VmInfo:
    """Creates a powered-off VM with no disks and no network adapter, and returns it.

    Raises HyperWardError: POLICY_DENIED without the provision tier, under a VM scope, or over the
    policy's limits (HYPERWARD_POLICY_LIMITS); INVALID_ARGUMENT for a bad name or setting, including
    secure boot on a generation 1 VM; ALREADY_EXISTS if a VM has that name; ACCESS_DENIED without
    Hyper-V rights. If Hyper-V fails partway the VM it made is removed.
    """
    lib = lib or load()
    request: dict[str, Any] = {
        "name": name,
        "generation": generation,
        "memory_mb": memory_mb,
        "processor_count": processors,
    }
    if secure_boot is not None:
        request["secure_boot"] = secure_boot
    return VmInfo.from_json(lib.vm_create(request))


def get_vm_settings(
    vm: str | uuid.UUID, *, lib: NativeLibrary | None = None
) -> VmSettings:
    """A VM's settings as the host reports them."""
    lib = lib or load()
    return VmSettings.from_json(lib.vm_get(str(resolve(vm, lib))))


def modify_vm(
    vm: str | uuid.UUID,
    *,
    memory_mb: int | None = None,
    processors: int | None = None,
    secure_boot: bool | None = None,
    secure_boot_template: str | None = None,
    enhanced_session_transport: str | None = None,
    network_boot_protocol: str | None = None,
    boot_order: Sequence[str] | None = None,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> VmSettings:
    """Changes the settings given (and only those) and returns the settings read back from the host.

    These are the only settings this can change. memory_mb, processors, secure_boot,
    network_boot_protocol and boot_order need the VM off; enhanced_session_transport ("vmbus" or
    "hvsocket") is not limited to that state. This sets the transport an Enhanced Session uses; it
    does not make a security key usable in a guest.

    network_boot_protocol ("ipv4" or "ipv6") is generation 2 only. boot_order is generation 1 only:
    one to four of "floppy", "cd", "ide", "pxe" (or "network"), "scsi", none twice; the devices not
    named follow in their current order. A generation 2 boot_order is NOT_IMPLEMENTED, because nothing
    Microsoft documents says which BootSourceOrder entry is the DVD drive or a given disk. Both are written, not yet verified on a host.

    Raises HyperWardError: POLICY_DENIED (tier, VM scope, or over HYPERWARD_POLICY_LIMITS),
    INVALID_ARGUMENT (an empty patch or a bad value), INVALID_STATE, NOT_FOUND, NOT_IMPLEMENTED, and
    BACKEND_FAILURE if the host accepted the change but did not apply it. expect_state: see hyperward.power.power.
    """
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    patch: dict[str, Any] = {}
    if memory_mb is not None:
        patch["memory_mb"] = memory_mb
    if processors is not None:
        patch["processors"] = processors
    if secure_boot is not None:
        patch["secure_boot"] = secure_boot
    if secure_boot_template is not None:
        patch["secure_boot_template"] = secure_boot_template
    if enhanced_session_transport is not None:
        patch["enhanced_session_transport"] = enhanced_session_transport
    if network_boot_protocol is not None:
        patch["network_boot_protocol"] = network_boot_protocol
    if boot_order is not None:
        patch["boot_order"] = list(boot_order)
    return VmSettings.from_json(lib.vm_modify(str(resolve(vm, lib)), patch, **guard))


def get_host_settings(*, lib: NativeLibrary | None = None) -> HostSettings:
    """The host's enhanced session mode and default disk path."""
    lib = lib or load()
    return HostSettings.from_json(lib.host_get())


def set_enhanced_session_mode(
    enabled: bool, *, lib: NativeLibrary | None = None
) -> HostSettings:
    """Permits or forbids enhanced sessions on the host. It applies to every VM, so it needs the
    provision tier with no VM scope. The default paths are not changeable here on purpose."""
    lib = lib or load()
    return HostSettings.from_json(lib.host_set({"enhanced_session_mode": enabled}))


def delete_vm(
    vm: str | uuid.UUID,
    *,
    confirm_name: str,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> None:
    """Deletes a VM that is Off or Saved, with its configuration and adapters. Whether Hyper-V also
    removes its checkpoints is unverified.

    confirm_name is required and must be the VM's current name, exactly (case-sensitive), so a wrong
    id does not delete a different VM. A Saved VM's saved state is discarded. Disk files are not
    deleted. A running or paused VM is refused: turn it off first, which is a separate call.

    Raises HyperWardError: POLICY_DENIED (needs the destructive tier, and the VM must be in any VM
    scope), INVALID_ARGUMENT (the name does not match), INVALID_STATE, NOT_FOUND, ACCESS_DENIED. expect_state: see
    hyperward.power.power.
    """
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    lib.vm_delete(str(resolve(vm, lib)), confirm_name, **guard)
