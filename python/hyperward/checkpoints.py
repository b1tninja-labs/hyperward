"""VM checkpoints. Listing needs read, create and apply need operate, delete needs destructive (see hyperward.policy)."""

from __future__ import annotations

import datetime
import uuid
from dataclasses import dataclass
from typing import Any

from ._native import NativeLibrary, load
from .models import VmState, expect_kwargs
from .power import resolve


@dataclass(frozen=True, slots=True)
class Checkpoint:
    id: uuid.UUID
    vm_id: uuid.UUID
    name: str
    created: datetime.datetime
    parent_id: uuid.UUID | None

    @classmethod
    def from_json(cls, data: dict[str, Any]) -> Checkpoint:
        parent = data.get("parent_id")
        return cls(
            id=uuid.UUID(data["id"]),
            vm_id=uuid.UUID(data["vm_id"]),
            name=data["name"],
            created=datetime.datetime.fromtimestamp(data["created_unix"], datetime.UTC),
            parent_id=uuid.UUID(parent) if parent else None,
        )


def _checkpoint_id(checkpoint: Checkpoint | str | uuid.UUID) -> str:
    return str(
        checkpoint.id
        if isinstance(checkpoint, Checkpoint)
        else uuid.UUID(str(checkpoint))
    )


def list_checkpoints(
    vm: str | uuid.UUID, *, lib: NativeLibrary | None = None
) -> list[Checkpoint]:
    """A VM's checkpoints, oldest first."""
    lib = lib or load()
    return [
        Checkpoint.from_json(item)
        for item in lib.checkpoint_list(str(resolve(vm, lib)))
    ]


def create_checkpoint(
    vm: str | uuid.UUID,
    name: str | None = None,
    *,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> Checkpoint:
    """Takes a checkpoint of a VM. Without a name Hyper-V picks one. expect_state: see hyperward.power.power."""
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    return Checkpoint.from_json(
        lib.checkpoint_create(str(resolve(vm, lib)), name, **guard)
    )


def apply_checkpoint(
    vm: str | uuid.UUID,
    checkpoint: Checkpoint | str | uuid.UUID,
    *,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> None:
    """Reverts a VM to a checkpoint. The VM's current state is lost unless it was checkpointed. expect_state: see hyperward.power.power."""
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    lib.checkpoint_apply(str(resolve(vm, lib)), _checkpoint_id(checkpoint), **guard)


def delete_checkpoint(
    vm: str | uuid.UUID,
    checkpoint: Checkpoint | str | uuid.UUID,
    *,
    expect_state: VmState | str | None = None,
    lib: NativeLibrary | None = None,
) -> None:
    """Deletes one checkpoint of a VM; its changes are merged into the next one. expect_state: see hyperward.power.power."""
    guard = expect_kwargs(expect_state)
    lib = lib or load()
    lib.checkpoint_delete(str(resolve(vm, lib)), _checkpoint_id(checkpoint), **guard)
