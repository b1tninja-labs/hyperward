"""The hyperward side of pxekit's Hyper-V network-boot lab (pxekit docs/hyperv-runbook.md, docs/hyperward-contract.md).

It makes ONE dedicated internal switch and one VM per generation, runs `pxeserve` as a child process on the host while a
guest tries to network boot, records the evidence in a run folder, and removes exactly what it made.

    A  generation 1, legacy adapter, BIOS PXE          boot file for option 93 = 0
    B  generation 2, synthetic adapter, UEFI PXE       boot file for option 93 = 7 (Secure Boot off)
    C  generation 2, UEFI HTTP Boot (a measurement)    http boot url for option 93 = 16

Default is a DRY RUN: it prints the plan, the operator's instructions and every check it can make without changing
anything (it reads the VM and switch lists, hashes the boot files and runs `pxeserve --print-config`, which opens no
socket). A real run needs `--execute` AND HYPERWARD_LAB_I_HAVE_THE_OWNERS_WORD=1 in the environment, and is refused
when the policy grants a TPM or an external switch. Host-side steps hyperward cannot do (the host address on
`vEthernet (<prefix>)`, the firewall rule, packet capture, the generation 2 boot order) are printed for the operator and
never executed. No boot loader is downloaded or run by this script; the operator supplies the files in --root.

It touches only objects it created in the same run: it refuses when anything on the host already has a name starting
with the prefix, creates only an `internal` switch, and the cleanup (in a `finally`) removes only the ids it recorded,
then checks by name prefix that nothing is left. Nothing here has run on a real host.

Exit codes: 0 done (a negative boot result is still a result), 1 a scenario could not be set up or run, 2 refused or a
preflight check failed (nothing was created), 3 fatal error, 4 the cleanup left something.
"""

from __future__ import annotations

import argparse
import dataclasses
import datetime
import hashlib
import json
import os
import pathlib
import queue
import re
import subprocess
import sys
import tempfile
import threading
import time
from collections.abc import Sequence
from typing import Any, TextIO

HERE = pathlib.Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent.parent / "python"))

import hyperward  # noqa: E402
from hyperward import ErrorCode, HyperWardError, NativeLibrary  # noqa: E402
from hyperward import broker as broker_module  # noqa: E402
from hyperward import policy as policy_module  # noqa: E402

OWNERS_WORD_VAR = "HYPERWARD_LAB_I_HAVE_THE_OWNERS_WORD"
GUARD_WORD = "no-other-dhcp-server-on-this-switch"
PREFIX_RE = re.compile(r"^[a-z][a-z0-9-]{2,23}$")
MARKER = ".pxelab-run"
REQUIRED_TIERS = ("read", "operate", "provision", "destructive")
BOOT_ORDER = ["pxe", "cd", "ide", "floppy"]


class Refused(Exception):
    """The run must not start; nothing has been created."""


class ScenarioFailed(Exception):
    """One scenario could not be set up or run; the rest and the cleanup continue."""


# ----------------------------------------------------------------------------------------------
# The scenarios, from docs/hyperv-runbook.md sections 4 to 6.
# ----------------------------------------------------------------------------------------------
@dataclasses.dataclass(frozen=True)
class Scenario:
    key: str
    title: str
    generation: int
    vm_suffix: str
    arch: int
    uefi_boot: bool  # False: the BIOS file; True: the UEFI file
    http: bool
    capture_name: str
    firmware_text: str


SCENARIOS = {
    "a": Scenario(
        "a",
        "Generation 1, legacy adapter, BIOS PXE",
        1,
        "g1",
        0,
        False,
        False,
        "Gen1Legacy",
        "BIOS, legacy adapter",
    ),
    "b": Scenario(
        "b",
        "Generation 2, synthetic adapter, UEFI PXE, Secure Boot off",
        2,
        "g2",
        7,
        True,
        False,
        "Gen2Pxe",
        "UEFI, synthetic adapter, Secure Boot off",
    ),
    "c": Scenario(
        "c",
        "Generation 2, UEFI HTTP Boot (a measurement; a negative result is a result)",
        2,
        "g2",
        16,
        True,
        True,
        "Gen2Http",
        "UEFI HTTP Boot, synthetic adapter, Secure Boot off",
    ),
}


def normalize_mac(text: str) -> str:
    """12 upper-case hex digits from 12 hex digits or six pairs joined by one kind of ':' or '-'.

    Refuses anything else, an all-zero address and a multicast one (low bit of the first octet), the
    same strict rules as hyperward's add_vm_nic.
    """
    if len(text) == 17 and text[2] in ":-" and all(c == text[2] for c in text[2::3]):
        digits = "".join(text[i : i + 2] for i in range(0, 17, 3))
    else:
        digits = text
    if len(digits) != 12 or any(c not in "0123456789abcdefABCDEF" for c in digits):
        raise Refused(
            "--static-mac is 12 hex digits or six pairs joined by ':' or '-' (aa:bb:cc:dd:ee:ff)"
        )
    digits = digits.upper()
    if int(digits, 16) == 0:
        raise Refused("--static-mac is the all-zero address")
    if int(digits[:2], 16) & 1:
        raise Refused(
            "--static-mac is a multicast address (low bit of the first octet set)"
        )
    return digits


@dataclasses.dataclass
class Options:
    prefix: str
    scenarios: list[str]
    root: pathlib.Path | None
    bios_file: str
    uefi_file: str
    host_ip: str
    prefix_length: int
    http_port: int
    pxeserve: str | None
    run_dir: pathlib.Path
    execute: bool
    operator_steps_done: bool
    go_timeout: float
    hold_seconds: float
    settle_seconds: float
    ready_timeout: float
    stop_timeout: float
    stop_method: str
    memory_mb: int
    emit_json: bool
    extra_args: list[str] = dataclasses.field(default_factory=list)
    marker_ocr: str | None = None
    static_mac: str | None = None

    @property
    def switch(self) -> str:
        return self.prefix

    def vm_name(self, scenario: Scenario) -> str:
        return f"{self.prefix}-{scenario.vm_suffix}"

    @property
    def interface(self) -> str:
        return f"vEthernet ({self.prefix}_Internal)"

    def boot_file(self, scenario: Scenario) -> str:
        return self.uefi_file if scenario.uefi_boot else self.bios_file

    def http_url(self, scenario: Scenario) -> str:
        return f"http://{self.host_ip}:{self.http_port}/{self.boot_file(scenario)}"

    def pxeserve_args(
        self, scenario: Scenario, log_file: pathlib.Path | None
    ) -> list[str]:
        """The argument vector for one scenario (docs/hyperv-runbook.md section 2; full DHCP is safe only on this dedicated switch)."""
        assert self.root is not None
        args = [
            "--bind", self.host_ip,
            "--root", str(self.root),
            "--mode", "dhcp",
            "--switch", self.switch,
            "--i-am-the-only-dhcp-server", GUARD_WORD,
        ]  # fmt: skip
        if scenario.http:
            args += [
                "--http-boot-url",
                f"{scenario.arch}={self.http_url(scenario)}",
                "--http-port",
                str(self.http_port),
            ]
        else:
            args += ["--arch", f"{scenario.arch}={self.boot_file(scenario)}"]
        if log_file is not None:
            args += ["--log-file", str(log_file)]
        return args + list(self.extra_args)


def stamp() -> str:
    return datetime.datetime.now(datetime.UTC).strftime("%Y%m%dT%H%M%SZ")


def sha256_file(path: pathlib.Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for block in iter(lambda: handle.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def inside_git_repository(path: pathlib.Path) -> pathlib.Path | None:
    """The nearest ancestor (or the path itself) that holds a `.git`, or None. `path` need not exist."""
    current = path.resolve()
    for candidate in (current, *current.parents):
        if (candidate / ".git").exists():
            return candidate
    return None


def is_inside(child: pathlib.Path, parent: pathlib.Path) -> bool:
    child, parent = child.resolve(), parent.resolve()
    return child == parent or parent in child.parents


# ----------------------------------------------------------------------------------------------
# The pxeserve decision log (docs/hyperward-contract.md "Standard error and the log").
# ----------------------------------------------------------------------------------------------
_PAIR = re.compile(r'(\w+)=("(?:[^"\\]|\\.)*"|\S+)')


def parse_log_line(line: str) -> dict[str, str]:
    out: dict[str, str] = {}
    for key, value in _PAIR.findall(line):
        if value.startswith('"') and value.endswith('"') and len(value) >= 2:
            value = value[1:-1].replace('\\"', '"').replace("\\\\", "\\")
        out[key] = value
    return out


def _mac_key(text: str | None) -> str | None:
    """A MAC from a log line or a read-back, as 12 upper-case hex digits, or None if it is not one."""
    if not text:
        return None
    try:
        return normalize_mac(text)
    except Refused:
        return None


def evaluate_level1(
    log_text: str,
    scenario: Scenario,
    boot_file: str,
    hash_ok: bool,
    server_alive: bool,
    expected_mac: str | None = None,
) -> dict[str, Any]:
    """Level 1 of the runbook's "What pass means": offered for the guest's MAC, then served over TFTP or HTTP, with no
    refused or dropped line for that MAC. Level 2 (the guest ran the program) is evaluate_level2."""
    rows = [parse_log_line(line) for line in log_text.splitlines() if line.strip()]
    if expected_mac is not None:
        # The guest has a static MAC: of the lines that name a MAC (DHCP), look only at that address's, not at whatever else
        # was on the wire. TFTP and HTTP lines name no MAC (`mac=-`): they are kept, since the lab's switch is dedicated to
        # the one guest and dropping them would throw away the proof that the file was served.
        want = _mac_key(expected_mac)
        rows = [
            r
            for r in rows
            if r.get("mac") in (None, "", "-") or _mac_key(r.get("mac")) == want
        ]
    wanted = "http" if scenario.http else "tftp"
    observed = sorted(
        {
            f"class={r.get('class', '-')} arch={r.get('arch', '-')}"
            for r in rows
            if r.get("proto") in ("dhcp", "proxydhcp")
        }
    )
    offered = [
        i
        for i, r in enumerate(rows)
        if r.get("proto") == "dhcp" and r.get("decision") == "offered"
    ]
    served = [
        i
        for i, r in enumerate(rows)
        if r.get("proto") == wanted and r.get("decision") == "served"
    ]
    reasons: list[str] = []
    mac = rows[served[0]].get("mac", "-") if served else None
    if expected_mac is not None and offered:
        mac = expected_mac  # the TFTP line names no MAC; the guest is the one whose DHCP lines matched
    if not offered:
        reasons.append(
            "no DHCP offer was logged (no DISCOVER from the guest, a guard, the firewall or the bind)"
        )
    if not served:
        reasons.append(
            f"no {wanted} 'served' line was logged"
            + (
                " after an offer (the guest never asked for the file)"
                if offered
                else ""
            )
        )
    if offered and served and min(offered) > min(served):
        reasons.append("the file was served before any offer was logged")
    if mac is not None and mac != "-":
        bad = [
            r
            for r in rows
            if _mac_key(r.get("mac")) == _mac_key(mac)
            and r.get("decision") in ("refused", "dropped")
        ]
        if bad:
            reasons.append(f"{len(bad)} refused or dropped line(s) for {mac}")
    if not server_alive:
        reasons.append("pxeserve exited before the run ended")
    if not hash_ok:
        reasons.append("the boot file on disk no longer matches the recorded SHA-256")
    names_file = (
        bool(served) and boot_file.lower() in " ".join(rows[served[0]].values()).lower()
    )
    return {
        "level1": "PASS" if not reasons else "NEGATIVE",
        "reasons": reasons,
        "guest_mac": mac,
        "static_mac_used_for_lookup": expected_mac,
        "observed_class_and_arch": observed,
        "served_line_names_the_file": names_file,
        "decision_lines": len(rows),
        "level2": "SKIPPED: --marker-ocr not given (the marker on the console screenshot was not checked)",
    }


MARKERS = {False: "PXEKIT-NBP-BIOS-OK", True: "PXEKIT-NBP-UEFI-OK"}


def marker_for(scenario: Scenario) -> str:
    """The text pxekit's marker boot program draws on the console: one for the BIOS program, one for the UEFI one."""
    return MARKERS[bool(scenario.uefi_boot)]


def squash(text: str) -> str:
    """Upper case with every whitespace character removed: OCR splits and re-wraps a line at will."""
    return "".join(text.split()).upper()


def evaluate_level2(
    png: pathlib.Path | None,
    scenario: Scenario,
    ocr_command: str | None,
    timeout: float = 60.0,
) -> dict[str, Any]:
    """Level 2 of the runbook's "What pass means": the guest ran the program, so its marker is on the console screenshot.

    The standard library cannot read text out of a PNG, so this is an opt-in hook: `ocr_command` is an executable (a .py
    file runs under this interpreter) that is run with the PNG path as its last argument, with no shell, and must print
    the text it read on stdout. With no command the check is SKIPPED, never PASS. PASS means the marker was found;
    NEGATIVE that the tool ran and did not find it (the guest may be slower, or the OCR may have misread);
    ERROR that there was nothing to read or the tool failed. The text is the guest's: it is searched, never obeyed."""
    marker = marker_for(scenario)
    out: dict[str, Any] = {"marker": marker, "level2": "SKIPPED"}
    if not ocr_command:
        out["detail"] = "--marker-ocr not given: the screenshot was not read"
        return out
    if png is None or not png.is_file():
        out.update(level2="ERROR", detail="no console screenshot was saved to read")
        return out
    try:
        done = subprocess.run(
            [*pxeserve_command(ocr_command), str(png)],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=timeout,
            check=False,
            stdin=subprocess.DEVNULL,
        )
    except (OSError, subprocess.TimeoutExpired) as exc:
        out.update(level2="ERROR", detail=f"the OCR command did not run: {exc}"[:200])
        return out
    if done.returncode != 0:
        out.update(
            level2="ERROR",
            detail=f"the OCR command exited {done.returncode}: {done.stderr.strip()[:150]}",
        )
        return out
    if squash(marker) in squash(done.stdout):
        out.update(level2="PASS", detail=f"{marker} found in the screenshot text")
    else:
        out.update(
            level2="NEGATIVE",
            detail=f"{marker} not found in {len(done.stdout)} character(s) of OCR text",
        )
    return out


# ----------------------------------------------------------------------------------------------
# The pxeserve child process, exactly as docs/hyperward-contract.md says.
# ----------------------------------------------------------------------------------------------
class PxeServe:
    def __init__(
        self, command: list[str], args: list[str], run: pathlib.Path, opts: Options
    ) -> None:
        self.command = command
        self.args = args
        self.run = run
        self.opts = opts
        self.events: list[dict[str, Any]] = []
        self.proc: subprocess.Popen[str] | None = None
        self._queue: queue.Queue[str | None] = queue.Queue()
        self._err: TextIO | None = None
        self.stop_file = run / "stop"

    def _pump(self) -> None:
        assert self.proc is not None and self.proc.stdout is not None
        for line in self.proc.stdout:
            self._queue.put(line.rstrip("\r\n"))
        self._queue.put(None)

    def _next(self, deadline: float) -> str | None | bool:
        """A line, None at end of output, or False on timeout."""
        try:
            return self._queue.get(timeout=max(0.0, deadline - time.monotonic()))
        except queue.Empty:
            return False

    def _record(self, line: str) -> dict[str, Any]:
        try:
            event = json.loads(line)
        except ValueError:
            event = {"event": "unparsed", "text": line[:200]}
        if not isinstance(event, dict):
            event = {"event": "unparsed", "text": line[:200]}
        self.events.append(event)
        return event

    def start(self) -> dict[str, Any]:
        env = dict(os.environ)
        env.pop("PXESERVE_STOP_FILE", None)
        if self.opts.stop_method == "file":
            env["PXESERVE_STOP_FILE"] = str(
                self.stop_file
            )  # must not exist when the server starts
        self._err = (self.run / "pxeserve.err").open("w", encoding="utf-8")
        self.proc = subprocess.Popen(
            [*self.command, *self.args],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=self._err,
            text=True, encoding="utf-8", env=env,
        )  # fmt: skip
        threading.Thread(target=self._pump, daemon=True).start()
        deadline = time.monotonic() + self.opts.ready_timeout
        while True:
            line = self._next(deadline)
            if line is False:
                self.kill()
                raise ScenarioFailed(
                    f"no 'ready' line within {self.opts.ready_timeout:g} seconds; pxeserve was killed"
                )
            if line is None:
                code = self.proc.wait(timeout=5)
                raise ScenarioFailed(f"pxeserve exited with code {code} before 'ready'")
            event = self._record(str(line))
            if event.get("event") == "error":
                self.proc.wait(timeout=5)
                raise ScenarioFailed(
                    f"pxeserve reported error kind={event.get('kind')} exit={event.get('exit')}: {str(event.get('message'))[:300]}"
                )
            if event.get("event") == "ready":
                return event

    def alive(self) -> bool:
        return self.proc is not None and self.proc.poll() is None

    def kill(self) -> None:
        if self.proc is not None and self.proc.poll() is None:
            self.proc.kill()
            try:
                self.proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                pass

    def stop(self) -> dict[str, Any]:
        """Ask it to stop, wait for 'stopped' and exit 0, kill after the stop timeout and say so."""
        result: dict[str, Any] = {
            "method": self.opts.stop_method,
            "killed": False,
            "stopped_event": None,
            "exit": None,
        }
        if self.proc is None:
            return result
        if self.proc.poll() is not None:
            result["exit"] = self.proc.returncode
            result["exited_before_stop_request"] = True
            return result
        try:
            if self.opts.stop_method == "file":
                self.stop_file.write_text("stop\n", encoding="utf-8")
            else:
                assert self.proc.stdin is not None
                self.proc.stdin.write("quit\n")
                self.proc.stdin.flush()
        except OSError as exc:
            result["stop_request_error"] = str(exc)
        deadline = time.monotonic() + self.opts.stop_timeout
        while True:
            line = self._next(deadline)
            if line is False or line is None:
                break
            event = self._record(str(line))
            if event.get("event") == "stopped":
                result["stopped_event"] = event
        try:
            self.proc.wait(timeout=max(0.0, deadline - time.monotonic()) + 0.5)
        except subprocess.TimeoutExpired:
            self.kill()
            result["killed"] = True
        result["exit"] = self.proc.returncode
        if self._err is not None:
            self._err.close()
        if self.proc.stdin is not None:
            try:
                self.proc.stdin.close()
            except OSError:
                pass
        return result


def pxeserve_command(spec: str) -> list[str]:
    """A .py stub runs under this interpreter; anything else is the executable."""
    return [sys.executable, spec] if spec.lower().endswith(".py") else [spec]


def preflight_config(
    opts: Options, scenario: Scenario, log_file: pathlib.Path | None
) -> dict[str, Any]:
    """`pxeserve --print-config`: validates everything a start validates, opens no socket (docs/hyperward-contract.md "Starting")."""
    assert opts.pxeserve is not None
    cmd = [
        *pxeserve_command(opts.pxeserve),
        *opts.pxeserve_args(scenario, log_file),
        "--print-config",
    ]
    try:
        done = subprocess.run(
            cmd,
            capture_output=True,
            text=True,
            encoding="utf-8",
            timeout=30,
            stdin=subprocess.DEVNULL,
            check=False,
        )
    except (OSError, subprocess.TimeoutExpired) as exc:
        raise Refused(
            f"scenario {scenario.key}: pxeserve --print-config did not run: {exc}"
        ) from exc
    first = done.stdout.strip().splitlines()[0] if done.stdout.strip() else ""
    try:
        event = json.loads(first)
    except ValueError:
        event = {}
    if done.returncode != 0 or event.get("event") != "config":
        message = event.get("message") if isinstance(event, dict) else None
        raise Refused(
            f"scenario {scenario.key}: pxeserve --print-config exited {done.returncode}: {message or first[:200] or done.stderr.strip()[:200]}"
        )
    problems = []
    if event.get("mode") != "dhcp":
        problems.append(f"mode is {event.get('mode')!r}, not 'dhcp'")
    if event.get("binds") != [opts.host_ip]:
        problems.append(f"binds are {event.get('binds')!r}, not {[opts.host_ip]!r}")
    if event.get("switch") != opts.switch:
        problems.append(f"switch is {event.get('switch')!r}, not {opts.switch!r}")
    key = str(scenario.arch)
    table = event.get("http_boot") if scenario.http else event.get("arch")
    if not isinstance(table, dict) or list(table) != [key]:
        problems.append(
            f"the {'http_boot' if scenario.http else 'arch'} table is {table!r}, not just {key!r}"
        )
    if problems:
        raise Refused(
            f"scenario {scenario.key}: the config pxeserve would use is not what was asked for: "
            + "; ".join(problems)
        )
    return event


# ----------------------------------------------------------------------------------------------
# Instructions for the operator: printed, never executed.
# ----------------------------------------------------------------------------------------------
def operator_instructions(
    opts: Options, scenarios: list[Scenario], nics: dict[str, str]
) -> list[str]:
    exe = (
        str(pathlib.Path(opts.pxeserve).resolve())
        if opts.pxeserve
        else "<path to pxeserve.exe>"
    )
    lines = [
        "OPERATOR STEPS (this script never runs these; they come from pxekit docs/hyperv-runbook.md and are unverified on a host):",
        "",
        "1. After the switch exists, give the host adapter the --bind address (elevated PowerShell):",
        f'     New-NetIPAddress -InterfaceAlias "{opts.interface}" -IPAddress {opts.host_ip} -PrefixLength {opts.prefix_length}',
        "2. Allow the traffic (the TFTP data ports are ephemeral, so the rule names the program, not ports):",
        f'     New-NetFirewallRule -DisplayName "{opts.prefix} pxeserve" -Direction Inbound -Action Allow -Program "{exe}" -InterfaceAlias "{opts.interface}" -Profile Any',
    ]
    n = 3
    if any(s.generation == 2 for s in scenarios):
        vm = opts.vm_name(SCENARIOS["b"])
        lines += [
            f"{n}. Generation 2: hyperward cannot put the network first (boot_order is NOT_IMPLEMENTED for generation 2). With {vm} Off:",
            f"     Set-VMFirmware -VMName {vm} -FirstBootDevice (Get-VMNetworkAdapter -VMName {vm})",
            f"     (Get-VMFirmware {vm}).BootOrder          # read it back",
        ]
        n += 1
    for s in scenarios:
        mac = nics.get(s.key) or "<MAC from Get-VMNetworkAdapter>"
        lines += [
            f"{n}. Scenario {s.key.upper()}, packet capture (from the pxekit checkout, elevated; read its dry-run output first, then add -Execute):",
            f'     .\\scripts\\capture-hyperv.ps1 -Scenario {s.capture_name} -VmName {opts.vm_name(s)} -ClientMac {mac} -GuestFirmware "{s.firmware_text}" -OutDir "{opts.run_dir / "capture" / s.key}"',
            f"   This script starts the VM itself, so start the capture BEFORE you create the go file {opts.run_dir / ('go-' + s.key)}"
            " (capture-hyperv.ps1 waits for you to start the VM; here that is this script, after pxeserve reported ready).",
        ]
        n += 1
    lines += [
        f"{n}. When the run is over (this script has removed the VMs and the switch): remove what you made:",
        f'     Remove-NetFirewallRule -DisplayName "{opts.prefix} pxeserve"',
        "   and stop any capture still running.",
    ]
    return lines


# ----------------------------------------------------------------------------------------------
# The lab itself.
# ----------------------------------------------------------------------------------------------
def foreign_vms_on_switch(
    lib: NativeLibrary, switch_id: Any, own_vm_ids: set[str]
) -> list[str]:
    """Names of VMs, not made by this run, that have an adapter on the switch. (The host's own vEthernet adapter is not a VM.)"""
    found = []
    for vm in lib.list_vms():
        if str(vm.id) in own_vm_ids:
            continue
        try:
            nics = hyperward.list_nics(vm.id, lib=lib)
        except HyperWardError:
            # Real host, 2026-12-15: a Saved VM left by an earlier run (hw-guest, hw-tpmprobe)
            # makes the adapter query fail with MI_Result 1. A VM that is not running cannot be
            # sending DHCP on a switch created seconds ago, so it is skipped; any other VM whose
            # adapters cannot be read counts as attached, because that is not provable.
            if vm.state in (hyperward.VmState.OFF, hyperward.VmState.SAVED):
                continue
            found.append(f"{vm.name} (adapters unreadable)")
            continue
        for nic in nics:
            if nic.switch_id is not None and str(nic.switch_id) == str(switch_id):
                found.append(vm.name)
                break
    return found


def names_with_prefix(lib: NativeLibrary, prefix: str) -> tuple[list[str], list[str]]:
    p = prefix.lower()
    vms = sorted(v.name for v in lib.list_vms() if v.name.lower().startswith(p))
    switches = sorted(
        s.name for s in hyperward.list_switches(lib=lib) if s.name.lower().startswith(p)
    )
    return vms, switches


class Lab:
    def __init__(self, opts: Options, lib: NativeLibrary | None) -> None:
        self.opts = opts
        self.lib = lib
        self.mutations = (
            0  # every call that creates, changes, starts or deletes something
        )
        self.report: dict[str, Any] = {
            "prefix": opts.prefix,
            "mode": "execute" if opts.execute else "dry-run",
            "static_mac_requested": opts.static_mac,
            "static_mac_read_back": {},
            "static_mac_matches": None,
            "scenarios": {},
            "problems": [],
        }
        self.switch_id: str | None = None
        self.vms: dict[
            str, tuple[str, str]
        ] = {}  # scenario generation key (g1, g2) -> (id, name)
        self.nic_macs: dict[str, str] = {}
        self.hashes: dict[str, str] = {}

    # --- output -----------------------------------------------------------------------------
    def say(self, text: str = "") -> None:
        print(text, flush=True)

    def selected(self) -> list[Scenario]:
        return [SCENARIOS[k] for k in self.opts.scenarios]

    # --- checks that change nothing ----------------------------------------------------------
    def check_location(self) -> None:
        o = self.opts
        repo = inside_git_repository(o.run_dir)
        if repo is not None:
            raise Refused(
                f"the run folder {o.run_dir} is inside the git repository {repo}; give --run-dir outside every repository"
            )
        if o.root is not None and (
            is_inside(o.run_dir, o.root) or is_inside(o.root, o.run_dir)
        ):
            raise Refused(
                "the run folder and the served root (--root) must not contain each other: nothing is written into the served root"
            )
        if o.execute and o.run_dir.exists() and any(o.run_dir.iterdir()):
            raise Refused(
                f"the run folder {o.run_dir} exists and is not empty; each run gets a new folder"
            )

    def check_files(self) -> None:
        o = self.opts
        if o.root is None:
            if o.execute:
                raise Refused(
                    "--root (the directory holding the boot files you fetched) is required"
                )
            self.report["problems"].append(
                "--root not given: the boot files were not checked or hashed"
            )
            self.say("  boot files: NOT CHECKED (no --root)")
            return
        if not o.root.is_dir():
            raise Refused(f"--root {o.root} is not a directory")
        needed = {o.boot_file(s) for s in self.selected()}
        for name in sorted(needed):
            path = o.root / name
            if "/" in name or "\\" in name or not path.is_file():
                raise Refused(
                    f"the boot file {name!r} is not a plain file directly in {o.root}"
                )
            self.hashes[name] = sha256_file(path)

    def check_names(self) -> None:
        """Refuse when the switch or any VM name this run would create, or anything starting with the prefix, exists."""
        if self.lib is None:
            if self.opts.execute:
                raise Refused(
                    "hyperward's native library could not be loaded, so existing names cannot be checked"
                )
            self.report["problems"].append(
                "hyperward's native library could not be loaded: existing names were not checked"
            )
            self.say(
                "  existing names: NOT CHECKED (the native library could not be loaded)"
            )
            return
        vms, switches = names_with_prefix(self.lib, self.opts.prefix)
        if vms or switches:
            raise Refused(
                f"names starting with {self.opts.prefix!r} already exist (VMs {vms}, switches {switches}); this run creates "
                f"the switch {self.opts.switch!r} and VMs {sorted({self.opts.vm_name(s) for s in self.selected()})} and removes "
                "only what it made, so it will not start beside anything with that prefix. Choose another --prefix."
            )

    def check_policy(self) -> None:
        """A real run: the tiers it needs, an internal switch allowed, no external switch, no TPM, no VM scope."""
        assert self.lib is not None
        if os.environ.get("HYPERWARD_VERIFY_TPM") == "1":
            raise Refused(
                "HYPERWARD_VERIFY_TPM=1 is set: a TPM is never part of this lab"
            )
        if "allow_tpm" in os.environ.get("HYPERWARD_POLICY_LIMITS", ""):
            raise Refused(
                "HYPERWARD_POLICY_LIMITS allows a TPM: refusing; this lab never turns one on and the policy should not permit it"
            )
        if os.environ.get("HYPERWARD_ALLOW_EXTERNAL") or os.environ.get(
            "HYPERWARD_INCLUDE_EXTERNAL"
        ):
            raise Refused("an external-switch opt-in is set in the environment")
        info = policy_module.get(lib=self.lib)
        granted = {t.value for t in info.tiers}
        missing = [t for t in REQUIRED_TIERS if t not in granted]
        if missing:
            raise Refused(
                f"the policy lacks the tier(s) {missing}: a run creates, powers and removes VMs and a switch"
            )
        if info.vms is not None:
            raise Refused(
                "the policy is scoped to specific VMs, which refuses creating VMs and switches"
            )
        if info.switches is None or "internal" not in info.switches.types:
            raise Refused(
                "the switch policy does not allow 'internal' (HYPERWARD_POLICY_SWITCHES)"
            )
        if "external" in info.switches.types:
            raise Refused(
                "the switch policy allows 'external' switches: refusing; narrow it to internal for this lab"
            )

    def check_pxeserve(self) -> None:
        """--print-config for every scenario. In a dry run no log file is passed (the run folder does not exist yet)."""
        if self.opts.pxeserve is None or self.opts.root is None:
            self.report["problems"].append(
                "--pxeserve or --root not given: the pxeserve preflight was not made"
            )
            self.say("  pxeserve preflight: NOT MADE (needs --pxeserve and --root)")
            return
        for s in self.selected():
            log = (
                (self.opts.run_dir / s.key / "pxeserve.log")
                if self.opts.execute
                else None
            )
            if self.opts.execute:
                # --print-config validates that the log's directory exists; it creates nothing.
                (self.opts.run_dir / s.key).mkdir(parents=True, exist_ok=True)
            preflight_config(self.opts, s, log)
            self.say(
                f"  pxeserve --print-config, scenario {s.key.upper()}: ok (mode dhcp, bind {self.opts.host_ip}, switch {self.opts.switch})"
            )

    def print_plan(self) -> None:
        o = self.opts
        self.say(
            f"PLAN ({'REAL RUN' if o.execute else 'DRY RUN: nothing will be changed'})"
        )
        self.say(f"  run folder      {o.run_dir}")
        self.say(f"  served root     {o.root}")
        self.say(
            f"  switch          {o.switch}  (internal; the only switch this run touches; host adapter {o.interface})"
        )
        if o.static_mac:
            self.say(
                f"  static MAC      {o.static_mac} (add_vm_nic mac_address; level 1 looks up this MAC)"
            )
        self.say(
            f"  pxeserve        {o.pxeserve or '(not given)'}   bind {o.host_ip}  mode dhcp (safe only because the switch is dedicated)"
        )
        for s in self.selected():
            self.say(f"  scenario {s.key.upper()}      {s.title}")
            self.say(f"      hyperward   create_vm {o.vm_name(s)} (generation {s.generation}, no disk)"
                     + (", secure_boot=False" if s.generation == 2 else ""))  # fmt: skip
            if s.generation == 1:
                self.say(
                    f"                  add_vm_nic legacy on {o.switch}; modify_vm boot_order {BOOT_ORDER}"
                )
            else:
                self.say(
                    f"                  add_vm_nic synthetic on {o.switch}; modify_vm network_boot_protocol ipv4 (boot order: operator step)"
                )
            if s.http:
                self.say(
                    f"      pxeserve    --http-boot-url {s.arch}={o.http_url(s)} --http-port {o.http_port}"
                )
            else:
                self.say(f"      pxeserve    --arch {s.arch}={o.boot_file(s)}")
        self.say(
            "  then per scenario: wait for the go file, start pxeserve, require 'ready', power the VM on, watch the log, turn it off, stop pxeserve."
        )
        self.say(
            "  finally: turn off, disconnect and delete what this run created, delete the switch, check names starting with the prefix."
        )

    # --- changes -----------------------------------------------------------------------------
    def _mut(self) -> None:
        self.mutations += 1

    def persist_created(self) -> None:
        data = {
            "prefix": self.opts.prefix,
            "switch": self.switch_id,
            "vms": {k: {"id": v[0], "name": v[1]} for k, v in self.vms.items()},
        }
        (self.opts.run_dir / "created.json").write_text(
            json.dumps(data, indent=2), encoding="utf-8"
        )

    def provision(self) -> None:
        assert self.lib is not None
        o = self.opts
        self._mut()
        switch = hyperward.create_switch(o.switch, type="internal", lib=self.lib)
        self.switch_id = str(switch.id)
        self.persist_created()
        if switch.type not in (None, "internal"):
            raise ScenarioFailed(
                f"the switch came back as type {switch.type!r}, not internal"
            )
        self.say(f"  created internal switch {switch.name} ({switch.id})")
        for s in self.selected():
            if s.vm_suffix in self.vms:
                continue
            self.provision_vm(s)

    def provision_vm(self, s: Scenario) -> None:
        assert self.lib is not None and self.switch_id is not None
        o = self.opts
        name = o.vm_name(s)
        self._mut()
        vm = hyperward.create_vm(
            name, generation=s.generation, memory_mb=o.memory_mb, processors=1,
            secure_boot=False if s.generation == 2 else None, lib=self.lib,
        )  # fmt: skip
        self.vms[s.vm_suffix] = (str(vm.id), name)
        self.persist_created()
        settings = hyperward.get_vm_settings(vm.id, lib=self.lib)
        if settings.generation != s.generation:
            raise ScenarioFailed(
                f"{name} reads back as generation {settings.generation}, not {s.generation}"
            )
        self._mut()
        nic = hyperward.add_nic(
            vm.id,
            switch=self.switch_id,
            adapter_kind="legacy" if s.generation == 1 else "synthetic",
            mac_address=o.static_mac,
            lib=self.lib,
        )
        listed = hyperward.list_nics(vm.id, lib=self.lib)
        mine = [n for n in listed if n.id == nic.id]
        want_kind = "legacy" if s.generation == 1 else "synthetic"
        if (
            not mine
            or str(mine[0].switch_id) != self.switch_id
            or mine[0].kind != want_kind
        ):
            raise ScenarioFailed(
                f"{name}: the adapter did not read back as a {want_kind} adapter on {o.switch}"
            )
        if mine[0].mac_address:
            self.nic_macs[s.key] = mine[0].mac_address
        if o.static_mac is not None:
            back = _mac_key(mine[0].mac_address)
            self.report["static_mac_read_back"][s.key] = mine[0].mac_address
            self.report["static_mac_matches"] = (
                self.report["static_mac_matches"] is not False and back == o.static_mac
            )
            if back != o.static_mac:
                self.say(
                    f"  WARNING: static MAC {o.static_mac} was requested, the adapter reads back {mine[0].mac_address!r}"
                )
        if s.generation == 1:
            self._mut()
            after = hyperward.modify_vm(vm.id, boot_order=BOOT_ORDER, lib=self.lib)
            if not after.boot_order or after.boot_order[0] != "pxe":
                raise ScenarioFailed(
                    f"{name}: boot order reads back as {after.boot_order!r}, pxe is not first"
                )
        else:
            self._mut()
            after = hyperward.modify_vm(
                vm.id, network_boot_protocol="ipv4", lib=self.lib
            )
            if after.secure_boot is not False or after.network_boot_protocol != "ipv4":
                raise ScenarioFailed(
                    f"{name}: reads back secure_boot={after.secure_boot!r}, network_boot_protocol={after.network_boot_protocol!r}"
                )
        self.say(
            f"  created {name} ({vm.id}), adapter {want_kind} on {o.switch}, MAC {self.nic_macs.get(s.key, 'not reported yet')}"
        )

    def wait_for_go(self, s: Scenario) -> None:
        o = self.opts
        if o.operator_steps_done:
            return
        go = o.run_dir / f"go-{s.key}"
        self.say(
            f"  waiting up to {o.go_timeout:g} s for the operator to finish the steps above and create {go}"
        )
        end = time.monotonic() + o.go_timeout
        while not go.exists():
            if time.monotonic() > end:
                raise ScenarioFailed(
                    f"the go file {go} did not appear within {o.go_timeout:g} seconds"
                )
            time.sleep(1.0)

    def run_scenario(self, s: Scenario) -> None:
        assert self.lib is not None and self.switch_id is not None
        o = self.opts
        sdir = o.run_dir / s.key
        sdir.mkdir(parents=True, exist_ok=True)
        entry: dict[str, Any] = {
            "title": s.title,
            "vm": o.vm_name(s),
            "boot_file": o.boot_file(s),
            "arch": s.arch,
        }
        self.report["scenarios"][s.key] = entry
        vm_id, vm_name = self.vms[s.vm_suffix]
        self.say(f"SCENARIO {s.key.upper()}: {s.title}")
        try:
            self.wait_for_go(s)
            state = hyperward.get_vm_settings(vm_id, lib=self.lib).state
            if state != hyperward.VmState.OFF:
                raise ScenarioFailed(f"{vm_name} is {state.value}, not Off")
            foreign = foreign_vms_on_switch(
                self.lib, self.switch_id, {v[0] for v in self.vms.values()}
            )
            if foreign:
                raise ScenarioFailed(
                    f"VMs this run did not create are attached to {o.switch}: {foreign}; full DHCP is not safe"
                )
            log = sdir / "pxeserve.log"
            assert o.pxeserve is not None
            server = PxeServe(
                pxeserve_command(o.pxeserve), o.pxeserve_args(s, log), sdir, o
            )
            try:
                ready = server.start()
                entry["ready"] = ready
                bad = []
                if ready.get("mode") != "dhcp":
                    bad.append(f"mode {ready.get('mode')!r}")
                if ready.get("binds") != [o.host_ip]:
                    bad.append(f"binds {ready.get('binds')!r}")
                if bad:
                    raise ScenarioFailed(
                        "the ready line differs from the request: " + ", ".join(bad)
                    )
                self.say(
                    f"  pxeserve ready (pid {ready.get('pid')}); powering {vm_name} on"
                )
                self._mut()
                hyperward.power(vm_id, "start", lib=self.lib)
                self.watch(s, server, log, sdir, entry, vm_id)
            finally:
                try:
                    state_now = hyperward.get_vm_settings(vm_id, lib=self.lib).state
                    if state_now != hyperward.VmState.OFF:
                        hyperward.power(vm_id, "turn_off", lib=self.lib)
                except HyperWardError as exc:
                    entry["power_off_error"] = str(exc)
                entry["alive_at_end"] = server.alive()
                entry["stop"] = server.stop()
                (sdir / "events.jsonl").write_text(
                    "".join(json.dumps(e) + "\n" for e in server.events),
                    encoding="utf-8",
                )
                if entry["stop"].get("killed"):
                    self.say(
                        "  pxeserve did not stop in time and was killed (recorded)"
                    )
            assert o.root is not None
            name = o.boot_file(s)
            hash_ok = self.hashes.get(name) == sha256_file(o.root / name)
            text = (
                log.read_text(encoding="utf-8", errors="replace")
                if log.exists()
                else ""
            )
            entry["result"] = evaluate_level1(
                text,
                s,
                o.boot_file(s),
                hash_ok,
                bool(entry.get("alive_at_end")),
                o.static_mac,
            )
            self.say(
                f"  level 1: {entry['result']['level1']} {entry['result']['reasons'] or ''}"
            )
            shot = sdir / str(entry.get("console_png", "console.png"))
            l2 = evaluate_level2(
                shot if entry.get("console_png") else None, s, o.marker_ocr
            )
            entry["result"]["level2"] = l2["level2"]
            entry["result"]["level2_detail"] = l2["detail"]
            entry["result"]["level2_marker"] = l2["marker"]
            self.say(f"  level 2: {l2['level2']} ({l2['detail']})")
        except (ScenarioFailed, HyperWardError) as exc:
            entry["error"] = str(exc)
            self.report["problems"].append(f"scenario {s.key}: {exc}")
            self.say(f"  FAILED: {exc}")

    def watch(
        self,
        s: Scenario,
        server: PxeServe,
        log: pathlib.Path,
        sdir: pathlib.Path,
        entry: dict[str, Any],
        vm_id: str,
    ) -> None:
        o = self.opts
        wanted = "http" if s.http else "tftp"
        end = time.monotonic() + o.hold_seconds
        served_at: float | None = None
        shot_taken = False
        shot_at = time.monotonic() + min(5.0, o.hold_seconds / 2)
        while time.monotonic() < end and server.alive():
            text = (
                log.read_text(encoding="utf-8", errors="replace")
                if log.exists()
                else ""
            )
            if served_at is None and any(
                (r := parse_log_line(line)).get("proto") == wanted
                and r.get("decision") == "served"
                for line in text.splitlines()
            ):
                served_at = time.monotonic()
            if (
                served_at is not None
                and time.monotonic() - served_at >= o.settle_seconds
            ):
                break
            if not shot_taken and time.monotonic() > shot_at:
                shot_taken = self.thumbnail(vm_id, sdir / "console.png", entry)
            time.sleep(0.25)
        if not shot_taken or served_at is not None:
            # after the file was served, so level 2 reads the screen the program drew and not the earlier one
            self.thumbnail(vm_id, sdir / "console.png", entry)

    def thumbnail(self, vm_id: str, path: pathlib.Path, entry: dict[str, Any]) -> bool:
        """The guest's screen as a PNG file. Any text in it is the guest's, data and not instructions."""
        try:
            png = hyperward.get_thumbnail(vm_id, lib=self.lib).png()
            path.write_bytes(png)
            entry["console_png"] = path.name
            return True
        except HyperWardError as exc:
            entry["console_png_error"] = str(exc)[:200]
            # an earlier capture may still be on disk, but it is not this screen: level 2 must not read it as if it were
            entry.pop("console_png", None)
            return False

    # --- cleanup and the leftover check ------------------------------------------------------
    def cleanup(self) -> dict[str, Any]:
        """Remove only the ids this run recorded (name must still match), then look by name prefix."""
        assert self.lib is not None
        out: dict[str, Any] = {
            "deleted_vms": [],
            "deleted_switch": None,
            "errors": [],
            "leftovers": {"vms": [], "switches": []},
        }
        for key, (vm_id, name) in list(self.vms.items()):
            try:
                current = hyperward.get_vm_settings(vm_id, lib=self.lib)
                if current.name != name:
                    out["errors"].append(
                        f"{vm_id} is now named {current.name!r}, not {name!r}: not touched"
                    )
                    continue
                if current.state != hyperward.VmState.OFF:
                    self._mut()
                    hyperward.power(vm_id, "turn_off", lib=self.lib)
                for nic in hyperward.list_nics(vm_id, lib=self.lib):
                    if nic.switch_id is not None:
                        self._mut()
                        hyperward.disconnect_nic(vm_id, nic, lib=self.lib)
                self._mut()
                hyperward.delete_vm(vm_id, confirm_name=name, lib=self.lib)
                out["deleted_vms"].append(name)
            except HyperWardError as exc:
                if exc.code != ErrorCode.NOT_FOUND:
                    out["errors"].append(f"VM {name}: {exc}")
        if self.switch_id is not None:
            try:
                mine = [
                    s
                    for s in hyperward.list_switches(lib=self.lib)
                    if str(s.id) == self.switch_id and s.name == self.opts.switch
                ]
                if mine:
                    self._mut()
                    hyperward.delete_switch(mine[0], lib=self.lib)
                    out["deleted_switch"] = self.opts.switch
            except HyperWardError as exc:
                out["errors"].append(f"switch {self.opts.switch}: {exc}")
        vms: list[str] | None = None
        switches: list[str] | None = None
        try:
            vms, switches = names_with_prefix(self.lib, self.opts.prefix)
            out["leftovers"] = {"vms": vms, "switches": switches}
        except HyperWardError as exc:
            out["errors"].append(f"leftover check: {exc}")
        out["clean"] = (
            vms is not None and not out["errors"] and not vms and not switches
        )
        return out


def build_options(argv: Sequence[str] | None) -> Options:
    p = argparse.ArgumentParser(
        description="hyperward side of pxekit's Hyper-V PXE lab. Dry run unless --execute."
    )
    p.add_argument(
        "--prefix",
        default="pxelab",
        help="the switch is named this and the VMs PREFIX-g1, PREFIX-g2 (default pxelab)",
    )
    p.add_argument(
        "--scenarios",
        default="a,b",
        help="a (gen 1 BIOS PXE), b (gen 2 UEFI PXE), c (gen 2 UEFI HTTP Boot); default a,b",
    )
    p.add_argument(
        "--root",
        type=pathlib.Path,
        help="directory holding the boot files the operator fetched (served read-only; nothing is written there)",
    )
    p.add_argument("--bios-file", default="undionly.kpxe")
    p.add_argument("--uefi-file", default="snponly.efi")
    p.add_argument(
        "--host-ip",
        default="192.168.77.1",
        help="the address the operator gives vEthernet (PREFIX); pxeserve binds it",
    )
    p.add_argument("--prefix-length", type=int, default=24)
    p.add_argument("--http-port", type=int, default=8080)
    p.add_argument(
        "--pxeserve",
        help="path to pxeserve.exe (a .py path runs under this Python: the test stub)",
    )
    p.add_argument(
        "--run-dir",
        type=pathlib.Path,
        help="default: <temp>/pxe-runs/<prefix>-<utc time>; must be outside every git repository",
    )
    p.add_argument(
        "--execute",
        action="store_true",
        help="really create, power and remove things (also needs "
        + OWNERS_WORD_VAR
        + "=1)",
    )
    p.add_argument(
        "--operator-steps-done",
        action="store_true",
        help="skip waiting for the go file: you affirm the operator steps are done",
    )
    p.add_argument("--go-timeout", type=float, default=900.0)
    p.add_argument(
        "--hold-seconds",
        type=float,
        default=120.0,
        help="the longest to leave a guest trying to boot",
    )
    p.add_argument(
        "--settle-seconds",
        type=float,
        default=5.0,
        help="how long to keep watching after the file was served",
    )
    p.add_argument("--ready-timeout", type=float, default=30.0)
    p.add_argument("--stop-timeout", type=float, default=15.0)
    p.add_argument("--stop-method", choices=("stdin", "file"), default="stdin")
    p.add_argument("--memory-mb", type=int, default=1024)
    p.add_argument(
        "--pxeserve-arg",
        action="append",
        default=[],
        help="an extra pxeserve flag, repeatable (e.g. --pxeserve-arg=--log-packets)",
    )
    p.add_argument(
        "--marker-ocr",
        default=None,
        metavar="COMMAND",
        help="level 2: an executable (a .py runs under this interpreter) run with the console PNG path as its last "
        "argument, no shell; it must print the text it read. The marker PXEKIT-NBP-BIOS-OK or PXEKIT-NBP-UEFI-OK "
        "is then looked for. Unset: level 2 is SKIPPED",
    )
    p.add_argument(
        "--static-mac",
        default=None,
        metavar="MAC",
        help="give the guest adapter this static MAC (add_vm_nic mac_address): 12 hex digits or aa:bb:cc:dd:ee:ff, "
        "not multicast, not all-zero. Level 1 then looks up this MAC. One VM only (scenario a, or b and/or c)",
    )
    p.add_argument(
        "--json",
        action="store_true",
        dest="emit_json",
        help="print the report as JSON at the end",
    )
    a = p.parse_args(argv)
    if not PREFIX_RE.match(a.prefix) or a.prefix in (
        "default",
        "default-switch",
        "external",
    ):
        raise Refused(
            "--prefix is 3 to 24 characters: a lowercase letter, then lowercase letters, digits and '-' (and not 'default')"
        )
    keys = [k.strip() for k in a.scenarios.split(",") if k.strip()]
    if not keys or any(k not in SCENARIOS for k in keys) or len(set(keys)) != len(keys):
        raise Refused("--scenarios is a comma list of a, b, c without repeats")
    static_mac = normalize_mac(a.static_mac) if a.static_mac is not None else None
    if static_mac and len({SCENARIOS[k].vm_suffix for k in keys}) > 1:
        raise Refused(
            "--static-mac gives one address to every VM it creates, and two VMs on one switch must not share it: "
            "select scenario a, or b and/or c"
        )
    run_dir = (
        a.run_dir
        or pathlib.Path(tempfile.gettempdir()) / "pxe-runs" / f"{a.prefix}-{stamp()}"
    )
    return Options(
        a.prefix, keys, a.root.resolve() if a.root else None, a.bios_file, a.uefi_file, a.host_ip, a.prefix_length, a.http_port,
        a.pxeserve, run_dir.resolve(), a.execute, a.operator_steps_done, a.go_timeout, a.hold_seconds, a.settle_seconds,
        a.ready_timeout, a.stop_timeout, a.stop_method, a.memory_mb, a.emit_json, list(a.pxeserve_arg),
        a.marker_ocr, static_mac,
    )  # fmt: skip


def open_library() -> NativeLibrary | None:
    try:
        return broker_module.from_environment() or hyperward.load()
    except HyperWardError:
        return None


def main(argv: Sequence[str] | None = None) -> int:
    try:
        opts = build_options(argv)
    except Refused as exc:
        print(f"REFUSED: {exc}")
        return 2
    lab = Lab(opts, open_library())
    try:
        return run(lab)
    except Refused as exc:
        print(f"REFUSED: {exc}", flush=True)
        lab.report["refused"] = str(exc)
        finish(lab, 0)
        return 2


def finish(lab: Lab, code: int) -> None:
    lab.report["mutations"] = lab.mutations
    lab.report["exit"] = code
    if lab.opts.execute and lab.opts.run_dir.is_dir():
        (lab.opts.run_dir / "report.json").write_text(
            json.dumps(lab.report, indent=2, default=str), encoding="utf-8"
        )
    if lab.opts.emit_json:
        print("REPORT " + json.dumps(lab.report, default=str), flush=True)


def run(lab: Lab) -> int:
    o = lab.opts
    lab.print_plan()
    lab.say()
    lab.say("CHECKS (read-only):")
    lab.check_location()
    lab.check_files()
    lab.say(
        f"  boot files: {', '.join(f'{n} sha256 {h[:16]}...' for n, h in lab.hashes.items())}"
    )
    lab.check_names()
    lab.say(
        f"  no VM or switch name starts with {o.prefix!r}; the lists were read, nothing else"
    )
    if o.execute:
        if os.environ.get(OWNERS_WORD_VAR) != "1":
            raise Refused(
                f"--execute needs {OWNERS_WORD_VAR}=1 in the environment (the owner's word to touch this host)"
            )
        if o.pxeserve is None:
            raise Refused("--execute needs --pxeserve")
        lab.check_policy()
        lab.say(
            "  policy: read, operate, provision, destructive; internal switches only; no TPM; no VM scope"
        )
    lab.check_pxeserve()
    lab.say()
    if not o.execute:
        for line in operator_instructions(o, lab.selected(), {}):
            lab.say(line)
        lab.say()
        lab.say(
            "DRY RUN complete: nothing was created, changed, started or deleted (mutating calls: 0)."
        )
        lab.say(
            f"To run for real: --execute with {OWNERS_WORD_VAR}=1, after the owner has said yes."
        )
        finish(lab, 0)
        return 0
    return execute(lab)


def execute(lab: Lab) -> int:
    o = lab.opts
    assert lab.lib is not None
    o.run_dir.mkdir(parents=True, exist_ok=True)
    (o.run_dir / MARKER).write_text("created by pxe_lab.py\n", encoding="utf-8")
    (o.run_dir / "hashes.json").write_text(
        json.dumps(lab.hashes, indent=2), encoding="utf-8"
    )
    lab.report["hashes"] = lab.hashes
    lab.report["started"] = stamp()
    lab.report["backend"] = (
        "fake (in-memory, nothing real)"
        if os.environ.get("HYPERWARD_BACKEND") == "fake"
        else "real"
    )
    lab.say("EXECUTING")
    cleanup: dict[str, Any] | None = None
    code = 0
    try:
        try:
            lab.provision()
        except (ScenarioFailed, HyperWardError) as exc:
            lab.report["problems"].append(f"setup: {exc}")
            lab.say(f"  SETUP FAILED: {exc}")
            code = 1
        else:
            lab.say()
            for line in operator_instructions(o, lab.selected(), lab.nic_macs):
                lab.say(line)
            lab.say()
            for s in lab.selected():
                lab.run_scenario(s)
            if any("error" in e for e in lab.report["scenarios"].values()):
                code = 1
    finally:
        lab.say("CLEANUP")
        cleanup = lab.cleanup()
        lab.report["cleanup"] = cleanup
        lab.say(
            f"  deleted VMs {cleanup['deleted_vms']}, switch {cleanup['deleted_switch']}, errors {cleanup['errors']}"
        )
        lab.say(
            f"  leftover check by name prefix {o.prefix!r}: VMs {cleanup['leftovers']['vms']}, switches {cleanup['leftovers']['switches']}"
        )
    if not cleanup or not cleanup.get("clean"):
        lab.say(
            "CLEANUP DID NOT FINISH: remove the objects named above by hand (only those); created.json lists the ids this run made."
        )
        code = 4
    lab.say()
    lab.say("RESULTS")
    for key, entry in lab.report["scenarios"].items():
        res = entry.get("result")
        lab.say(
            f"  {key.upper()}: "
            + (
                f"level 1 {res['level1']} {res['reasons']}; level 2 {str(res['level2']).split(':')[0]}"
                if res
                else f"no result ({entry.get('error')})"
            )
        )
    lab.say(f"  run folder (logs, hashes, report.json): {o.run_dir}")
    finish(lab, code)
    return code


if __name__ == "__main__":
    sys.exit(main())
