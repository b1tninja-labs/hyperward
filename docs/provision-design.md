# Provision tier: design

Design for workstream A of `plan.md`: creating VMs and changing what they are made of. **Status (2026-12-02): all six steps are built (ABI 6 to 11) against the in-memory backend and the DLL, and since run on a host (2026-12-12; `real-host-verification.md` says what passed); `phase0.md` records what each step became, including where it differs from this design, and `real-host-verification.md` is how the unverified points get settled.** The text below is the design as written before the build: tenses, line references and "nothing uses it" statements describe the code at that time. It was written so each section can be implemented and verified on its own, in the order below, the way power (ABI 4) and checkpoints (ABI 5) were.

## How claims are marked

- **repo** - read in this checkout; the path and line follow.
- **verified (W/slug)** - read on Microsoft's page `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/<slug>` on 2026-12-02. `W` below always means that prefix.
- **measured** - recorded in `docs/phase0.md` as run on a real host.
- **unverified** - from memory or inference; the first real-host test of that step must settle it. Nothing marked unverified is relied on without a fallback.

This host has Hyper-V (`vmms` running; `Get-VMHost` works, enhanced session mode is on, default VHD path `C:\ProgramData\Microsoft\Windows\Virtual Hard Disks`). The account that wrote this document is not a Hyper-V administrator: `Get-VM` fails with "object not found", the same hiding spike 1 recorded (`phase0.md:141`). So no real-host step below was run for this document; every verification plan needs an account that is in Hyper-V Administrators.

## What the existing code gives us

- A tier per operation, checked before the VM is looked up: `CurrentPolicy().Require(Tier.X, vm, "op")` (`src/HyperWard.Native/CheckpointExports.cs:53,64,74`). `Tier.Provision` already exists (`Models.cs:44-46`, `Policy.cs:7`, `python/hyperward/policy.py:30`) and nothing uses it.
- The scope rule: with a VM scope, a tier above read needs a named VM inside it, and an operation naming none is refused (`Policy.cs:168-185`, `docs/policy.md`).
- A backend interface with an in-memory twin for tests (`IHyperVBackend.cs:8-37`, `InMemoryBackend` at `:40`), selected by `HYPERWARD_BACKEND=fake` (`Exports.cs:107-116`).
- WMI plumbing: `Run` (`WmiBackend.cs:410`), `WithVm` (`:291`), `WaitForMethod` for return value 0 or 4096 plus job polling with a 3 minute limit (`:333-377`, `:58`), and `MethodFailure` mapping Hyper-V codes to ours (`:379-391`).
- ABI discipline: every export is `Guard`-wrapped, strings are UTF-8, results are JSON through `byte** outJson` freed with `hw_free`, and the version constant is bumped with each landing (`Exports.cs:20-24`; 4 = power, 5 = checkpoints). Python checks the version for equality (`_native.py:19,84-90`), so the DLL and the wheel ship together.
- Spike 3: a non-elevated member of Hyper-V Administrators could create a VM, change CPU, memory and firmware, create and attach a VHDX, create private and internal switches, connect an adapter, export, and remove the VM (measured, `phase0.md:67`), but `New-VHD` into `C:\Windows` was refused (`phase0.md:69`).

## Cross-cutting decisions

### Error codes and Hyper-V return values

The provision methods do not all use the return-value family `MethodFailure` knows (`WmiBackend.cs:379-391` handles the 32768..32779 family). Verified per method:

| Method | Error family |
|---|---|
| `DefineSystem`, `AddResourceSettings`, switch `DefineSystem` | 1 NotSupported, 2 Failed, 3 Timeout, 4 InvalidParameter, then 4096 job started (W/definesystem-msvm-virtualsystemmanagementservice, W/addresourcesettings-msvm-virtualsystemmanagementservice, W/definesystem-msvm-virtualethernetswitchmanagementservice) |
| `DestroySystem` | the same, plus 5 InvalidState (W/destroysystem-msvm-virtualsystemmanagementservice) |
| `ModifySystemSettings` | the same, plus 5 InvalidState and 6 IncompatibleParameters (W/modifysystemsettings-msvm-virtualsystemmanagementservice) |
| `CreateVirtualHardDisk`, `ExportSystemDefinition`, `ImportSystemDefinition`, `RealizePlannedSystem`, `ModifyServiceSettings` | 32768..32779, including 32774 in use, 32775 invalid state, 32779 file not found or in use (W/createvirtualharddisk-msvm-imagemanagementservice, W/exportsystemdefinition-msvm-virtualsystemmanagementservice, W/importsystemdefinition-msvm-virtualsystemmanagementservice, W/realizeplannedsystem-msvm-virtualsystemmanagementservice, W/modifyservicesettings-msvm-virtualsystemmanagementservice) |

`MethodFailure` therefore needs a second table keyed by method family: 4 and 6 become `InvalidArgument`, 5 becomes `InvalidState`, 1 becomes `NotImplemented`, 2 and 3 stay `BackendFailure` and `Timeout`. Today code 4 would fall to "failed".

New code, following how ABI 4 added `InvalidState` (`Models.cs:138`, `errors.py:19`, kept in sync by hand):

| Code | Value | Used when |
|---|---|---|
| `AlreadyExists` | 10 | a VM name, VHDX path, switch name or export directory is already taken |
| `ApprovalRequired` | 11 | the broker holds the request until an operator approves it (broker only; see `policy.md`, "Operator approval") |

Path refusals are `PolicyDenied` with the path and the missing root in the message (the policy is what said no, not the host). Everything else reuses `InvalidArgument`, `NotFound`, `InvalidState`, `AccessDenied`, `Timeout`, `BackendFailure`.

### Strict request JSON

Existing inputs that are JSON (`hw_guest_start`, `hw_policy_restrict`) deserialize leniently (`PolicyExports.cs:16` sets only naming). For provisioning, an unknown field must fail: `{"secureboot": true}` silently ignored is a VM created without what the caller asked for. Every new request type goes in a source-generated context with `UnmappedMemberHandling = Disallow`, and every response record is added to `HyperWardJsonContext` (`Json.cs:9-16`) so NativeAOT serializes it.

### Names

VM, switch and adapter names: 1 to 100 characters, no control characters. The 100 limit is Hyper-V's for `ElementName` (verified, W/msvm-virtualsystemsettingdata); the control-character rule is the existing checkpoint one (`CheckpointExports.cs:48`). Duplicate names are refused with `AlreadyExists` as a best-effort check (racy, so not a security property): `resolve()` already fails when two VMs share a name (`python/hyperward/power.py:33-37`) and an agent that created a twin would break its own later calls. Names are labels; policy and every follow-up call use ids.

### The broker path

Each new operation gets a broker request with the same shape as the checkpoint ones (`BrokerServer.cs:218-248`): parse, `caller.Policy.Require...`, backend call. Two changes to the broker are needed before the first provision request:

- `BrokerClient.Call` has a fixed parameter list (`src/HyperWard.Broker.Client/BrokerClient.cs`); add an overload taking a `JsonObject`.
- The per-caller config (`BrokerConfig.cs:11-60`) gains the new policy fields below (`paths`, `switches`, `limits`), parsed fail-closed like the rest.

The broker is also where path policy matters most, because it is where the identity that touches files stops being the caller. Spike 3 measured that `New-VHD` was refused for a caller who could not write there (`phase0.md:69`), but that was a process running as the caller. Behind the broker, vmms sees the service account (`NT SERVICE\hyperward-broker`, in Hyper-V Administrators), so the OS check is against the broker's rights, which are wider than a given caller's. **Unverified**: whether vmms checks file access against the connecting identity in that setup. Until `scripts/verify-broker.ps1` is extended to do a granted write (it only covered reads, `phase0.md:198`), assume the broker's path policy is the only check.

## Policy

### Tier per operation

| Operation | Tier | Names a VM | Under a VM scope |
|---|---|---|---|
| create VM | provision | no | refused |
| get VM settings | read | yes | allowed (read is never scoped, `policy.md`) |
| create VHDX alone | provision | no | refused |
| create-and-attach, attach, detach disk | provision | yes | allowed if the VM is in scope, and the path passes the path policy |
| list disks, switches, adapters, host settings | read | n/a | allowed |
| create switch | provision | no | refused |
| delete switch | destructive | no | refused (it disconnects VMs that may be outside the scope) |
| add, connect, disconnect, remove adapter | provision | yes | allowed if the VM is in scope, and the switch passes the switch policy |
| modify VM (memory, CPUs, firmware, enhanced session transport) | provision | yes | allowed if in scope |
| change host setting (enhanced session mode) | provision | no | refused |
| export | provision | yes | allowed if in scope, and the directory passes the path policy |
| import | provision | no | refused |
| delete VM | destructive | yes | allowed if in scope |

`docs/policy.md` lists "Delete VMs, checkpoints or disks" under destructive and "switches and disks" under provision. Make that text say: destructive also covers switches; provision covers creating and attaching disks. No VHDX file deletion is offered at all (below).

### Creating a VM under a VM scope

`policy.md` is right to refuse: a VM that does not exist yet cannot be shown to be in a list of ids. Options considered:

1. **Refuse (recommended for the first landing).** `create_vm` fails with `POLICY_DENIED: the provision tier is limited to specific VMs and this operation names none.` (`Policy.cs:174-176`). A scoped caller works on VMs an operator made. The MCP server does not register nameless tools when the policy has a VM scope (below), so an agent is not offered a tool that cannot work.
2. **Pre-create, then scope.** An operator creates the VM unscoped and starts the agent with `HYPERWARD_POLICY_VMS=<id>`. This already works with option 1 and needs no code.
3. **A `new` token in the scope** (`HYPERWARD_POLICY_VMS=<id>,new`), meaning "VMs this policy object creates". The policy would add each created id to its own set. This lets one agent create and then operate its own VMs while never touching others. It is a deliberate exception to "scope never grows" and must be explicit in configuration, must not survive `Narrow` unless the request also lists `new`, and in the broker must be per connection (not per caller entry, or two connections would share ownership). Defer until there is a user for it; do not build it speculatively.

For disks the scope problem is smaller: `vm_disk_attach` takes a `create` block (below), so a scoped caller can add a new disk to a VM in its scope without the nameless `vhd_create`.

### Path policy

Where a file may be created or attached needs its own rule, not just a tier. Everything that takes a path (VHDX create, attach, parent of a differencing disk, export directory, import file) goes through it.

Configuration (proposal):

| Variable | Meaning | Default |
|---|---|---|
| `HYPERWARD_POLICY_PATHS` | Directory roots, separated by `;` only (the existing splitter also splits on spaces, `Policy.cs` `Split`, which breaks `C:\Program Files`). | **none: every path-taking operation is refused** |
| `HYPERWARD_POLICY_SWITCHES` | Switch ids or type words (`private`, `internal`, `external`) an adapter may be connected to or a switch may be created as. | `private` |
| `HYPERWARD_POLICY_LIMITS` | `memory_mb=`, `processors=`, `disk_gb=`, `vms=` caps, comma separated. | conservative built-in caps; fixed disks refused unless a `disk_gb` cap is set |

The defaults deliberately differ from the VM scope, where an unset list means "any VM". Here an unset list means nothing is allowed, because creating files is the new risk and "any path" would make the tier a host-wide file writer. A malformed value fails closed exactly like the existing ones (`policy.md`): every call reports `INVALID_ARGUMENT` naming the variable.

Rules, in the order they are checked (all before the backend is called, and again in the broker):

1. Absolute local path with a drive letter. Refused: relative paths, UNC (`\\server\share`), device and extended prefixes (`\\?\`, `\\.\`), drive-relative (`C:foo`), alternate data streams (`:` after the drive), reserved device names, trailing dots or spaces. UNC is refused outright because vmms or the broker account would authenticate to an arbitrary server with the host's credentials.
2. Canonicalize (`Path.GetFullPath`), then resolve reparse points on the longest existing ancestor (`GetFinalPathNameByHandle`), so a junction or symlink under a root cannot lead outside it. Compare case-insensitively, whole segments only (`C:\vm` is not a root of `C:\vm2`).
3. Extension by purpose: `.vhdx` for create and attach (`.vhd` attach only if the first real-host test shows it works, which is unverified); `.iso` for DVD attach if added; export directory has none.
4. Create refuses an existing file (`AlreadyExists`); attach requires one. Neither overwrites.
5. A differencing disk's parent, and every parent up its chain, must also be inside the roots. Read the chain with `Msvm_ImageManagementService.GetVirtualHardDiskSettingData` (method exists, verified W/msvm-imagemanagementservice; its parameters are unverified) before attach. Otherwise a differencing disk placed inside a root exposes any parent on the host.
6. A path is checked when requested and cannot be made atomic with Hyper-V's own open (time of check to time of use). Roots should therefore be directories only the operator can write; document it. The policy is a guard, like the rest (`policy.md`).
7. Pass-through physical disks are never accepted: no `\\.\PHYSICALDRIVE*`, and no setting that would reach one. `AllowFullSCSICommandSet` is documented as un-filtering SCSI commands to pass-through disks and "we recommend that SCSI filtering remain enabled" (verified, W/msvm-virtualsystemsettingdata); it is not in the modify allow-list.
8. The roots themselves must exist and be local fixed drives; refuse `C:\` and the Windows directory as a root at parse time unless an explicit `allow_wide_root` is later designed (not proposed now).

The host's default VHD path is read from `Msvm_VirtualSystemManagementServiceSettingData.DefaultVirtualHardDiskPath` (verified, W/msvm-virtualsystemmanagementservicesettingdata); on this host it is not the documented example (`Users\Public\Documents\...`) but `C:\ProgramData\Microsoft\Windows\Virtual Hard Disks`, so never hard-code it. Roots are the operator's choice; the default path is only what an omitted `path` resolves into, and only when it falls inside a root.

Where the check lives: a new `PathPolicy` type in `HyperWard.Core` carried by `Policy` (so the broker and the in-process guard share it), with `Policy.RequirePath(...)` and `RequireSwitch(...)` called next to `Require`. `Check` and `Allows` keep their current signatures so nothing that exists changes behaviour. `Narrow` takes `paths` and `switches` and keeps only roots that are inside current roots (never widens). `hw_policy_get` and `hw_policy_restrict` change shape (`PolicyExports.cs:10` `PolicyJson`, `python/hyperward/policy.py:36-48`), which is an ABI change, so it lands with ABI 6.

### MCP registration under a scope

`build_server` registers a tool only if its tier is granted (`mcp_server.py:288`) and already reads the scope for `hyperward_policy` (`:297-305`). Add: a tool flagged "names no VM" is also not registered when `info.vms is not None`. Calls are still checked either way, as the module says (`mcp.md:247`).

## Implementation order

Each step is a commit, with its own ABI bump, tests and doc lines, the way checkpoints landed (`git show e8cfe3b --stat`: C# core, WMI, Native, Broker, Python, tests, docs together).

The steps are in the order asked for. Step 4 (modify, including `EnhancedSessionTransportType`) depends only on step 1's `get_vm_settings` and on nothing in steps 2 and 3, so if the Enhanced Session work is wanted sooner it can go second without touching the others.

### Step 1: create and define a VM (ABI 6)

**WMI.** `Msvm_VirtualSystemManagementService.DefineSystem(SystemSettings, ResourceSettings[], ReferenceConfiguration)`: `SystemSettings` is an embedded `Msvm_VirtualSystemSettingData`; a default set of devices, including processor and memory with default values, is created whether or not `ResourceSettings` is given; unspecified properties get defaults (verified, W/definesystem-msvm-virtualsystemmanagementservice). Embedded instances must be CIM-XML strings (measured, `phase0.md:141`, where DefineSystem, ModifyResourceSettings and DestroySystem ran on a throwaway VM under NativeAOT through nativecim).

- Generation: `VirtualSystemSubType` is `Microsoft:Hyper-V:SubType:1` or `:2`, Gen 1 and Gen 2 (verified, W/msvm-virtualsystemsettingdata). The page lists the property as read-only; that it is accepted as an input to DefineSystem is **unverified**, and is the first thing the real-host test checks. Fallback: define, then none (it cannot be changed after), so if it is refused the design needs a reference configuration, which is a larger change; find out first.
- Memory and processors: define with defaults, then `ModifyResourceSettings` on the VM's memory and processor settings, which spike 1 verified for memory (`phase0.md:141`). Passing them in `ResourceSettings` is a possible optimization, unverified. Two calls are acceptable at 2 s total (`phase0.md:67`).
- Secure boot: `SecureBootEnabled` read/write, Gen 2 only (verified, W/msvm-virtualsystemsettingdata). `SecureBootTemplateId` is listed read/write but the page says it changes through a method it calls `ModifyVirtualSystem`, which is not in the method table (verified table, W/msvm-virtualsystemmanagementservice); use `ModifySystemSettings` and treat as unverified. The template GUIDs are not on the page; do not hard-code them. Offer a fixed set of words (`microsoft-windows`, `microsoft-uefi-ca`) whose ids are read at test time from a VM Hyper-V Manager created, recorded in this doc, then pinned.
- TPM: `Msvm_SecuritySettingData.TpmEnabled` exists, but is listed read-only, defaults off, Windows 10 1703 and later (verified, W/msvm-securitysettingdata). Microsoft lists `Msvm_SecurityService` methods `GetKeyProtector`, `SetKeyProtector` (`SecuritySettingData` embedded instance, `KeyProtector` raw `uint8[]`), `SetSecurityPolicy` and `ModifySecuritySettings` (`SecuritySettingData`; return codes 0..6 and 4096), and says `Msvm_TPMSettingData.KeyProtector` is "from Host Guardian Service client" (verified, W/msvm-securityservice, W/msvm-tpmsettingdata). The key protector is an opaque blob. nativecim can now send and decode `uint8[]` (`AddUInt8Array`/`SetUInt8Array`), and Microsoft says `GetKeyProtector` "receives the raw byte array that contains the key protector currently in use" (verified, W/msvm-securityservice-getkeyprotector, -setkeyprotector). Microsoft documents **no** WMI method that creates a local key protector: `GetKeyProtector` reads one, `SetKeyProtector` applies a blob the caller already holds, and that blob is said to come from the Host Guardian Service client. So creation stays with PowerShell, and `SetKeyProtector` is not called (it would only serve copying a protector on export or import, which hyperward does not do). **Written, unverified:** `tpm=true` first asks `GetKeyProtector` whether the VM already has a protector (only the byte length is examined, never logged, returned or put in an error) and keeps it if so; otherwise it runs `Set-VMKeyProtector -VMId <guid> -NewLocalKeyProtector` (Microsoft's documented local protector, from the host's local certificates; only the parsed GUID is on the command line), then `ModifySecuritySettings` with the security setting's `InstanceID` and `TpmEnabled=true`, then reads `TpmEnabled` back and asks `GetKeyProtector` again, failing with `BACKEND_FAILURE` when none is reported. Unverified on a host: that the security setting is reached from the system setting by association, that `TpmEnabled` alone is enough, what `GetKeyProtector` returns for a VM with none (an error or an empty array; both are read as none, except access denied), that its `SecuritySettingData` accepts an instance carrying only `InstanceID`, and that the `KeyProtector` output decodes as a byte array. Covered by tests without a host: the keep-or-create decision and the byte-array length check. Gated by the provision tier and `allow_tpm=1`; generation 2 only; Off only; turning a TPM off is refused.
- TPM, key protector route found 2026-12-04 (documented classes; not run on a host, nothing in the code changed). Microsoft does publish a WMI way to make the blob, in a different namespace than Hyper-V's: `MSFT_HgsKeyProtector` and `MSFT_HgsGuardian`, namespace `root\Microsoft\Windows\Hgs`, provider HgsClientWmi (all https://learn.microsoft.com/en-us/previous-versions/windows/desktop/hgsclientwmi/..., accessed 2026-12-04): `msft-hgskeyprotector` (property `RawData` is `uint8[]`, "the raw bytes of the Key Protector"; methods `NewByGuardians`, `ConvertToByRawBytes`, `Grant`, `Revoke`), `msft-hgskeyprotector-newbyguardians` (`NewByGuardians(AllowUntrustedRoot, AllowExpired, Owner, Guardian[], out cmdletOutput)`, "Creates a new key protector"), `msft-hgskeyprotector-converttobyrawbytes`, `msft-hgsguardian` and `msft-hgsguardian-newbygeneratecertificates` (`NewByGenerateCertificates(Name, GenerateCertificates, out cmdletOutput)`, "Creates a guardian and a self-signed encryption certificate"; Name is the name in the guardian store). The cmdlet pages agree: `New-HgsKeyProtector` "generates a key and wraps it for the specified guardian owner" and `-AllowUntrustedRoot` allows self-signed certificates (https://learn.microsoft.com/en-us/powershell/module/hgsclient/new-hgskeyprotector), and `Set-VMKeyProtector -KeyProtector` takes a `Byte[]` with the example `-KeyProtector $kp.RawData` (https://learn.microsoft.com/en-us/powershell/module/hyper-v/set-vmkeyprotector). These classes are present on this machine (live `Get-CimClass` introspection, read-only, with the same method and parameter names). So the procedure is: (1) `MSFT_HgsGuardian.NewByGenerateCertificates(Name, GenerateCertificates=true)` unless a guardian of that name is already in the store; (2) `MSFT_HgsKeyProtector.NewByGuardians(Owner=<guardian>, AllowUntrustedRoot=true)`, read `cmdletOutput.RawData`; (3) `Msvm_SecurityService.SetKeyProtector(SecuritySettingData, KeyProtector=RawData)`; (4) `ModifySecuritySettings` with `TpmEnabled`. Steps 1 to 3 are documented per method; the order and the guardian name come from a **secondary source**: the MIT-licensed C# library HyperV.NET (https://github.com/jscarle/HyperV.NET, `HyperV.NET/VMMS.internal.cs` `NewByGuardians`/`GetUntrustedGuardian`/`NewByGenerateCertificates`/`SetKeyProtector`/`ModifySecuritySettings`, and `VMMS.public.cs` around the "Configure Security Settings" block; accessed 2026-12-04; repository archived 2024-07-29). It looks up `MSFT_HgsGuardian WHERE Name = "UntrustedGuardian"`, creates it if missing with `GenerateCertificates=true`, calls `NewByGuardians` with only `Owner` and `AllowUntrustedRoot=true`, then sets `TpmEnabled` (and optionally `EncryptStateAndVmMigrationTraffic`, `ShieldingRequested`) on the VM's `Msvm_SecuritySettingData`, calls `SetKeyProtector`, then `ModifySecuritySettings`, each with the embedded instance serialised as WMI DTD 2.0 text. The name `UntrustedGuardian` is also used in third-party guides (not Microsoft, not read in full). Still unknown, so not switched on: (a) Microsoft does not say that `-NewLocalKeyProtector` makes the same thing (same guardian name and store, same certificates in `Shielded VM Local Certificates`), only that it "generates a new local key protector"; (b) no page publishes the byte layout, and this route does not need it, the blob stays opaque; (c) whether `AllowExpired` or a `Guardian` list matters; (d) whether `ModifySecuritySettings` accepts an embedded instance carrying only `InstanceID` plus `TpmEnabled`; (e) the guardian and certificates are machine state in the host's store that `Remove` does not clean up on VM removal. A flagged follow-up would add a WMI-only branch behind a flag after a host run; the current PowerShell creation stays the default.
- Open Specifications search for the TPM route, 2026-12-04, primarysource `openspecs` index. [MS-VMMP] is not in the catalogue (also a 404 at `https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-vmmp/`). Searches for `key protector`, `SetKeyProtector`, `Msvm_SecuritySettingData`, `ModifySecuritySettings`, `virtual TPM`, `shielded VM`, `Host Guardian Service`, `guarded host attestation`, `Hyper-V WMI Msvm` and `VMMP` found nothing that defines a Hyper-V key protector. The only hits were: `MS-WINPROTLP` technical-documents page (a one-line description of the Host Guardian Service as a server role for Shielded VMs; defines no structure), `MS-WINERRATA` entries for MS-NKPU, MS-HGSA, MS-KPS and MS-TPMVSC (errata lists only), `MS-ERREF` 2.1.1 (`FVE_E_PROTECTOR_EXISTS`, BitLocker, unrelated), and `MS-TPMVSC` (TPM virtual smart cards, unrelated to vTPM). `MS-HVRS`, `MS-RSVD`, `MS-VHDX`, `MS-VSOD`, `MS-HRL` have indexed pages and no match for `protector` or `TPM`. At the time of the search `MS-HGSA`, `MS-KPS`, `MS-WMI` had 0 pages indexed, so they were not read; they were catalogued and being synced at that time; the re-check was done later the same day (see the "Open Specifications read of the remainder" bullet below). Routes tried: live WMI introspection (found the creator in the HGS namespace, see above; `Msvm_SecurityService` itself has only `ModifySecuritySettings`, `SetSecurityPolicy`, `SetKeyProtector`, `GetKeyProtector`, `RestoreLastKnownGoodKeyProtector`, so there is no creator method in the Hyper-V namespace; there is no `Msvm_KeyProtector` or guardian class there), `*.mof` search under `C:\Windows\System32\wbem` (unreadable: access denied on AutoRecover files; no MOF mentioning the names was found in readable ones), Microsoft Learn pages above, GitHub code (HyperV.NET; Microsoft's GuardedFabricTools `ShieldedVMDeployment.psm1` was read and uses the Hyper-V cmdlets `Set-VMKeyProtector`/`Enable-VMTPM` plus `SetSecurityPolicy` through `Invoke-CimMethod`, so it is no help for a PowerShell-free path), web search for a byte layout (none found: every source treats the blob as opaque).
- TPM, opt-in WMI-only key protector route (`HYPERWARD_TPM_KEY_PROTECTOR=wmi`): **written, unverified on a host, and no longer blocked on nativecim** (2026-12-04: nativecim cdcbd72 added the two abilities listed below). Unset, empty or `powershell` keeps the PowerShell path above unchanged; any other value is refused with `INVALID_ARGUMENT` so a typo cannot pick a route. The sequence, from the Microsoft Learn hgsclientwmi pages as named in the task brief (`previous-versions/windows/desktop/hgsclientwmi/`; those pages were not re-read in this pass), namespace `root\Microsoft\Windows\Hgs`, provider HgsClientWmi) and the secondary reference jscarle/HyperV.NET (`VMMS.internal.cs`, `VMMS.public.cs`, read with `gh api`): if the VM has no key protector (`GetKeyProtector`, length only), find the guardian `UntrustedGuardian` (WQL on `MSFT_HgsGuardian`) or make it with `MSFT_HgsGuardian.NewByGenerateCertificates(Name, GenerateCertificates=true, out cmdletOutput)`; make the protector with `MSFT_HgsKeyProtector.NewByGuardians(AllowUntrustedRoot=true, Owner=<guardian>, out cmdletOutput)` and take `RawData` (uint8[]) from the output; `Msvm_SecurityService.SetKeyProtector(SecuritySettingData, KeyProtector)`; `ModifySecuritySettings` with `TpmEnabled=true`; read back `TpmEnabled` and the protector length. HyperV.NET passes only `Owner`; the task brief also names `Guardian[]` and `AllowExpired`, which would need an embedded-instance array, so which of them the provider needs is unconfirmed. **Equivalence to `Set-VMKeyProtector -NewLocalKeyProtector` is unconfirmed**: that cmdlet's own guardian and certificates are not documented to be the same as `UntrustedGuardian`'s, and nothing was run. Code: `TpmLogic` (switch parsing, return-code rule, the sequence and rollback), `IHgsClient` and `ITpmSecurityHost` (the two fakeable seams), `WmiBackend.Tpm.cs` (the real Hyper-V half, which uses only calls nativecim already has). Provision tier, `allow_tpm=1`, generation 2 and Off are checked before either route runs, so they apply to both. Fail closed: the HGS steps happen before anything on the VM changes, so a refusal there leaves the VM untouched; only a return value of exactly 0 is success (a missing or non-numeric one is a failure); if enabling or the read-back fails the TPM is turned off again; the blob is zeroed after use and is never logged, returned, put in an error or audited. **A protector already applied cannot be removed** (no documented method; `RestoreLastKnownGoodKeyProtector` is not called), so after a late failure it stays on the VM and the error says so; during `create_vm` the VM is removed like for any other failure. **Machine state that outlives the VM:** the guardian named `UntrustedGuardian` and its generated certificates (in the host's local certificate stores) are created once, shared by every VM made this way, never deleted by hyperward, and deleting them would break those VMs' protectors; the guardian is made with `AllowUntrustedRoot`, which HyperV.NET sets and which relaxes the chain check on self-generated certificates. **What the real HGS client does now** (`HgsWmiClient`, `HgsWmi` in `src/HyperWard.Wmi/HgsWmiClient.cs`; nativecim cdcbd72, not edited there): `GuardianExists` is a WQL query `SELECT * FROM MSFT_HgsGuardian WHERE Name = '<n>'` (escaped with `WqlString`) in `root/Microsoft/Windows/Hgs`; `CreateGuardian` is `MiSession.InvokeStatic(ns, "MSFT_HgsGuardian", "NewByGenerateCertificates", {Name, GenerateCertificates=true})`; `NewKeyProtector` re-queries the guardian as an owned instance (the creation output only comes back as a snapshot, which cannot be passed on) and calls `InvokeStatic(ns, "MSFT_HgsKeyProtector", "NewByGuardians", {AllowUntrustedRoot=true, Owner=<guardian via AddInstance>})`, requires `ReturnValue` exactly 0, and returns `cmdletOutput.RawData` (the snapshot's own `byte[]`, so the caller's zeroing clears it; never logged or put in an error). Like HyperV.NET it passes neither `AllowExpired` nor `Guardian[]`; Microsoft's page lists both as inputs, so **whether the provider needs either is still unconfirmed** (`AddInstanceArray` exists in nativecim if it does). **Tested without a host:** the sequence and rollback through fakes of `IHgsClient` and `ITpmSecurityHost`; the WQL text and its escaping; the parameter sets, built with the real mi.dll and read back through the snapshot (names, types, `Owner` as an embedded `MSFT_HgsGuardian`, nothing else in the set); the reading of `RawData` and its failure cases. **Untested:** the three native calls themselves (`QueryInstances`, `QueryOwned`, `InvokeStatic` against the HGS provider), because `MiSession` is sealed over a native handle and cannot be faked, and this host has no HGS provider (`Get-CimInstance MSFT_HgsGuardian` returns nothing); that the provider accepts a deep-copied embedded `Owner`; that `cmdletOutput.RawData` decodes as `byte[]` from a live output; that the blob equals what `-NewLocalKeyProtector` makes. OpCatalog statuses are unchanged.
- Open Specifications re-read of the TPM route, 2026-12-04, after the sync (primarysource `openspecs`). Read: [MS-KPS] sections 1 and 2 (51 of 94 pages indexed; sections 3 to 9, including Appendix B Product Behavior and the footnotes it carries, were still "not downloaded"). [MS-HGSA] (113 of 113) and [MS-DCOM] (177 of 177) are indexed. [MS-WMIO] was still 0 pages ("catalogued but not downloaded") after waiting and re-checking about six minutes apart. [MS-WMI] began to appear on the last check: sections 1 and 2 up to 2.2.13.1 were readable and everything from 2.2.13.2 on (including 3.1.4.3.22 `IWbemServices::ExecMethod` and 3.2.4.2.5) was not. From [MS-WMI] 1.3: WMI is a DCOM-based protocol over `IWbemServices` and related interfaces, carries management information as a custom-marshaled payload ([MS-DCOM] 2.2.18.6) and "serializes the management information that is transmitted, as specified in [MS-WMIO]"; it also says WMI is not fully compliant with DMTF DSP0004, with the exceptions documented where applicable. What [MS-KPS] says (all read from the text): it defines the Key Protection Service of the Host Guardian Service, an HTTP or HTTPS 1.1 service (2.1), not a Hyper-V WMI interface; its glossary defines a key protector as "a data structure used to secure transport keys by cryptographic wrapping for distribution to authorized guardians and/or owners", with at least one owner and zero or more guardians, a guardian as an entity authorised to receive and decrypt a transport key created by an owner, and says an owner "can be expressed in a key protector as a self-signed wrapping" (1.1). `Protector` (2.2.2.3) is an XML element holding `Wrappings`, `TransportKeySignature` (a signature "computed by using a key derived from the actual transport key" over the whole `Wrappings` element) and `GuardianSignature` (computed with the signing certificate named by `WrappingId`), plus an optional `MaxOfflineUnwraps` attribute (default 0; non-zero allows offline unwrapping). Each `Wrapping` (2.2.2.4) has an `Id`, a `SigningCertificate`, a `SigningCertificateSignature` (made by the parent wrapping's signing certificate, 2.2.2.12), an `EncryptionCertificate`, an `EncryptionCertificateSignature` (made by this wrapping's signing certificate, 2.2.2.13) and a `TransportKey` holding `EncryptedData` (2.2.2.14, 2.2.2.11). Certificates are DER X.509 as base64 (2.2.3.11). Both signatures are over the exclusive-XML-canonicalised (`http://www.w3.org/2001/10/xml-exc-c14n#`) `Wrappings` element converted to UTF-8 (2.2.2.7, 2.2.2.8). An ingress or egress protector is "the entire ... protector as serialized to a file" and base64-encoded (2.2.3.1, 2.2.3.6). The decrypted transport key BLOB is `DataSize`, `Version` (1 or 2), `NumberOfKeys`, `KeyLength`, `KeyValue`, and for version 2 `NumberOfPolicies` and policy entries with `PolicyId` fixed at 1 and `PolicyType` at 6 (2.2.3.10). Algorithm identifiers are URIs and the algorithms are not fixed in the sections read (2.2.3.12). **What it does not say**: nothing in [MS-KPS], [MS-HGSA] or the searches (`Hyper-V`, `SetKeyProtector`, `Msvm_SecurityService`) ties this `Protector` XML to the `uint8[]` that `Msvm_SecurityService.SetKeyProtector` exchanges or to `MSFT_HgsKeyProtector.RawData`, so that the Hyper-V blob is this structure, or a base64 or UTF-8 form of it, is **not confirmed**; the blob stays opaque to hyperward. Per question: (a) building a local key protector: [MS-KPS] gives the XML shape and the signing and wrapping relationships a protector has when HGS makes one, but no procedure, algorithm URIs or byte framing a client could follow to build the Hyper-V blob, and it defines no WMI creator; the documented creator remains `MSFT_HgsKeyProtector.NewByGuardians` (above), unchanged; (b) enabling the TPM through `ModifySecuritySettings`: not addressed by any of the read documents; (c) embedded-instance and `uint8[]` serialisation for WMI inputs: not answered: [MS-WMI] 1.3 only says the binary DCOM protocol serialises objects per [MS-WMIO], whose sections were not indexed, and the `ExecMethod` sections were not downloaded. That binary encoding is the DCOM route and is not evidently the CIM-XML text that the code sends for embedded instances (the "measured" rule at `phase0.md:141`), so even once read these specs may not govern that text. [MS-DCOM] is the transport and was not read for this. [MS-HGSA] (1.3, 2.2.1.2, 3.1.5) covers host attestation (TPM, Active Directory and host-key modes, health certificates, signing certificates), a different protocol from key protectors, and gives no constraint on the blob. The re-check of [MS-KPS] sections 3 to 9, the rest of [MS-WMI] and [MS-WMIO] was done afterwards: see the next bullet, which supersedes the "not read" and "not indexed" statements above.
- Open Specifications read of the remainder, 2026-12-04, after the sync completed (primarysource `openspecs`; every ref below was read from the text in this pass; [MS-KPS] and [MS-WMIO] outlines list all their pages and every section named was readable). **[MS-KPS] sections 3 to 9.** 3.1.1: the server model holds `IngressProtector`, `Protector`, `Wrapping`, `EgressProtector`, the primary encryption and signing certificates, `IngressTransportKey`, `EgressTransportKey`. 3.1.5.1.1.1: `RollTransportKey` "handles the unwrapping of a TransportKey from a Protector by this KPS" and generates a new transport key and protector; "the resulting new key protector will be owned by the original Owner, and Key Protection Service will be the Guardian". The request carries `HealthCertificate`, `IngressProtector` (base64 of the protector serialised to a file, UTF-8 for example), and three algorithm identifiers. 3.1.5.1.1.3: the server validates the health certificate, the protector XML, the guardian and transport-key signatures, and each wrapping (X.509 validity, parent-wrapping signature, "Current Wrapping chains up to the owner of the protector"), then builds and signs the egress protector "in an implementation-specific manner". 3.2.4.1 and 3.2.5.1: the client (a guarded host holding a health certificate issued by an attestation service per [MS-HGSA]) POSTs `RollTransportKey`; on 200 "the guarded host is enabled to run securely on a VM"; 3.2.1 holds only a `Retries` count. Section 4 (examples) and 5.1 (security considerations for implementers) are each the single word "None". Appendix A (6.1 to 6.5) is the XML schema already summarised above. Appendix B (section 7) lists applicable products as Windows 10 v1703 and later, Windows 11 and Windows Server 2016 and later, and carries four footnotes, all of the form "not supported in client releases earlier than Windows 10 v1803 or server releases earlier than Windows Server v1803": <1> section 2.2.2.3 (the `MaxOfflineUnwraps` attribute), <2> 2.2.3.10 (`Version`), <3> 2.2.3.10.2 (`Payload_V2`), <4> 2.2.3.10.2.1 (policy data). Nothing in sections 3 to 9 or Appendix B mentions Hyper-V, a virtual TPM, `Msvm_*`, `MSFT_HgsKeyProtector`, `RawData`, `SetKeyProtector` or a local key protector (the search for "owner local key protector Hyper-V virtual TPM" returned only glossary, `Protector`, the `RollTransportKey` text and schema pages). So: (1) the only creation text is the owner and guardian wording above and the glossary's "an owner can be expressed in a key protector as a self-signed wrapping" (1.1), both about an HGS protector; **the text does not state that the `Protector` XML is, or maps to, the `uint8[]` `RawData` of `MSFT_HgsKeyProtector` or the `KeyProtector` of `Msvm_SecurityService.SetKeyProtector`** (the question is not addressed, in either direction), and no creation procedure for a client is given. **[MS-WMI] 3.1.4.3.22 `IWbemServices::ExecMethod`**: `strObjectPath` "MUST be the CIM path to the class or instance that implements the method" and "MUST contain the class name and the value of the key properties"; `pInParams` "MUST contain an instance of input parameter CIM class as defined in [MS-WMIO] (section 2.3.3), with method parameter values set as properties" and is NULL when there are no inputs; `ppOutParams` carries the output parameters, which are "an instance of the output parameter CIM class" ([MS-WMIO] 2.3.3); on a synchronous call `ppOutParams` must be non-NULL on input; access needs `WBEM_METHOD_EXECUTE` and `WBEM_REMOTE_ENABLE`; `WBEM_E_METHOD_DISABLED` and `WBEM_E_METHOD_NOT_IMPLEMENTED` are the named failures. 3.1.4.3.23 (`ExecMethodAsync`) has the same path and `pInParams` rules. 3.2.4.2.5: the client creates an instance of the input parameter class "by matching the parameter name to the property name" and passes it as `pInParams`; output comes back as an instance of the output class (3.2.4.2.6, .7, .9). **Static methods: neither section, nor a search of [MS-WMI] and [MS-WMIO] for "static", says anything about class (static) methods**; the only wording is that the path names "the class or instance". So that a class-only path (no key values) works for a static method is not stated, though "the class or instance that implements the method" is consistent with it, and the sentence that the path must contain key property values is not qualified for classes. **Out parameters and embedded objects in method input or output**: [MS-WMIO] 2.3.3: the signature is two embedded `__PARAMETERS` objects, both marked abstract; one holds all `[in]` parameters and one all `[out]` parameters plus a property literally named `ReturnValue`, with an `ID(n)` qualifier giving the original position; per-parameter qualifiers become property qualifiers. [MS-WMI] 2.2.32: the `CIMType` qualifier is created for every property and method parameter, `"object:EmbedClass"` for an embedded object and `"ref:ClassName"` for a reference. **[MS-WMIO] value encoding.** 2.2.71 `EncodedValue`: sint8/uint8/16/32/64 and real32/64 are inline numeric (2.2.72: uint8 and sint8 are one OCTET; wider integers little-endian); boolean is inline (2.2.75); string, datetime and reference are a `HeapRef` to an `Encoded-String`; an array type is a `HeapRef` to an `Encoded-Array`; "if the value type is CIM-TYPE-OBJECT, the EncodedValue is a HeapRef to the object encoded as an ObjectEncodingLength (section 2.2.4) followed by an ObjectBlock (section 2.2.5)". 2.2.79 `Encoded-Array = ArrayCount *EncodedValue`, `ArrayCount` a UINT32, zero entries allowed, "every element of an array MUST be of the same CimBaseType". 2.2.82 `CimType`: `CIM-TYPE-UINT8` is 17, `CIM-TYPE-OBJECT` is 13, an array type is the base type OR 0x2000, so `CIM-ARRAY-UINT8` is 8209 and `CIM-ARRAY-OBJECT` is 8205. A `uint8[]` is therefore a heap `Encoded-Array` of one-octet elements (the one-octet element size is implied by 2.2.72 and 2.2.79, not stated in one sentence), and an array of embedded objects is an `Encoded-Array` whose elements are each a `HeapRef` to an `ObjectEncodingLength` plus `ObjectBlock` (again implied by 2.2.71 plus 2.2.79). 2.2.82 as printed has table errors (`CIM-ARRAY-UINT32` shown as 8201 and `CIM-ARRAY-UINT64` as 8203, the same as `CIM-ARRAY-BOOLEAN`; the OR rule gives 8211 and 8213), so rely on the OR rule, not that table; hyperward does not use these numbers. **Text form versus binary**: [MS-WMIO] 1 and 1.1 say the DMTF only specifies the text MOF, that MOF is "inefficient for network use", that this specification is the binary format used by [MS-WMI] over DCOM, and (1.1) that MOF "is not used within protocol operations defined in [MS-WMI]" and is for illustration only. **Neither [MS-WMI] nor [MS-WMIO] mentions CIM-XML, WMI DTD 2.0 or an XML text form of embedded objects.** So the specifications confirm how an embedded object and a `uint8[]` travel in the binary DCOM route and say nothing about the text form; the text form that Hyper-V accepts for an embedded-instance string parameter remains known only from the measured rule at `phase0.md:141` and from the HyperV.NET code, and the two encodings should not be assumed to share a rule. The MI API that nativecim uses sits above this wire encoding. **[MS-DCOM]** (177 of 177 pages) is the transport; it was not read beyond what [MS-WMI] cites. **Effect on `MSFT_HgsKeyProtector.NewByGuardians` parameters: none.** [MS-KPS], [MS-HGSA], [MS-WMI] and [MS-WMIO] do not define the HgsClientWmi class, its method, `AllowUntrustedRoot`, `AllowExpired`, `Owner` or `Guardian[]`, so which of them the provider requires is still known only from the Microsoft Learn method page (lists `AllowUntrustedRoot`, `AllowExpired`, `Owner`, `Guardian[]`) and HyperV.NET (passes `Owner` and `AllowUntrustedRoot`), exactly as stated above, and stays unconfirmed. What the specs do add: the owner and guardian vocabulary of [MS-KPS] 1.1 matches the `Owner` and `Guardian[]` names (a protector has one owner and zero or more guardians), which is consistent with `Owner` being the required one and `Guardian[]` optional, but that is an inference from vocabulary, not a statement about the method.
- Where the VM's files go: the host default (`DefaultExternalDataRoot`, verified read-only, W/msvm-virtualsystemmanagementservicesettingdata). Step 1 takes no path for the configuration. `ConfigurationDataRoot` is read-only on the setting data (verified), so supplying one at define time is unverified; leaving it out also keeps VM creation off the path policy. Cost: configuration folders land under the host default and Hyper-V leaves them behind after removal (measured, `phase0.md:167`).
- Finding the result: DefineSystem returns `ResultingSystem`, and when it runs as a job the VM is the job's affected element through `Msvm_AffectedJobElement` (the pattern in Microsoft's RealizePlannedSystem sample, verified, W/realizeplannedsystem-msvm-virtualsystemmanagementservice). Prefer that to the before-and-after comparison the checkpoint code needed (`phase0.md:212`).
- On failure after the VM exists (the memory modify fails), the backend destroys what it created (`DestroySystem`) and reports both failures if cleanup also fails. A half-defined VM is worse than none.

**Backend (`IHyperVBackend`).**
```
VmInfo CreateVm(CreateVmRequest request);          // Name, Generation, MemoryMb, ProcessorCount, SecureBoot?, SecureBootTemplate?
VmSettings GetVmSettings(Guid vmId);               // read: generation, memory, processors, secure boot, template, enhanced session transport, state
```
`VmSettings`, `CreateVmRequest` go in `Models.cs`; `InMemoryBackend` grows a VM list it can add to, so tests run without Hyper-V.

**C ABI.**

| Export | Arguments | Result | Needs |
|---|---|---|---|
| `hw_vm_create` | `const char* requestJson`, `char** outJson` | `VmInfo` JSON | provision, no VM |
| `hw_vm_get` | `const char* vmId`, `char** outJson` | `VmSettings` JSON | read |

Codes: `INVALID_ARGUMENT` (name, generation not 1 or 2, secure boot on Gen 1, a value over a limit), `POLICY_DENIED`, `ACCESS_DENIED`, `ALREADY_EXISTS`, `TIMEOUT`, `BACKEND_FAILURE`, `NOT_FOUND` (`hw_vm_get`).

**Python** (new `python/hyperward/vmconfig.py`, like `checkpoints.py`):
```
create_vm(name, *, generation=2, memory_mb=2048, processors=2, secure_boot=None, secure_boot_template=None, lib=None) -> VmInfo
get_vm_settings(vm, *, lib=None) -> VmSettings
```
`_native.py` gets the two signatures and wrappers (`:45-64`, `:131-147` pattern) and `ABI_VERSION = 6`.

**MCP.**

| Tool | Tier | Annotations |
|---|---|---|
| `create_vm` | provision | not read-only, not destructive, not idempotent; not registered under a VM scope |
| `get_vm_settings` | read | read-only |

**Broker.** `create_vm`, `get_vm_settings` requests.

**Real-Hyper-V verification** (`HYPERWARD_REAL_HYPERV=1`, in a new `python/tests/test_provision.py` reusing `child()` and the scratch approach of `test_power.py:140-154`, with cleanup limited to names carrying a `hw-prov-` prefix):
- Create Gen 2 and Gen 1; compare name, id, generation, memory, processor count, secure boot against `Get-VM`, `Get-VMMemory`, `Get-VMProcessor`, `Get-VMFirmware` as an independent oracle.
- Gen 1 with secure boot is refused before Hyper-V is called.
- Duplicate name is `ALREADY_EXISTS`; over-limit memory is `POLICY_DENIED`.
- Force the failure after define (a memory value Hyper-V rejects) and check no VM remains.
- A non-member gets `ACCESS_DENIED` (the hidden-service case, `phase0.md:141`).
- Tier tests with the fake backend, as in `test_checkpoints.py:34-60`: read-only is `POLICY_DENIED`; with provision and a VM scope it is `POLICY_DENIED` naming the scope.

**Risks.** Resource exhaustion (memory, CPUs, VM count; hence limits). A name collision or lookalike name confusing a human. Orphaned configuration folders. Unverified whether `VirtualSystemSubType` is accepted at define time.

### Step 2: VHDX create, attach, detach (ABI 7)

**WMI.**
- Create: `Msvm_ImageManagementService.CreateVirtualHardDisk(VirtualDiskSettingData)` with an embedded `Msvm_VirtualHardDiskSettingData`: `Type` 2 fixed, 3 dynamic, 4 differencing; `Format` 2 VHD, 3 VHDX, 4 VHDSet; `Path`, `ParentPath`, `MaxInternalSize` in bytes, all read/write (verified, W/createvirtualharddisk-msvm-imagemanagementservice, W/msvm-virtualharddisksettingdata). Format is always 3 (VHDX); the other formats are not offered.
- Validate and inspect an existing file before attaching: `ValidateVirtualHardDisk` and `GetVirtualHardDiskSettingData` exist (verified, method table W/msvm-imagemanagementservice); their parameters are unverified.
- Attach and detach: `AddResourceSettings(AffectedConfiguration, ResourceSettings[])` and `RemoveResourceSettings` on `Msvm_VirtualSystemManagementService` (both verified to exist; `AddResourceSettings` signature verified, W/addresourcesettings-msvm-virtualsystemmanagementservice; `RemoveResourceSettings` parameters unverified). The resource settings are `Msvm_ResourceAllocationSettingData` derivatives; the storage one, `Msvm_StorageAllocationSettingData`, is named on two verified pages (W/msvm-virtualsystemexportsettingdata, W/msvm-virtualsystemmanagementservicesettingdata) but its subtypes, the controller-then-drive-then-disk sequence, and the Gen 1 IDE versus Gen 2 SCSI rules are **unverified**. Spike 3 showed the operations work (`phase0.md:67`); the exact WMI sequence is the first thing to capture on the real host (read a VM Hyper-V Manager built with a disk, dump its RASDs, copy the shape).
- List disks: read the VM's storage RASDs; association names unverified.
- Create-and-attach is one request so a scoped caller can add a disk to its own VM (policy section above).
- VM state: require Off for attach and detach in the first landing (`INVALID_STATE` otherwise). Whether SCSI hot-add works while running is unverified; relax later with evidence.
- No deletion of the file. The method table has no delete for a virtual disk (verified list, W/msvm-imagemanagementservice), so deleting would be a plain file delete by the broker account, which is the least-checked thing in this design. It is left out and listed under open decisions.

**Backend.**
```
DiskInfo CreateVhd(CreateVhdRequest request);                    // Path, SizeBytes, Kind (dynamic|fixed|differencing), ParentPath?
IReadOnlyList<DiskInfo> ListDisks(Guid vmId);
DiskInfo AttachDisk(Guid vmId, AttachDiskRequest request);       // Path | Create{...}, Controller (scsi|ide), Location?, ReadOnly?
void DetachDisk(Guid vmId, string diskId);                       // diskId is the RASD InstanceID; contains backslashes, so it is a string, not a Guid
```

**C ABI.**

| Export | Arguments | Needs |
|---|---|---|
| `hw_vhd_create` | `requestJson`, `char** outJson` | provision, no VM, path |
| `hw_vm_disks` | `vmId`, `char** outJson` | read |
| `hw_vm_disk_attach` | `vmId`, `requestJson`, `char** outJson` | provision on VM, path |
| `hw_vm_disk_detach` | `vmId`, `diskId` | provision on VM |

Codes: `INVALID_ARGUMENT` (size 0 or over limit, bad kind, parent missing), `POLICY_DENIED` (outside roots, no roots configured), `ALREADY_EXISTS` (target file exists), `NOT_FOUND` (VM, disk, file to attach), `INVALID_STATE` (VM not off), `ACCESS_DENIED`, `TIMEOUT` (a large fixed disk can exceed the 3 minute wait, `WmiBackend.cs:58`), `BACKEND_FAILURE`.

**Python** (`python/hyperward/storage.py`): `create_vhd(path, size_gb, *, kind="dynamic", parent=None)`, `list_disks(vm)`, `attach_disk(vm, path=None, *, create_size_gb=None, controller=None, read_only=False)`, `detach_disk(vm, disk)`.

**MCP.**

| Tool | Tier | Annotations |
|---|---|---|
| `list_vm_disks` | read | read-only |
| `create_vhd` | provision | additive (destructive false), not idempotent; not registered under a VM scope |
| `attach_vm_disk` | provision | additive; not idempotent |
| `detach_vm_disk` | provision | destructive true (removes a configuration item; the file stays), not idempotent |

**Verification.** In an allowed scratch root (`HYPERWARD_POLICY_PATHS` set to it in the child): create dynamic and differencing; compare size, type and parent with `Get-VHD`; attach to a scratch VM and compare `Get-VMHardDiskDrive`; detach; file still present. Path refusals, each as `POLICY_DENIED` with no file created: outside the root, `..`, a junction inside the root pointing outside, UNC, `C:\Windows\x.vhdx`, a sibling named like the root plus a suffix, no `HYPERWARD_POLICY_PATHS` at all. Create over an existing file is `ALREADY_EXISTS` and the file is unchanged. A differencing disk whose parent is outside the root is refused. Run once through the broker as the service account with a caller that holds no rights (extend `scripts/verify-broker.ps1`), which also answers the unverified identity question above.

**Risks.** Writing files anywhere (path policy); filling the disk (fixed disks, `disk_gb` cap); exposing host data by attaching a disk the caller should not read (not tested, `phase0.md:70`; roots plus parent-chain check are the mitigation); a disk attached to two VMs (Hyper-V's own sharing rules apply; refuse if the file is in use, 32774); symlink and TOCTOU; stale `Timeout` leaving a file half-created (the job keeps running; surface that in the message).

### Virtual DVD drives (extends Step 2; ABI 14)

Added 2026-12-06 so that a VM can use an ISO. Passed on a host 2026-12-12. Sources are in `docs/wmi-desk-verification.md`.

- **Operations:** `list_vm_dvd_drives` (read); `add_vm_dvd_drive`, `insert_vm_dvd`, `eject_vm_dvd`, `remove_vm_dvd_drive` (provision on the VM, `expect_state`). C ABI `hw_vm_dvd_drives`, `hw_vm_dvd_add`, `hw_vm_dvd_insert`, `hw_vm_dvd_eject`, `hw_vm_dvd_remove`. The broker names a drive in the request's `drive` field.
- **VM state:** Off for every change, as for disks. Swapping media in a running VM is likely possible but no page read here says so; relax with evidence.
- **WMI:** a drive is a `Msvm_ResourceAllocationSettingData` (type 16, `Microsoft:Hyper-V:Synthetic DVD Drive`) on an IDE or SCSI controller. The ISO is a `Msvm_StorageAllocationSettingData` (type 31, `Microsoft:Hyper-V:Virtual CD/DVD Disk`) whose `Parent` is the drive and `HostResource` the file: insert adds it, eject removes it. A drive takes a slot as a disk drive does.
- **Path policy:** as for a disk attach, with the extension `.iso`. No ownership record (see `docs/policy.md`).
- **ISO inspector:** optional (`HYPERWARD_ISOKIT_CLI`), unlike the VHD inspector, because an ISO names no other host file.
- **Booting:** generation 1 uses `modify_vm` `boot_order` with `cd` first. A generation 2 boot order is not implemented (below).
- **Import:** `import_vm` holds every existing storage file of a definition to the `.vhdx` rules, so a definition with an ISO inserted is refused. Eject before exporting.

### Step 3: virtual switches and adapter connection (ABI 8)

**WMI.**
- Create: `Msvm_VirtualEthernetSwitchManagementService.DefineSystem(SystemSettings, ResourceSettings[])`, `SystemSettings` an embedded `Msvm_VirtualEthernetSwitchSettingData`, result an `Msvm_VirtualEthernetSwitch` (verified, W/definesystem-msvm-virtualethernetswitchmanagementservice; the page links the settings class, whose properties are unverified). Delete: `DestroySystem` on the same service (verified in the method table, W/msvm-virtualethernetswitchmanagementservice; parameters unverified).
- Private versus internal: spike 3 made both through PowerShell, the internal one in about 1 s (`phase0.md:67`). An internal switch gets a host-side adapter; the WMI route to that (a port allocation naming the host) is **unverified**. First landing offered `private` only. **Update 2026-12-03:** `internal` and `external` are written (not run). Sources: DefineSystem's `ResourceSettings` is an array of embedded `Msvm_EthernetPortAllocationSettingData` for the new switch's ports (W/definesystem-msvm-virtualethernetswitchmanagementservice); only `HostResource[0]` is used, and a port whose host resource is an `Msvm_ComputerSystem` is the internal connection, one naming an `Msvm_ExternalEthernetPort` the external connection (W/msvm-ethernetportallocationsettingdata, W/querying-networking-objects); Microsoft's Networking sample builds an internal switch as one port to the hosting `Msvm_ComputerSystem` (Caption "Hosting Computer System") and an external-only switch as one port to the named external port, found by `Name`. This backend creates those two shapes only; the shared external switch (two ports, copied MAC) is not built. External is gated: provision tier, the `external` type word, and an `adapter:NAME` entry (`docs/policy.md`); a bound adapter is refused, and the new ports are read back and the switch removed if they differ. Unverified: the port subtype and the object paths of the host and the adapter, as built by hand.
- Connect: a VM's adapter is connected by a switch-port allocation, `Msvm_EthernetPortAllocationSettingData`, whose `HostResource[0]` is a reference to the host resource (the switch) to connect to, `ResourceType` is 33, and `EnabledState` 2 means enabled (verified, W/msvm-ethernetportallocationsettingdata). Creating the VM's synthetic adapter itself, and the `AddResourceSettings` and `ModifyResourceSettings` calls that connect, follow the same unverified-sequence caveat as disks; capture a Hyper-V Manager built VM first.
- The "Default Switch" on this host is `Internal`, and it is the NAT switch with outside access: an internal switch is not isolated. So the switch policy names switches or types, and `internal` is not the default.

**Backend.**
```
IReadOnlyList<SwitchInfo> ListSwitches();
SwitchInfo CreateSwitch(CreateSwitchRequest request);                 // Name, Type (private)
void DeleteSwitch(Guid switchId);
IReadOnlyList<NicInfo> ListNics(Guid vmId);
NicInfo AddNic(Guid vmId, AddNicRequest request);                     // Name?, SwitchId?
void ConnectNic(Guid vmId, string nicId, Guid? switchId);             // null disconnects
void RemoveNic(Guid vmId, string nicId);
```

**C ABI.** `hw_vswitch_list`, `hw_vswitch_create(requestJson, out)`, `hw_vswitch_delete(switchId)`, `hw_vm_nics(vmId, out)`, `hw_vm_nic_add(vmId, requestJson, out)`, `hw_vm_nic_connect(vmId, nicId, switchId-or-null)`, `hw_vm_nic_remove(vmId, nicId)`.

| Export | Needs |
|---|---|
| `hw_vswitch_list`, `hw_vm_nics` | read |
| `hw_vswitch_create` | provision, no VM, and the type allowed by the switch policy |
| `hw_vswitch_delete` | destructive, no VM |
| `hw_vm_nic_add`, `hw_vm_nic_connect`, `hw_vm_nic_remove` | provision on the VM; connect and add-with-switch also need the switch to pass the switch policy |

Codes: `NOT_FOUND` (VM, switch or adapter), `ALREADY_EXISTS` (switch name), `INVALID_STATE` (VM state: adapter changes while running are unverified, so Off only at first), `POLICY_DENIED`, the rest as before.

**Legacy (emulated) adapters, added 2026-12-05. WRITTEN, NOT RUN on a host.** `AddNicRequest` takes an optional `adapter_kind`, `synthetic` (the default, so nothing changes for a request that omits it) or `legacy`, and `NicInfo` reports `kind`. Why: a generation 1 VM can PXE boot only from a legacy adapter (Microsoft's generation page, read 2026-12-05); a generation 2 VM network boots from its ordinary adapter and has no legacy adapter (`Msvm_EmulatedEthernetPort`: "not available to generation 2 virtual machines"). Rules:
- `legacy` on a generation 2 VM, or on a VM whose generation cannot be read, is `INVALID_ARGUMENT`, checked before the VM-state check; an unknown kind word is `INVALID_ARGUMENT` before the switch policy or the backend runs.
- The VM must be Off, as for every adapter change. **No Microsoft page read states a state rule for adding an emulated adapter**, so Off is the conservative choice, not a documented requirement.
- Policy: provision on the VM, and a switch named at add time passes the same `HYPERWARD_POLICY_SWITCHES` rules as for a synthetic adapter; the kind widens nothing. Connect, disconnect and remove are unchanged and work on either kind (the connection setting's `Parent` is the adapter's own setting path).
- WMI: `AddResourceSettings` with an embedded `Msvm_EmulatedEthernetPortSettingData` (`ResourceType` 10, `ElementName`, `StaticMacAddress` false; no `VirtualSystemIdentifiers` or `DeviceNamingEnabled`, which that class does not list). Its `ResourceSubType` is **unconfirmed and the sources conflict** (`Microsoft Emulated Ethernet Port` on the class page; the synthetic class page uses a `Microsoft:Hyper-V:` form): the code sends the class page's own string and a rejection is a `BackendFailure` that changes nothing. After the add the new setting's class is read back (`NetworkLogic.RequireKind`) and a connection is read back with `RequireConnectedTo`. Listing queries each setting class separately. Rows: `docs/wmi-desk-verification.md`, "add_vm_nic with `adapter_kind` legacy".
- **ABI: not bumped (stays 13).** No export is added or changed, `hw_vm_nic_add` still takes a request JSON, and `adapter_kind` and `kind` are optional additive members of the JSON (`docs/architecture.md`: the JSON inside the calls is not the public contract; the ABI number gates exports). The default request is byte-for-byte what it was; the Python binding sends `adapter_kind` only for `legacy`, so a new binding with an old DLL fails loudly (`INVALID_ARGUMENT`, unknown member) rather than adding the wrong adapter, and an old binding reads `kind` as absent, meaning synthetic. If the owner prefers every JSON change to gate the version, it is a one-line bump in `Exports.cs` and `_native.py`.
- Boot order (putting the legacy adapter first) is not part of this change.

**Python** (`python/hyperward/network.py`): `list_switches()`, `create_switch(name, *, type="private")`, `delete_switch(switch)`, `list_nics(vm)`, `add_nic(vm, *, name=None, switch=None, adapter_kind="synthetic")`, `connect_nic(vm, nic, switch)`, `disconnect_nic(vm, nic)`, `remove_nic(vm, nic)`. Switches are addressed by id; a name is accepted only through a lookup that must be unambiguous, like `resolve` for VMs.

**MCP.**

| Tool | Tier | Annotations |
|---|---|---|
| `list_vswitches`, `list_vm_nics` | read | read-only |
| `create_vswitch` | provision | additive; not registered under a VM scope |
| `delete_vswitch` | destructive | destructive; not registered under a VM scope |
| `add_vm_nic` | provision | additive |
| `connect_vm_nic` | provision | destructive true (it replaces the current connection), idempotent true (connecting to the same switch again changes nothing) |
| `remove_vm_nic` | provision | destructive |

**Verification.** Create a private switch; compare `Get-VMSwitch`; add an adapter; connect; compare `Get-VMNetworkAdapter` (`SwitchName`, `Status`); disconnect; remove; delete the switch; each oracle read from PowerShell, cleanup limited to a `hw-prov-` prefix. Policy cases: connecting to `Default Switch` is refused by default; `internal` requires the token; deleting a switch with a VM attached (behaviour unverified: refuse with `INVALID_STATE`, or Hyper-V does it). Check that creating a private switch leaves the host's adapter list unchanged, and (when internal lands) that it adds exactly one.

**Risks.** Network exposure (external bridging, NAT switch reachability); host network disruption; deleting a switch under running VMs; MAC address pool exhaustion; the internal switch's host adapter and IP configuration (DHCP or none) changing what the host can reach.

### Step 4: modify settings, including the Enhanced Session transport and host-side mode (ABI 9)

**WMI, per VM.**
- `ModifySystemSettings(SystemSettings)` takes an embedded `Msvm_VirtualSystemSettingData` whose `InstanceID` identifies the VM setting to change (verified, W/modifysystemsettings-msvm-virtualsystemmanagementservice); the VM instance may change as a side effect. The repo already uses the same method on a checkpoint's settings to rename it (`WmiBackend.cs:163`).
- `EnhancedSessionTransportType` (uint16, read/write, "added in Windows 10, version 1803"): 0 is VMBus Pipe, 1 is Hyper-V Socket (verified, W/msvm-virtualsystemsettingdata). This is the property behind `Set-VM -EnhancedSessionTransportType`; the PowerShell parameter exists on this host (checked with `Get-Command Set-VM`).
- Memory and processors: `ModifyResourceSettings` (spike 1 changed memory 1024 to 2048 MB and read it back, `phase0.md:141`; processor count uses the same method on the processor setting, unverified). Changing processor count on a running VM is expected to fail; the first landing requires Off for CPU and memory and reports `INVALID_STATE` rather than letting Hyper-V say 32775. Whether the transport type can change while running is unverified and is a row in the test matrix.
- Secure boot and template: as in step 1.

**WMI, host.** `Msvm_VirtualSystemManagementServiceSettingData.EnhancedSessionModeEnabled` (boolean) is "whether enhanced session mode is permitted on the server" and, like the rest of that class, changes only through `ModifyServiceSettings(SettingData)` with an embedded instance (verified, W/msvm-virtualsystemmanagementservicesettingdata and W/modifyservicesettings-msvm-virtualsystemmanagementservice). That this specific property is accepted by `ModifyServiceSettings` is **unverified**; the PowerShell equivalent, `Set-VMHost -EnableEnhancedSessionMode`, exists on this host (checked), which makes it very likely. The host setting is read back through the same class, which is what `hw_host_get` returns: `enhanced_session_mode`, `default_vhd_path`, `default_vm_path`. Host default paths are not writable through hyperward: moving them changes where new files land and would sidestep the path roots (spike 3 changed the default VM path via PowerShell, `phase0.md:67`; we do not offer it).

**The patch is an allow-list.** `hw_vm_modify` takes a JSON patch whose fields are exactly: `memory_mb`, `processors`, `secure_boot`, `secure_boot_template`, `enhanced_session_transport` (`vmbus` or `hvsocket`), `network_boot_protocol` (`ipv4` or `ipv6`) and `boot_order` (a list of device words). Anything else is rejected by the strict deserializer. See "Network boot protocol and generation 1 boot order" below for the two newest fields; adding them changed no export signature, so the ABI version did not move. Left out on purpose, with the reason on the verified page: `AllowFullSCSICommandSet` (un-filters SCSI to pass-through disks), `DebugPort`, `DebugPortEnabled`, `DebugChannelId` (opens a debug channel), `BIOSGUID` and the serial numbers, `AutomaticStartupAction` and the shutdown and recovery actions (change what the host does at boot), `ConsoleMode`, `LockOnDisconnect`, `GuestControlledCacheTypes`, the MMIO gap sizes, and dynamic memory (properties not verified). Adding a field later is a code change plus a doc line, not a flag.

**Backend.**
```
VmSettings ModifyVm(Guid vmId, VmPatch patch);        // only non-null fields change; returns the settings read back
HostSettings GetHostSettings();                        // read
HostSettings SetHostSettings(HostPatch patch);         // EnhancedSessionMode?
```

**C ABI.**

| Export | Arguments | Needs |
|---|---|---|
| `hw_vm_modify` | `vmId`, `patchJson`, `char** outJson` | provision on VM |
| `hw_host_get` | `char** outJson` | read |
| `hw_host_set` | `patchJson`, `char** outJson` | provision, no VM |

Codes: `INVALID_ARGUMENT` (unknown field, secure boot on Gen 1, empty patch), `INVALID_STATE`, `NOT_FOUND`, `POLICY_DENIED` (including a limit), `ACCESS_DENIED`, `BACKEND_FAILURE`. The call reads back and returns the settings, so a caller sees what Hyper-V actually applied, and if a field did not take effect the result says so rather than reporting success.

**Python** (`vmconfig.py`, `host.py`): `modify_vm(vm, *, memory_mb=None, processors=None, secure_boot=None, secure_boot_template=None, enhanced_session_transport=None, network_boot_protocol=None, boot_order=None)`, `get_host_settings()`, `set_enhanced_session_mode(enabled)`.

**MCP.**

| Tool | Tier | Annotations |
|---|---|---|
| `modify_vm` | provision | not read-only, destructive true (overwrites values), idempotent true |
| `get_host_settings` | read | read-only |
| `set_host_enhanced_session_mode` | provision | destructive true, idempotent true; not registered under a VM scope (host-wide) |

**Verification.** On a scratch VM: set each field, read back through hyperward and through `Get-VM`, `Get-VMMemory`, `Get-VMProcessor`, `Get-VMFirmware`, and `(Get-VM).EnhancedSessionTransportType`; run the state matrix (Off, Running, Saved, Paused) for each field and record which are accepted, which become `INVALID_STATE`. For the host setting: read, flip, read back against `Get-VMHost`, and flip back in a `finally` so the host is left as found. A VM in the middle of a state change gives `INVALID_STATE`. Under a VM scope, `hw_vm_modify` on an in-scope VM works and on another is `POLICY_DENIED`.

**Scope of this step for the passkey question.** It sets the host and VM switches that make an Enhanced Session over a Hyper-V socket possible. It does not make a security key usable in a guest: that needs an RDP client speaking MS-RDPEWA (`plan.md:11-16`, which marks it reported and open). Do not describe step 4 as passkey support.

**Risks.** A wrong memory value starving the host; processor changes on a VM mid-state; toggling a host-wide setting that affects every VM including ones outside any scope (hence no VM scope); the transport change breaking an existing client's connection; read-back lag on a running VM.

### Network boot protocol and generation 1 boot order (extends Step 4; no ABI change)

Added 2026-12-05 to `hw_vm_modify`'s allow-list, from `docs/research` in pxekit (`hyperv-network-boot.md`, section 2) and re-read against Microsoft's `Msvm_VirtualSystemSettingData` page the same day. Only what that page documents is built.

- **`network_boot_protocol`**: `ipv4` or `ipv6`, written to `NetworkBootPreferredProtocol` (uint16, read/write; 4096 is IPv4, 4097 is IPv6). The WMI page does not say which generation it applies to. Microsoft's generation comparison page gives network boot over IPv4 and IPv6 to generation 2, so a generation 1 request is refused with `INVALID_ARGUMENT` (a decision on a secondary page, not a statement on the WMI one). The VM must be off: no page says when it may change, so this is hyperward's rule, like the other firmware fields.
- **`boot_order`** (generation 1 only): the documented `BootOrder` uint16 array, four values, each device once, 0 floppy, 1 CD-ROM, 2 IDE hard drive, 3 PXE boot, 4 SCSI hard drive, 5 to 65535 reserved. Words: `floppy`, `cd`, `ide`, `pxe` (alias `network`), `scsi`; case-sensitive. A request names one to four devices; the core reads the VM's current order, puts the named ones first and keeps the others in their current relative order (read-modify-write), so the host always gets four distinct values. Unknown words, a device named twice (`pxe` and `network` are one device), more than four, or an empty list are `INVALID_ARGUMENT`. A current order the host reports as anything but four distinct values is `BACKEND_FAILURE` and nothing is written. After the write the order is read back and a difference is `BACKEND_FAILURE`.
- **Off only.** Both fields need the VM Off (`INVALID_STATE` otherwise, nothing written). Not documented by Microsoft; the state matrix in `scripts/verify_provision.py` is the place to learn whether a running VM accepts them.
- **Generation 2 `boot_order` is not implemented** and answers `NOT_IMPLEMENTED` naming the open question. Updated 2026-12-06: the write is settled (Microsoft's `Generation2VM/cs/SetBootOrder.cs` sample reorders `BootSourceOrder`, an array of paths to `Msvm_BootSourceSettingData`, through `ModifySystemSettings`), but the sample picks an entry by a `FirmwareDevicePath` the caller already knows, and no page says how an entry maps to the DVD drive or a disk (`BootSourceType` says only Drive, Network or File). Writing one would also have to keep the File entries (the hazard in pxekit's note). `OpCatalog` lists it as `boot_order_generation_2` under `modify_vm`'s unimplemented parts.
- **Write path.** `ModifySystemSettings` with an embedded `Msvm_VirtualSystemSettingData` holding `InstanceID` plus the properties changed, as for secure boot. nativecim has no uint16-array writer, so this embedded instance is hand-written CIM-XML (`WmiBackend.FirmwareXml`, tested for its form without a host). Unverified: that Hyper-V accepts that text and that `BootOrder` and `NetworkBootPreferredProtocol` are changeable through this method (the page says only "Read/write").
- **ABI decision.** `hw_vm_modify` takes a JSON patch and returns settings JSON; no export signature or meaning changed, the strict deserializer simply gained two allowed names and the settings reply gained two optional fields. The ABI version is unchanged. A caller that sends the new fields to an older DLL gets the existing unknown-field refusal.
- **Legacy adapters.** Generation 1 PXE needs a legacy network adapter, which hyperward does not list or add; `boot_order` with `pxe` first on a VM that has none will succeed and then not boot from the network.
- **Status.** Written, not verified on a host (`modify_vm` stays `written`).

### Step 5: export and import (ABI 10)

**WMI.**
- Export: `ExportSystemDefinition(ComputerSystem, ExportDirectory, ExportSettingData)`. The VM must be powered off or saved. `ExportSettingData` is an embedded `Msvm_VirtualSystemExportSettingData` with `CopyVmStorage`, `CopyVmRuntimeInformation`, `CopySnapshotConfiguration` (0 all, 1 none, 2 one, 3 one for backup) and `CreateVmExportSubdirectory` (verified, W/exportsystemdefinition-msvm-virtualsystemmanagementservice, W/msvm-virtualsystemexportsettingdata). Defaults for the tool: copy storage true, runtime information false, no checkpoints (1), subdirectory true.
- Import is three calls: `ImportSystemDefinition(SystemDefinitionFile, SnapshotFolder, GenerateNewSystemIdentifier)` makes a *planned* system from a `.vmcx`, `.xml` or `.exp` file (verified, W/importsystemdefinition-msvm-virtualsystemmanagementservice); `ValidatePlannedSystem` exists (method table verified, parameters unverified); `RealizePlannedSystem(PlannedSystem)` makes the real VM (verified, W/realizeplannedsystem-msvm-virtualsystemmanagementservice). Between import and realize, hyperward reads the planned system's storage paths and, if any is outside the roots, destroys the planned system (`DestroySystem`, which the destroy page's own sample uses on a planned VM, verified, W/destroysystem-msvm-virtualsystemmanagementservice) and returns `POLICY_DENIED`. Without that step a crafted definition file is a way to attach any VHDX on the host while the path policy looked only at the file's own directory.
- **Written 2026-12-03, not run** (`WmiBackend.Import.cs`, `ImportLogic.cs`): the planned system's settings are found as the `Msvm_VirtualSystemSettingData` of type `Microsoft:Hyper-V:System:Planned` whose `VirtualSystemIdentifier` is the planned system's `Name` (snapshots: type `Microsoft:Hyper-V:Snapshot:Planned`), and every setting associated with them is read: a `HostResource` of any class goes to the path policy, an Ethernet connection must name a virtual switch, a non-empty `Connection` (serial pipe) and PCI, Fibre Channel and GPU settings are refused, and memory and processors are the planned system's own `Msvm_MemorySettingData` and `Msvm_ProcessorSettingData`. Only a plan this process made can be realized or destroyed.
- `GenerateNewSystemIdentifier` is always true. With false, the imported VM keeps the old id, so a VM could be given an id that another caller's `HYPERWARD_POLICY_VMS` already names, putting an unrelated VM inside that caller's scope. No parameter is offered.

**Backend.**
```
ExportInfo ExportVm(Guid vmId, ExportRequest request);     // Directory, CopyStorage, IncludeCheckpoints
VmInfo ImportVm(ImportRequest request);                    // DefinitionPath, optional SnapshotFolder
```

**C ABI.** `hw_vm_export(vmId, requestJson, outJson)` (provision on the VM, directory under the roots; `INVALID_STATE` if the VM is not off or saved; `ALREADY_EXISTS` if the target directory exists). `hw_vm_import(requestJson, outJson)` (provision, no VM, definition file and snapshot folder under the roots, every storage path in the definition under the roots; `ALREADY_EXISTS` if Hyper-V refuses a duplicate id).

**Python** (`python/hyperward/transfer.py`): `export_vm(vm, directory, *, copy_storage=True, include_checkpoints=False)`, `import_vm(definition_path, *, snapshot_folder=None)`.

**MCP.**

| Tool | Tier | Annotations |
|---|---|---|
| `export_vm` | provision | additive (destructive false), not idempotent |
| `import_vm` | provision | additive; not registered under a VM scope |

**Verification.** Scratch VM with a 1 MB dynamic VHDX, Off: export, check the directory against `Export-VM` output shape; import into a new id; compare the imported VM (`Get-VM`, disk path) and confirm the id differs from the source; a running VM is `INVALID_STATE`; an export directory outside the roots, and an import whose definition (edited in a scratch copy) points a disk outside the roots, are both `POLICY_DENIED` and leave no planned VM behind. Cleanup removes the imported VM and the directories.

**Risks.** Exporting copies a disk's whole contents to wherever the roots allow, which is data exfiltration by design, so the roots must be directories the agent cannot read back out of. Size and time: exports can run past the 3 minute job wait (`WmiBackend.cs:58`); the first landing gives these methods a longer wait and, on `TIMEOUT`, a message saying the job may still be running and how to find it, and a job-status call is listed under open decisions. Treat a definition file as untrusted input to vmms. Planned systems left behind by a failed import.

### Step 6: delete a VM (ABI 11)

**WMI.** `DestroySystem(AffectedSystem)`: the VM must be powered off or saved; it removes the machine and its resource definitions from the host (verified, W/destroysystem-msvm-virtualsystemmanagementservice). It does not say it deletes files, and Hyper-V leaves configuration folders behind (measured, `phase0.md:167`). Whether it removes the VM's checkpoints, and what happens to its VHDX and AVHDX files, is **unverified**; the test must record both. No file is deleted by hyperward: attached disks and leftover folders stay, and the result lists the paths left behind so an operator can clean up.

**Backend.** `void DeleteVm(Guid vmId, string expectedName)`. The name is a confirmation, compared in the core to the VM's current name (case-sensitive) and refused with `INVALID_ARGUMENT` on a mismatch, so an agent that has the wrong id in hand does not delete a different VM. It lives in the core, not the Python wrapper, because a wrapper check is skippable.

**State.** Unlike apply-checkpoint, which turns a running VM off first (`WmiBackend.cs:176-181`), delete does not. A running or paused VM is `INVALID_STATE`: the caller must turn it off, which is its own explicit, separately granted `operate` call. A Saved VM is allowed (its saved state is discarded; say so in the tool text).

**C ABI.** `hw_vm_delete(const char* vmId, const char* expectedName)`: destructive on the VM, checked before lookup like the other VM operations.

**Python** (`vmconfig.py`): `delete_vm(vm, *, confirm_name)`; `confirm_name` is required, not defaulted.

**MCP.** `delete_vm` (destructive tier; destructive true, idempotent false; takes `confirm_name`). Registered whenever the destructive tier is granted; under a VM scope it only works for in-scope VMs, which is the intended behaviour.

**Verification.** Scratch VM with a disk: delete while Running and Paused is `INVALID_STATE`; Off works and `Get-VM` no longer lists it; wrong `confirm_name` is `INVALID_ARGUMENT` and the VM remains; an out-of-scope id is `POLICY_DENIED`; an unknown id is `NOT_FOUND`; record checkpoint and file behaviour. The fixture removes leftovers by name prefix only.

**Risks.** Prompt-injected deletion (tier, scope, confirmation); deleting a VM whose disk is the parent of someone else's differencing disk (file stays, so nothing breaks until the file is removed by other means); orphaned files holding data.

## ABI summary

Follows how 4 and 5 were done: one bump per landing, a line added to the comment on the `AbiVersion` constant (`Exports.cs:20-24`), `ABI_VERSION` in `_native.py` changed in the same commit, signatures added to `_declare` (`_native.py:45-64`).

| ABI | Lands | New exports | Also |
|---|---|---|---|
| 6 | policy additions, step 1 | `hw_vm_create`, `hw_vm_get` | `ALREADY_EXISTS` code (10); `hw_policy_get`/`restrict` gain `paths`, `switches` and limits (a JSON shape change); method-result mapping for the 1..6 family |
| 7 | step 2 | `hw_vhd_create`, `hw_vm_disks`, `hw_vm_disk_attach`, `hw_vm_disk_detach` | |
| 8 | step 3 | `hw_vswitch_list`, `hw_vswitch_create`, `hw_vswitch_delete`, `hw_vm_nics`, `hw_vm_nic_add`, `hw_vm_nic_connect`, `hw_vm_nic_remove` | |
| 9 | step 4 | `hw_vm_modify`, `hw_host_get`, `hw_host_set` | |
| 10 | step 5 | `hw_vm_export`, `hw_vm_import` | |
| 11 | step 6 | `hw_vm_delete` | |
| 14 | virtual DVD drives | `hw_vm_dvd_drives`, `hw_vm_dvd_add`, `hw_vm_dvd_insert`, `hw_vm_dvd_eject`, `hw_vm_dvd_remove` | `DvdExports.cs` |

New Native files, one per area like `PowerExports.cs` and `CheckpointExports.cs`: `ProvisionExports.cs` (create, modify, delete, host), `StorageExports.cs`, `NetworkExports.cs`, `TransferExports.cs`. `PolicyExports.cs`'s list of checked calls (line 27 comment) and `docs/policy.md` get a row per export.

## MCP tools in one table

| Tool | Tier | readOnly | destructive | idempotent | Registered under VM scope |
|---|---|---|---|---|---|
| `get_vm_settings`, `list_vm_disks`, `list_vswitches`, `list_vm_nics`, `get_host_settings` | read | true | n/a | n/a | yes |
| `create_vm` | provision | false | false | false | no |
| `create_vhd` | provision | false | false | false | no |
| `attach_vm_disk` | provision | false | false | false | yes |
| `detach_vm_disk` | provision | false | true | false | yes |
| `list_vm_dvd_drives` | read | true | n/a | n/a | yes |
| `add_vm_dvd_drive`, `insert_vm_dvd` | provision | false | false | false | yes |
| `eject_vm_dvd`, `remove_vm_dvd_drive` | provision | false | true | false | yes |
| `create_vswitch` | provision | false | false | false | no |
| `delete_vswitch` | destructive | false | true | false | no |
| `add_vm_nic` | provision | false | false | false | yes |
| `connect_vm_nic` | provision | false | true | true | yes |
| `remove_vm_nic` | provision | false | true | false | yes |
| `modify_vm` | provision | false | true | true | yes |
| `set_host_enhanced_session_mode` | provision | false | true | true | no |
| `export_vm` | provision | false | false | false | yes |
| `import_vm` | provision | false | false | false | no |
| `delete_vm` | destructive | false | true | false | yes |

All carry `openWorldHint=False` through the existing `tool()` helper (`mcp_server.py:284-295`). Tool names follow the existing `*_vm_*` style (`create_vm_checkpoint`, `mcp.md:253-257`). Each description states what is not undone, the way `apply_vm_checkpoint` does (`mcp_server.py:361`).

## Tests, by layer

- C# unit: `InMemoryBackend` models VMs, disks, switches, adapters and exports well enough to run policy, path and limit tests (`tests/HyperWard.Core.Tests`, in the style of `PowerTests.cs` and `BrokerTests.cs`). Path policy gets a table-driven test with every refusal rule above.
- Python through the DLL with `HYPERWARD_BACKEND=fake` in a child process, for tiers, scope and strict JSON (`test_checkpoints.py:34-60` pattern).
- Real Hyper-V: `HYPERWARD_REAL_HYPERV=1`, an account in Hyper-V Administrators, independent PowerShell oracle for every read-back, cleanup by `hw-prov-` prefix in a `finally` (`test_power.py:140-154`). Exit criterion from `plan.md:28`: the same scratch-VM verification as power and checkpoints, per operation.
- Broker: each op added to `BrokerTests.cs` with the in-memory backend, then a run of the extended `scripts/verify-broker.ps1` for one granted write as the service account.

## Docs to change when it lands

`docs/policy.md` (tier wording at line 64, the checked-calls table at 81-91, the new variables), `docs/mcp.md` (tool table at 249-261, and the "Not built yet" line at 278), `docs/phase0.md` (a section per landed step, like "VM checkpoints" at 208-216), `docs/plan.md` (workstream A status), `README.md`, `python/README.md`.

## Open decisions and unverified items

Decisions for the owner:

- Whether the `new` scope token (option 3) is wanted at all.
- Internal and external switches: decided and written 2026-12-03 (see Step 3). Still open for the owner: whether the shared (management OS) external switch is wanted, and whether external should also require operator approval (it can be listed under `approval` in the broker config like any provision operation).
- File deletion: a VHDX delete tool would be a plain file delete by the broker account. Left out. If wanted, it needs its own tier decision, the path roots, an "not attached to any VM" check, and the `.vhdx` extension check.
- A job-status call for operations that outlive the wait (export, large fixed disks).
- TPM: its WMI route and the host key-protector implications. Re-researched 2026-12-04 for a purely-WMI path (no PowerShell); **result: not documented well enough, so nothing was changed.** Pages read (all `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/`, accessed 2026-12-04): `msvm-securityservice`, `msvm-securityservice-setkeyprotector`, `-getkeyprotector`, `-restorelastknowngoodkeyprotector`, `-modifysecuritysettings`, `msvm-securitysettingdata`. (b) Enabling the vTPM is documented as far as the method signature goes: `ModifySecuritySettings(SecuritySettingData string, out Job)` and the `TpmEnabled` boolean ("true to enable a trusted platform module"; the property is listed read-only, which is how every `Msvm_*SettingData` property is listed and does not settle whether the modify method accepts it). What is missing: no page says a key protector must exist first, what the method returns without one, or which properties a minimal embedded instance needs. (a) Creating a local key protector is **not** documented: `SetKeyProtector(SecuritySettingData string, KeyProtector uint8[], out Job)` is described only as "Raw byte array that contains the key protector to set", `GetKeyProtector` as "the key protector currently in use", `RestoreLastKnownGoodKeyProtector` as restoring "the last known good key protector". No page defines the blob's format (it is not stated to be the `Set-VMKeyProtector -GetBytes` output or a Host Guardian Service structure), how to build one from the host's local certificates, or any method that returns a freshly made one. Generating the bytes ourselves would be a guess about an undocumented binary structure, so it was not attempted. The Msvm_Tpm class and the `Msvm_TPMSettingData` page were not re-read in this pass; the earlier pass above recorded that the latter's `KeyProtector` is "from Host Guardian Service client". The Open Specifications index could not be searched in this pass (its index had a schema version mismatch), so [MS-VMMP] was not checked for a blob definition; that is a remaining place to look. Microsoft-documented alternative: the Hyper-V cmdlet `Set-VMKeyProtector -NewLocalKeyProtector` (and `-KeyProtector` with bytes from `Get-VMKeyProtector`) followed by `Enable-VMTPM`, which is what the code does for creation; WMI is used for `ModifySecuritySettings` and the read-back. Nothing here was run on a host.
- Whether limits have built-in defaults or must be set before any provision call works.

Unverified, each settled by the first real-host test of its step: that `VirtualSystemSubType` is accepted by DefineSystem; whether memory and processors can be passed at define time; the RASD subtypes and sequence for disks and adapters; `RemoveResourceSettings`, `GetVirtualHardDiskSettingData`, `ValidatePlannedSystem` and switch `DestroySystem` parameters; whether `ModifyServiceSettings` accepts `EnhancedSessionModeEnabled`; which states allow each modify; whether `DestroySystem` removes checkpoints; whether vmms checks file access against the broker account or the caller; whether `.vhd` attaches; secure boot template ids; whether a non-member's VM creation fails the same hidden-service way (`phase0.md:141`).
