"""Virtual switches and VM network adapters.

Making a switch and adding or connecting an adapter need the provision tier; deleting a switch needs
destructive; listing needs read. An adapter may only be connected to a switch the host's
HYPERWARD_POLICY_SWITCHES allows (switch ids and the words private, internal, external; unset means
private only), because the host's Default Switch is internal and reaches the outside network.
"""

from __future__ import annotations

import uuid
from typing import Any

from ._native import NativeLibrary, load
from .errors import ErrorCode, HyperWardError
from .models import Nic, Switch, VmState, expect_kwargs
from .power import resolve


def _switch_id(switch: Switch | str | uuid.UUID, lib: NativeLibrary) -> uuid.UUID:
    """A switch's id, given the switch, its id or its name. A name must match exactly one switch."""
    if isinstance(switch, Switch):
        return switch.id
    if isinstance(switch, uuid.UUID):
        return switch
    try:
        return uuid.UUID(switch)
    except ValueError:
        matches = [s for s in lib.vswitch_list() if s["name"] == switch]
        if len(matches) != 1:
            raise HyperWardError(
                ErrorCode.NOT_FOUND,
                (
                    f"No switch is named {switch!r}. Names are matched exactly, case included; "
                    "list_vswitches shows the current names and ids."
                    if not matches
                    else f"{len(matches)} switches are named {switch!r}, so the name is ambiguous. "
                    "Pass the id of one (list_vswitches shows them) instead of the name."
                ),
            ) from None
        return uuid.UUID(matches[0]["id"])


def list_switches(*, lib: NativeLibrary | None = None) -> list[Switch]:
    """The host's virtual switches. A switch whose type the host did not report has type None."""
    lib = lib or load()
    return [Switch.from_json(item) for item in lib.vswitch_list()]


def create_switch(
    name: str,
    *,
    type: str = "private",
    adapter: str | None = None,
    lib: NativeLibrary | None = None,
) -> Switch:
    """Makes a virtual switch. A scoped policy refuses this (it names no VM).

    `type` is private (guests only), internal (guests and the host) or external (guests bridged onto
    the physical adapter named by `adapter`, which the policy must also list as `adapter:NAME` in
    HYPERWARD_POLICY_SWITCHES; refused by default). Internal passed on a real host; external has
    not run on one.

    Raises HyperWardError: POLICY_DENIED (tier, a type the switch policy does not allow, or an
    adapter it does not list), INVALID_ARGUMENT (external without an adapter, or an adapter on another
    type), ALREADY_EXISTS, NOT_FOUND (no such adapter), INVALID_STATE (adapter already bound).
    """
    lib = lib or load()
    request: dict[str, str] = {"name": name, "type": type}
    if adapter is not None:
        request["adapter"] = adapter
    return Switch.from_json(lib.vswitch_create(request))


def delete_switch(
    switch: Switch | str | uuid.UUID, *, lib: NativeLibrary | None = None
) -> None:
    """Deletes a switch. Destructive tier, and refused under a VM scope. Nothing here checks first
    whether adapters are connected to it, and what Hyper-V does to them is unverified, so disconnect
    them first."""
    lib = lib or load()
    lib.vswitch_delete(str(_switch_id(switch, lib)))


def list_nics(vm: str | uuid.UUID, *, lib: NativeLibrary | None = None) -> list[Nic]:
    """The network adapters of a VM, each with the IP addresses its guest reports (untrusted)."""
    lib = lib or load()
    return [Nic.from_json(item) for item in lib.vm_nics(str(resolve(vm, lib)))]


def add_nic(
    vm: str | uuid.UUID,
    *,
    name: str | None = None,
    switch: Switch | str | uuid.UUID | None = None,
    adapter_kind: str = "synthetic",
    mac_address: str | None = None,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> Nic:
    """Adds an adapter to a powered-off VM, connected when a switch is given.

    `adapter_kind` is "synthetic" (the default) or "legacy", an emulated adapter that a generation 1
    VM needs to boot from the network and that a generation 2 VM does not have (refused with
    INVALID_ARGUMENT). A legacy adapter connected to a switch follows the same switch policy. The legacy
    kind has not run on a real Hyper-V.

    `mac_address` asks for a static MAC address (12 hex digits, or six pairs separated by ":" or "-"),
    for example to pre-register a PXE lab client. A multicast or all-zero address is refused. Setting a
    static address has not run on a real Hyper-V.

    Raises HyperWardError: INVALID_STATE unless the VM is Off, POLICY_DENIED for a switch the
    switch policy does not allow, NOT_FOUND, INVALID_ARGUMENT for an unknown kind, a malformed MAC
    address or a legacy adapter on a generation 2 VM. expect_state: see hyperward.power.power.
    """
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    request: dict[str, Any] = {}
    if name is not None:
        request["name"] = name
    if switch is not None:
        request["switch_id"] = str(_switch_id(switch, lib))
    if adapter_kind != "synthetic":
        # Sent only when it is not the default, so a request that asks for nothing new is the request an older library accepts.
        request["adapter_kind"] = adapter_kind
    if mac_address is not None:
        request["mac_address"] = mac_address
    return Nic.from_json(lib.vm_nic_add(str(resolve(vm, lib)), request, **guard))


def connect_nic(
    vm: str | uuid.UUID,
    nic: Nic | str,
    switch: Switch | str | uuid.UUID,
    *,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> None:
    """Connects an adapter to a switch the switch policy allows, replacing its current connection. expect_state: see hyperward.power.power."""
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    lib.vm_nic_connect(
        str(resolve(vm, lib)), _nic_id(nic), str(_switch_id(switch, lib)), **guard
    )


def disconnect_nic(
    vm: str | uuid.UUID,
    nic: Nic | str,
    *,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> None:
    """Disconnects an adapter from its switch. It needs no permission on any switch. expect_state: see hyperward.power.power."""
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    lib.vm_nic_connect(str(resolve(vm, lib)), _nic_id(nic), None, **guard)


def remove_nic(
    vm: str | uuid.UUID,
    nic: Nic | str,
    *,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> None:
    """Removes an adapter from a powered-off VM. expect_state: see hyperward.power.power."""
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    lib.vm_nic_remove(str(resolve(vm, lib)), _nic_id(nic), **guard)


def _nic_id(nic: Nic | str) -> str:
    return nic.id if isinstance(nic, Nic) else nic
