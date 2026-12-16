"""What the Python layer sends to the library, and how it resolves names, with no DLL.

A recording stand-in for the native library answers just enough, so these tests pin the request
bodies (what is omitted, what is overridden) and the refusals that never reach the library.
"""

from __future__ import annotations

import uuid
from typing import Any

import pytest

from hyperward import ErrorCode, HyperWardError
from hyperward import network, storage, vmconfig
from hyperward.models import Disk, Nic

VM = uuid.UUID("00000000-0000-0000-0000-0000000000aa")
SW1 = uuid.UUID("00000000-0000-0000-0000-000000000001")
SW2 = uuid.UUID("00000000-0000-0000-0000-000000000002")


class RecordingLib:
    """Records every call as (name, args, kwargs) and returns canned answers."""

    def __init__(self, switches: list[dict[str, Any]] | None = None) -> None:
        self.calls: list[tuple[str, tuple[Any, ...], dict[str, Any]]] = []
        self.switches = switches or []

    def _record(self, name: str, *args: Any, **kwargs: Any) -> None:
        self.calls.append((name, args, kwargs))

    def vswitch_list(self) -> list[dict[str, Any]]:
        return self.switches

    def vswitch_create(self, request: dict[str, Any]) -> dict[str, Any]:
        self._record("vswitch_create", request)
        return {"id": str(SW1), "name": request["name"], "type": request["type"]}

    def vswitch_delete(self, switch_id: str) -> None:
        self._record("vswitch_delete", switch_id)

    def vm_nic_add(self, vm: str, request: dict[str, Any], **kw: Any) -> dict[str, Any]:
        self._record("vm_nic_add", vm, request, **kw)
        return {
            "id": "nic",
            "vm_id": vm,
            "name": "n",
            "switch_id": request.get("switch_id"),
        }

    def vhd_create(self, request: dict[str, Any]) -> dict[str, Any]:
        self._record("vhd_create", request)
        return {"path": request["path"]}

    def vm_disk_attach(
        self, vm: str, request: dict[str, Any], **kw: Any
    ) -> dict[str, Any]:
        self._record("vm_disk_attach", vm, request, **kw)
        return {"path": request["path"], "id": "d1", "vm_id": vm}

    def vm_disk_detach(self, vm: str, disk_id: str, **kw: Any) -> None:
        self._record("vm_disk_detach", vm, disk_id, **kw)

    def vm_create(self, request: dict[str, Any]) -> dict[str, Any]:
        self._record("vm_create", request)
        return {
            "id": str(VM),
            "name": request["name"],
            "state": "Off",
            "generation": request["generation"],
            "memory_assigned_mb": request["memory_mb"],
            "uptime_seconds": 0,
        }

    def vm_modify(self, vm: str, patch: dict[str, Any], **kw: Any) -> dict[str, Any]:
        self._record("vm_modify", vm, patch, **kw)
        return {
            "id": vm,
            "name": "v",
            "state": "Off",
            "generation": 2,
            "memory_mb": 1,
            "processor_count": 1,
        }


def sw(id_: uuid.UUID, name: str) -> dict[str, Any]:
    return {"id": str(id_), "name": name, "type": "private"}


def test_a_switch_is_found_by_exact_name_including_case() -> None:
    lib = RecordingLib([sw(SW1, "Lab"), sw(SW2, "lab")])
    assert network._switch_id("Lab", lib) == SW1  # type: ignore[arg-type]
    assert network._switch_id("lab", lib) == SW2  # type: ignore[arg-type]
    with pytest.raises(HyperWardError) as info:
        network._switch_id("LAB", lib)  # type: ignore[arg-type]
    assert info.value.code is ErrorCode.NOT_FOUND
    assert "No switch is named" in str(info.value)


def test_two_switches_with_one_name_are_ambiguous_not_first_wins() -> None:
    lib = RecordingLib([sw(SW1, "dup"), sw(SW2, "dup")])
    with pytest.raises(HyperWardError) as info:
        network._switch_id("dup", lib)  # type: ignore[arg-type]
    assert info.value.code is ErrorCode.NOT_FOUND
    assert "ambiguous" in str(info.value)


def test_a_uuid_or_its_text_is_used_without_listing_switches() -> None:
    lib = RecordingLib()  # an empty list: a lookup by name would fail
    assert network._switch_id(SW1, lib) == SW1  # type: ignore[arg-type]
    assert network._switch_id(str(SW2), lib) == SW2  # type: ignore[arg-type]


def test_create_switch_sends_the_adapter_only_when_given() -> None:
    lib = RecordingLib()
    network.create_switch("a", lib=lib)  # type: ignore[arg-type]
    network.create_switch("b", type="external", adapter="Ethernet 2", lib=lib)  # type: ignore[arg-type]
    assert lib.calls[0][1][0] == {"name": "a", "type": "private"}
    assert lib.calls[1][1][0] == {
        "name": "b",
        "type": "external",
        "adapter": "Ethernet 2",
    }


def test_add_nic_sends_only_what_was_asked_and_resolves_a_switch_name() -> None:
    lib = RecordingLib([sw(SW2, "lab")])
    network.add_nic(VM, lib=lib)  # type: ignore[arg-type]
    network.add_nic(VM, name="eth", switch="lab", expect_state="Off", lib=lib)  # type: ignore[arg-type]
    assert lib.calls[0][1][1] == {}
    assert lib.calls[0][2] == {}
    assert lib.calls[1][1][1] == {"name": "eth", "switch_id": str(SW2)}
    assert lib.calls[1][2] == {"expect_state": "Off"}


def test_add_nic_sends_adapter_kind_only_when_it_is_not_the_default() -> None:
    lib = RecordingLib()
    network.add_nic(VM, adapter_kind="synthetic", lib=lib)  # type: ignore[arg-type]
    network.add_nic(VM, name="pxe", adapter_kind="legacy", lib=lib)  # type: ignore[arg-type]
    assert lib.calls[0][1][1] == {}
    assert lib.calls[1][1][1] == {"name": "pxe", "adapter_kind": "legacy"}


def test_add_nic_sends_a_mac_address_only_when_one_is_given() -> None:
    lib = RecordingLib()
    network.add_nic(VM, lib=lib)  # type: ignore[arg-type]
    network.add_nic(VM, mac_address="00:15:5d:01:02:03", lib=lib)  # type: ignore[arg-type]
    assert lib.calls[0][1][1] == {}
    assert lib.calls[1][1][1] == {"mac_address": "00:15:5d:01:02:03"}


def test_a_nic_lists_its_kind_and_a_missing_kind_reads_as_synthetic() -> None:
    base = {"id": "i", "vm_id": str(VM), "name": "n", "switch_id": None}
    assert Nic.from_json({**base, "kind": "legacy"}).kind == "legacy"
    assert Nic.from_json(base).kind == "synthetic"
    assert Nic.from_json({**base, "kind": None}).kind == "synthetic"


def test_a_differencing_disk_ignores_the_size_and_names_its_parent() -> None:
    lib = RecordingLib()
    storage.create_vhd("c.vhdx", 50, kind="differencing", parent="p.vhdx", lib=lib)  # type: ignore[arg-type]
    storage.create_vhd("d.vhdx", 7, lib=lib)  # type: ignore[arg-type]
    assert lib.calls[0][1][0] == {
        "path": "c.vhdx",
        "size_gb": 0,
        "kind": "differencing",
        "parent_path": "p.vhdx",
    }
    assert lib.calls[1][1][0] == {"path": "d.vhdx", "size_gb": 7, "kind": "dynamic"}


def test_attach_disk_sends_optional_fields_only_when_given_and_keeps_zero_values() -> (
    None
):
    lib = RecordingLib()
    storage.attach_disk(VM, "a.vhdx", lib=lib)  # type: ignore[arg-type]
    storage.attach_disk(
        VM,
        "b.vhdx",
        create_size_gb=2,
        kind="fixed",
        controller="scsi",
        location=0,
        read_only=True,
        lib=lib,  # type: ignore[arg-type]
    )
    assert lib.calls[0][1][1] == {"path": "a.vhdx", "read_only": False}
    assert lib.calls[1][1][1] == {
        "path": "b.vhdx",
        "read_only": True,
        "create": {"size_gb": 2, "kind": "fixed"},
        "controller": "scsi",
        "location": 0,
    }


def test_detaching_a_disk_that_was_never_attached_is_refused_before_the_library() -> (
    None
):
    lib = RecordingLib()
    bare = Disk(
        id=None,
        vm_id=None,
        path="x",
        size_gb=None,
        kind=None,
        controller=None,
        location=None,
        read_only=False,
    )
    with pytest.raises(ValueError, match="not attached"):
        storage.detach_disk(VM, bare, lib=lib)  # type: ignore[arg-type]
    assert lib.calls == []


def test_detach_accepts_a_disk_or_its_id_and_passes_expect_state() -> None:
    lib = RecordingLib()
    attached = Disk(
        id="Microsoft:1\\2",
        vm_id=VM,
        path="x",
        size_gb=None,
        kind=None,
        controller=None,
        location=None,
        read_only=False,
    )
    storage.detach_disk(VM, attached, expect_state="Off", lib=lib)  # type: ignore[arg-type]
    storage.detach_disk(VM, "raw-id", lib=lib)  # type: ignore[arg-type]
    assert lib.calls[0] == (
        "vm_disk_detach",
        (str(VM), "Microsoft:1\\2"),
        {"expect_state": "Off"},
    )
    assert lib.calls[1] == ("vm_disk_detach", (str(VM), "raw-id"), {})


def test_create_vm_sends_secure_boot_only_when_chosen() -> None:
    lib = RecordingLib()
    vmconfig.create_vm("a", lib=lib)  # type: ignore[arg-type]
    vmconfig.create_vm(
        "b", generation=1, memory_mb=512, processors=1, secure_boot=False, lib=lib
    )  # type: ignore[arg-type]
    assert lib.calls[0][1][0] == {
        "name": "a",
        "generation": 2,
        "memory_mb": 2048,
        "processor_count": 2,
    }
    assert lib.calls[1][1][0] == {
        "name": "b",
        "generation": 1,
        "memory_mb": 512,
        "processor_count": 1,
        "secure_boot": False,
    }


def test_modify_vm_sends_exactly_the_named_settings_and_keeps_false_and_zero_distinct_from_unset() -> (
    None
):
    lib = RecordingLib()
    vmconfig.modify_vm(VM, secure_boot=False, lib=lib)  # type: ignore[arg-type]
    vmconfig.modify_vm(
        VM,
        memory_mb=4096,
        processors=4,
        secure_boot=True,
        secure_boot_template="MicrosoftUEFICertificateAuthority",
        enhanced_session_transport="hvsocket",
        expect_state="Off",
        lib=lib,  # type: ignore[arg-type]
    )
    assert lib.calls[0][1][1] == {"secure_boot": False}
    assert lib.calls[1][1][1] == {
        "memory_mb": 4096,
        "processors": 4,
        "secure_boot": True,
        "secure_boot_template": "MicrosoftUEFICertificateAuthority",
        "enhanced_session_transport": "hvsocket",
    }
    assert lib.calls[1][2] == {"expect_state": "Off"}


def test_modify_vm_sends_the_boot_fields_under_their_names_and_nothing_else() -> None:
    lib = RecordingLib()
    vmconfig.modify_vm(VM, network_boot_protocol="ipv6", lib=lib)  # type: ignore[arg-type]
    vmconfig.modify_vm(VM, boot_order=("network", "cd"), lib=lib)  # type: ignore[arg-type]
    vmconfig.modify_vm(VM, boot_order=[], lib=lib)  # type: ignore[arg-type]
    assert lib.calls[0][1][1] == {"network_boot_protocol": "ipv6"}
    assert lib.calls[1][1][1] == {"boot_order": ["network", "cd"]}
    # An empty list is a value, not "unset": the core refuses it, so the wrapper must send it.
    assert lib.calls[2][1][1] == {"boot_order": []}
