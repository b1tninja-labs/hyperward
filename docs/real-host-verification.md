# Real-host verification of the provision tier

All six provision steps (create a VM, disks, switches and adapters, change settings, export and import, delete a VM) were written against the in-memory backend first. Both harnesses have since run on a host; the dated results are at the end of this page. `docs/plan.md` (workstream A) sets the exit criterion: the same scratch-VM verification per operation, with `HYPERWARD_REAL_HYPERV=1`. This page is how someone who can run it does that in one pass, and how the result comes back into the docs.

The procedure below is unchanged by those runs. The latest results are under "Import, and fixed memory (2026-12-12)".

## What you need

- A Windows host with Hyper-V, and an account that is **elevated** or in **Hyper-V Administrators** (sign out and in after being added; until then `Get-VM` fails with "object not found").
- Python 3.12 or newer, and the NativeAOT DLL: `scripts\publish-native.ps1` leaves it in `python\hyperward\_bin`. Or pass `-NativeDll`, or `-BrokerPipe <name>` to go through a running broker (see "Through the broker").
- About 1 GB free in the temp directory: several 1 GB dynamic VHDX files (a few MB each on disk) plus an exported copy.
- A few minutes. Every VM is started at most for a moment, and has no OS.

## Run it

From an elevated PowerShell in the repository root:

```powershell
.\scripts\verify-provision.ps1
```

Options: `-ScratchRoot <dir>` (default the temp directory; Hyper-V's service must be able to write VHDX files there, so if the first disk check fails with access denied, pass another local folder), `-ResultsPath <file>` (default `%TEMP%\hyperward-verify-provision-<timestamp>.json`, kept after cleanup), `-IncludeHostSetting` (also flips the host's enhanced session mode and flips it back), `-BrokerPipe`, `-NativeDll`, `-Python`.

Exit code: 0 all operations passed (documented `NOT_IMPLEMENTED` and `SKIPPED` do not fail the run), 1 at least one FAIL, 2 or 3 the runner refused or hit a fatal error, 4 cleanup left something. The script prints one line per operation as it goes.

`python\tests\test_real_provision.py` has the same scenarios as pytest tests, for a developer iterating on one step: `HYPERWARD_REAL_HYPERV=1 HYPERWARD_NATIVE_DLL=<dll> python -m pytest tests/test_real_provision.py` (the test children set `HYPERWARD_ALLOW_UNSAFE_DLL=1`, since a build folder is user-writable; the script does not, so give it a DLL under an administrator-only folder, the packaged `_bin` DLL, or set that variable yourself, knowingly) from `python\` (add `HYPERWARD_REAL_HYPERV_HOST=1` for the host setting test). They skip without the variable. Use the script, not the tests, when the output is to be pasted back: it records the read-backs and the WMI evidence.

## What it refuses, creates and cleans up

Refuses to start, creating nothing, if: the account is neither elevated nor in Hyper-V Administrators; `Get-VM` or `Get-VMSwitch` fails; `HYPERWARD_BACKEND` or `HYPERWARD_TEST_HOOKS` is set (the first selects the in-memory backend and every result would be meaningless; the second is the opt-in for every test hook); the DLL is missing; **any existing VM or virtual switch has a name starting with `hw-prov-`**. The last rule is what makes the cleanup safe: after it passes, everything carrying the prefix belongs to this run.

Creates, all named `hw-prov-<runid>-...` (runid is 8 hex characters):

- one scratch directory `hw-prov-<runid>` under `-ScratchRoot`, with a marker file `.hw-prov-owned`. `HYPERWARD_POLICY_PATHS` is set to this directory only, and every VHDX and export lives in it;
- VMs: generation 2 and generation 1 (`-g2`, `-g1`), `-exp` (exported), `-del` (deleted by the test), and an imported copy if import works;
- private virtual switches `-swA`, `-swB`;
- a few probe names that must be refused and must not exist afterwards (`hw-prov-canary-<runid>...`, including one path under `C:\Windows`, one under a UNC host that does not exist, one next to the scratch directory).

Cleanup runs in a `finally`, so it happens after a FAIL, a crash or Ctrl+C, and each step is separate so one failure does not stop the rest. It selects by prefix only: VMs (turned off, checkpoints removed, then removed), switches, the scratch directory (only if it carries the prefix and the marker), the canary names, and a VM's own folder only if the folder's name starts with the prefix. Hyper-V leaves configuration folders under the host default (`phase0.md`, "Provision, step 1"); those are **listed as `left_behind` and not touched**, because their names carry no prefix. It then asks Hyper-V again and reports `STILL PRESENT` if anything with the prefix remains. With `-IncludeHostSetting` the host's enhanced session mode is put back to the value found at the start, in the check's own `finally` and again in the cleanup.

Inside the runner, every call that changes or removes a VM or switch goes through a check that the id was created in this run; the one exception is `delete_vm` on a made-up id (`...00ff`) that must return `NOT_FOUND`, and it is skipped if that id turns out to exist. Nothing outside the prefix is deleted, stopped, changed or read for any purpose but the check.

## Reading the results file

One JSON file. Top level:

| Key | Meaning |
|---|---|
| `host` | OS, build, account, computer name, the host's current enhanced session mode and default paths. |
| `mode` | `dll` or `broker`. |
| `operations` | One entry per operation, in order: `id` (`S<step>.<nn>`), `step` (1 to 6), `title`, `status`, `error` (`code` and `message`, or null), `detail`, `seconds`. |
| `wmi_points` | One entry per unverified point `W01` to `W32`: `label`, `status`, `evidence`. |
| `captures` | Raw WMI dumps (`rasd_*`, `epasd_*`) of the VM's resource settings after each disk and adapter change, and the PowerShell read of the VM after each state. This is the "capture a Hyper-V Manager built VM" material the research note asks for, from our own VMs. |
| `created` | The VMs and switches this run made (id to name). |
| `cleanup` | What was removed, `left_behind`, `errors`, `clean`. |
| `fatal` | Present only if the runner stopped early. |

Operation `status`:

- `PASS`: the call succeeded or was refused as designed, and the result equals what PowerShell (`Get-VM`, `Get-VMMemory`, `Get-VMProcessor`, `Get-VMFirmware`, `Get-VHD`, `Get-VMHardDiskDrive`, `Get-VMSwitch`, `Get-VMNetworkAdapter`, `Get-VMHost`, and `Get-CimInstance` on the WMI classes) reports.
- `FAIL`: with `error.code` one of the hyperward codes (the call raised it), `CHECK` (the call worked and PowerShell disagrees; the message lists each field both ways) or `HARNESS` (the harness itself failed: an oracle command or a bug; has a `trace`).
- `NOT_IMPLEMENTED`: the call returned that code. Read-only attach and naming a secure boot template with no pinned id are documented to; anything else is news.
- `SKIPPED`: a prerequisite did not pass (`error.message` says which), or the check is manual or not requested.

`wmi_points` status:

- `SETTLED`: the point was exercised and behaved as the design assumed (the evidence says what was seen).
- `CONTRADICTED`: it was exercised and the assumption is wrong; the code or docs need a change.
- `CAPTURED`: a measurement, not an assertion (list a value, record a behaviour), for example what deleting a switch with a connected adapter does.
- `INCONCLUSIVE`: the run could not tell (the evidence says why).
- `BLOCKED`: the operation that would settle it ended FAIL or NOT_IMPLEMENTED first; the evidence repeats its error, which is often the answer in itself.
- `NOT_RUN`: not reached.

## The unverified points and what settles them

Points are those listed in `phase0.md` (steps 1 to 6), `provision-design.md` ("Open decisions and unverified items") and section 5 of `docs/research/wmi-disks-and-adapters.md`.

| Point | Unverified claim | Settled by |
|---|---|---|
| W01 | `DefineSystem` accepts `VirtualSystemSubType` (generation) | S1.01, S1.02: `Get-VM.Generation` equals the request, for 1 and 2 |
| W02 | processors change through `ModifyResourceSettings` at create | S1.01: `Get-VMProcessor.Count` is 2 |
| W03 | an omitted property in `ModifySystemSettings` is left alone | S4.01: only memory changes; every other field is compared before and after |
| W04 | what memory below the default does | S1.01: created with 512 MB |
| W05 | a failure after define removes the VM | S1.06: create with 1 MB; no VM remains. `INCONCLUSIVE` if it was refused before Hyper-V |
| W06 | hand-written minimal settings and hand-built `Parent`/`HostResource` path strings are accepted | S2.05: the disk reads back through `Get-VMHardDiskDrive` |
| W07 | SCSI attach; a generation 2 VM has or gets a SCSI controller | S2.05: controllers before, and the drive's controller type, number and location |
| W08 | IDE attach on generation 1, slot numbers | S2.06 |
| W09 | `HostResource` read-back form of the path | S2.05: the raw path `list_disks` reports against the one given |
| W10 | what `Access` reads for read-only | S2.07: expected `NOT_IMPLEMENTED`, so `INCONCLUSIVE` unless that is lifted |
| W11 | `RemoveResourceSettings` accepts a queried instance in the reference array | S2.08 (disk, drive), S3.11 (adapter) |
| W12 | removing the disk setting versus its drive: what is left | S2.08: the WMI settings of that kind still present after detach, in the evidence and `captures` |
| W13 | MAC address format | S3.05: hyperward's string against `Get-VMNetworkAdapter.MacAddress` |
| W14 | a disconnected adapter reads back with no switch | S3.10 |
| W15 | remove-then-add moves an adapter to another switch | S3.08: `SwitchName` after, and the count of port allocation settings |
| W16 | removing an adapter removes its connection setting | S3.11: port allocation settings left for the VM |
| W17 | `DefineSystem` with only `ElementName` makes a private switch, no host adapter | S3.01: `SwitchType`, and `Get-NetAdapter -IncludeHidden` before and after |
| W18 | `DestroySystem` of a switch with a connected adapter | S3.12 (`CAPTURED`: refused with which code, or deleted and what the adapter then shows) |
| W19 | the type a listed switch reports | S3.01 (`CAPTURED`; `phase0.md` says unknown on the real backend) |
| W20 | `ModifyServiceSettings` accepts `EnhancedSessionModeEnabled` | S4.09 (needs `-IncludeHostSetting`) |
| W21 | processors change through `ModifyResourceSettings` on an existing VM | S4.02 |
| W22 | which states accept memory, processors, secure boot | S4.08: the table `state` by field, with `INVALID_STATE` or `OK` |
| W23 | the transport changing while running | S4.08 |
| W24 | export: embedded settings as one string, `CopySnapshotConfiguration` as 16 bits, target directory created | S5.01: succeeds and the directory holds a definition and a VHDX |
| W25 | export time against the job wait | S5.01 (`CAPTURED`: seconds for a 1 GB dynamic disk; a big disk needs its own trial) |
| W26 | import (`ImportSystemDefinition` output reference, the planned system's settings, `RealizePlannedSystem`, `DestroySystem` on a planned system) | S5.05: written 2026-12-03, expected to run; mark it settled or contradicted |
| W27 | `DestroySystem` removes a VM with checkpoints, and the checkpoints | S6.05: checkpoint settings left after delete |
| W28 | disk files stay; which folders are left | S6.05: file exists, the VM's folders and their files |
| W29 | hot-add of a disk or adapter to a running VM | S4.08: the Running row for `attach_disk` and `add_nic` |
| W30 | whether vmms checks file access against the broker account or the caller | S2.01 in broker mode with a caller that cannot write to the scratch directory; in DLL mode it stays `INCONCLUSIVE` |
| W31 | secure boot template ids | S1.01 (`CAPTURED`: `Get-VMFirmware.SecureBootTemplate` and what hyperward reports) |
| W32 | `Default Switch` is refused by the switch policy on a real host | S3.09 |

Not covered, and why:

- A non-member's `create_vm` failing "the same hidden-service way" (`phase0.md`): the script refuses a non-member before calling hyperward. Its refusal message prints what `Get-VM` says; to see hyperward's code, run `python -c "import hyperward; print(hyperward.list_vms())"` as a non-member.
- The import path check (a definition pointing a disk outside the roots): S5.06 is `SKIPPED` because it needs a hand-edited `.xml` definition, and the real import (written, never run) needs a real export first.
- Read-only attach and `.vhd` attach: refused by design (NOT_IMPLEMENTED or by policy), recorded as such. Differencing disks, internal and external switches, import, TPM, the secure boot template, `get_thumbnail`, `expect_state` and `subscribe` are not in this runner: they have their own harness, `verify-written-ops.ps1` (next section).

## The rest of the `written` operations: `verify-written-ops.ps1`

`verify-provision.ps1` does not reach every operation `OpCatalog.cs` still marks `written`. `scripts\verify-written-ops.ps1` does the others, and the network-boot settings, as the steps below (X01 to X14). Same rules as above: scratch objects only, cleanup in a `finally`. Run `verify-provision.ps1` first (or the same day): several flips below also need its steps.

| Step | What it does | Covers (OpCatalog ops) | Needs |
|---|---|---|---|
| X01 | internal switch: `Get-VMSwitch` says Internal, exactly one new host `vEthernet` adapter, `list_vswitches` shows it, delete removes both | `create_vswitch`, `list_vswitches`, `delete_vswitch` | |
| X02 | external switch on the one adapter you name: `Get-VMSwitch` says External on that adapter, delete frees it | `create_vswitch`, `delete_vswitch` | `-IncludeExternal -ExternalAdapter` |
| X03 | differencing disk: `Get-VHD` says Differencing with the parent path, a missing parent is `NOT_FOUND`, attach and detach through `Get-VMHardDiskDrive` | `create_vhd`, `attach_vm_disk`, `detach_vm_disk`, `list_vm_disks` | |
| X04 | export a scratch VM with a disk, then import its definition: new id, Off, the disk is the exported copy | `export_vm`, `import_vm` | |
| X05 | TPM on a generation 2 VM: `Get-VMSecurity` TpmEnabled and a key protector, turning it off is refused | `modify_vm` | |
| X06 | the secure boot template word, against the id you pinned | `modify_vm` | `-SecureBootTemplateId` |
| X07 | start a scratch VM (no OS) for a moment, `get_thumbnail` returns a PNG of the size reported, turn it off | `get_thumbnail` | |
| X08 | `expect_state` mismatch on `vm_power` and `modify_vm` is `INVALID_STATE` and changes nothing; a correct one succeeds | none (a field on already `verified` and `written` ops; the result is recorded) | `-BrokerPipe` |
| X09 | `subscribe`, then start and turn off a scratch VM on another connection: the `Running` and `Off` events arrive | `subscribe` | `-BrokerPipe` |
| X10 | add a DVD drive, insert an ISO, eject it, remove the drive | `list_vm_dvd_drives`, `add_vm_dvd_drive`, `insert_vm_dvd`, `eject_vm_dvd`, `remove_vm_dvd_drive` | |
| X11 | generation 1 `boot_order`: `pxe` first, then `cd` and `ide`, each read back through hyperward, the WMI `BootOrder` array and `Get-VMBios`; `network_boot_protocol` is refused | `modify_vm` | |
| X12 | generation 2 `network_boot_protocol`: `ipv6`, then `ipv4`, each read back through hyperward, the WMI `NetworkBootPreferredProtocol` and `Get-VMFirmware`; `boot_order` is `NOT_IMPLEMENTED` | `modify_vm` | |
| X13 | legacy adapter on generation 1, connected to a private switch, read back through `Get-VMNetworkAdapter`, then removed; generation 2 refuses one | `add_vm_nic`, `list_vm_nics`, `remove_vm_nic` | |
| X14 | capture only: a generation 2 VM's `BootSourceOrder` entries and the device `Get-VMFirmware` maps each to; nothing is reordered | none | |

```powershell
# elevated PowerShell, repository root. What would it do? (no rights needed, creates nothing)
.\scripts\verify-written-ops.ps1 -WhatIf

# the DLL steps (X01, X03, X04, X07, X10 to X14); X02, X05, X06, X08, X09 report SKIP with the reason
.\scripts\verify-written-ops.ps1

# everything the broker can do as well
.\scripts\verify-written-ops.ps1 -BrokerPipe hyperward-broker -SecureBootTemplateId <guid from a Hyper-V Manager VM>

# external switch as well, from a local console, on a SPARE adapter
.\scripts\verify-written-ops.ps1 -IncludeExternal -ExternalAdapter 'Ethernet 2'
```

Safety, beyond the shared rules:

- **Prefix.** Each run picks a random 8 hex character id and names everything `hw-wo-<id>-...` (scratch directory `hw-wo-<id>`, marker `.hw-wo-owned`). Cleanup, in the script's `finally` and again by the runner for the ids it made, selects that exact prefix, so leftovers of an earlier run are warned about and never touched. It refuses to start without Hyper-V rights, with `HYPERWARD_BACKEND` or `HYPERWARD_TEST_HOOKS` set, or without the DLL (or `-BrokerPipe`).
- **External switch** is skipped unless you pass `-IncludeExternal` **and** `-ExternalAdapter`; `-SkipExternal` is the default and wins if given. No adapter is ever chosen for you. It refuses a virtual adapter, one that already backs an external switch, and the adapter that carries the host's default route (override with `-AllowDefaultRouteAdapter`, from a local console only), prints a loud warning and waits 15 seconds (Ctrl+C aborts with nothing created). The host loses that adapter until the switch is deleted at the end; if the run is killed, `Remove-VMSwitch` on the `hw-wo-<id>-ext` switch gives it back. In DLL mode the policy lists `adapter:<name>` for that one adapter only; through the broker, put the same in its config.
- **Template.** The id is the one you read from a VM Hyper-V Manager made with the template (`policy.md`); the script pins `<word>=<id>` for the run (DLL mode; in broker mode the broker's config must already carry it). The step also fails if the VM already had that template, because it would prove nothing; pick a word whose id differs from the default.
- **TPM.** `allow_tpm=1` is set in the run's DLL policy (the broker's config needs it). Enabling a TPM makes a local key protector, which leaves self-signed certificates in the host's `Shielded VM Local Certificates` store after the VM is removed. Expected (unverified); remove them by hand if you do not want them.
- **Thumbnail, `expect_state` and `subscribe`** start VMs that have no OS and turn them off in a `finally`.

Results: a JSON file (`-ResultsPath`, default `%TEMP%\hyperward-verify-written-ops-<timestamp>.json`) with `steps` (`id`, `title`, `covers`, `status` PASS, FAIL or SKIP, `error` with `code` and `message`, `detail`, `seconds`), `counts`, `flip` (per operation: `flip`, `partial`, `blocked`, `not_yet` or `hold`, with each covering step's status and any `also_needs`), `flip_ready`, and, after cleanup, `cleanup`. The last line the runner prints is one machine-readable `SUMMARY {...}` line (counts, status by step, `flip_ready`). Exit codes: 0 no FAIL, 1 a FAIL, 2 refused, 3 fatal, 4 cleanup left something. A SKIP never fails the run, and a SKIP is never evidence.

**What may then be flipped.** The run prints "OpCatalog statuses that may now be flipped from written to verified". An operation is listed only if every step that covers it is PASS and the cleanup was clean (a dirty cleanup holds every flip back). The sets: `get_thumbnail` needs X07; `subscribe` X09; `import_vm` X04; `export_vm` X04 plus `verify-provision.ps1` step 5; `create_vswitch` X01 and X02 (so not without an external run), plus its private case from `verify-provision.ps1`; `modify_vm` X05, X06, X11 and X12, plus `verify-provision.ps1` step 4; `create_vhd`, `attach_vm_disk`, `detach_vm_disk`, `list_vm_disks`, `list_vswitches`, `delete_vswitch` as the table says, each also needing the matching `verify-provision.ps1` steps, which the report names. `expect_state` is a field on operations, not a status: X08's result is recorded in the results file and in `docs/gui-design.md`'s account of the precondition when you update it, and flips nothing. To flip, change the status in `src/HyperWard.Core/OpCatalog.cs` (and nowhere else: the tests compare it with `docs/mcp.md`), then fix the docs that say "written, not run".

### Boot settings and the legacy adapter (X11 to X14), run once on 2026-12-14

Added 2026-12-14 for `ROADMAP.md` rows `pxe.boot-order-gen1`, `pxe.network-boot-protocol`, `pxe.legacy-adapter`, `wmi.bootorder-cimxml`, `wmi.legacy-subtype` and `d25.boot-first-run`. **Ran on the development host 2026-12-14 (see "Result" below).** From an elevated PowerShell in the repository root:

```powershell
.\scripts\publish-native.ps1                 # the DLL must be current
.\scripts\verify-written-ops.ps1 -WhatIf     # lists the steps, creates nothing
.\scripts\verify-written-ops.ps1             # leave HYPERWARD_VERIFY_TPM unset
```

There is no way to run these steps alone: the last command also runs the other DLL steps (X01 makes and deletes an internal switch, which adds a host adapter for that moment). No external switch is made. X11 to X14 start no VM; every VM they change is one the run made and is Off.

**Result, 2026-12-14, not elevated (the account is a Hyper-V administrator), `HYPERWARD_VERIFY_TPM` unset, DLL mode.** Run `8d31a730`: X01, X03, X04, X07, X10, X11, X12 and X14 PASS; X02, X05, X06, X08, X09 SKIP; **X13 FAIL**. hyperward sent `Microsoft Emulated Ethernet Port` as the legacy adapter's `ResourceSubType` and Hyper-V refused it (code 32768, `0x80004005`); `Add-VMNetworkAdapter -IsLegacy` on the same VM made an adapter whose subtype is `Microsoft:Hyper-V:Emulated Ethernet Port`. The string in `WmiBackend.Network.cs` was changed to that form and the step re-run as run `4cd46f9c`: **X13 PASS**, X11, X12, X14 PASS again. In that second run X03 failed once with `Get-VHD ... Getting the mounted storage instance ... failed` from the PowerShell oracle (it had passed in the first run; `Get-VM` also failed for a short time after the first run and worked again later); the cause was not found and X03 is not counted as re-verified. Both runs ended with no VM, switch or folder carrying the run prefix. No statuses in `OpCatalog.cs` were flipped. Not run: X02, X05, X06 and the broker steps.

| Result | What it settles |
|---|---|
| X11 and X12 PASS | Hyper-V accepts the hand-written CIM-XML for `BootOrder` and for `NetworkBootPreferredProtocol` through `ModifySystemSettings` (`wmi.bootorder-cimxml`). A rejection is a FAIL with Hyper-V's message. |
| X13 PASS | the `ResourceSubType` hyperward sends for a legacy adapter is accepted (`wmi.legacy-subtype`). On a rejection the message also gives the string of the adapter `Add-VMNetworkAdapter -IsLegacy` made on the same VM; on a PASS both are in `detail` (`reference_resource_subtype`, `hyperward_port_settings`). |
| X14 PASS | only that the capture was read. `detail` pairs each `BootSourceOrder` entry's `FirmwareDevicePath` with the device `Get-VMFirmware` names, the evidence `wmi.bootsourceorder` lacks. Writing a generation 2 order stays unimplemented and unverified. |

PXE booting itself is not tried (`pxe.lab-integration`).

## Through the broker

`-BrokerPipe hyperward-broker` (the pipe name) runs the operations through the broker as a service account, which is what settles W30. The broker's config must grant the caller `read`, `operate`, `provision` and `destructive`, with the scratch directory (print it first: `$env:TEMP\hw-prov-<runid>` is only known once the script starts, so pick `-ScratchRoot` and put that folder in the broker's path list) and the switches allowed. The checks that start a child with a narrower policy (S1.07, S2.04's last case, S3.03/S3.04, S6.04) and the over-limit checks (S1.05, S4.07) do not apply there and are recorded as notes, not results. The PowerShell reads still use this account, so it still needs the rights.

## The broker's own reads: `verify-broker.ps1`

`scripts\verify-broker.ps1` runs the broker as the service account `NT SERVICE\hyperward-broker` with one throwaway caller that holds the `read` tier and no Hyper-V rights. It needs an elevated shell, creates a service and two local users, and removes them again; it has no dry run. Besides `list_vms` and a refused `vm_power`, that caller makes the three requests that report on the broker itself. All three only read, and the script prints each reply on one line, `<account> | ok: <json>`, for comparison by eye:

| Request | What the reply should show |
|---|---|
| `whoami` | `caller` is `hw-listed`, `server` the service account, `tiers` `["read"]`, `vms` null, `matched` 1; `paths`, `export_paths`, `copy_paths` and `approval_ops` empty |
| `capabilities` | `protocol_version` and one entry in `ops` for each operation in `OpCatalog.All`, each with `op`, `tier`, `names_vm` and `status` |
| `audit_tail` (made last) | `enabled` true, `corrupt_lines` 0, `next_before` null. Newest first: `vm_power` with `phase` `outcome` and `outcome` `PolicyDenied`, `vm_power` with `phase` `started`, then the outcomes (`Ok`) of `list_vms`, `capabilities` and `whoami`. No `broker_start` record and no `caller` or `sid` field |

The `vm_power` request takes the first VM's id, so on a host with no VM it fails in the client and leaves no record. The audit file is `hyperward-broker-audit.jsonl` beside the config, and the cleanup deletes it with the directory, so what the script prints is the evidence to keep. A `whoami`, `capabilities` or `audit_tail` run recorded this way is what `OpCatalog`'s `written` for those three waits on.

The script also sets the access list of `C:\ProgramData\hyperward-verify` itself. A new folder there lets `BUILTIN\Users` add files, and the broker refuses to start on such a config directory.

**Not run on a host with these steps.** On 2026-12-14, at this commit, the script's `--client` lines for `hw-listed` were run unelevated against `hyperward-broker.exe --fake --test-hooks`, with the current account as both service and caller: the replies matched the table (apart from the two account names), and a config directory with the `ProgramData` rule for Users was refused at start while the script's access list was accepted. The service, the throwaway users, the access list on `ProgramData` and Hyper-V were not exercised.

## Approval through the broker

Approval (R10) has been tested only against the in-memory backend and over real pipes on one account. To check it on a host: start the broker as the service account with a caller entry whose `approval` is `["destructive"]` for an account that is not an administrator; from that account make a `delete_vm` call on a scratch VM and confirm it fails with `APPROVAL_REQUIRED` (code 11) and the VM is still there; from that account try to open `\\.\pipe\hyperward-broker-admin` and confirm `ACCESS_DENIED`; from an **elevated** administrator prompt run `hyperward-broker --pending`, then `--approve <id>`; repeat the identical call as the caller and confirm the VM is deleted exactly once; confirm the audit file has `requested`, `approved` and `consumed` records naming the administrator's name and SID. Record whether a non-elevated administrator is refused by the pipe (expected: yes, Administrators is deny-only in a filtered token). None of this has been run on a real host.

## Pasting the results back

1. Keep the whole JSON file. Nothing in it is secret: it holds VM and switch names with the prefix, ids made for this run, file paths under the scratch directory, the account name and computer name (remove those two from `host` if you prefer).
2. Paste it, or attach it, with: the output of the script (it prints one line per operation and the cleanup report), the Windows build, and whether you used DLL or broker mode.
3. What gets updated from it: each `SETTLED` point loses its "unverified" mark in `provision-design.md` and `phase0.md`; each `CONTRADICTED` or `FAIL` becomes a fix, with the `captures` as the shape to copy (the research note's "build a VM with Hyper-V Manager and dump its settings" is answered by `rasd_*` in `captures`); `CAPTURED` values are written into `phase0.md` under the step; `NOT_IMPLEMENTED` rows that were expected stay as they are. `plan.md` workstream A changes from "written but not run" to what ran.
4. If `cleanup.left_behind` is not empty, those are configuration folders Hyper-V left under the host's default path; remove them by hand after checking they belong to `hw-prov-` VMs (the VM names are in `created`).

## Results of the first run on a host (2026-12-06)

Windows 11 build 26300, `vmms.exe` 10.0.26100.9974, account in Hyper-V Administrators, through the DLL (no broker), at `a6d04c3` plus the script fixes.

**The TPM step (X05) disrupted Hyper-V management on this host**, and two VMs and one switch had to be removed by hand afterwards. Do not run X05 on a host that matters; it is now off unless `HYPERWARD_VERIFY_TPM=1`.

`verify-provision.ps1`: 19 passed, 8 failed, 22 skipped, 1 not implemented.

- **Bug: disk attach does not work.** `attach_vm_disk` reports that no new `Msvm_StorageAllocationSettingData` appeared, and its undo cannot remove the SCSI controller (event 12136). This also failed every export, import and delete step that needed a disk. Fix written 2026-12-06, not yet re-run on a host: the drive is now added and looked for as `Msvm_ResourceAllocationSettingData` (`docs/wmi-desk-verification.md`, "list_vm_disks"). S2.05 and S2.06 are the steps to repeat; virtual DVD drives use the same path and have no step yet.
- S3.01 and X01 expected no new adapter of the other kind; Hyper-V adds a hidden `vSwitch (name)` adapter. Probably the checks, not the product.
- S2.02, S3.04 and S4.06 expect `NOT_IMPLEMENTED` or old template names for things since implemented: stale script expectations.

`verify-written-ops.ps1`: 0 passed, 5 failed, 4 skipped. X03 `Get-VHD` could not read the differencing child; X04 hit the attach bug; X05 is the TPM step above; X07 ran while `vmms` was down, so it says nothing.

**Also seen:** with one orphaned VM on the host (configuration storage missing), `Get-VM` without a name filter fails entirely, and `list_vms` reports that VM as `Saved`, generation 0.

## Results of the second run on a host (2026-12-06)

Same host and account, through the DLL, `verify-provision.ps1` only, with the disk attach fix and the updated S2.02, S3.01, S3.04 and S4.06. TPM off, no `-IncludeHostSetting`, `verify-written-ops.ps1` not run. `vmms` stayed Running and no `hw-prov-*` VM, switch or adapter remained.

32 passed, 4 failed, 2 not implemented (S2.07 and S4.06, both documented), 12 skipped.

**Disk attach, cause and fix.** A synthetic disk drive is a `Msvm_ResourceAllocationSettingData`: `AddResourceSettings` accepted the embedded instance written as `Msvm_StorageAllocationSettingData`, returned 0 and made a resource setting (seen with a hand-made call on a scratch VM). The code read it back from the storage class, found nothing, and then could not remove the controller that still held the drive. Listing, attach planning and detach looked for drives in the same wrong place. S2.05, S2.06, S2.08, S5.00, S6.00 and S6.05 now pass. The undo was also checked by hand: attaching a corrupt `.vhdx` to a scratch VM with no SCSI controller returned Hyper-V's own message and left no controller and no drive.

Still failing:

- **S2.02:** hyperward creates the differencing child, and `Get-VHD` cannot read it ("Getting the mounted storage instance for the path ... failed"). `Get-VHD` reads a child made by `New-VHD` on this host. The cause is not known (X03 reported the same).
- **S3.05:** `add_vm_nic` is `POLICY_DENIED` for the run's own private switch, "unknown type": the real backend reports no switch type (W19), so the policy cannot allow it. S3.06 to S3.13 are skipped behind it.
- **S5.01 and S5.04:** the script sets no `HYPERWARD_POLICY_EXPORT_PATHS`, so export is `POLICY_DENIED`. The export root may not overlap the attach root, so the script needs a second directory. Not changed.

## Provision re-run after the fixes (2026-12-12)

`verify-provision.ps1`, TPM off: 45 passed, 1 failed, 2 not implemented, 2 skipped (not requested or manual). `vmms` stayed
Running and no scratch VM, switch or directory was left.

Two defects were found and fixed on the way:

- **Adapter connections were made disabled.** The connection setting was written without `EnabledState`, so Hyper-V made it 3
  and showed the adapter on no switch, while hyperward reported it connected. It now writes 2, and a disabled connection is
  reported as not connected.
- **Switch type was inferred from the wrong rows.** Ports whose `HostResource` names a switch are VM connections; a switch's
  own ports carry its id in `InstanceID`. An internal or external switch with no VM on it was reported private. External
  switches have not been checked on a host.

**Still failing, S5.05:** `import_vm` takes only `.xml` and `.exp`, and this host exports `.vmcx`, so an export cannot be
imported back.

`verify-written-ops.ps1 -SkipExternal`, TPM off, the same day: X01 (internal switch), X03 (differencing disk and disk
detach), X07 (thumbnail) and X10 (DVD drives) passed. X04 failed on the same `.vmcx` import gap. X02 (external switch), X05
(TPM), X06 (secure boot template), X08 and X09 (broker) were skipped. No scratch object was left. The first run of the day
found two things, both fixed before the second:

- **Every thumbnail was discarded.** `ImageData` carries a 4-byte big-endian count of the whole array in front of the pixels.
- X01 counted Hyper-V's hidden `vSwitch (name)` adapter as a second host connection.

## Import, and fixed memory (2026-12-12)

`verify-provision.ps1`: 46 passed, 0 failed, 2 not implemented, 2 skipped. `verify-written-ops.ps1 -SkipExternal`: X01, X03,
X04, X07 and X10 passed; X02, X05, X06, X08 and X09 skipped. TPM off. No scratch or planned VM, switch or directory was left.
This closes S5.05 and X04 above.

- **`import_vm` takes `.vmcx`**, which is what this host exports.
- **The imported definition names the source VM's own disks**, not the copies in the export. Import works once the source is
  deleted and its disk files are still there; with the source present it is refused.
- **A VM made here could grow to 1 TB.** The host defines VMs with dynamic memory on and a 1,048,576 MB maximum, and
  `memory_mb` was checked only against the startup size. Create and a memory change now turn dynamic memory off. Import is
  what showed it: the same limit refused hyperward's own export.

## The TPM and secure boot probes on a host (2026-12-10)

Windows 11 build 26300 (`CurrentBuild` 26300, `UBR` 9974), `vmms.exe` file version 10.0.26100.8115, account in Hyper-V
Administrators. **No harness run**: hand-made PowerShell against `root/virtualization/v2` and the Hyper-V cmdlets, on scratch
VMs named `hw-tpmprobe` and `hw-tmplprobe`, each removed afterwards. `vmms` stayed Running and no `hw-*` VM or switch remains;
two configuration cache folders under the host default (`Virtual Machines Cache\<id>.vmcx`) were left for the two probe VMs
whose removal landed while `vmms` was restarting, which is the `left_behind` case above.

**Turning a TPM on did not work and can disrupt Hyper-V management.** Do not run that step on a host that matters; keep
`HYPERWARD_VERIFY_TPM` unset until it is understood. `OpCatalog`'s `modify_vm` stays `written`.

**What the probes did settle:**

- `ModifySystemSettings` with an embedded `Msvm_VirtualSystemSettingData` carrying `InstanceID` and `SecureBootTemplateId`
  returns 0 and changes the template on this host: `1734C6E8-3154-4DDA-BA5F-A874CC483422` became
  `272E7447-90A4-4563-A4B9-8E4AB00526CE` and read back from the realized setting. This is the call the secure boot template
  path makes, so row `secure-boot.template-ids` is about the pin, not the write.
- The three template ids Hyper-V accepts on this host, read with `Get-VMFirmware` after `Set-VMFirmware -SecureBootTemplateId`:
  `MicrosoftWindows` = `1734c6e8-3154-4dda-ba5f-a874cc483422`, `MicrosoftUEFICertificateAuthority` =
  `272e7447-90a4-4563-a4b9-8e4ab00526ce`, `OpenSourceShieldedVM` = `4292ae2b-ee2c-42b5-a969-dd8f8689f6f3`. Every VM on this
  host reports the first. `Set-VMFirmware -SecureBootTemplate` takes the **word** and refuses a GUID; `-SecureBootTemplateId`
  takes the GUID.
- **`Set-VMKeyProtector` and `Get-VMKeyProtector` have no `-VMId` parameter on this host** (Hyper-V module 2.0.0.0, read
  2026-12-06), so the default TPM route as first written passed a parameter that does not exist and failed at parameter
  binding before it made anything; the code passed `-VMId '{guid}'`. The route now names the VM with `-VMName`, looked up from
  the GUID over WMI in this process first, and refuses a VM that does not exist rather than starting PowerShell for it. This
  is the reason the first X05 attempt could not even reach the protector step. Row `wmi.keyprotector-cmdlet-parameter`.
- `Set-VMKeyProtector -NewLocalKeyProtector` makes a protector (5207 bytes) and leaves two certificates in
  `Cert:\LocalMachine\Shielded VM Local Certificates`, `Shielded VM Signing Certificate (UntrustedGuardian)` and
  `Shielded VM Encryption Certificate (UntrustedGuardian)`, which survive the VM's removal. The `UntrustedGuardian` guardian is
  already in this host's HGS store, so the opt-in WMI route would reuse it rather than create one.
- `MSFT_HgsGuardian` and `MSFT_HgsKeyProtector` (`NewByGuardians`, `Grant`, `Revoke`, `ConvertToByRawBytes`) are present in
  `root\Microsoft\Windows\Hgs` on this machine.

**The host's Hyper-V cmdlets went stale during the session.** After a number of probe VMs had been created and removed,
`Get-VM`, `Get-VMFirmware`, `Get-VMSecurity`, `Get-VMKeyProtector`, `Set-VMKeyProtector` and `Remove-VM` all began answering
"the object was not found ... Verify that the Virtual Machine Management service on the computer is running" for VMs that
`Get-VM` and `Get-CimInstance` still listed, while the management service stayed running. The same script run a
minute later worked. Until that clears, the oracle commands in both harnesses are unreliable and a `CHECK` or `HARNESS`
failure may be the host, not hyperward.

## A guest booted through hyperward (2026-12-13)

By hand, through the Python binding and a DLL built from `269c382`, on the same host. No harness script records this run.

- `create_vm` (generation 2, 4096 MB, 2 processors), `create_vhd` as a differencing disk over a prepared Windows Server 2025 image (build 26100, the guest agent already installed), `attach_disk`, `power` start.
- The guest agent answered about 210 seconds after the start. Commands run through it reported the computer name, the Windows version and `nt authority\system`. `get_thumbnail` showed the lock screen. The heartbeat read OK.
- The guest was then shut down from inside, `add_nic` put an adapter on the Default Switch, and after the next start the guest had an IPv4 address, got ping replies from `1.1.1.1` and fetched a page by name over HTTP. `nslookup` timed out against the gateway.
- The start job was found by `Msvm_ConcreteJob.InstanceID`, the lookup `WaitForMethod` makes.

Two settings were needed for that process only. `HYPERWARD_POLICY_TRUST_EXISTING_DISKS=1`, because no `vhdkit-cli` is installed to show that the parent disk's chain stays inside the allowed directories (it was checked with `Get-VHD`). `HYPERWARD_POLICY_SWITCHES` naming the Default Switch, which is refused by default.

Not covered: installing from media, a Linux guest, or anything through the broker.

## Console keyboard and mouse (2026-12-13)

By hand, through the Python binding and a DLL built from `414202f`, on the guest above, judged from `get_thumbnail` pictures.

- `get_screen_size` returned 1024x768. `press_ctrl_alt_del` brought a blank screen to the sign-in screen.
- `move_mouse` and `click_mouse` with `left` opened the accessibility menu at the point aimed for, so pointer coordinates are screen pixels from the top left and button 1 is the left one.
- `type_text` with `abc` showed three masked characters in the password box; it was not submitted. `press_keys` with `backspace`, three times, emptied the box. `escape` was accepted but did not empty it, so no effect of Escape is recorded.

Not run: `type_scancodes`, `scroll_mouse`, the right and middle buttons, key chords, a generation 1 VM, a paused VM, or input before an operating system is up.

## Guest integration services (2026-12-14)

`get_guest_info` and `copy_file_to_guest` through the Python package in DLL mode (not through the broker), policy `read,guest-exec` scoped to one VM made for testing: a running Windows Server 2025 (26100) guest, English host. The Guest Service Interface was turned on for the run and off again afterwards. Code: `9aff2a0` plus the two fixes below, which were rerun.

| Call | Result |
|---|---|
| `get_guest_info` | 21 intrinsic items and one guest item; OS name, version, build and computer name correct. `NetworkAddressIPv4`, `NetworkAddressIPv6`, `RDPAddressIPv4` and `RDPAddressIPv6` held a sentence saying the key is deprecated; they are now left out (17 items) |
| copy with the Guest Service Interface off | `INVALID_STATE`, nothing copied |
| copy into a missing directory without `create_directories` | Hyper-V job code 32779 ("a file is in use") with `0x80070002` in the description; now `NOT_FOUND` |
| copy with `create_directories` | 37 bytes; read back inside the guest with the same contents |
| copy onto an existing file, `overwrite` off | job code 32768 with `0x80070050`; now `INVALID_STATE` |
| copy onto an existing file, `overwrite` on | copied |

Not checked: a Linux guest, the broker path, a large file, and a VM that is off. The test file `C:\hyperward-test\hello.txt` was left in the guest.

## Checked without Hyper-V

- `verify-provision.ps1` parses (`[System.Management.Automation.Language.Parser]::ParseFile`), and run on an account without Hyper-V rights it stops at the first check with the `Get-VM` error and creates nothing.
- `scripts/verify_provision.py` and `python/tests/test_real_provision.py` pass `ruff check`; the Python tests are collected (9) and skipped without `HYPERWARD_REAL_HYPERV`. The runner refuses without `HYPERWARD_REAL_HYPERV=1`, with `HYPERWARD_BACKEND` or `HYPERWARD_TEST_HOOKS` set, and without a scratch directory carrying the marker.
- `verify-written-ops.ps1`, `verify-written-ops-lib.ps1` and `test-verify-written-ops-lib.ps1` parse under Windows PowerShell 5.1 (PowerShell 7 was not available on the machine that wrote them; they use only constructs common to both), `-WhatIf` and `-DryRun` run to the end and create nothing, a real run on an account without rights stops at the `Get-VM` error, and the lib's 24 checks pass (`powershell -NoProfile -File scripts\\test-verify-written-ops-lib.ps1`; run it under `pwsh` too). `python/tests/test_verify_written_ops.py` (23 tests on 2026-12-14) covers the pure helpers: ownership by prefix, the flip classification, PNG and event parsing, the policy environment, the dry run. The steps had not run against Hyper-V when this was written (nine of them then); the results sections above record what has run since. X11 to X14, added 2026-12-14, have not run: they were checked with a throwaway in-memory stand-in for hyperward and the PowerShell reads, and the PowerShell snippets that stand-in collected were parsed, not executed.
- **Not checked:** that any PowerShell oracle command, the Python calls or the cleanup work against Hyper-V. Expect the first real run to turn up harness mistakes (PowerShell property names, quoting) as `HARNESS` failures; those are fixes to the harness, not findings about hyperward.

## The PXE boot lab runner

`scripts/lab/pxe_lab.py` is the hyperward side of pxekit's Hyper-V network-boot lab (an internal switch, a generation 1 and a generation 2 VM, `pxeserve` as a child process). It is a dry run unless `--execute` and `HYPERWARD_LAB_I_HAVE_THE_OWNERS_WORD=1` are both given, has not run on a host, and flips no operation status. `docs/pxe-lab.md` says what it creates, refuses and leaves to the operator.
