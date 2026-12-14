"""VM power operations. All of them need the operate tier (see hyperward.policy)."""

from __future__ import annotations

import enum
import uuid

from ._native import NativeLibrary, load
from .errors import ErrorCode, HyperWardError
from .models import VmState, expect_kwargs


class PowerAction(str, enum.Enum):
    START = "start"
    """Starts an off or saved VM."""
    SHUTDOWN = "shutdown"
    """Asks the guest to shut down through its integration services."""
    TURN_OFF = "turn_off"
    """Powers off at once, like pulling the plug."""
    SAVE = "save"
    """Saves memory to disk and stops the VM."""
    PAUSE = "pause"
    RESUME = "resume"
    RESET = "reset"


def resolve(vm: str | uuid.UUID, lib: NativeLibrary) -> uuid.UUID:
    """A VM's id, given its name or id. Policy always sees the id."""
    if isinstance(vm, uuid.UUID):
        return vm
    try:
        return uuid.UUID(vm)
    except ValueError:
        matches = [v for v in lib.list_vms() if v.name == vm]
        if len(matches) != 1:
            raise HyperWardError(
                ErrorCode.NOT_FOUND,
                (
                    f"No VM is named {vm!r}. Names are matched exactly, case included; "
                    "list_vms shows the current names and ids."
                    if not matches
                    else f"{len(matches)} VMs are named {vm!r}, so the name is ambiguous. "
                    "Pass one of their ids (list_vms shows them) instead of the name."
                ),
            ) from None
        return matches[0].id


def power(
    vm: str | uuid.UUID,
    action: PowerAction | str,
    *,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> None:
    """Performs a power action on a VM given by name or id, and waits for it to finish.

    Raises HyperWardError: POLICY_DENIED without the operate tier, INVALID_STATE if the VM's state
    does not allow the action (or expect_state does not match), NOT_FOUND, TIMEOUT, ACCESS_DENIED without Hyper-V rights.

    expect_state (Running, Off, Saved, Paused or Transitioning) makes the broker refuse with INVALID_STATE, changing nothing,
    unless the VM is in that state when it runs the call. The DLL has no such check and refuses it with NOT_IMPLEMENTED.
    """
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    lib.vm_power(str(resolve(vm, lib)), PowerAction(action).value, **guard)
