"""Real-host verification of the OpCatalog operations still marked `written` that scripts/verify-provision.ps1 does not
reach: internal and external switches, differencing disks, export then import, TPM, the secure boot template, get_thumbnail,
the two broker-only behaviours (the `expect_state` precondition and the `subscribe` event stream), and the network-boot
settings: the generation 1 boot order, the generation 2 network boot protocol and the legacy adapter.

Started by scripts/verify-written-ops.ps1, which does the safety work (rights check, scratch directory, cleanup by prefix);
do not run it by hand against a real host. `--dry-run` needs nothing: it lists the steps and prints what would be reported.

Every step ends PASS, FAIL or SKIP. The results JSON carries one entry per step and, from the table STEP_COVERS, which
OpCatalog statuses may be flipped to `verified` afterwards (only when every step that covers an operation passed, and the
cleanup was clean). Everything it creates is named PREFIX + run id + "-", and every change goes through an ownership check.
"""

from __future__ import annotations

import argparse
import base64
import dataclasses
import datetime
import json
import os
import pathlib
import queue
import re
import secrets
import sys
import threading
import time
import traceback
import urllib.parse
from collections.abc import Callable
from typing import Any

PREFIX = "hw-wo-"
HERE = pathlib.Path(__file__).resolve().parent
REPO = HERE.parent
CATALOG_CS = REPO / "src" / "HyperWard.Core" / "OpCatalog.cs"
PASS, FAIL, SKIP = "PASS", "FAIL", "SKIP"
GUID_RE = re.compile(r"^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$")
PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"


# ----------------------------------------------------------------------------------------------
# The step table. STEP_COVERS says which OpCatalog operations a step exercises; an operation may be
# flipped to verified only if every step that lists it passed.
# ----------------------------------------------------------------------------------------------
@dataclasses.dataclass(frozen=True)
class Step:
    id: str
    title: str
    covers: tuple[str, ...]
    needs: str = ""  # "", "broker", "external", "template"
    plan: str = ""


STEPS: tuple[Step, ...] = (
    Step(
        "X01",
        "internal switch",
        ("create_vswitch", "list_vswitches", "delete_vswitch"),
        plan="create an internal switch; Get-VMSwitch says Internal; exactly one host vEthernet adapter appears; list shows it; delete it; the adapter goes",
    ),
    Step(
        "X02",
        "external switch",
        ("create_vswitch", "delete_vswitch"),
        needs="external",
        plan="bind the one adapter the operator named (the host loses it until the switch is deleted); Get-VMSwitch says External on that adapter; delete it",
    ),
    Step(
        "X03",
        "differencing disk",
        ("create_vhd", "attach_vm_disk", "detach_vm_disk", "list_vm_disks"),
        plan="create a parent and a differencing child; Get-VHD says Differencing with that ParentPath; attach the child to a scratch VM; Get-VMHardDiskDrive agrees; detach",
    ),
    Step(
        "X04",
        "export then import",
        ("export_vm", "import_vm"),
        plan="export a scratch VM with a disk; import its definition; the imported VM has a new id, is Off and its disk is the exported copy",
    ),
    Step(
        "X05",
        "TPM",
        ("modify_vm",),
        plan="enable a TPM on a generation 2 scratch VM; Get-VMSecurity says TpmEnabled and a key protector exists; turning it off is refused",
    ),
    Step(
        "X06",
        "secure boot template",
        ("modify_vm",),
        needs="template",
        plan="set the template word the operator pinned; the firmware's template id equals the pinned id",
    ),
    Step(
        "X07",
        "get_thumbnail",
        ("get_thumbnail",),
        plan="start a scratch VM (no OS) for a moment; the thumbnail is a PNG within the limits; turn it off",
    ),
    Step(
        "X08",
        "expect_state mismatch",
        (),
        needs="broker",
        plan="vm_power and modify_vm with a wrong expect_state are INVALID_STATE and change nothing; the right one succeeds",
    ),
    Step(
        "X09",
        "subscribe event",
        ("subscribe",),
        needs="broker",
        plan="subscribe; start then turn off a scratch VM through another connection; the matching state events arrive",
    ),
    Step(
        "X10",
        "DVD drives",
        ("list_vm_dvd_drives", "add_vm_dvd_drive", "insert_vm_dvd", "eject_vm_dvd", "remove_vm_dvd_drive"),
        plan="add a DVD drive to a scratch VM; insert an ISO; eject it; remove the drive; list shows the drive before and not after",
    ),
    Step(
        "X11",
        "generation 1 boot order",
        ("modify_vm",),
        plan="on an Off generation 1 scratch VM put pxe first, then cd and ide; the WMI BootOrder array and Get-VMBios agree with each read-back; a network boot protocol is refused and changes nothing",
    ),
    Step(
        "X12",
        "generation 2 network boot protocol",
        ("modify_vm",),
        plan="on an Off generation 2 scratch VM set ipv6, then ipv4; the WMI NetworkBootPreferredProtocol and Get-VMFirmware agree with each read-back; a boot order is NOT_IMPLEMENTED and changes nothing",
    ),
    Step(
        "X13",
        "legacy adapter",
        ("add_vm_nic", "list_vm_nics", "remove_vm_nic"),
        plan="record the ResourceSubType of a legacy adapter made by Add-VMNetworkAdapter on a generation 1 scratch VM and remove it; add one through hyperward on a private switch; Get-VMNetworkAdapter says IsLegacy on that switch; remove it; a generation 2 VM refuses one",
    ),
    Step(
        "X14",
        "generation 2 boot sources (capture)",
        (),
        plan="give an Off generation 2 scratch VM a disk, a DVD drive and an adapter; record BootSourceOrder, each entry's firmware device path and the device Get-VMFirmware maps it to; nothing is reordered",
    ),
)
STEP_BY_ID = {s.id: s for s in STEPS}

# Parts of an operation that this harness cannot reach, so a flip also needs the named run to have passed.
ALSO_NEEDS: dict[str, str] = {
    "create_vhd": "scripts\\verify-provision.ps1 (dynamic disks, step 2)",
    "attach_vm_disk": "scripts\\verify-provision.ps1 (step 2); read_only stays NOT_IMPLEMENTED",
    "detach_vm_disk": "scripts\\verify-provision.ps1 (step 2)",
    "list_vm_disks": "scripts\\verify-provision.ps1 (step 2)",
    "modify_vm": "scripts\\verify-provision.ps1 (step 4: memory, processors, secure boot, transport)",
    "list_vswitches": "scripts\\verify-provision.ps1 (step 3)",
    "delete_vswitch": "scripts\\verify-provision.ps1 (step 3)",
    "create_vswitch": "scripts\\verify-provision.ps1 (step 3: private)",
    "export_vm": "scripts\\verify-provision.ps1 (step 5)",
}


# ----------------------------------------------------------------------------------------------
# Pure helpers (tested without Hyper-V)
# ----------------------------------------------------------------------------------------------
def new_run_id() -> str:
    return secrets.token_hex(4)


def run_prefix(run_id: str) -> str:
    """The name prefix of everything one run creates."""
    return f"{PREFIX}{run_id}-"


def is_owned(name: str, run_id: str) -> bool:
    return name.startswith(run_prefix(run_id))


def valid_run_id(run_id: str) -> bool:
    return re.fullmatch(r"[0-9a-f]{8}", run_id) is not None


def parse_op_statuses(cs_text: str) -> dict[str, str]:
    """Operation name to status word (`written`, `verified`, `not_implemented`) from OpCatalog.cs."""
    words = {
        "Verified": "verified",
        "Written": "written",
        "NotImplemented": "not_implemented",
    }
    found = re.findall(
        r'new\("([a-z_]+)",\s*[^,]+,\s*(?:true|false),\s*OpStatus\.(\w+)', cs_text
    )
    return {op: words[status] for op, status in found}


def load_op_statuses(path: pathlib.Path = CATALOG_CS) -> dict[str, str]:
    return parse_op_statuses(path.read_text(encoding="utf-8"))


def covering_steps(op: str) -> list[str]:
    return [s.id for s in STEPS if op in s.covers]


def covered_ops() -> list[str]:
    return sorted({op for s in STEPS for op in s.covers})


def classify(
    step_status: dict[str, str], op_status: dict[str, str], cleanup_clean: bool | None
) -> dict[str, dict[str, Any]]:
    """What may be flipped. For each covered operation currently `written`:
    flip (every covering step PASS, cleanup clean), partial (some PASS, none FAIL), blocked (a covering step FAIL),
    not_yet (nothing passed). A cleanup that is not known to be clean holds every flip back."""
    out: dict[str, dict[str, Any]] = {}
    for op in covered_ops():
        if op_status.get(op) != "written":
            continue
        ids = covering_steps(op)
        states = {i: step_status.get(i, SKIP) for i in ids}
        if any(v == FAIL for v in states.values()):
            verdict = "blocked"
        elif all(v == PASS for v in states.values()):
            verdict = "flip" if cleanup_clean is True else "hold"
        elif any(v == PASS for v in states.values()):
            verdict = "partial"
        else:
            verdict = "not_yet"
        entry: dict[str, Any] = {"verdict": verdict, "steps": states}
        if verdict in ("flip", "hold", "partial") and op in ALSO_NEEDS:
            entry["also_needs"] = ALSO_NEEDS[op]
        if verdict == "hold":
            entry["reason"] = "every step passed but the cleanup was not reported clean"
        out[op] = entry
    return out


def counts(steps: list[dict[str, Any]]) -> dict[str, int]:
    c = {PASS: 0, FAIL: 0, SKIP: 0}
    for s in steps:
        c[s["status"]] = c.get(s["status"], 0) + 1
    return c


def render_flip_report(flip: dict[str, dict[str, Any]]) -> list[str]:
    lines: list[str] = []
    ready = [op for op, e in flip.items() if e["verdict"] == "flip"]
    lines.append(
        "OpCatalog statuses that may now be flipped from written to verified (src/HyperWard.Core/OpCatalog.cs):"
    )
    if not ready:
        lines.append("  none")
    for op in ready:
        extra = (
            f"   (only if {flip[op]['also_needs']} also passed)"
            if "also_needs" in flip[op]
            else ""
        )
        lines.append(f"  {op}{extra}")
    for op, e in flip.items():
        if e["verdict"] == "partial":
            missing = [i for i, v in e["steps"].items() if v != PASS]
            lines.append(f"  not yet: {op} (steps not passed: {', '.join(missing)})")
        elif e["verdict"] == "blocked":
            bad = [i for i, v in e["steps"].items() if v == FAIL]
            lines.append(f"  BLOCKED: {op} (FAIL in {', '.join(bad)})")
        elif e["verdict"] == "hold":
            lines.append(f"  held back: {op} ({e['reason']})")
    return lines


# Msvm_VirtualSystemSettingData.BootOrder codes by hyperward's device word, and Get-VMBios's name for the same device. SCSI
# (code 4) has no Get-VMBios name, and X11 never names it.
BOOT_CODES: dict[str, int] = {"floppy": 0, "cd": 1, "ide": 2, "pxe": 3, "scsi": 4}
BIOS_NAMES: dict[str, str] = {
    "floppy": "Floppy",
    "cd": "CD",
    "ide": "IDE",
    "pxe": "LegacyNetworkAdapter",
}
# NetworkBootPreferredProtocol by word: the WMI value and Get-VMFirmware's name.
NETWORK_PROTOCOLS: dict[str, tuple[int, str]] = {
    "ipv4": (4096, "IPv4"),
    "ipv6": (4097, "IPv6"),
}


def merged_boot_order(current: list[str], requested: list[str]) -> list[str]:
    """The named devices first, then the others in their current order."""
    return requested + [d for d in current if d not in requested]


def png_info(data: bytes) -> tuple[int, int] | None:
    """Width and height from a PNG's IHDR, or None if the bytes are not a PNG."""
    if len(data) < 24 or not data.startswith(PNG_SIGNATURE) or data[12:16] != b"IHDR":
        return None
    return int.from_bytes(data[16:20], "big"), int.from_bytes(data[20:24], "big")


def normalize_guid(text: str) -> str:
    return text.strip().strip("{}").lower()


def find_state_event(
    events: list[dict[str, Any]], vm_id: str, state: str
) -> dict[str, Any] | None:
    want = vm_id.lower()
    for e in events:
        if (
            e.get("event") == "vm"
            and e.get("change") == "state"
            and str(e.get("vm", "")).lower() == want
            and e.get("state") == state
        ):
            return e
    return None


def snapshot_has(snapshot: list[dict[str, Any]], vm_id: str) -> bool:
    return any(str(v.get("id", "")).lower() == vm_id.lower() for v in snapshot)


def new_adapters(before: list[str], after: list[str], switch_name: str) -> list[str]:
    """Host adapters that appeared, as `vEthernet (name)` for the switch named."""
    # Hyper-V also adds a hidden `vSwitch (name)` adapter, which is not the host's connection.
    appeared = [a for a in after if a not in before and a.startswith("vEthernet (")]
    return [a for a in appeared if switch_name.lower() in a.lower()]


def policy_environment(
    scratch: str, external_adapter: str | None, template: tuple[str, str] | None
) -> dict[str, str]:
    """The DLL's policy for one run: the scratch directory only, internal switches, and external only for the one adapter."""
    switches = "private,internal"
    if external_adapter:
        switches += ",external,adapter:" + urllib.parse.quote(external_adapter, safe="")
    
    # Create a separate export root that doesn't overlap the attach root
    scratch_path = pathlib.Path(scratch)
    export_root = scratch_path.parent / f"{scratch_path.name}-export"
    if scratch_path.is_dir():
        export_root.mkdir(exist_ok=True)
    
    env = {
        "HYPERWARD_POLICY": "read,operate,provision,destructive",
        "HYPERWARD_POLICY_PATHS": scratch,
        "HYPERWARD_POLICY_EXPORT_PATHS": str(export_root),
        "HYPERWARD_POLICY_LIMITS": "memory_mb=2048,processors=4,vms=1000,disk_gb=4,allow_tpm=1",
        "HYPERWARD_POLICY_SWITCHES": switches,
    }
    if template:
        env["HYPERWARD_SECURE_BOOT_TEMPLATES"] = f"{template[0]}={template[1]}"
    return env


def now() -> str:
    return datetime.datetime.now(datetime.UTC).isoformat(timespec="seconds")


class Skip(Exception):
    """A step that cannot run; the message says why."""


class CheckFailed(Exception):
    """The host reported something other than what the step asserts."""


# ----------------------------------------------------------------------------------------------
# The runner
# ----------------------------------------------------------------------------------------------
class Run:
    def __init__(
        self,
        scratch: pathlib.Path,
        run_id: str,
        *,
        external_adapter: str | None,
        template: tuple[str, str] | None,
    ) -> None:
        # imported here so that the pure helpers and --dry-run need neither the DLL nor Hyper-V
        sys.path.insert(0, str(REPO / "python"))
        sys.path.insert(0, str(HERE))
        import hyperward
        import verify_provision as vp
        from hyperward import broker as broker_module

        self.hw = hyperward
        self.vp = vp
        self.broker_module = broker_module
        self.scratch = scratch
        self.rid = run_id
        self.external_adapter = external_adapter
        self.template = template
        self.lib = broker_module.from_environment() or hyperward.load()
        self.broker = isinstance(self.lib, broker_module.BrokerLibrary)
        self.vms: dict[str, str] = {}
        self.switches: dict[str, str] = {}
        self.results: list[dict[str, Any]] = []

    # --- naming and ownership ---------------------------------------------------------------
    def n(self, suffix: str) -> str:
        return f"{run_prefix(self.rid)}{suffix}"

    def disk(self, name: str) -> str:
        return str(self.scratch / f"{name}.vhdx")

    def own_vm(self, vm_id: Any) -> str:
        key = str(vm_id)
        if key not in self.vms:
            raise RuntimeError(f"refusing: VM {key} was not created in this run")
        return key

    def own_switch(self, switch_id: Any) -> str:
        key = str(switch_id)
        if key not in self.switches:
            raise RuntimeError(f"refusing: switch {key} was not created in this run")
        return key

    def mk_vm(self, suffix: str, **kwargs: Any) -> Any:
        info = self.hw.create_vm(self.n(suffix), lib=self.lib, **kwargs)
        assert is_owned(info.name, self.rid)
        self.vms[str(info.id)] = info.name
        return info

    def mk_switch(self, suffix: str, **kwargs: Any) -> Any:
        sw = self.hw.create_switch(self.n(suffix), lib=self.lib, **kwargs)
        assert is_owned(sw.name, self.rid)
        self.switches[str(sw.id)] = sw.name
        return sw

    def state_of(self, vm_id: str) -> str | None:
        found = self.vp.oracle_vm(self.own_vm(vm_id))
        return found["State"] if found else None

    def power(self, vm_id: str, action: str) -> None:
        self.hw.power(self.own_vm(vm_id), action, lib=self.lib)

    def wait_state(self, vm_id: str, want: str, seconds: int = 60) -> bool:
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            if self.state_of(vm_id) == want:
                return True
            time.sleep(1)
        return False

    def expect(self, code: Any, fn: Callable[[], Any]) -> str:
        try:
            fn()
        except self.hw.HyperWardError as e:
            if e.code == code:
                return e.message
            raise
        raise CheckFailed(f"expected {code.name}, the call succeeded")

    # --- one step ---------------------------------------------------------------------------
    def step(self, step: Step, fn: Callable[[], Any]) -> None:
        started = time.monotonic()
        entry: dict[str, Any] = {
            "id": step.id,
            "title": step.title,
            "covers": list(step.covers),
            "status": PASS,
            "error": None,
            "detail": None,
            "seconds": None,
        }
        try:
            if step.needs == "broker" and not self.broker:
                raise Skip(
                    "broker only: run with -BrokerPipe (the DLL has no connection to push events on and no expect_state)"
                )
            if step.needs == "external" and not self.external_adapter:
                raise Skip(
                    "external switches are skipped unless -SkipExternal:$false and -ExternalAdapter name one"
                )
            if step.needs == "template" and not self.template:
                raise Skip(
                    "pass -SecureBootTemplateId (the id this host's Hyper-V Manager VM reports) to pin and check a template"
                )
            entry["detail"] = fn()
        except Skip as e:
            entry.update(status=SKIP, error={"code": None, "message": str(e)})
        except self.hw.HyperWardError as e:
            entry.update(status=FAIL, error={"code": e.code.name, "message": e.message})
        except CheckFailed as e:
            entry.update(status=FAIL, error={"code": "CHECK", "message": str(e)})
        except Exception as e:  # a harness bug is a FAIL with a trace, never a crash that skips the later steps
            entry.update(
                status=FAIL,
                error={
                    "code": "HARNESS",
                    "message": f"{type(e).__name__}: {e}",
                    "trace": traceback.format_exc(limit=6),
                },
            )
        entry["seconds"] = round(time.monotonic() - started, 1)
        self.results.append(entry)
        why = f"  [{entry['error']['message']}]" if entry["error"] else ""
        print(f"{entry['status']:<6}{step.id}  {step.title}{why}", flush=True)

    # --- the steps ----------------------------------------------------------------------------
    def x01(self) -> Any:
        vp, hw = self.vp, self.hw
        before = vp.oracle_host_adapters()
        sw = self.mk_switch("int", type="internal")
        seen = vp.oracle_switch(str(sw.id))
        if not seen:
            raise CheckFailed("Get-VMSwitch does not find the new switch")
        after = vp.oracle_host_adapters()
        appeared = new_adapters(before, after, sw.name)
        if seen["SwitchType"] != "Internal":
            raise CheckFailed(
                f"Get-VMSwitch SwitchType is {seen['SwitchType']!r}, expected Internal"
            )
        if len(appeared) != 1:
            raise CheckFailed(
                f"expected exactly one host vEthernet adapter for the switch, saw {appeared!r} (all new: {[a for a in after if a not in before]!r})"
            )
        listed = [s for s in hw.list_switches(lib=self.lib) if str(s.id) == str(sw.id)]
        if len(listed) != 1:
            raise CheckFailed("list_switches does not list the new switch")
        hw.delete_switch(self.own_switch(sw.id), lib=self.lib)
        if vp.oracle_switch(str(sw.id)):
            raise CheckFailed("the switch is still there after delete_switch")
        gone = [a for a in vp.oracle_host_adapters() if a in appeared]
        return {
            "switch": sw.name,
            "reported_type": sw.type,
            "listed_type": listed[0].type,
            "host_adapter": appeared[0],
            "host_adapter_removed_with_switch": not gone,
        }

    def x02(self) -> Any:
        vp, hw = self.vp, self.hw
        assert self.external_adapter
        sw = self.mk_switch("ext", type="external", adapter=self.external_adapter)
        seen = vp.ps_list(
            f"Get-VMSwitch -Id {vp.q(str(sw.id))} | ForEach-Object {{ [pscustomobject]@{{ SwitchType=$_.SwitchType.ToString(); AllowManagementOS=[bool]$_.AllowManagementOS; Adapter=$_.NetAdapterInterfaceDescription }} }}"
        )
        if not seen:
            raise CheckFailed("Get-VMSwitch does not find the new switch")
        info = seen[0]
        detail = {"switch": sw.name, "reported_type": sw.type, "oracle": info}
        problems = []
        if info["SwitchType"] != "External":
            problems.append(f"SwitchType is {info['SwitchType']!r}, expected External")
        wanted = vp.ps_list(
            f"Get-NetAdapter -Name {vp.q(self.external_adapter)} | ForEach-Object {{ $_.InterfaceDescription }}"
        )
        if wanted and info.get("Adapter") not in wanted:
            problems.append(
                f"bound adapter is {info.get('Adapter')!r}, the operator named {wanted!r}"
            )
        hw.delete_switch(self.own_switch(sw.id), lib=self.lib)
        if vp.oracle_switch(str(sw.id)):
            problems.append("the switch is still there after delete_switch")
        if problems:
            raise CheckFailed("; ".join(problems))
        return detail

    def x03(self) -> Any:
        vp, hw = self.vp, self.hw
        parent, child = self.disk("parent"), self.disk("child")
        hw.create_vhd(parent, 1, kind="dynamic", lib=self.lib)
        made = hw.create_vhd(child, 1, kind="differencing", parent=parent, lib=self.lib)
        seen = vp.oracle_vhd(child)
        if not seen:
            raise CheckFailed("the differencing disk file is not there")
        same = [
            ("type", "Differencing", seen["VhdType"]),
            (
                "parent",
                vp.norm_path(parent),
                vp.norm_path(seen.get("ParentPath") or ""),
            ),
        ]
        bad = [f"{k}: expected {a!r}, Get-VHD {b!r}" for k, a, b in same if a != b]
        if bad:
            raise CheckFailed("; ".join(bad))
        self.expect(
            hw.ErrorCode.NOT_FOUND,
            lambda: hw.create_vhd(
                self.disk("orphan"),
                1,
                kind="differencing",
                parent=self.disk("nothing"),
                lib=self.lib,
            ),
        )
        if os.path.exists(self.disk("orphan")):
            raise CheckFailed("a refused differencing disk left a file behind")
        vm = self.mk_vm("diff", generation=2, memory_mb=512, processors=1)
        disk = hw.attach_disk(vm.id, child, lib=self.lib)
        drives = vp.oracle_drives(str(vm.id))
        if [vp.norm_path(d["Path"]) for d in drives] != [vp.norm_path(child)]:
            raise CheckFailed(f"Get-VMHardDiskDrive reports {drives!r}")
        listed = hw.list_disks(vm.id, lib=self.lib)
        if len(listed) != 1:
            raise CheckFailed(f"list_disks reports {len(listed)} disks")
        hw.detach_disk(vm.id, disk, lib=self.lib)
        if vp.oracle_drives(str(vm.id)):
            raise CheckFailed("the drive is still attached after detach_disk")
        if not os.path.exists(child):
            raise CheckFailed("detach_disk removed the file")
        return {
            "created": made.kind,
            "oracle": seen,
            "attached_as": {"controller": disk.controller, "location": disk.location},
        }

    def x04(self) -> Any:
        vp, hw = self.vp, self.hw
        src = self.mk_vm("exp", generation=2, memory_mb=512, processors=1)
        hw.attach_disk(src.id, self.disk("exp"), create_size_gb=1, lib=self.lib)
        
        # Use the export root (sibling to scratch) for exports
        scratch_path = pathlib.Path(self.scratch)
        export_root = scratch_path.parent / f"{scratch_path.name}-export"
        export_root.mkdir(exist_ok=True)
        target = str(export_root / "export")
        
        info = hw.export_vm(src.id, target, lib=self.lib)
        definitions = sorted(pathlib.Path(target).rglob("*.xml")) + sorted(
            pathlib.Path(target).rglob("*.vmcx")
        )
        disks = sorted(pathlib.Path(target).rglob("*.vhdx"))
        if not definitions or not disks:
            raise CheckFailed(
                f"the export directory holds {len(definitions)} definitions and {len(disks)} disks"
            )
        # The definition names the source's own disk, not the exported copy, and a disk attached to another VM is refused,
        # so the source goes first. Its disk file stays.
        hw.delete_vm(self.own_vm(src.id), confirm_name=src.name, lib=self.lib)
        imported = hw.import_vm(str(definitions[0]), lib=self.lib)
        self.vms[str(imported.id)] = (
            imported.name
        )  # registered at once, so cleanup and the checks see it
        if not is_owned(imported.name, self.rid):
            raise CheckFailed(
                f"the imported VM is named {imported.name!r}, which does not carry this run's prefix; it was left alone"
            )
        seen = vp.oracle_vm(str(imported.id))
        if not seen:
            raise CheckFailed("Get-VM does not find the imported VM")
        problems = []
        if str(imported.id) == str(src.id):
            problems.append("the imported VM has the source's id")
        if seen["State"] != "Off":
            problems.append(f"imported VM state is {seen['State']}")
        drives = vp.oracle_drives(str(imported.id))
        if len(drives) != 1 or vp.norm_path(drives[0]["Path"]) != vp.norm_path(self.disk("exp")):
            problems.append(
                f"imported VM drives {[d['Path'] for d in drives]!r} are not the source's disk {self.disk('exp')!r}"
            )
        if problems:
            raise CheckFailed("; ".join(problems))
        return {
            "export": {
                "copied_storage": info.copied_storage,
                "definition": definitions[0].name,
                "disks": [d.name for d in disks],
            },
            "imported": {
                "name": imported.name,
                "id": str(imported.id),
                "new_id": str(imported.id) != str(src.id),
            },
        }

    def x05(self) -> Any:
        vp, hw = self.vp, self.hw
        # This step can disrupt Hyper-V management on a real host.
        if os.environ.get("HYPERWARD_VERIFY_TPM") != "1":
            raise Skip("TPM step is off: it can disrupt Hyper-V management. Set HYPERWARD_VERIFY_TPM=1 to run it anyway.")
        vm = self.mk_vm("tpm", generation=2, memory_mb=512, processors=1)
        self.lib.vm_modify(str(self.own_vm(vm.id)), {"tpm": True})
        seen = vp.ps_json(
            f"& {{ $v = Get-VM -Id {vp.q(str(vm.id))}; [pscustomobject]@{{ Tpm=[bool](Get-VMSecurity -VM $v).TpmEnabled; Protector=@(Get-VMKeyProtector -VM $v).Length }} }}"
        )
        if seen["Tpm"] is not True or not seen["Protector"]:
            raise CheckFailed(f"Get-VMSecurity / Get-VMKeyProtector report {seen!r}")
        refusal = None
        try:
            self.lib.vm_modify(str(vm.id), {"tpm": False})
        except hw.HyperWardError as e:
            refusal = f"{e.code.name}: {e.message}"
        if refusal is None:
            raise CheckFailed(
                "turning the TPM off was accepted; it is documented as refused"
            )
        still = vp.ps_json(
            f"[pscustomobject]@{{ Tpm=[bool](Get-VMSecurity -VM (Get-VM -Id {vp.q(str(vm.id))})).TpmEnabled }}"
        )
        if still["Tpm"] is not True:
            raise CheckFailed("the refused turn-off left the TPM disabled")
        return {"oracle": seen, "turn_off_refused_with": refusal}

    def x06(self) -> Any:
        vp, hw = self.vp, self.hw
        assert self.template
        word, tid = self.template
        vm = self.mk_vm("tpl", generation=2, memory_mb=512, processors=1)
        read = lambda: vp.ps_json(  # noqa: E731
            "& { $s = Get-CimInstance -Namespace root\\virtualization\\v2 -ClassName Msvm_VirtualSystemSettingData"
            f" | Where-Object {{ $_.VirtualSystemIdentifier -eq {vp.q(str(vm.id))} -and $_.VirtualSystemType -eq 'Microsoft:Hyper-V:System:Realized' }};"
            " [pscustomobject]@{ TemplateId=[string]$s.SecureBootTemplateId } }"
        )
        before = read()["TemplateId"]
        after_settings = hw.modify_vm(vm.id, secure_boot_template=word, lib=self.lib)
        after = read()["TemplateId"]
        problems = []
        if normalize_guid(after) != normalize_guid(tid):
            problems.append(
                f"Hyper-V reports template id {after!r}, the pinned id for {word!r} is {tid!r}"
            )
        if after_settings.secure_boot_template != word:
            problems.append(
                f"hyperward reports {after_settings.secure_boot_template!r}, expected {word!r}"
            )
        if normalize_guid(before) == normalize_guid(tid):
            problems.append(
                "the VM already had the pinned template, so this proves nothing: pick a word whose id differs from the default"
            )
        if problems:
            raise CheckFailed("; ".join(problems))
        return {"word": word, "id_before": before, "id_after": after}

    def x07(self) -> Any:
        hw = self.hw
        vm = self.mk_vm("thumb", generation=2, memory_mb=512, processors=1)
        vid = str(self.own_vm(vm.id))
        on_off = None
        try:
            hw.get_thumbnail(vid, lib=self.lib)
            on_off = "a thumbnail of an Off VM was returned"
        except hw.HyperWardError as e:
            on_off = f"an Off VM: {e.code.name}: {e.message}"
        try:
            self.power(vid, "start")
            if not self.wait_state(vid, "Running"):
                raise CheckFailed("the scratch VM did not reach Running in 60 s")
            time.sleep(3)
            thumb = hw.get_thumbnail(vid, 320, 240, lib=self.lib)
            png = base64.b64decode(thumb.data, validate=True)
            size = png_info(png)
            if size is None:
                raise CheckFailed("the thumbnail is not a PNG")
            if size != (thumb.width, thumb.height):
                raise CheckFailed(
                    f"the PNG header says {size}, the reply says {(thumb.width, thumb.height)}"
                )
            small = hw.get_thumbnail(vid, 64, 48, lib=self.lib)
            return {
                "off_vm": on_off,
                "running": {
                    "width": thumb.width,
                    "height": thumb.height,
                    "bytes": len(png),
                },
                "requested_64x48_got": [small.width, small.height],
            }
        finally:
            try:
                self.power(vid, "turn_off")
            except Exception:  # the final cleanup turns it off again
                pass

    def x08(self) -> Any:
        hw, vp = self.hw, self.vp
        vm = self.mk_vm("exp-state", generation=2, memory_mb=512, processors=1)
        vid = str(self.own_vm(vm.id))
        call = (
            self.lib._request
        )  # the typed API has no expect_state; the broker's envelope does
        notes: dict[str, Any] = {}
        notes["power_mismatch"] = self.expect(
            hw.ErrorCode.INVALID_STATE,
            lambda: call("vm_power", vm=vid, action="start", expect_state="Running"),
        )
        if self.state_of(vid) != "Off":
            raise CheckFailed(
                "a refused start with the wrong expect_state changed the VM's state"
            )
        notes["modify_mismatch"] = self.expect(
            hw.ErrorCode.INVALID_STATE,
            lambda: call(
                "modify_vm", vm=vid, request={"memory_mb": 1024}, expect_state="Running"
            ),
        )
        seen = vp.oracle_vm(vid)
        if not seen or seen["MemoryStartupMB"] != 512:
            raise CheckFailed(f"a refused modify_vm changed the VM: {seen!r}")
        try:
            call("vm_power", vm=vid, action="start", expect_state="Off")
            if not self.wait_state(vid, "Running"):
                raise CheckFailed(
                    "start with the right expect_state did not reach Running"
                )
            call("vm_power", vm=vid, action="turn_off", expect_state="Running")
            if not self.wait_state(vid, "Off"):
                raise CheckFailed(
                    "turn_off with the right expect_state did not reach Off"
                )
        finally:
            try:
                self.power(vid, "turn_off")
            except Exception:
                pass
        return notes

    def x09(self) -> Any:
        vm = self.mk_vm("sub", generation=2, memory_mb=512, processors=1)
        vid = str(self.own_vm(vm.id))
        pipe = os.environ["HYPERWARD_BROKER_PIPE"].strip()
        transport = self.broker_module.PipeTransport(pipe)
        events: list[dict[str, Any]] = []
        lines: queue.Queue[dict[str, Any] | None] = queue.Queue()
        try:
            reply = transport.call({"op": "subscribe"})
            if reply.get("ok") is not True:
                raise CheckFailed(f"subscribe was refused: {reply!r}")
            snapshot = reply["result"]["vms"]
            if not snapshot_has(snapshot, vid):
                raise CheckFailed("the snapshot does not contain the scratch VM")

            def reader() -> None:
                try:
                    while True:
                        while b"\n" not in transport._buffer:
                            chunk = transport._file.read(65536)
                            if not chunk:
                                lines.put(None)
                                return
                            transport._buffer += chunk
                        line, _, transport._buffer = transport._buffer.partition(b"\n")
                        lines.put(json.loads(line))
                except Exception:
                    lines.put(None)

            threading.Thread(target=reader, daemon=True).start()

            def wait_for(state: str, seconds: int = 30) -> dict[str, Any] | None:
                end = time.monotonic() + seconds
                while time.monotonic() < end:
                    hit = find_state_event(events, vid, state)
                    if hit:
                        return hit
                    try:
                        item = lines.get(timeout=1)
                    except queue.Empty:
                        continue
                    if item is None:
                        return None
                    events.append(item)
                return find_state_event(events, vid, state)

            self.power(vid, "start")
            running = wait_for("Running")
            if not running:
                raise CheckFailed(
                    f"no state event for Running within 30 s; saw {events!r}"
                )
            self.power(vid, "turn_off")
            off = wait_for("Off")
            if not off:
                raise CheckFailed(f"no state event for Off within 30 s; saw {events!r}")
            return {
                "poll_ms": reply["result"].get("poll_ms"),
                "running_event": running,
                "off_event": off,
                "events_seen": len(events),
            }
        finally:
            transport.close()

    def x10(self) -> Any:
        vp, hw = self.vp, self.hw
        vm = self.mk_vm("dvd", generation=2, memory_mb=512, processors=1)
        vid = str(self.own_vm(vm.id))
        
        # Create a test ISO file in the scratch directory
        iso_path = str(self.scratch / "test-dvd.iso")
        # Create a minimal ISO file (at least 1 sector of 2048 bytes)
        with open(iso_path, "wb") as f:
            f.write(b"\0" * 2048)
        
        try:
            # List DVD drives before adding one
            drives_before = hw.list_dvd_drives(vid, lib=self.lib)
            
            # Add a DVD drive
            drive = hw.add_dvd_drive(vid, lib=self.lib)
            drive_id = str(drive.id)
            
            # List DVD drives after adding
            drives_after_add = hw.list_dvd_drives(vid, lib=self.lib)
            if len(drives_after_add) != len(drives_before) + 1:
                raise CheckFailed(
                    f"expected {len(drives_before) + 1} drives after adding, got {len(drives_after_add)}"
                )
            
            # Insert the ISO
            hw.insert_dvd(vid, drive_id, iso_path, lib=self.lib)
            
            # List to verify the ISO is in the drive
            drives_with_iso = hw.list_dvd_drives(vid, lib=self.lib)
            target_drive = next((d for d in drives_with_iso if str(d.id) == drive_id), None)
            if target_drive is None:
                raise CheckFailed(f"cannot find drive {drive_id} in the list")
            if target_drive.iso_path != iso_path:
                raise CheckFailed(
                    f"expected ISO {iso_path}, got {target_drive.iso_path}"
                )
            
            # Eject the ISO
            hw.eject_dvd(vid, drive_id, lib=self.lib)
            
            # List to verify the drive is empty
            drives_after_eject = hw.list_dvd_drives(vid, lib=self.lib)
            target_drive = next((d for d in drives_after_eject if str(d.id) == drive_id), None)
            if target_drive is None:
                raise CheckFailed(f"cannot find drive {drive_id} after eject")
            if target_drive.iso_path is not None:
                raise CheckFailed(
                    f"expected no ISO after eject, got {target_drive.iso_path}"
                )
            
            # Remove the DVD drive
            hw.remove_dvd_drive(vid, drive_id, lib=self.lib)
            
            # List to verify the drive is gone
            drives_after_remove = hw.list_dvd_drives(vid, lib=self.lib)
            if len(drives_after_remove) != len(drives_before):
                raise CheckFailed(
                    f"expected {len(drives_before)} drives after removal, got {len(drives_after_remove)}"
                )
            
            return {
                "drive_added": drive_id,
                "iso_path": iso_path,
                "drives_before": len(drives_before),
                "drives_after_add": len(drives_after_add),
                "drives_after_remove": len(drives_after_remove),
            }
        finally:
            # Clean up the test ISO
            if os.path.exists(iso_path):
                try:
                    os.unlink(iso_path)
                except Exception:
                    pass

    # --- boot settings and the legacy adapter -------------------------------------------------
    def firmware_settings(self, vm_id: str) -> dict[str, Any]:
        """The boot properties of the realized setting data, read without hyperward."""
        vp = self.vp
        return vp.ps_json(
            "& { $s = Get-CimInstance -Namespace root\\virtualization\\v2 -ClassName Msvm_VirtualSystemSettingData"
            f" | Where-Object {{ $_.VirtualSystemIdentifier -eq {vp.q(self.own_vm(vm_id))} -and $_.VirtualSystemType -eq 'Microsoft:Hyper-V:System:Realized' }};"
            " if (-not $s) { throw 'no realized setting data for the VM' };"
            " [pscustomobject]@{ BootOrder=@($s.BootOrder | Where-Object { $null -ne $_ } | ForEach-Object { [int]$_ });"
            " NetworkBootPreferredProtocol=$s.NetworkBootPreferredProtocol } }"
        )

    def legacy_view(self, vm_id: str) -> list[dict[str, Any]]:
        vp = self.vp
        return vp.ps_list(
            f"Get-VM -Id {vp.q(self.own_vm(vm_id))} | Get-VMNetworkAdapter | ForEach-Object {{ [pscustomobject]@{{ Name=$_.Name; IsLegacy=[bool]$_.IsLegacy; SwitchName=$_.SwitchName; MacAddress=$_.MacAddress }} }}"
        )

    def x11(self) -> Any:
        vp, hw = self.vp, self.hw
        vm = self.mk_vm("boot1", generation=1, memory_mb=512, processors=1)
        vid = str(self.own_vm(vm.id))
        start = hw.get_vm_settings(vid, lib=self.lib).boot_order
        if start is None or sorted(start) != sorted(BIOS_NAMES):
            raise CheckFailed(
                f"a new generation 1 VM reports boot_order {start!r}, expected floppy, cd, ide and pxe in some order"
            )
        current = list(start)
        raw = self.firmware_settings(vid)
        if raw["BootOrder"] != [BOOT_CODES[d] for d in current]:
            raise CheckFailed(
                f"boot_order reads {current!r}, the WMI BootOrder is {raw['BootOrder']!r}"
            )
        changes = []
        for requested in (["pxe"], ["cd", "ide"]):
            want = merged_boot_order(current, requested)
            returned = hw.modify_vm(vid, boot_order=requested, lib=self.lib).boot_order
            again = hw.get_vm_settings(vid, lib=self.lib).boot_order
            raw = self.firmware_settings(vid)
            bios = vp.ps_list(
                f"(Get-VMBios -VM (Get-VM -Id {vp.q(vid)})).StartupOrder | ForEach-Object {{ $_.ToString() }}"
            )
            same = [
                ("modify_vm", want, list(returned or ())),
                ("get_vm_settings", want, list(again or ())),
                ("WMI BootOrder", [BOOT_CODES[d] for d in want], raw["BootOrder"]),
                ("Get-VMBios StartupOrder", [BIOS_NAMES[d] for d in want], bios),
                ("state", "Off", self.state_of(vid)),
            ]
            bad = [f"{k}: expected {a!r}, got {b!r}" for k, a, b in same if a != b]
            if bad:
                raise CheckFailed(f"boot_order {requested!r}: " + "; ".join(bad))
            changes.append(
                {"requested": requested, "order": want, "wmi": raw, "bios": bios}
            )
            current = want
        before = self.firmware_settings(vid)
        refused = self.expect(
            hw.ErrorCode.INVALID_ARGUMENT,
            lambda: hw.modify_vm(vid, network_boot_protocol="ipv6", lib=self.lib),
        )
        if self.firmware_settings(vid) != before:
            raise CheckFailed("a refused network_boot_protocol changed the VM")
        return {"start": list(start), "changes": changes, "protocol_refused": refused}

    def x12(self) -> Any:
        vp, hw = self.vp, self.hw
        vm = self.mk_vm("netboot", generation=2, memory_mb=512, processors=1)
        vid = str(self.own_vm(vm.id))
        start = {
            "hyperward": hw.get_vm_settings(vid, lib=self.lib).network_boot_protocol,
            "wmi": self.firmware_settings(vid),
        }
        changes = []
        # ipv6 first: ipv4 is what a new VM is expected to have, so writing it first could prove nothing.
        for word in ("ipv6", "ipv4"):
            code, label = NETWORK_PROTOCOLS[word]
            returned = hw.modify_vm(vid, network_boot_protocol=word, lib=self.lib)
            again = hw.get_vm_settings(vid, lib=self.lib)
            raw = self.firmware_settings(vid)
            shown = vp.ps_list(
                f"(Get-VMFirmware -VM (Get-VM -Id {vp.q(vid)})).PreferredNetworkBootProtocol | ForEach-Object {{ $_.ToString() }}"
            )
            same = [
                ("modify_vm", word, returned.network_boot_protocol),
                ("get_vm_settings", word, again.network_boot_protocol),
                (
                    "WMI NetworkBootPreferredProtocol",
                    code,
                    raw["NetworkBootPreferredProtocol"],
                ),
                ("Get-VMFirmware", [label], shown),
                ("state", "Off", self.state_of(vid)),
            ]
            bad = [f"{k}: expected {a!r}, got {b!r}" for k, a, b in same if a != b]
            if bad:
                raise CheckFailed(f"network_boot_protocol {word}: " + "; ".join(bad))
            changes.append({"set": word, "wmi": raw, "firmware": shown})
        before = self.firmware_settings(vid)
        refused = self.expect(
            hw.ErrorCode.NOT_IMPLEMENTED,
            lambda: hw.modify_vm(vid, boot_order=["pxe"], lib=self.lib),
        )
        if self.firmware_settings(vid) != before:
            raise CheckFailed("a refused boot_order changed the VM")
        return {"start": start, "changes": changes, "boot_order_refused": refused}

    def x13(self) -> Any:
        vp, hw = self.vp, self.hw
        switch = self.mk_switch("legacy")
        self.own_switch(switch.id)
        vm = self.mk_vm("legacy", generation=1, memory_mb=512, processors=1)
        vid = str(self.own_vm(vm.id))
        emulated = "Msvm_EmulatedEthernetPortSettingData"
        # Hyper-V's own legacy adapter first, so that the run has the real ResourceSubType even if hyperward's add is refused.
        vp.ps(
            f"Add-VMNetworkAdapter -VM (Get-VM -Id {vp.q(vid)} -ErrorAction Stop) -Name 'reference' -IsLegacy $true -ErrorAction Stop"
        )
        reference = [r["ResourceSubType"] for r in vp.oracle_cim_rasd(vid, emulated)]
        vp.ps(
            f"Get-VMNetworkAdapter -VM (Get-VM -Id {vp.q(vid)} -ErrorAction Stop) -Name 'reference' | Remove-VMNetworkAdapter -ErrorAction Stop"
        )
        if self.legacy_view(vid):
            raise CheckFailed("the reference adapter was not removed")
        try:
            nic = hw.add_nic(
                vid,
                name="legacy",
                switch=switch,
                adapter_kind="legacy",
                lib=self.lib,
            )
        except hw.HyperWardError as e:
            raise CheckFailed(
                f"add_nic legacy: {e.code.name}: {e.message}; Add-VMNetworkAdapter -IsLegacy made ResourceSubType {reference!r}"
            ) from e
        seen = self.legacy_view(vid)
        rows = vp.oracle_cim_rasd(vid, emulated)
        listed = hw.list_nics(vid, lib=self.lib)
        same = [
            ("add_nic kind", "legacy", nic.kind),
            (
                "list_nics",
                [("legacy", str(switch.id))],
                [(n.kind, str(n.switch_id)) for n in listed],
            ),
            (
                "Get-VMNetworkAdapter",
                [("legacy", True, switch.name)],
                [(a["Name"], a["IsLegacy"], a["SwitchName"]) for a in seen],
            ),
            ("emulated port settings", 1, len(rows)),
        ]
        bad = [f"{k}: expected {a!r}, got {b!r}" for k, a, b in same if a != b]
        if bad:
            raise CheckFailed(
                "; ".join(bad) + f"; reference ResourceSubType {reference!r}"
            )
        hw.remove_nic(vid, nic, lib=self.lib)
        connections = vp.oracle_cim_rasd(vid, "Msvm_EthernetPortAllocationSettingData")
        if self.legacy_view(vid) or vp.oracle_cim_rasd(vid, emulated) or connections:
            raise CheckFailed(
                f"after remove_nic an adapter or its connection setting is left: {connections!r}"
            )
        second = self.mk_vm("legacy-g2", generation=2, memory_mb=512, processors=1)
        gid = str(self.own_vm(second.id))
        refused = self.expect(
            hw.ErrorCode.INVALID_ARGUMENT,
            lambda: hw.add_nic(gid, adapter_kind="legacy", lib=self.lib),
        )
        if self.legacy_view(gid):
            raise CheckFailed(
                "a refused legacy adapter was added to the generation 2 VM"
            )
        hw.delete_switch(self.own_switch(switch.id), lib=self.lib)
        return {
            "reference_resource_subtype": reference,
            "hyperward_port_settings": rows,
            "mac": seen[0]["MacAddress"],
            "generation_2_refused": refused,
        }

    def x14(self) -> Any:
        vp, hw = self.vp, self.hw
        vm = self.mk_vm("sources", generation=2, memory_mb=512, processors=1)
        vid = str(self.own_vm(vm.id))
        hw.attach_disk(vid, self.disk("sources"), create_size_gb=1, lib=self.lib)
        hw.add_dvd_drive(vid, lib=self.lib)
        hw.add_nic(vid, name="sources", lib=self.lib)
        cmdlet = vp.ps_list(
            f"(Get-VMFirmware -VM (Get-VM -Id {vp.q(vid)})).BootOrder | ForEach-Object {{ [pscustomobject]@{{ BootType=[string]$_.BootType; FirmwarePath=$_.FirmwarePath; Device=$(if ($_.Device) {{ $_.Device.GetType().Name }}); Description=$_.Description }} }}"
        )
        wmi = vp.ps_list(
            "$s = Get-WmiObject -Namespace root\\virtualization\\v2 -Class Msvm_VirtualSystemSettingData"
            f" | Where-Object {{ $_.VirtualSystemIdentifier -eq {vp.q(vid)} -and $_.VirtualSystemType -eq 'Microsoft:Hyper-V:System:Realized' }};"
            " $s.BootSourceOrder | ForEach-Object { $e = [wmi]$_; [pscustomobject]@{ Path=[string]$_; BootSourceType=$e.BootSourceType;"
            " BootSourceDescription=$e.BootSourceDescription; FirmwareDevicePath=$e.FirmwareDevicePath; OtherLocation=$e.OtherLocation } }"
        )
        if not cmdlet or not wmi:
            raise CheckFailed(
                f"no boot sources were read: Get-VMFirmware {cmdlet!r}, BootSourceOrder {wmi!r}"
            )
        return {"get_vmfirmware": cmdlet, "boot_source_order": wmi}

    def run(self) -> None:
        for s, fn in zip(
            STEPS,
            (
                self.x01,
                self.x02,
                self.x03,
                self.x04,
                self.x05,
                self.x06,
                self.x07,
                self.x08,
                self.x09,
                self.x10,
                self.x11,
                self.x12,
                self.x13,
                self.x14,
            ),
            strict=True,
        ):
            self.step(s, fn)

    # --- cleanup of what this run made, by id; the .ps1's cleanup by prefix is the backstop ------
    def cleanup(self) -> dict[str, Any]:
        vp, hw = self.vp, self.hw
        report: dict[str, Any] = {
            "vms_removed": [],
            "switches_removed": [],
            "errors": [],
        }
        for vm_id, name in list(self.vms.items()):
            try:
                if not is_owned(name, self.rid):
                    raise RuntimeError("name lost its prefix")
                state = self.state_of(vm_id)
                if state is None:
                    continue
                if state != "Off":
                    vp.ps(
                        f"Stop-VM -Id {vp.q(vm_id)} -TurnOff -Force -ErrorAction Stop"
                    )
                vp.ps(
                    f"Get-VM -Id {vp.q(vm_id)} | Get-VMSnapshot -ErrorAction SilentlyContinue | Remove-VMSnapshot -ErrorAction SilentlyContinue"
                )
                hw.delete_vm(vm_id, confirm_name=name, lib=self.lib)
                report["vms_removed"].append(name)
            except Exception as e:
                report["errors"].append(f"VM {name}: {type(e).__name__}: {e}")
        for sw_id, name in list(self.switches.items()):
            try:
                if vp.oracle_switch(sw_id) is None:
                    continue
                if not is_owned(name, self.rid):
                    raise RuntimeError("name lost its prefix")
                hw.delete_switch(sw_id, lib=self.lib)
                report["switches_removed"].append(name)
            except Exception as e:
                report["errors"].append(f"switch {name}: {type(e).__name__}: {e}")
        return report


# ----------------------------------------------------------------------------------------------
# Results file and report
# ----------------------------------------------------------------------------------------------
def build_summary(
    steps: list[dict[str, Any]],
    op_status: dict[str, str],
    cleanup_clean: bool | None,
    meta: dict[str, Any],
) -> dict[str, Any]:
    flip = classify({s["id"]: s["status"] for s in steps}, op_status, cleanup_clean)
    return {
        "schema": 1,
        **meta,
        "steps": steps,
        "counts": counts(steps),
        "flip": flip,
        "flip_ready": sorted(op for op, e in flip.items() if e["verdict"] == "flip"),
    }


def write_results(path: pathlib.Path, data: dict[str, Any]) -> None:
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(data, indent=2, default=str), encoding="utf-8")
    tmp.replace(path)


def print_summary(data: dict[str, Any]) -> None:
    print(f"== steps: {data['counts']}")
    for line in render_flip_report(data["flip"]):
        print(line)
    machine = {
        "counts": data["counts"],
        "steps": {s["id"]: s["status"] for s in data["steps"]},
        "flip_ready": data["flip_ready"],
    }
    print("SUMMARY " + json.dumps(machine, separators=(",", ":")))


def merge_cleanup(results: pathlib.Path, cleanup: pathlib.Path) -> int:
    data = json.loads(results.read_text(encoding="utf-8"))
    data["cleanup"] = json.loads(cleanup.read_text(encoding="utf-8-sig"))
    clean = bool(data["cleanup"].get("clean"))
    fresh = build_summary(
        data["steps"],
        load_op_statuses(),
        clean,
        {
            k: data[k]
            for k in data
            if k not in ("steps", "counts", "flip", "flip_ready", "schema")
        },
    )
    write_results(results, fresh)
    print(
        "== after cleanup" + ("" if clean else " (NOT clean: no status may be flipped)")
    )
    print_summary(fresh)
    return 0


def dry_run(
    external: str | None,
    template: tuple[str, str] | None,
    broker: bool,
    op_status: dict[str, str],
) -> dict[str, Any]:
    steps = []
    for s in STEPS:
        reason = "dry run: nothing was created or changed"
        if s.needs == "broker" and not broker:
            reason = "broker only (pass -BrokerPipe); " + reason
        if s.needs == "external" and not external:
            reason = "skipped unless an external adapter is named; " + reason
        if s.needs == "template" and not template:
            reason = "skipped unless a template id is pinned; " + reason
        steps.append(
            {
                "id": s.id,
                "title": s.title,
                "covers": list(s.covers),
                "status": SKIP,
                "error": {"code": None, "message": reason},
                "detail": {"would": s.plan},
                "seconds": 0,
            }
        )
        print(f"{SKIP:<6}{s.id}  {s.title}  [{reason}]")
        print(f"       would: {s.plan}")
    return build_summary(
        steps, op_status, None, {"mode": "dry-run", "started": now(), "finished": now()}
    )


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--results")
    ap.add_argument("--scratch")
    ap.add_argument("--run-id")
    ap.add_argument("--external-adapter")
    ap.add_argument("--template-word", default="microsoft-uefi-ca")
    ap.add_argument("--template-id")
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument(
        "--broker",
        action="store_true",
        help="with --dry-run: pretend a broker pipe is given",
    )
    ap.add_argument("--merge-cleanup", metavar="CLEANUP_JSON")
    args = ap.parse_args()
    template = None
    if args.template_id:
        if not GUID_RE.match(args.template_id.strip("{}")):
            print("refusing: --template-id is not a GUID", file=sys.stderr)
            return 2
        template = (args.template_word, normalize_guid(args.template_id))
    op_status = load_op_statuses()
    if args.dry_run:
        data = dry_run(args.external_adapter, template, args.broker, op_status)
        missing = [op for op in covered_ops() if op not in op_status]
        if missing:
            print(
                f"warning: covered operations that OpCatalog.cs does not list: {missing}",
                file=sys.stderr,
            )
        print_summary(data)
        if args.results:
            write_results(pathlib.Path(args.results), data)
        return 0
    if not args.results:
        print("refusing: --results is required", file=sys.stderr)
        return 2
    results_path = pathlib.Path(args.results)
    if args.merge_cleanup:
        return merge_cleanup(results_path, pathlib.Path(args.merge_cleanup))
    if os.environ.get("HYPERWARD_REAL_HYPERV") != "1":
        print("refusing: HYPERWARD_REAL_HYPERV=1 is not set", file=sys.stderr)
        return 2
    for var in ("HYPERWARD_BACKEND", "HYPERWARD_TEST_HOOKS"):
        if os.environ.get(var):
            print(
                f"refusing: {var} is set, so results would not come from a real Hyper-V",
                file=sys.stderr,
            )
            return 2
    if not args.scratch or not args.run_id or not valid_run_id(args.run_id):
        print(
            "refusing: --scratch and an 8 hex character --run-id are required (start this through scripts/verify-written-ops.ps1)",
            file=sys.stderr,
        )
        return 2
    scratch = pathlib.Path(args.scratch)
    if (
        not scratch.name == f"{PREFIX}{args.run_id}"
        or not (scratch / ".hw-wo-owned").exists()
    ):
        print(
            f"refusing: {scratch} is not a scratch directory made by verify-written-ops.ps1",
            file=sys.stderr,
        )
        return 2
    if not os.environ.get("HYPERWARD_BROKER_PIPE"):
        os.environ.update(
            policy_environment(str(scratch), args.external_adapter, template)
        )
        os.environ.pop("HYPERWARD_POLICY_VMS", None)
    meta: dict[str, Any] = {
        "run_id": args.run_id,
        "prefix": run_prefix(args.run_id),
        "mode": "broker" if os.environ.get("HYPERWARD_BROKER_PIPE") else "dll",
        "scratch": str(scratch),
        "external_adapter": args.external_adapter,
        "template": {"word": template[0], "id": template[1]} if template else None,
        "started": now(),
    }
    steps: list[dict[str, Any]] = []
    run: Run | None = None
    exit_code = 0
    try:
        run = Run(
            scratch,
            args.run_id,
            external_adapter=args.external_adapter,
            template=template,
        )
        run.run()
        steps = run.results
    except Exception as e:
        meta["fatal"] = f"{type(e).__name__}: {e}"
        print(f"fatal: {meta['fatal']}", file=sys.stderr)
        steps = run.results if run else []
        exit_code = 3
    finally:
        if run is not None:
            try:
                meta["inline_cleanup"] = run.cleanup()
            except Exception as e:  # the .ps1 cleanup by prefix still runs
                meta["inline_cleanup"] = {"errors": [f"{type(e).__name__}: {e}"]}
        meta["finished"] = now()
        data = build_summary(steps, op_status, None, meta)
        write_results(results_path, data)
    print_summary(data)
    if exit_code:
        return exit_code
    return 1 if data["counts"][FAIL] else 0


if __name__ == "__main__":
    sys.exit(main())
