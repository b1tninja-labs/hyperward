"""Real-host verification of the provision tier. Started by scripts/verify-provision.ps1, which does the
safety work (rights check, prefix check, scratch directory, cleanup); do not run this by hand.

It runs every provision operation through the hyperward Python API against the real Hyper-V, in the order
of the verification scenarios in docs/provision-design.md, and compares each result with an independent
PowerShell read. Every operation ends PASS, FAIL (error code and message kept), NOT_IMPLEMENTED (the
documented refusals) or SKIPPED, and the unverified WMI points of docs/phase0.md are separate, labelled
results (W01 and on; docs/real-host-verification.md maps each one to the operation that settles it).

Safety: everything it creates is named with PREFIX, and every call that changes or removes something goes
through own_vm / own_switch, which refuse an id this run did not create.
"""

from __future__ import annotations

import argparse
import dataclasses
import datetime
import hashlib
import json
import os
import pathlib
import subprocess
import sys
import time
import traceback
import uuid
from collections.abc import Callable
from typing import Any

PREFIX = "hw-prov-"
HERE = pathlib.Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "python"))

import hyperward  # noqa: E402
from hyperward import ErrorCode, HyperWardError, PowerAction  # noqa: E402
from hyperward import broker as broker_module  # noqa: E402

# ----------------------------------------------------------------------------------------------
# The unverified points: id, where phase0.md / provision-design.md / the research note lists it.
# ----------------------------------------------------------------------------------------------
POINTS: dict[str, str] = {
    "W01": "DefineSystem accepts VirtualSystemSubType (generation) as an input (phase0 step 1)",
    "W02": "Processors change through ModifyResourceSettings at create time (phase0 step 1)",
    "W03": "An omitted property in the ModifySystemSettings instance is left alone (phase0 steps 1, 4)",
    "W04": "What memory below the default does at create (phase0 step 1)",
    "W05": "A failure after DefineSystem removes the VM it made (design step 1)",
    "W06": "Hand-written minimal resource settings are accepted by AddResourceSettings, with the hand-built Parent/HostResource path strings (research note 5.1, 5.2)",
    "W07": "SCSI attach, and a generation 2 VM from DefineSystem has (or gets) a SCSI controller (research 5.4, 5.5)",
    "W08": "IDE attach on generation 1 and its slot numbers (research 5.4, 5.7)",
    "W09": "HostResource read-back form of a disk's path (research 5.6)",
    "W10": "What Access reads for a read-only disk (research 5.6)",
    "W11": "RemoveResourceSettings accepts a queried instance in the reference array, for disks and adapters (phase0 steps 2, 3)",
    "W12": "Removing a disk setting versus its drive: what is left (research section 3)",
    "W13": "MAC Address format of an adapter (research 5.6)",
    "W14": "A disconnected adapter reads back with no switch (research 5.8)",
    "W15": "Remove-then-add moves an adapter to another switch (research 5.9)",
    "W16": "Removing an adapter also removes its connection setting (research 5.9)",
    "W17": "DefineSystem with only ElementName makes a private switch, and no host adapter is added (phase0 step 3)",
    "W18": "DestroySystem of a switch that still has a connected adapter (phase0 step 3)",
    "W19": "The type a listed switch reports (phase0 step 3: unknown on the real backend)",
    "W20": "ModifyServiceSettings accepts EnhancedSessionModeEnabled (phase0 step 4)",
    "W21": "Processors change through ModifyResourceSettings on an existing VM (phase0 step 4)",
    "W22": "Which VM states accept memory, processors and secure boot changes (design step 4)",
    "W23": "Whether the Enhanced Session transport changes while the VM is running (phase0 step 4)",
    "W24": "Export: embedded settings accepted as one string, CopySnapshotConfiguration as 16 bits, target directory created (phase0 step 5)",
    "W25": "How long an export takes against the job wait (phase0 step 5)",
    "W26": "Import: ImportSystemDefinition's output reference (phase0 step 5; refuses NOT_IMPLEMENTED today)",
    "W27": "DestroySystem removes a VM that has checkpoints, and the checkpoints (phase0 step 6)",
    "W28": "DestroySystem leaves every disk file in place, and what folders it leaves (phase0 step 6)",
    "W29": "Hot-add of a disk or adapter to a running VM (research 2, design steps 2 and 3)",
    "W30": "Whether vmms checks file access against the broker account or the caller (design 'The broker path')",
    "W31": "Secure boot template ids as Hyper-V reports them (design step 1; captured, not asserted)",
    "W32": "Connecting to the host's Default Switch is refused by the switch policy on the real host (design step 3)",
}


class CheckFailed(Exception):
    """An assertion about what the host reported."""


class Results:
    def __init__(self, path: pathlib.Path, run_id: str, scratch: pathlib.Path) -> None:
        self.path = path
        self.data: dict[str, Any] = {
            "schema": 1,
            "run_id": run_id,
            "prefix": PREFIX,
            "started": now(),
            "scratch": str(scratch),
            "mode": "broker" if os.environ.get("HYPERWARD_BROKER_PIPE") else "dll",
            "host": {},
            "operations": [],
            "wmi_points": {
                k: {"label": v, "status": "NOT_RUN", "evidence": None}
                for k, v in POINTS.items()
            },
            "captures": {},
            "finished": None,
        }

    def save(self) -> None:
        tmp = self.path.with_suffix(".tmp")
        tmp.write_text(json.dumps(self.data, indent=2, default=str), encoding="utf-8")
        tmp.replace(self.path)


def now() -> str:
    return datetime.datetime.now(datetime.UTC).isoformat(timespec="seconds")


# ----------------------------------------------------------------------------------------------
# PowerShell oracle
# ----------------------------------------------------------------------------------------------
def q(text: str) -> str:
    """A PowerShell single-quoted literal."""
    return "'" + text.replace("'", "''") + "'"


def ps(script: str, timeout: int = 180) -> str:
    done = subprocess.run(
        ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script],
        capture_output=True,
        text=True,
        check=False,
        timeout=timeout,
    )
    if done.returncode != 0:
        raise RuntimeError(
            f"PowerShell oracle failed: {done.stdout.strip()} {done.stderr.strip()}"
        )
    return done.stdout.strip()


def ps_json(expr: str) -> Any:
    out = ps(
        f"$ErrorActionPreference='Stop'; ConvertTo-Json -Depth 6 -Compress -InputObject ({expr})"
    )
    return json.loads(out) if out else None


def ps_list(expr: str) -> list[Any]:
    out = ps(
        f"$ErrorActionPreference='Stop'; ConvertTo-Json -Depth 6 -Compress -InputObject @({expr})"
    )
    return json.loads(out) if out else []


def oracle_vm(vm_id: str) -> dict[str, Any] | None:
    found = ps_list(f"Get-VM -Id {q(str(vm_id))} -ErrorAction SilentlyContinue")
    if not found:
        return None
    return ps_json(
        f"""& {{
        $v = Get-VM -Id {q(str(vm_id))}
        $m = Get-VMMemory -VM $v
        $p = Get-VMProcessor -VM $v
        $f = $null
        if ($v.Generation -eq 2) {{ $f = Get-VMFirmware -VM $v }}
        [pscustomobject]@{{
            Name = $v.Name; Id = $v.Id.Guid; Generation = [int]$v.Generation; State = $v.State.ToString()
            MemoryStartupMB = [int]($m.Startup / 1MB); DynamicMemory = [bool]$m.DynamicMemoryEnabled; Processors = [int]$p.Count
            SecureBoot = $(if ($f) {{ $f.SecureBoot.ToString() }} else {{ $null }})
            SecureBootTemplate = $(if ($f) {{ [string]$f.SecureBootTemplate }} else {{ $null }})
            Transport = $v.EnhancedSessionTransportType.ToString()
            Path = $v.Path; ConfigurationLocation = $v.ConfigurationLocation
        }} }}"""
    )


def oracle_vms_named(name: str) -> list[dict[str, Any]]:
    return ps_list(
        f"Get-VM -ErrorAction SilentlyContinue | Where-Object {{ $_.Name -ceq {q(name)} }} | ForEach-Object {{ [pscustomobject]@{{ Name=$_.Name; Id=$_.Id.Guid }} }}"
    )


def oracle_drives(vm_id: str) -> list[dict[str, Any]]:
    return ps_list(
        f"Get-VM -Id {q(vm_id)} | Get-VMHardDiskDrive | ForEach-Object {{ [pscustomobject]@{{ Path=$_.Path; ControllerType=$_.ControllerType.ToString(); ControllerNumber=[int]$_.ControllerNumber; ControllerLocation=[int]$_.ControllerLocation }} }}"
    )


def oracle_scsi_controllers(vm_id: str) -> int:
    return len(ps_list(f"Get-VM -Id {q(vm_id)} | Get-VMScsiController"))


def oracle_vhd(path: str) -> dict[str, Any] | None:
    if not os.path.exists(path):
        return None
    return ps_json(
        f"Get-VHD -Path {q(path)} | ForEach-Object {{ [pscustomobject]@{{ VhdType=$_.VhdType.ToString(); VhdFormat=$_.VhdFormat.ToString(); Size=[int64]$_.Size; ParentPath=$_.ParentPath }} }}"
    )


def oracle_nics(vm_id: str) -> list[dict[str, Any]]:
    return ps_list(
        f"Get-VM -Id {q(vm_id)} | Get-VMNetworkAdapter | ForEach-Object {{ [pscustomobject]@{{ Name=$_.Name; Id=$_.Id; SwitchName=$_.SwitchName; MacAddress=$_.MacAddress; Status=($_.Status -join ',') }} }}"
    )


def oracle_switch(switch_id: str) -> dict[str, Any] | None:
    found = ps_list(
        f"Get-VMSwitch -Id {q(switch_id)} -ErrorAction SilentlyContinue | ForEach-Object {{ [pscustomobject]@{{ Name=$_.Name; Id=$_.Id.Guid; SwitchType=$_.SwitchType.ToString() }} }}"
    )
    return found[0] if found else None


def oracle_host_adapters() -> list[str]:
    return sorted(
        ps_list(
            "Get-NetAdapter -IncludeHidden -ErrorAction SilentlyContinue | ForEach-Object { $_.Name }"
        )
    )


def oracle_cim_rasd(
    vm_id: str, cls: str = "Msvm_ResourceAllocationSettingData"
) -> list[dict[str, Any]]:
    """The raw WMI settings of a VM, for the captures the research note asks for."""
    return ps_list(
        f"Get-CimInstance -Namespace root\\virtualization\\v2 -ClassName {cls} -ErrorAction SilentlyContinue"
        f" | Where-Object {{ $_.InstanceID -like {q('Microsoft:' + str(vm_id).upper() + '*')} }}"
        " | ForEach-Object { [pscustomobject]@{ InstanceID=$_.InstanceID; ResourceType=$_.ResourceType;"
        " ResourceSubType=$_.ResourceSubType; ElementName=$_.ElementName; Parent=$_.Parent;"
        " AddressOnParent=$_.AddressOnParent; Address=$_.Address; HostResource=($_.HostResource -join ';') } }"
    )


def oracle_host() -> dict[str, Any]:
    return ps_json(
        "& { $h = Get-VMHost; [pscustomobject]@{ EnableEnhancedSessionMode=[bool]$h.EnableEnhancedSessionMode;"
        " VirtualHardDiskPath=$h.VirtualHardDiskPath; VirtualMachinePath=$h.VirtualMachinePath;"
        " Os=(Get-CimInstance Win32_OperatingSystem).Caption; Build=(Get-CimInstance Win32_OperatingSystem).BuildNumber;"
        " User=[Security.Principal.WindowsIdentity]::GetCurrent().Name; ComputerName=$env:COMPUTERNAME } }"
    )


def as_dict(value: Any) -> dict[str, Any]:
    return {
        k: str(v) if isinstance(v, uuid.UUID) else v
        for k, v in dataclasses.asdict(value).items()
    }


def norm_path(path: str) -> str:
    return os.path.normcase(os.path.normpath(path))


def same_value(v: Any) -> Any:
    return v


def on_off(v: Any) -> str:
    return "On" if v else "Off"


def lower(v: Any) -> str:
    return str(v).lower()


def norm_mac(mac: str | None) -> str | None:
    return None if mac is None else mac.replace("-", "").replace(":", "").upper()


# ----------------------------------------------------------------------------------------------
# The run
# ----------------------------------------------------------------------------------------------
class Run:
    def __init__(
        self, results: Results, scratch: pathlib.Path, run_id: str, host_setting: bool
    ) -> None:
        self.r = results
        self.scratch = scratch
        self.rid = run_id
        self.host_setting = host_setting
        self.lib = broker_module.from_environment() or hyperward.load()
        self.broker = isinstance(self.lib, broker_module.BrokerLibrary)
        self.vms: dict[str, str] = {}  # id -> name, only what this run created
        self.switches: dict[str, str] = {}
        self.state: dict[str, Any] = {}
        self.current_points: set[str] = set()
        self.touched: set[str] = set()

    # --- naming and ownership -------------------------------------------------------------
    def n(self, suffix: str) -> str:
        return f"{PREFIX}{self.rid}-{suffix}"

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

    def mk_vm(self, suffix: str, **kwargs: Any) -> hyperward.VmInfo:
        info = hyperward.create_vm(self.n(suffix), lib=self.lib, **kwargs)
        assert info.name.startswith(PREFIX)
        self.vms[str(info.id)] = info.name
        return info

    def mk_switch(self, suffix: str) -> hyperward.Switch:
        sw = hyperward.create_switch(self.n(suffix), lib=self.lib)
        assert sw.name.startswith(PREFIX)
        self.switches[str(sw.id)] = sw.name
        return sw

    # --- bookkeeping ----------------------------------------------------------------------
    def point(self, pid: str, status: str, evidence: Any) -> None:
        """status: SETTLED (works as written), CONTRADICTED (the docs' assumption is wrong), INCONCLUSIVE, CAPTURED."""
        self.r.data["wmi_points"][pid].update(status=status, evidence=evidence)
        self.touched.add(pid)

    def capture(self, key: str, value: Any) -> None:
        self.r.data["captures"][key] = value

    def op(
        self,
        op_id: str,
        step: int,
        title: str,
        fn: Callable[[], Any],
        points: tuple[str, ...] = (),
        needs: tuple[str, ...] = (),
    ) -> bool:
        """Runs one operation. fn returns a detail dict, or raises CheckFailed / HyperWardError."""
        entry: dict[str, Any] = {
            "id": op_id,
            "step": step,
            "title": title,
            "status": None,
            "error": None,
            "detail": None,
            "seconds": None,
        }
        failed_needs = [d for d in needs if self.status_of(d) != "PASS"]
        started = time.monotonic()
        before = set(self.touched)
        if failed_needs:
            entry.update(
                status="SKIPPED",
                error={
                    "code": None,
                    "message": f"needs {', '.join(failed_needs)} to have passed",
                },
            )
        else:
            try:
                entry["detail"] = fn()
                entry["status"] = "PASS"
            except HyperWardError as e:
                entry["status"] = (
                    "NOT_IMPLEMENTED" if e.code == ErrorCode.NOT_IMPLEMENTED else "FAIL"
                )
                entry["error"] = {"code": e.code.name, "message": e.message}
            except CheckFailed as e:
                entry.update(status="FAIL", error={"code": "CHECK", "message": str(e)})
            except (
                Exception
            ) as e:  # a harness bug or an oracle failure: say so, keep going
                entry.update(
                    status="FAIL",
                    error={
                        "code": "HARNESS",
                        "message": f"{type(e).__name__}: {e}",
                        "trace": traceback.format_exc(limit=6),
                    },
                )
        entry["seconds"] = round(time.monotonic() - started, 2)
        if entry["status"] != "PASS":
            for pid in points:
                if pid not in before:
                    err = entry["error"] or {}
                    self.point(
                        pid,
                        "BLOCKED",
                        f"{op_id} ended {entry['status']}: {err.get('code')} {err.get('message')}",
                    )
        self.r.data["operations"].append(entry)
        self.r.save()
        print(
            f"{entry['status']:<16}{op_id}  {title}"
            + (
                f"  [{entry['error']['code']}: {entry['error']['message']}]"
                if entry["error"]
                else ""
            ),
            flush=True,
        )
        return entry["status"] == "PASS"

    def skip(self, op_id: str, step: int, title: str, reason: str) -> None:
        self.r.data["operations"].append(
            {
                "id": op_id,
                "step": step,
                "title": title,
                "status": "SKIPPED",
                "error": {"code": None, "message": reason},
                "detail": None,
                "seconds": 0,
            }
        )
        self.r.save()
        print(f"{'SKIPPED':<16}{op_id}  {title}  [{reason}]", flush=True)

    def status_of(self, op_id: str) -> str | None:
        for e in self.r.data["operations"]:
            if e["id"] == op_id:
                return e["status"]
        return None

    # --- helpers for checks ---------------------------------------------------------------
    @staticmethod
    def same(label: str, pairs: list[tuple[str, Any, Any]]) -> dict[str, Any]:
        bad = [f"{k}: hyperward {a!r}, PowerShell {b!r}" for k, a, b in pairs if a != b]
        if bad:
            raise CheckFailed(f"{label} disagrees: " + "; ".join(bad))
        return {k: a for k, a, _ in pairs}

    def expect(self, code: ErrorCode, fn: Callable[[], Any]) -> str:
        """Calls fn and requires HyperWardError(code). NOT_IMPLEMENTED when not asked for passes through as that status."""
        try:
            fn()
        except HyperWardError as e:
            if e.code == code:
                return e.message
            raise
        raise CheckFailed(f"expected {code.name}, the call succeeded")

    def child(self, code: str, **env: str) -> list[str]:
        """A fresh process with its own policy (the policy is read when the library first loads)."""
        environ = {
            k: v for k, v in os.environ.items() if not k.startswith("HYPERWARD_POLICY")
        }
        environ.update(env)
        environ["PYTHONPATH"] = str(HERE.parent / "python")
        done = subprocess.run(
            [sys.executable, "-c", code],
            env=environ,
            capture_output=True,
            text=True,
            check=False,
            timeout=300,
        )
        if done.returncode != 0:
            raise CheckFailed(f"child process failed: {done.stderr.strip()[-600:]}")
        return done.stdout.strip().splitlines()

    def child_outcome(self, body: str, **env: str) -> tuple[str, str]:
        """Runs `body` (which uses h = hyperward) and returns (CODE or OK, message)."""
        code = (
            "import hyperward as h\nfrom hyperward import HyperWardError\ntry:\n"
            + "\n".join("    " + line for line in body.strip().splitlines())
            + "\n    print('OK|')\nexcept HyperWardError as e:\n    print(e.code.name + '|' + e.message)\n"
        )
        line = self.child(code, **env)[-1]
        c, _, m = line.partition("|")
        return c, m

    def tier_env(self, **extra: str) -> dict[str, str]:
        # Export root must not overlap attach root; create a sibling directory for exports.
        export_root = self.scratch.parent / f"{self.scratch.name}-export"
        export_root.mkdir(exist_ok=True)
        env = {
            "HYPERWARD_POLICY": "read,operate,provision,destructive",
            "HYPERWARD_POLICY_PATHS": str(self.scratch),
            "HYPERWARD_POLICY_EXPORT_PATHS": str(export_root),
            "HYPERWARD_POLICY_LIMITS": "memory_mb=2048,processors=4,vms=1000,disk_gb=4",
        }
        env.update(extra)
        return env

    # ============================================================================================
    # Step 1
    # ============================================================================================
    def step1(self) -> None:
        def create(
            suffix: str, gen: int, mem: int, procs: int, sb: bool | None
        ) -> dict[str, Any]:
            info = self.mk_vm(
                suffix, generation=gen, memory_mb=mem, processors=procs, secure_boot=sb
            )
            vm_id = str(info.id)
            st = hyperward.get_vm_settings(info.id, lib=self.lib)
            o = oracle_vm(vm_id)
            if o is None:
                raise CheckFailed("create returned a VM that Get-VM does not find")
            pairs = [
                ("name", info.name, o["Name"]),
                ("generation", info.generation, o["Generation"]),
                ("state", info.state.value, o["State"]),
                ("settings.memory_mb", st.memory_mb, o["MemoryStartupMB"]),
                ("settings.processor_count", st.processor_count, o["Processors"]),
                ("settings.generation", st.generation, o["Generation"]),
                ("requested memory", mem, o["MemoryStartupMB"]),
                ("requested processors", procs, o["Processors"]),
            ]
            if gen == 2:
                pairs.append(
                    (
                        "settings.secure_boot",
                        "On" if st.secure_boot else "Off",
                        o["SecureBoot"],
                    )
                )
            if sb is not None and gen == 2:
                pairs.append(
                    ("requested secure_boot", "On" if sb else "Off", o["SecureBoot"])
                )
            pairs.append(("dynamic memory", False, o["DynamicMemory"]))
            detail = self.same(f"create gen {gen}", pairs)
            detail["oracle"] = o
            detail["settings_json"] = {
                "secure_boot_template": st.secure_boot_template,
                "enhanced_session_transport": st.enhanced_session_transport,
            }
            self.state[f"vm_{suffix}"] = vm_id
            return detail

        def g2() -> dict[str, Any]:
            d = create("g2", 2, 512, 2, True)
            self.point(
                "W02",
                "SETTLED",
                "created with 2 processors; Get-VMProcessor.Count is 2",
            )
            self.point(
                "W04",
                "SETTLED",
                "created with 512 MB, below the 1024 MB default; Get-VMMemory.Startup is 512",
            )
            self.point(
                "W31",
                "CAPTURED",
                {
                    "Get-VMFirmware.SecureBootTemplate": d["oracle"][
                        "SecureBootTemplate"
                    ],
                    "hyperward secure_boot_template": d["settings_json"][
                        "secure_boot_template"
                    ],
                },
            )
            return d

        def g1() -> dict[str, Any]:
            d = create("g1", 1, 512, 1, None)
            self.point(
                "W01",
                "SETTLED",
                f"generation 1 and 2 both read back as requested (Get-VM.Generation {d['oracle']['Generation']} after asking 1)",
            )
            return d

        self.op(
            "S1.01",
            1,
            "create generation 2 VM (512 MB, 2 CPUs, secure boot) and compare with Get-VM",
            g2,
            ("W01", "W02", "W04"),
        )
        self.op(
            "S1.02",
            1,
            "create generation 1 VM (512 MB, 1 CPU) and compare with Get-VM",
            g1,
            ("W01",),
        )

        def gen1_secure() -> Any:
            msg = self.expect(
                ErrorCode.INVALID_ARGUMENT,
                lambda: hyperward.create_vm(
                    self.n("g1sb"), generation=1, secure_boot=True, lib=self.lib
                ),
            )
            if oracle_vms_named(self.n("g1sb")):
                raise CheckFailed("a VM was made despite the refusal")
            return {"message": msg}

        self.op(
            "S1.03",
            1,
            "generation 1 with secure boot is refused before Hyper-V and makes no VM",
            gen1_secure,
        )

        def duplicate() -> Any:
            msg = self.expect(
                ErrorCode.ALREADY_EXISTS,
                lambda: hyperward.create_vm(self.n("g2"), lib=self.lib),
            )
            if len(oracle_vms_named(self.n("g2"))) != 1:
                raise CheckFailed(
                    "the duplicate attempt changed the number of VMs with that name"
                )
            return {"message": msg}

        self.op(
            "S1.04", 1, "duplicate name is ALREADY_EXISTS", duplicate, needs=("S1.01",)
        )

        def over_limit() -> Any:
            if self.broker:
                return {
                    "note": "limits come from the broker's config; the request below was sent as is"
                }
            msg = self.expect(
                ErrorCode.POLICY_DENIED,
                lambda: hyperward.create_vm(
                    self.n("big"), memory_mb=4096, lib=self.lib
                ),
            )
            if oracle_vms_named(self.n("big")):
                raise CheckFailed("a VM was made despite the refusal")
            return {"message": msg}

        self.op(
            "S1.05",
            1,
            "memory over the policy limit is POLICY_DENIED and makes no VM",
            over_limit,
        )

        def rollback() -> Any:
            name = self.n("rollback")
            try:
                info = hyperward.create_vm(name, memory_mb=1, lib=self.lib)
            except HyperWardError as e:
                left = oracle_vms_named(name)
                if left:
                    raise CheckFailed(
                        f"{e.code.name} was reported but a VM named {name} remains"
                    ) from e
                reached = e.code == ErrorCode.BACKEND_FAILURE
                self.point(
                    "W05",
                    "SETTLED" if reached else "INCONCLUSIVE",
                    f"1 MB create: {e.code.name}: {e.message}; no VM left"
                    + (
                        ""
                        if reached
                        else " (refused before Hyper-V, so rollback was not exercised)"
                    ),
                )
                return {
                    "code": e.code.name,
                    "message": e.message,
                    "reached_hyperv": reached,
                }
            self.vms[str(info.id)] = info.name
            self.point(
                "W05",
                "INCONCLUSIVE",
                "Hyper-V accepted 1 MB, so there was no failure to roll back",
            )
            raise CheckFailed(
                "create with memory_mb=1 was accepted; the scenario needs a value Hyper-V rejects (the VM is removed by the cleanup)"
            )

        self.op(
            "S1.06",
            1,
            "force a failure after define (memory 1 MB) and check no VM remains",
            rollback,
            ("W05",),
        )

        def readonly_denied() -> Any:
            if self.broker:
                return {
                    "note": "not run through a broker: the caller's tiers are the broker's config"
                }
            c, m = self.child_outcome(
                f"h.create_vm({self.n('ro')!r})", HYPERWARD_POLICY="read"
            )
            if c != "POLICY_DENIED":
                raise CheckFailed(f"read-only policy gave {c}: {m}")
            if oracle_vms_named(self.n("ro")):
                raise CheckFailed("a VM was made")
            return {"message": m}

        self.op("S1.07", 1, "a read-only policy cannot create a VM", readonly_denied)

    # ============================================================================================
    # Step 2
    # ============================================================================================
    def step2(self) -> None:
        a = self.disk("disk-a")
        b = self.disk("disk-b")
        c = self.disk("disk-c")

        def create_dynamic() -> Any:
            d = hyperward.create_vhd(a, 1, lib=self.lib)
            o = oracle_vhd(a)
            if o is None:
                raise CheckFailed("create returned but the file does not exist")
            detail = self.same(
                "create_vhd",
                [
                    ("size_gb", d.size_gb, 1),
                    ("kind", d.kind, "dynamic"),
                    ("Get-VHD size", o["Size"], 1024**3),
                    ("Get-VHD type", o["VhdType"], "Dynamic"),
                    ("Get-VHD format", o["VhdFormat"], "VHDX"),
                ],
            )
            detail["path_reported"] = d.path
            # a file made inside the scratch root by the connecting identity: W30 evidence in broker mode
            self.point(
                "W30",
                "SETTLED" if self.broker else "INCONCLUSIVE",
                "created the file through the broker; run as a caller without write access to the folder to settle which identity vmms checks"
                if self.broker
                else "DLL mode: vmms acts for the running account, so this cannot tell broker from caller; run with HYPERWARD_BROKER_PIPE set",
            )
            return detail

        self.op(
            "S2.01",
            2,
            "create a 1 GB dynamic VHDX and compare with Get-VHD",
            create_dynamic,
            ("W30",),
        )

        def differencing() -> Any:
            child, parent = self.disk("diff"), self.disk("diff-parent")
            hyperward.create_vhd(parent, 1, lib=self.lib)
            hyperward.create_vhd(
                child, 0, kind="differencing", parent=parent, lib=self.lib
            )
            o = ps_json(f"Get-VHD -Path {q(child)} | Select-Object VhdType, ParentPath")
            return self.same(
                "differencing create",
                [
                    ("type", str(o["VhdType"]) in ("4", "Differencing"), True),
                    ("parent", parent.lower(), str(o["ParentPath"]).lower()),
                ],
            )

        self.op(
            "S2.02",
            2,
            "create a differencing VHDX and compare with Get-VHD",
            differencing,
        )

        def existing() -> Any:
            before = (
                os.path.getsize(a),
                hashlib.sha256(pathlib.Path(a).read_bytes()).hexdigest(),
                os.path.getmtime(a),
            )
            msg = self.expect(
                ErrorCode.ALREADY_EXISTS,
                lambda: hyperward.create_vhd(a, 2, lib=self.lib),
            )
            after = (
                os.path.getsize(a),
                hashlib.sha256(pathlib.Path(a).read_bytes()).hexdigest(),
                os.path.getmtime(a),
            )
            if before != after:
                raise CheckFailed("the existing file changed")
            return {"message": msg}

        self.op(
            "S2.03",
            2,
            "create over an existing file is ALREADY_EXISTS and leaves it unchanged",
            existing,
            needs=("S2.01",),
        )

        def refusals() -> Any:
            canary = f"{PREFIX}canary-{self.rid}"
            parent = self.scratch.parent
            cases = {
                "sibling directory with the root's name plus a suffix": f"{self.scratch}-x\\{canary}.vhdx",
                "outside the root (its parent)": str(parent / f"{canary}.vhdx"),
                "dot-dot": f"{self.scratch}\\..\\{canary}.vhdx",
                "UNC": f"\\\\{PREFIX}no-such-host\\share\\{canary}.vhdx",
                "Windows directory": f"C:\\Windows\\{canary}.vhdx",
                "wrong extension": f"{self.scratch}\\{canary}.vhd",
            }
            out: dict[str, str] = {}
            for label, path in cases.items():
                try:
                    hyperward.create_vhd(path, 1, lib=self.lib)
                except HyperWardError as e:
                    if e.code not in (
                        ErrorCode.POLICY_DENIED,
                        ErrorCode.INVALID_ARGUMENT,
                    ):
                        raise CheckFailed(f"{label}: {e.code.name}: {e.message}") from e
                    out[label] = f"{e.code.name}"
                    if os.path.exists(path):
                        raise CheckFailed(
                            f"{label}: refused but the file exists"
                        ) from e
                else:
                    raise CheckFailed(f"{label}: accepted; a file may exist at {path}")
            if not self.broker:
                code, msg = self.child_outcome(
                    f"h.create_vhd({str(self.scratch / (canary + '.vhdx'))!r}, 1)",
                    HYPERWARD_POLICY="read,provision",
                )
                if code != "POLICY_DENIED":
                    raise CheckFailed(f"no HYPERWARD_POLICY_PATHS gave {code}: {msg}")
                out["no HYPERWARD_POLICY_PATHS at all"] = code
            return out

        self.op("S2.04", 2, "path refusals each leave no file", refusals)

        def attach_scsi() -> Any:
            g2 = self.own_vm(self.state["vm_g2"])
            before_ctrl = oracle_scsi_controllers(g2)
            self.capture("rasd_g2_before_disk", oracle_cim_rasd(g2))
            d = hyperward.attach_disk(g2, a, lib=self.lib)
            self.capture("rasd_g2_after_disk", oracle_cim_rasd(g2))
            drives = oracle_drives(g2)
            if len(drives) != 1:
                raise CheckFailed(f"Get-VMHardDiskDrive shows {len(drives)} drives")
            listed = hyperward.list_disks(g2, lib=self.lib)
            if len(listed) != 1:
                raise CheckFailed(f"list_disks shows {len(listed)} disks")
            self.state["disk_a"] = d
            detail = self.same(
                "attach",
                [
                    ("path", norm_path(d.path), norm_path(a)),
                    (
                        "Get-VMHardDiskDrive path",
                        norm_path(drives[0]["Path"]),
                        norm_path(a),
                    ),
                    ("controller type", drives[0]["ControllerType"], "SCSI"),
                    ("listed path", norm_path(listed[0].path), norm_path(a)),
                ],
            )
            detail.update(
                scsi_controllers_before=before_ctrl,
                oracle_drive=drives[0],
                disk=as_dict(d),
                listed_path_raw=listed[0].path,
            )
            self.point(
                "W06",
                "SETTLED",
                "AddResourceSettings accepted the hand-written settings and path strings (the disk reads back through Get-VMHardDiskDrive)",
            )
            self.point(
                "W07",
                "SETTLED",
                f"generation 2 VM had {before_ctrl} SCSI controller(s) before; attached on {drives[0]['ControllerType']} controller {drives[0]['ControllerNumber']} location {drives[0]['ControllerLocation']}",
            )
            self.point(
                "W09",
                "SETTLED" if listed[0].path == a else "INCONCLUSIVE",
                f"list_disks reports the path as {listed[0].path!r}; requested {a!r}",
            )
            return detail

        self.op(
            "S2.05",
            2,
            "attach a VHDX to the generation 2 VM (SCSI) and compare with Get-VMHardDiskDrive",
            attach_scsi,
            ("W06", "W07", "W09"),
            needs=("S1.01", "S2.01"),
        )

        def attach_ide() -> Any:
            g1 = self.own_vm(self.state["vm_g1"])
            d = hyperward.attach_disk(g1, b, create_size_gb=1, lib=self.lib)
            self.capture("rasd_g1_after_disk", oracle_cim_rasd(g1))
            drives = oracle_drives(g1)
            if len(drives) != 1:
                raise CheckFailed(f"Get-VMHardDiskDrive shows {len(drives)} drives")
            o = oracle_vhd(b)
            if o is None:
                raise CheckFailed("attach with create made no file")
            self.state["disk_b"] = d
            detail = self.same(
                "attach+create",
                [
                    (
                        "Get-VMHardDiskDrive path",
                        norm_path(drives[0]["Path"]),
                        norm_path(b),
                    ),
                    ("controller type", drives[0]["ControllerType"], "IDE"),
                    ("Get-VHD size", o["Size"], 1024**3),
                ],
            )
            detail.update(oracle_drive=drives[0], disk=as_dict(d))
            self.point(
                "W08",
                "SETTLED",
                f"generation 1 attach on IDE controller {drives[0]['ControllerNumber']} location {drives[0]['ControllerLocation']}",
            )
            return detail

        self.op(
            "S2.06",
            2,
            "attach with create to the generation 1 VM (IDE) and compare",
            attach_ide,
            ("W08",),
            needs=("S1.02",),
        )

        def readonly() -> Any:
            g1 = self.own_vm(self.state["vm_g1"])
            hyperward.create_vhd(c, 1, lib=self.lib)
            d = hyperward.attach_disk(g1, c, read_only=True, lib=self.lib)
            self.point(
                "W10",
                "INCONCLUSIVE",
                f"read-only attach succeeded; list_disks says read_only={d.read_only}; confirm in Hyper-V Manager",
            )
            return {"read_only_reported": d.read_only}

        self.op(
            "S2.07",
            2,
            "read-only attach (documented NOT_IMPLEMENTED)",
            readonly,
            ("W10",),
            needs=("S1.02",),
        )

        def detach() -> Any:
            g2 = self.own_vm(self.state["vm_g2"])
            g1 = self.own_vm(self.state["vm_g1"])
            out: dict[str, Any] = {}
            for label, vm, disk, path in (
                ("scsi", g2, self.state["disk_a"], a),
                ("ide", g1, self.state["disk_b"], b),
            ):
                hyperward.detach_disk(vm, disk, lib=self.lib)
                if oracle_drives(vm):
                    raise CheckFailed(
                        f"{label}: a drive is still attached after detach"
                    )
                if not os.path.exists(path):
                    raise CheckFailed(f"{label}: the file is gone after detach")
                left = [
                    r
                    for r in oracle_cim_rasd(vm)
                    if "Disk" in str(r["ResourceSubType"])
                    or "Drive" in str(r["ResourceSubType"])
                ]
                out[label] = {"rasd_left_after_detach": left}
                self.capture(f"rasd_{label}_after_detach", oracle_cim_rasd(vm))
            self.point(
                "W11",
                "SETTLED",
                "RemoveResourceSettings accepted the queried disk setting and drive setting",
            )
            self.point("W12", "SETTLED", out)
            return out

        self.op(
            "S2.08",
            2,
            "detach both disks; the files stay; record what settings are left",
            detach,
            ("W11", "W12"),
            needs=("S2.05", "S2.06"),
        )

    # ============================================================================================
    # Step 3
    # ============================================================================================
    def step3(self) -> None:
        def make_switch() -> Any:
            before = oracle_host_adapters()
            sw = self.mk_switch("swA")
            # Hyper-V lists a hidden "vSwitch (name)" adapter for the switch itself; any other new one fails the check.
            after = [
                a for a in oracle_host_adapters() if a != f"vSwitch ({self.n('swA')})"
            ]
            o = oracle_switch(str(sw.id))
            if o is None:
                raise CheckFailed("Get-VMSwitch does not find the new switch")
            listed = [
                s
                for s in hyperward.list_switches(lib=self.lib)
                if str(s.id) == str(sw.id)
            ]
            if len(listed) != 1:
                raise CheckFailed("list_switches does not show the new switch once")
            self.state["swA"] = sw
            detail = self.same(
                "create_switch",
                [
                    ("name", sw.name, o["Name"]),
                    ("Get-VMSwitch type", o["SwitchType"], "Private"),
                    ("host adapters unchanged", after, before),
                ],
            )
            detail["type_reported_by_list_switches"] = listed[0].type
            self.point(
                "W17",
                "SETTLED",
                "private switch made by DefineSystem with only ElementName; host adapter list unchanged",
            )
            self.point(
                "W19",
                "CAPTURED",
                f"list_switches reports type {listed[0].type!r} for a switch Get-VMSwitch calls {o['SwitchType']}",
            )
            return detail

        self.op(
            "S3.01",
            3,
            "create a private switch; compare with Get-VMSwitch; host adapters unchanged",
            make_switch,
            ("W17", "W19"),
        )

        def dup_switch() -> Any:
            return {
                "message": self.expect(
                    ErrorCode.ALREADY_EXISTS,
                    lambda: hyperward.create_switch(self.n("swA"), lib=self.lib),
                )
            }

        self.op(
            "S3.02",
            3,
            "duplicate switch name is ALREADY_EXISTS",
            dup_switch,
            needs=("S3.01",),
        )

        def internal_denied() -> Any:
            if self.broker:
                return {"note": "switch policy comes from the broker's config"}
            msg = self.expect(
                ErrorCode.POLICY_DENIED,
                lambda: hyperward.create_switch(
                    self.n("swI"), type="internal", lib=self.lib
                ),
            )
            if ps_list(
                f"Get-VMSwitch -Name {q(self.n('swI'))} -ErrorAction SilentlyContinue"
            ):
                raise CheckFailed("a switch was made")
            return {"message": msg}

        self.op(
            "S3.03",
            3,
            "internal switch under the default (private only) policy is POLICY_DENIED",
            internal_denied,
        )

        def internal_allowed() -> Any:
            if self.broker:
                return {"note": "switch policy comes from the broker's config"}
            name = self.n("swI2")
            c, m = self.child_outcome(
                f"h.create_switch({name!r}, type='internal')",
                **self.tier_env(HYPERWARD_POLICY_SWITCHES="private,internal"),
            )
            if c != "OK":
                raise CheckFailed(f"internal switch gave {c}: {m}")
            found = ps_list(
                f"Get-VMSwitch -Name {q(name)} -ErrorAction SilentlyContinue | ForEach-Object {{ [string]$_.SwitchType }}"
            )
            return self.same(
                "internal switch", [("Get-VMSwitch type", found, ["Internal"])]
            )

        self.op(
            "S3.04",
            3,
            "internal switch when the policy allows it; compare with Get-VMSwitch",
            internal_allowed,
        )

        def nic_a() -> Any:
            g2 = self.own_vm(self.state["vm_g2"])
            sw = self.state["swA"]
            self.own_switch(sw.id)
            nic = hyperward.add_nic(g2, name="nic-a", switch=sw, lib=self.lib)
            self.capture("rasd_g2_after_nic_a", oracle_cim_rasd(g2))
            self.capture(
                "epasd_g2_after_nic_a",
                oracle_cim_rasd(g2, "Msvm_EthernetPortAllocationSettingData"),
            )
            o = oracle_nics(g2)
            if len(o) != 1:
                raise CheckFailed(f"Get-VMNetworkAdapter shows {len(o)} adapters")
            listed = hyperward.list_nics(g2, lib=self.lib)
            self.state["nic_a"] = nic
            detail = self.same(
                "add_nic",
                [
                    ("name", nic.name, o[0]["Name"]),
                    ("switch", o[0]["SwitchName"], sw.name),
                    ("list_nics switch", str(listed[0].switch_id), str(sw.id)),
                    ("mac", norm_mac(nic.mac_address), norm_mac(o[0]["MacAddress"])),
                ],
            )
            detail.update(
                mac_reported=nic.mac_address, mac_oracle=o[0]["MacAddress"], oracle=o[0]
            )
            self.point(
                "W13",
                "SETTLED"
                if norm_mac(nic.mac_address) == norm_mac(o[0]["MacAddress"])
                else "CONTRADICTED",
                f"hyperward reports {nic.mac_address!r}, Get-VMNetworkAdapter {o[0]['MacAddress']!r}",
            )
            return detail

        self.op(
            "S3.05",
            3,
            "add an adapter connected to the switch; compare with Get-VMNetworkAdapter",
            nic_a,
            ("W13",),
            needs=("S1.01", "S3.01"),
        )

        def nic_b_unconnected() -> Any:
            g2 = self.own_vm(self.state["vm_g2"])
            nic = hyperward.add_nic(g2, name="nic-b", lib=self.lib)
            o = [x for x in oracle_nics(g2) if x["Name"] == "nic-b"]
            if len(o) != 1:
                raise CheckFailed("Get-VMNetworkAdapter does not show nic-b once")
            self.state["nic_b"] = nic
            return self.same(
                "add_nic unconnected",
                [
                    ("hyperward switch_id", nic.switch_id, None),
                    ("SwitchName", o[0]["SwitchName"], None),
                ],
            )

        self.op(
            "S3.06",
            3,
            "add an adapter with no switch",
            nic_b_unconnected,
            needs=("S3.05",),
        )

        def connect_first() -> Any:
            g2 = self.own_vm(self.state["vm_g2"])
            sw = self.state["swA"]
            hyperward.connect_nic(g2, self.state["nic_b"], sw, lib=self.lib)
            o = [x for x in oracle_nics(g2) if x["Name"] == "nic-b"]
            return self.same(
                "first connect", [("SwitchName", o[0]["SwitchName"], sw.name)]
            )

        self.op(
            "S3.07",
            3,
            "connect the unconnected adapter (first connection)",
            connect_first,
            needs=("S3.06",),
        )

        def move() -> Any:
            g2 = self.own_vm(self.state["vm_g2"])
            sw_b = self.mk_switch("swB")
            self.state["swB"] = sw_b
            hyperward.connect_nic(g2, self.state["nic_b"], sw_b, lib=self.lib)
            o = {x["Name"]: x for x in oracle_nics(g2)}
            epasd = oracle_cim_rasd(g2, "Msvm_EthernetPortAllocationSettingData")
            detail = self.same(
                "move",
                [
                    ("nic-b SwitchName", o["nic-b"]["SwitchName"], sw_b.name),
                    (
                        "nic-a SwitchName untouched",
                        o["nic-a"]["SwitchName"],
                        self.state["swA"].name,
                    ),
                ],
            )
            detail["epasd_count_after_move"] = len(epasd)
            if len(epasd) != 2:
                self.point(
                    "W15",
                    "CONTRADICTED",
                    f"moved, but {len(epasd)} port allocation settings exist for two connected adapters: {epasd}",
                )
                raise CheckFailed(
                    f"{len(epasd)} port allocation settings for two connected adapters (expected 2)"
                )
            self.point(
                "W15",
                "SETTLED",
                "remove-then-add moved the adapter; two connected adapters have two port allocation settings",
            )
            return detail

        self.op(
            "S3.08",
            3,
            "move an adapter to another switch",
            move,
            ("W15",),
            needs=("S3.07",),
        )

        def default_switch() -> Any:
            g2 = self.own_vm(self.state["vm_g2"])
            found = ps_list(
                "Get-VMSwitch -Name 'Default Switch' -ErrorAction SilentlyContinue | ForEach-Object { $_.Id.Guid }"
            )
            if not found:
                self.point("W32", "INCONCLUSIVE", "this host has no Default Switch")
                raise CheckFailed("no Default Switch on this host; scenario not run")
            msg = self.expect(
                ErrorCode.POLICY_DENIED,
                lambda: hyperward.connect_nic(
                    g2, self.state["nic_b"], found[0], lib=self.lib
                ),
            )
            now_on = [x for x in oracle_nics(g2) if x["Name"] == "nic-b"][0][
                "SwitchName"
            ]
            self.point(
                "W32",
                "SETTLED",
                "connect to Default Switch refused with POLICY_DENIED; adapter stayed where it was",
            )
            return self.same(
                "default switch refusal",
                [("nic-b still on", now_on, self.state["swB"].name)],
            ) | {"message": msg}

        self.op(
            "S3.09",
            3,
            "connecting to the Default Switch is POLICY_DENIED and changes nothing",
            default_switch,
            ("W32",),
            needs=("S3.08",),
        )

        def disconnect() -> Any:
            g2 = self.own_vm(self.state["vm_g2"])
            hyperward.disconnect_nic(g2, self.state["nic_b"], lib=self.lib)
            o = [x for x in oracle_nics(g2) if x["Name"] == "nic-b"][0]
            listed = [
                n for n in hyperward.list_nics(g2, lib=self.lib) if n.name == "nic-b"
            ][0]
            detail = self.same(
                "disconnect",
                [
                    ("SwitchName", o["SwitchName"], None),
                    ("list_nics switch_id", listed.switch_id, None),
                ],
            )
            self.point(
                "W14",
                "SETTLED",
                "after disconnect both Get-VMNetworkAdapter and list_nics show no switch",
            )
            return detail

        self.op(
            "S3.10", 3, "disconnect an adapter", disconnect, ("W14",), needs=("S3.08",)
        )

        def remove_nic() -> Any:
            g2 = self.own_vm(self.state["vm_g2"])
            hyperward.remove_nic(g2, self.state["nic_b"], lib=self.lib)
            names = [x["Name"] for x in oracle_nics(g2)]
            epasd = oracle_cim_rasd(g2, "Msvm_EthernetPortAllocationSettingData")
            self.capture("epasd_g2_after_nic_b_removed", epasd)
            detail = self.same("remove_nic", [("remaining adapters", names, ["nic-a"])])
            detail["epasd_left"] = len(epasd)
            self.point(
                "W11",
                "SETTLED",
                "RemoveResourceSettings also accepted adapter and connection settings",
            )
            self.point(
                "W16",
                "SETTLED" if len(epasd) == 1 else "CONTRADICTED",
                f"{len(epasd)} port allocation setting(s) remain for nic-a only (expected 1): {epasd}",
            )
            return detail

        self.op(
            "S3.11",
            3,
            "remove an adapter; record whether its connection setting went with it",
            remove_nic,
            ("W16",),
            needs=("S3.10",),
        )

        def delete_connected() -> Any:
            g2 = self.own_vm(self.state["vm_g2"])
            sw = self.state["swA"]
            self.own_switch(sw.id)
            outcome: dict[str, Any]
            try:
                hyperward.delete_switch(sw, lib=self.lib)
                outcome = {"result": "deleted"}
            except HyperWardError as e:
                outcome = {"result": e.code.name, "message": e.message}
            gone = oracle_switch(str(sw.id)) is None
            nic = [x for x in oracle_nics(g2) if x["Name"] == "nic-a"]
            outcome.update(
                switch_gone_per_oracle=gone, nic_a_after=nic[0] if nic else None
            )
            if outcome["result"] == "deleted" and not gone:
                raise CheckFailed(
                    "delete_switch returned but Get-VMSwitch still lists it"
                )
            if outcome["result"] != "deleted" and gone:
                raise CheckFailed("delete_switch failed but the switch is gone")
            self.point("W18", "CAPTURED", outcome)
            return outcome

        self.op(
            "S3.12",
            3,
            "delete a switch that still has a connected adapter (a measurement)",
            delete_connected,
            ("W18",),
            needs=("S3.05",),
        )

        def tidy() -> Any:
            g2 = self.own_vm(self.state["vm_g2"])
            hyperward.remove_nic(g2, self.state["nic_a"], lib=self.lib)
            if oracle_nics(g2):
                raise CheckFailed("adapters remain")
            out = []
            for key in ("swA", "swB"):
                sw = self.state[key]
                if oracle_switch(str(sw.id)) is not None:
                    hyperward.delete_switch(self.own_switch(sw.id), lib=self.lib)
                if oracle_switch(str(sw.id)) is not None:
                    raise CheckFailed(f"{sw.name} remains after delete_switch")
                out.append(sw.name)
            return {"deleted": out}

        self.op(
            "S3.13",
            3,
            "remove the last adapter and delete both switches",
            tidy,
            needs=("S3.08",),
        )

    # ============================================================================================
    # Step 4
    # ============================================================================================
    def step4(self) -> None:
        def field(
            label: str,
            patch: dict[str, Any],
            key: str,
            oracle_key: str,
            convert: Callable[[Any], Any] = same_value,
            points: tuple[str, ...] = (),
            oconv: Callable[[Any], Any] = same_value,
        ) -> Callable[[], Any]:
            def run() -> Any:
                g2 = self.own_vm(self.state["vm_g2"])
                before = hyperward.get_vm_settings(g2, lib=self.lib)
                after = hyperward.modify_vm(g2, lib=self.lib, **patch)
                o = oracle_vm(g2)
                assert o is not None
                detail = self.same(
                    label,
                    [
                        (key, convert(getattr(after, key)), oconv(o[oracle_key])),
                        (
                            "requested",
                            convert(next(iter(patch.values()))),
                            oconv(o[oracle_key]),
                        ),
                    ],
                )
                others = {
                    k: (getattr(before, k), getattr(after, k))
                    for k in (
                        "memory_mb",
                        "processor_count",
                        "secure_boot",
                        "enhanced_session_transport",
                        "generation",
                    )
                    if k != key and getattr(before, k) != getattr(after, k)
                }
                if others:
                    raise CheckFailed(f"fields not in the patch changed: {others}")
                detail["other_fields_untouched"] = True
                for p in points:
                    self.point(
                        p,
                        "SETTLED",
                        f"{label}: read-back equals the oracle and the other fields were left alone",
                    )
                return detail

            return run

        self.op(
            "S4.01",
            4,
            "modify memory on an Off VM; others untouched",
            field(
                "memory",
                {"memory_mb": 768},
                "memory_mb",
                "MemoryStartupMB",
                points=("W03",),
            ),
            ("W03",),
            needs=("S1.01",),
        )
        self.op(
            "S4.02",
            4,
            "modify processors on an Off VM",
            field(
                "processors",
                {"processors": 1},
                "processor_count",
                "Processors",
                points=("W21",),
            ),
            ("W21",),
            needs=("S1.01",),
        )
        self.op(
            "S4.03",
            4,
            "turn secure boot off, then on",
            lambda: [
                field(
                    "secure boot off",
                    {"secure_boot": False},
                    "secure_boot",
                    "SecureBoot",
                    on_off,
                )(),
                field(
                    "secure boot on",
                    {"secure_boot": True},
                    "secure_boot",
                    "SecureBoot",
                    on_off,
                )(),
            ][-1],
            needs=("S1.01",),
        )
        self.op(
            "S4.04",
            4,
            "set the enhanced session transport to hvsocket, then vmbus",
            lambda: [
                field(
                    "transport hvsocket",
                    {"enhanced_session_transport": "hvsocket"},
                    "enhanced_session_transport",
                    "Transport",
                    lower,
                    oconv=lower,
                )(),
                field(
                    "transport vmbus",
                    {"enhanced_session_transport": "vmbus"},
                    "enhanced_session_transport",
                    "Transport",
                    lower,
                    oconv=lower,
                )(),
            ][-1],
            needs=("S1.01",),
        )

        def empty_patch() -> Any:
            return {
                "message": self.expect(
                    ErrorCode.INVALID_ARGUMENT,
                    lambda: hyperward.modify_vm(
                        self.own_vm(self.state["vm_g2"]), lib=self.lib
                    ),
                )
            }

        self.op(
            "S4.05",
            4,
            "an empty patch is INVALID_ARGUMENT",
            empty_patch,
            needs=("S1.01",),
        )

        def template() -> Any:
            if os.environ.get("HYPERWARD_SECURE_BOOT_TEMPLATES"):
                return {"note": "template ids are pinned: nothing to refuse"}
            hyperward.modify_vm(
                self.own_vm(self.state["vm_g2"]),
                secure_boot_template="microsoft-uefi-ca",
                lib=self.lib,
            )
            raise CheckFailed(
                "a template with no pinned id succeeded; the docs say NOT_IMPLEMENTED"
            )

        self.op(
            "S4.06",
            4,
            "name a secure boot template with no pinned id (documented NOT_IMPLEMENTED)",
            template,
            ("W31",),
            needs=("S1.01",),
        )

        def over() -> Any:
            if self.broker:
                return {"note": "limits come from the broker's config"}
            g2 = self.own_vm(self.state["vm_g2"])
            before = oracle_vm(g2)
            msg = self.expect(
                ErrorCode.POLICY_DENIED,
                lambda: hyperward.modify_vm(g2, memory_mb=4096, lib=self.lib),
            )
            after = oracle_vm(g2)
            if (
                before is None
                or after is None
                or after["MemoryStartupMB"] != before["MemoryStartupMB"]
            ):
                raise CheckFailed("memory changed despite the refusal")
            return {"message": msg}

        self.op(
            "S4.07",
            4,
            "modify over the policy limit is POLICY_DENIED and changes nothing",
            over,
            needs=("S1.01",),
        )

        def matrix() -> Any:
            g2 = self.own_vm(self.state["vm_g2"])
            probe_disk = self.disk("disk-hot")
            fields: dict[str, Callable[[], Any]] = {
                "memory_mb": lambda: hyperward.modify_vm(
                    g2, memory_mb=1024, lib=self.lib
                ),
                "processors": lambda: hyperward.modify_vm(
                    g2, processors=2, lib=self.lib
                ),
                "secure_boot": lambda: hyperward.modify_vm(
                    g2, secure_boot=False, lib=self.lib
                ),
                "enhanced_session_transport": lambda: hyperward.modify_vm(
                    g2, enhanced_session_transport="hvsocket", lib=self.lib
                ),
            }
            hot: dict[str, Callable[[], Any]] = {
                "attach_disk (create)": lambda: hyperward.attach_disk(
                    g2, probe_disk, create_size_gb=1, lib=self.lib
                ),
                "add_nic": lambda: hyperward.add_nic(g2, name="nic-hot", lib=self.lib),
            }
            table: dict[str, dict[str, str]] = {}
            bad: list[str] = []
            for state_name, enter in (
                ("Running", ["start"]),
                ("Paused", ["pause"]),
                ("Saved", ["resume", "save"]),
            ):
                for action in enter:
                    hyperward.power(g2, action, lib=self.lib)
                table[state_name] = {
                    "state_reported": hyperward.get_vm_settings(
                        g2, lib=self.lib
                    ).state.value
                }
                for label, call in list(fields.items()) + (
                    list(hot.items()) if state_name == "Running" else []
                ):
                    try:
                        call()
                        table[state_name][label] = "OK"
                    except HyperWardError as e:
                        table[state_name][label] = f"{e.code.name}: {e.message}"
                        if e.code not in (ErrorCode.INVALID_STATE,):
                            bad.append(f"{state_name}/{label}: {e.code.name}")
                self.capture(f"oracle_g2_after_{state_name}", oracle_vm(g2))
            # back to Off whatever happened, so later steps and the cleanup see a plain VM
            for attempt in ("turn_off", "start", "turn_off"):
                state = hyperward.get_vm_settings(g2, lib=self.lib).state.value
                if state == "Off":
                    break
                if attempt == "start" and state != "Saved":
                    continue
                if attempt == "turn_off" and state == "Saved":
                    continue
                hyperward.power(g2, attempt, lib=self.lib)
            if hyperward.get_vm_settings(g2, lib=self.lib).state.value != "Off":
                raise CheckFailed("could not return the VM to Off")
            running = table["Running"]
            self.point(
                "W22",
                "CAPTURED",
                {
                    s: {
                        k: v
                        for k, v in t.items()
                        if k in ("memory_mb", "processors", "secure_boot")
                    }
                    for s, t in table.items()
                },
            )
            self.point(
                "W23",
                "CAPTURED",
                {s: t.get("enhanced_session_transport") for s, t in table.items()},
            )
            self.point("W29", "CAPTURED", {k: running.get(k) for k in hot})
            if bad:
                raise CheckFailed(
                    "outcomes other than OK or INVALID_STATE: " + "; ".join(bad)
                )
            return table

        self.op(
            "S4.08",
            4,
            "state matrix: each field (and hot-add) while Running, Paused, Saved; record what is accepted",
            matrix,
            ("W22", "W23", "W29"),
            needs=("S1.01",),
        )

        def host() -> Any:
            h0 = hyperward.get_host_settings(lib=self.lib)
            o0 = oracle_host()
            detail = self.same(
                "host read",
                [
                    (
                        "enhanced_session_mode",
                        h0.enhanced_session_mode,
                        o0["EnableEnhancedSessionMode"],
                    ),
                    (
                        "default_vhd_path",
                        norm_path(h0.default_vhd_path or ""),
                        norm_path(o0["VirtualHardDiskPath"] or ""),
                    ),
                ],
            )
            flipped: Any = None
            try:
                flipped = hyperward.set_enhanced_session_mode(
                    not h0.enhanced_session_mode, lib=self.lib
                )
                o1 = oracle_host()
                detail.update(
                    self.same(
                        "host flip",
                        [
                            (
                                "returned",
                                flipped.enhanced_session_mode,
                                not h0.enhanced_session_mode,
                            ),
                            (
                                "Get-VMHost",
                                o1["EnableEnhancedSessionMode"],
                                not h0.enhanced_session_mode,
                            ),
                        ],
                    )
                )
            finally:
                hyperward.set_enhanced_session_mode(
                    h0.enhanced_session_mode, lib=self.lib
                )
            if oracle_host()["EnableEnhancedSessionMode"] != h0.enhanced_session_mode:
                raise CheckFailed(
                    "the host setting was not restored; restore it with Set-VMHost -EnableEnhancedSessionMode"
                )
            self.point(
                "W20",
                "SETTLED",
                "ModifyServiceSettings accepted EnhancedSessionModeEnabled; Get-VMHost agrees; restored",
            )
            return detail

        if self.host_setting:
            self.op(
                "S4.09",
                4,
                "host enhanced session mode: read, flip, compare with Get-VMHost, flip back",
                host,
                ("W20",),
            )
        else:
            self.skip(
                "S4.09",
                4,
                "host enhanced session mode: read, flip, compare with Get-VMHost, flip back",
                "not requested: pass -IncludeHostSetting (it flips a host-wide setting and flips it back)",
            )

    # ============================================================================================
    # Step 5
    # ============================================================================================
    def step5(self) -> None:
        # Export root must not overlap attach root; use a subdirectory of the export root.
        export_root = self.scratch.parent / f"{self.scratch.name}-export"
        export_root.mkdir(exist_ok=True)
        export_dir = export_root / "export-1"

        def make_source() -> Any:
            info = self.mk_vm("exp", generation=2, memory_mb=512, processors=1)
            d = hyperward.attach_disk(
                info.id, self.disk("disk-e"), create_size_gb=1, lib=self.lib
            )
            self.state["vm_exp"] = str(info.id)
            return {"vm": info.name, "disk": d.path}

        self.op(
            "S5.00", 5, "make the VM to export (with a 1 GB dynamic disk)", make_source
        )

        def export() -> Any:
            vm = self.own_vm(self.state["vm_exp"])
            t = time.monotonic()
            info = hyperward.export_vm(vm, str(export_dir), lib=self.lib)
            secs = round(time.monotonic() - t, 1)
            files = sorted(
                str(p.relative_to(export_dir))
                for p in export_dir.rglob("*")
                if p.is_file()
            )
            if not files:
                raise CheckFailed(
                    "export reported success and the directory holds no files"
                )
            self.state["export_files"] = files
            if not any(f.lower().endswith(".vhdx") for f in files):
                raise CheckFailed(
                    f"copy_storage was asked for and no VHDX was exported: {files}"
                )
            self.point(
                "W24",
                "SETTLED",
                f"export accepted; directory created by the service or by hyperward, holds {len(files)} files",
            )
            self.point("W25", "CAPTURED", f"{secs} s for a 1 GB dynamic disk")
            return {
                "info": {
                    "vm_id": str(info.vm_id),
                    "directory": info.directory,
                    "copied_storage": info.copied_storage,
                },
                "seconds": secs,
                "files": files,
            }

        self.op(
            "S5.01",
            5,
            "export an Off VM and list what was written",
            export,
            ("W24", "W25"),
            needs=("S5.00",),
        )

        def existing() -> Any:
            return {
                "message": self.expect(
                    ErrorCode.ALREADY_EXISTS,
                    lambda: hyperward.export_vm(
                        self.own_vm(self.state["vm_exp"]), str(export_dir), lib=self.lib
                    ),
                )
            }

        self.op(
            "S5.02",
            5,
            "export to an existing directory is ALREADY_EXISTS",
            existing,
            needs=("S5.01",),
        )

        def outside() -> Any:
            target = self.scratch.parent / f"{PREFIX}canary-{self.rid}-export"
            msg = self.expect(
                ErrorCode.POLICY_DENIED,
                lambda: hyperward.export_vm(
                    self.own_vm(self.state["vm_exp"]), str(target), lib=self.lib
                ),
            )
            if target.exists():
                raise CheckFailed("the directory outside the roots was created")
            return {"message": msg}

        self.op(
            "S5.03",
            5,
            "export to a directory outside the roots is POLICY_DENIED and creates nothing",
            outside,
            needs=("S5.00",),
        )

        def running() -> Any:
            vm = self.own_vm(self.state["vm_exp"])
            hyperward.power(vm, PowerAction.START, lib=self.lib)
            try:
                msg = self.expect(
                    ErrorCode.INVALID_STATE,
                    lambda: hyperward.export_vm(
                        vm, str(self.scratch.parent / f"{self.scratch.name}-export" / "running"), lib=self.lib
                    ),
                )
            finally:
                hyperward.power(vm, PowerAction.TURN_OFF, lib=self.lib)
            if (self.scratch.parent / f"{self.scratch.name}-export" / "running").exists():
                raise CheckFailed("a directory was created for the refused export")
            return {"message": msg}

        self.op(
            "S5.04",
            5,
            "export a Running VM is INVALID_STATE",
            running,
            needs=("S5.00",),
        )

        def imp() -> Any:
            files = self.state.get("export_files", [])
            defs = [f for f in files if f.lower().endswith((".vmcx", ".xml", ".exp"))]
            if not defs:
                raise CheckFailed(f"no definition file in the export: {files}")
            source = self.state["vm_exp"]
            # The definition names the source's own disks, and a disk attached to another VM is refused, so the source goes
            # first. Its disk files stay.
            hyperward.delete_vm(
                self.own_vm(source), confirm_name=self.vms[source], lib=self.lib
            )
            tried: dict[str, str] = {}
            for rel in defs:
                path = str(export_dir / rel)
                try:
                    vm = hyperward.import_vm(path, lib=self.lib)
                except HyperWardError as e:
                    tried[rel] = f"{e.code.name}: {e.message}"
                    if e.code == ErrorCode.NOT_IMPLEMENTED:
                        self.point(
                            "W26",
                            "CAPTURED",
                            f"import refuses on the real backend: {e.message}",
                        )
                        raise
                    continue
                self.vms[str(vm.id)] = vm.name
                o = oracle_vm(str(vm.id))
                if o is None:
                    raise CheckFailed("import returned a VM that Get-VM does not find")
                detail = self.same(
                    "import",
                    [
                        ("id differs from the source", str(vm.id) != source, True),
                        ("name", vm.name, o["Name"]),
                        ("state", vm.state.value, "Off"),
                    ],
                )
                detail["definition"] = rel
                self.point(
                    "W26", "SETTLED", f"imported {rel} under a new id; Get-VM agrees"
                )
                return detail
            raise CheckFailed(f"no definition imported: {tried}")

        self.op(
            "S5.05",
            5,
            "import the export under a new id, once the source VM is deleted",
            imp,
            ("W26",),
            needs=("S5.01",),
        )

        self.skip(
            "S5.06",
            5,
            "import a definition that points a disk outside the roots",
            "manual: needs a hand-edited .xml definition (see docs/real-host-verification.md)",
        )

    # ============================================================================================
    # Step 6
    # ============================================================================================
    def step6(self) -> None:
        def make() -> Any:
            info = self.mk_vm("del", generation=2, memory_mb=512, processors=1)
            vm = str(info.id)
            disk = self.disk("disk-f")
            hyperward.attach_disk(vm, disk, create_size_gb=1, lib=self.lib)
            cp = hyperward.create_checkpoint(vm, "hw-prov-cp", lib=self.lib)
            o = oracle_vm(vm)
            assert o is not None
            snaps = ps_list(
                f"Get-VMSnapshot -VMName {q(info.name)} | ForEach-Object {{ $_.Id.Guid }}"
            )
            self.state.update(
                vm_del=vm,
                vm_del_name=info.name,
                del_disk=disk,
                del_snapshots=snaps,
                del_path=o["Path"],
                del_cfg=o["ConfigurationLocation"],
            )
            if not snaps:
                raise CheckFailed("the checkpoint is not visible to Get-VMSnapshot")
            return {
                "checkpoint": str(getattr(cp, "id", cp)),
                "snapshots_oracle": snaps,
                "vm_path": o["Path"],
                "configuration_location": o["ConfigurationLocation"],
            }

        self.op("S6.00", 6, "make a VM with a disk and a checkpoint", make)

        def running() -> Any:
            vm = self.own_vm(self.state["vm_del"])
            name = self.state["vm_del_name"]
            out: dict[str, str] = {}
            hyperward.power(vm, PowerAction.START, lib=self.lib)
            try:
                out["Running"] = self.expect(
                    ErrorCode.INVALID_STATE,
                    lambda: hyperward.delete_vm(vm, confirm_name=name, lib=self.lib),
                )
                hyperward.power(vm, PowerAction.PAUSE, lib=self.lib)
                out["Paused"] = self.expect(
                    ErrorCode.INVALID_STATE,
                    lambda: hyperward.delete_vm(vm, confirm_name=name, lib=self.lib),
                )
            finally:
                hyperward.power(vm, PowerAction.TURN_OFF, lib=self.lib)
            if oracle_vm(vm) is None:
                raise CheckFailed("the VM is gone after refused deletes")
            return out

        self.op(
            "S6.01",
            6,
            "delete while Running and while Paused is INVALID_STATE",
            running,
            needs=("S6.00",),
        )

        def wrong_name() -> Any:
            vm = self.own_vm(self.state["vm_del"])
            msg = self.expect(
                ErrorCode.INVALID_ARGUMENT,
                lambda: hyperward.delete_vm(
                    vm, confirm_name=self.state["vm_del_name"].upper(), lib=self.lib
                ),
            )
            if oracle_vm(vm) is None:
                raise CheckFailed("the VM is gone after a wrong confirm_name")
            return {"message": msg}

        self.op(
            "S6.02",
            6,
            "wrong confirm_name is INVALID_ARGUMENT and the VM remains",
            wrong_name,
            needs=("S6.00",),
        )

        def unknown() -> Any:
            ghost = "00000000-0000-0000-0000-0000000000ff"
            if oracle_vm(ghost) is not None:
                raise CheckFailed(
                    "the all-zero test id exists on this host; not touching it"
                )
            # nothing exists under this id, so this cannot touch a VM the run did not create
            return {
                "message": self.expect(
                    ErrorCode.NOT_FOUND,
                    lambda: hyperward.delete_vm(ghost, confirm_name="x", lib=self.lib),
                )
            }

        self.op("S6.03", 6, "an unknown id is NOT_FOUND", unknown)

        def scope() -> Any:
            if self.broker:
                return {"note": "the VM scope is the broker's config"}
            other = self.own_vm(self.state["vm_g1"])
            target = self.own_vm(self.state["vm_del"])
            c, m = self.child_outcome(
                f"h.delete_vm({target!r}, confirm_name={self.state['vm_del_name']!r})",
                **self.tier_env(HYPERWARD_POLICY_VMS=other),
            )
            if c != "POLICY_DENIED":
                raise CheckFailed(f"out-of-scope delete gave {c}: {m}")
            if oracle_vm(target) is None:
                raise CheckFailed("the out-of-scope VM was deleted")
            return {"message": m}

        self.op(
            "S6.04",
            6,
            "an out-of-scope VM is POLICY_DENIED and remains",
            scope,
            needs=("S6.00",),
        )

        def delete_off() -> Any:
            vm = self.own_vm(self.state["vm_del"])
            snaps, disk, path, cfg = (
                self.state["del_snapshots"],
                self.state["del_disk"],
                self.state["del_path"],
                self.state["del_cfg"],
            )
            hyperward.delete_vm(
                vm, confirm_name=self.state["vm_del_name"], lib=self.lib
            )
            if oracle_vm(vm) is not None:
                raise CheckFailed("Get-VM still lists the VM after delete_vm")
            snap_left = []
            for s in snaps:
                snap_left += ps_list(
                    f"Get-CimInstance -Namespace root\\virtualization\\v2 -ClassName Msvm_VirtualSystemSettingData | Where-Object {{ $_.InstanceID -like {q('*' + s + '*')} }} | ForEach-Object {{ $_.InstanceID }}"
                )
            left = {
                "disk_file_exists": os.path.exists(disk),
                "vm_path_exists": bool(path) and os.path.exists(path),
                "configuration_location_exists": bool(cfg) and os.path.exists(cfg),
            }
            files = []
            for folder in {p for p in (path, cfg) if p and os.path.isdir(p)}:
                files += [
                    str(p) for p in pathlib.Path(folder).rglob("*") if p.is_file()
                ][:40]
            detail = {
                "checkpoint_settings_left": snap_left,
                **left,
                "files_left_under_vm_folders": files,
            }
            self.point(
                "W27",
                "SETTLED" if not snap_left else "CONTRADICTED",
                "deleted a VM that had a checkpoint; "
                + (
                    f"checkpoint settings still present: {snap_left}"
                    if snap_left
                    else "no checkpoint settings remain"
                ),
            )
            self.point(
                "W28", "SETTLED" if left["disk_file_exists"] else "CONTRADICTED", detail
            )
            if not left["disk_file_exists"]:
                raise CheckFailed(
                    "the disk file is gone after delete_vm; nothing here may delete disks"
                )
            return detail

        self.op(
            "S6.05",
            6,
            "delete the Off VM; record checkpoint, disk file and leftover folder behaviour",
            delete_off,
            ("W27", "W28"),
            needs=("S6.00",),
        )

    def run(self) -> None:
        self.r.data["host"] = oracle_host()
        for step in (
            self.step1,
            self.step2,
            self.step3,
            self.step4,
            self.step5,
            self.step6,
        ):
            try:
                step()
            except Exception as e:  # never let one step's harness bug skip the rest
                self.r.data["operations"].append(
                    {
                        "id": f"{step.__name__}-harness",
                        "step": 0,
                        "title": "harness error",
                        "status": "FAIL",
                        "error": {
                            "code": "HARNESS",
                            "message": f"{type(e).__name__}: {e}",
                            "trace": traceback.format_exc(limit=6),
                        },
                        "detail": None,
                        "seconds": None,
                    }
                )
        for pid, p in self.r.data["wmi_points"].items():
            if p["status"] == "NOT_RUN":
                p["evidence"] = (
                    "the operation that settles it did not reach it (see the operations list)"
                )
        self.r.data["created"] = {"vms": self.vms, "switches": self.switches}


def merge_cleanup(results: pathlib.Path, cleanup: pathlib.Path) -> int:
    data = (
        json.loads(results.read_text(encoding="utf-8"))
        if results.exists()
        else {"schema": 1, "operations": [], "note": "the run produced no results file"}
    )
    data["cleanup"] = json.loads(cleanup.read_text(encoding="utf-8-sig"))
    results.write_text(json.dumps(data, indent=2), encoding="utf-8")
    return 0


def summary(data: dict[str, Any]) -> str:
    counts: dict[str, int] = {}
    for e in data["operations"]:
        counts[e["status"]] = counts.get(e["status"], 0) + 1
    points: dict[str, int] = {}
    for p in data["wmi_points"].values():
        points[p["status"]] = points.get(p["status"], 0) + 1
    return f"operations {counts}; WMI points {points}"


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--results", required=True)
    ap.add_argument("--scratch")
    ap.add_argument("--run-id")
    ap.add_argument("--host-setting", action="store_true")
    ap.add_argument("--merge-cleanup", metavar="CLEANUP_JSON")
    args = ap.parse_args()
    results_path = pathlib.Path(args.results)
    if args.merge_cleanup:
        return merge_cleanup(results_path, pathlib.Path(args.merge_cleanup))
    if os.environ.get("HYPERWARD_REAL_HYPERV") != "1":
        print("refusing: HYPERWARD_REAL_HYPERV=1 is not set", file=sys.stderr)
        return 2
    if os.environ.get("HYPERWARD_BACKEND"):
        print(
            "refusing: HYPERWARD_BACKEND is set, so the DLL would use a fake backend and every result would be meaningless",
            file=sys.stderr,
        )
        return 2
    if os.environ.get("HYPERWARD_TEST_HOOKS"):
        print("refusing: HYPERWARD_TEST_HOOKS is set, which enables the fake backend and guest loopback", file=sys.stderr)
        return 2
    if not args.scratch or not args.run_id:
        print(
            "refusing: --scratch and --run-id are required (start this through scripts/verify-provision.ps1)",
            file=sys.stderr,
        )
        return 2
    scratch = pathlib.Path(args.scratch)
    if not scratch.name.startswith(PREFIX) or not (scratch / ".hw-prov-owned").exists():
        print(
            f"refusing: {scratch} is not a scratch directory made by verify-provision.ps1",
            file=sys.stderr,
        )
        return 2
    # the policy is read when the library first loads, so it is set before anything calls it
    if not os.environ.get("HYPERWARD_BROKER_PIPE"):
        os.environ["HYPERWARD_POLICY"] = "read,operate,provision,destructive"
        os.environ["HYPERWARD_POLICY_PATHS"] = str(scratch)
        # Export root must not overlap attach root; create a sibling directory for exports.
        export_root = scratch.parent / f"{scratch.name}-export"
        export_root.mkdir(exist_ok=True)
        os.environ["HYPERWARD_POLICY_EXPORT_PATHS"] = str(export_root)
        os.environ["HYPERWARD_POLICY_LIMITS"] = (
            "memory_mb=2048,processors=4,vms=1000,disk_gb=4"
        )
        os.environ["HYPERWARD_POLICY_SWITCHES"] = "private"
        os.environ.pop("HYPERWARD_POLICY_VMS", None)
    results = Results(results_path, args.run_id, scratch)
    try:
        run = Run(results, scratch, args.run_id, args.host_setting)
        existing = [
            v.name for v in run.lib.list_vms() if v.name.startswith(PREFIX)
        ] + [
            s.name
            for s in hyperward.list_switches(lib=run.lib)
            if s.name.startswith(PREFIX)
        ]
        if existing:
            print(
                f"refusing: VMs or switches with the prefix {PREFIX} exist: {existing}",
                file=sys.stderr,
            )
            return 2
        run.run()
    except HyperWardError as e:
        results.data["fatal"] = f"{e.code.name}: {e.message}"
        print(f"fatal: {results.data['fatal']}", file=sys.stderr)
        return 3
    finally:
        results.data["finished"] = now()
        results.save()
    print(summary(results.data))
    return 1 if any(e["status"] == "FAIL" for e in results.data["operations"]) else 0


if __name__ == "__main__":
    sys.exit(main())
