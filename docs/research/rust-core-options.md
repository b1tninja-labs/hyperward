# Moving the core to Rust: options for the owner

Written 2026-12-03. This is a scoping document for a decision, not a plan to execute. No product code was written or changed. **Measured** means counted in this tree on this date (non-blank and blank lines alike, `bin`/`obj` excluded). **Verified** means read on a primary source listed in the last section. **Judgment** means my estimate, not evidence. Nothing here was run against Hyper-V: this account lacks Hyper-V Administrators.

## 1. Short answer

- The expensive, risky part of a Rust move is not the language. It is (a) re-doing WMI method calls with embedded-instance parameters and (b) re-doing the broker's pipe ACL and impersonation code, neither of which has been verified on a real Hyper-V host even in C#.
- The portable logic is large (policy, path rules, provisioning rules, the in-memory backend) and ports mechanically, but it is guarded by 800 C# test declarations that reach into `internal` types and cannot be pointed at Rust.
- Recommendation: do option A (a Rust WMI layer behind the existing C ABI) **as a time-boxed spike only**, and decide on B or C from what it proves. Details in section 7.

## 2. What exists (measured)

Lines are physical lines of `*.cs`, `*.py` and so on. Counts are from the worktree of 2026-12-03.

| Area | Files | Lines |
|---|---:|---:|
| `src/HyperWard.Core` | 20 | 4,848 |
| `src/HyperWard.Wmi` | 16 | 2,978 |
| `src/HyperWard.Native` (the C ABI, 40 `hw_*` exports, ABI version 13) | 10 | 1,088 |
| `src/HyperWard.Broker` | 12 | 3,935 |
| `src/HyperWard.Broker.Client` | 5 | 1,188 |
| `src/HyperWard.Guest` | 5 | 1,007 |
| `src/HyperWard.Agent` (Windows guest agent) | 3 | 695 |
| `D:\code\nativecim` (`src` + `tests`) | 4 + 4 | 1,121 + 358 |
| `tests/HyperWard.Core.Tests` | 59 | 16,970 (800 `[Fact]`/`[Theory]` declarations) |
| `tests/HyperWard.VhdStub` | 1 | 127 |
| `python/hyperward` (ctypes binding, broker client, MCP server) | 16 | about 3,630 |
| `python/tests` | 25 | about 6,200 (231 `def test_`) |
| `agent-linux` (C agent, tests, install) | 11 | 1,384 |
| `scripts` (PowerShell, two Python) | 15 | 3,708 |
| `spikes` | 6 | 806 |

The product C# is about 15,700 lines; tests are larger than it. The user's "1280+ C# tests" figure is not something I measured: I counted 800 test declarations, and `[Theory]` rows expand into more cases at run time. I did not run the suites.

Why C# was chosen is on record: `docs/research/HyperV library Python dotnet interop.md` recommends "keep C# as the single source of truth", NativeAOT, a C ABI and ctypes. It compared C# options and pythonnet. **Rust is not evaluated anywhere in this repository's docs.** (`rdpkit`, a sibling project, is Rust, and `docs/plan.md` records the owner's decision that RDP work is Rust.)

## 3. Classification

Mixed files are counted whole in the Windows bucket, which overstates it.

**Must be Windows API** (cannot be a pure port; needs a Windows binding in any language):

| Piece | Where | Lines | Windows surface |
|---|---|---:|---|
| WMI calls | `Wmi/WmiBackend*.cs`, `VmMapper.cs`, plus all of nativecim | 2,414 + 1,121 | `root\virtualization\v2`, MI API (`Mi.dll`) |
| Named-pipe server, caller identity, admin pipe, service host | `Broker/BrokerServer.cs`, `Program.cs`, `BrokerService.cs` | 1,906 (mixed) | pipe ACLs, impersonation, SCM |
| Config and location ACL checks | `Broker/ConfigLoader.cs`, `Core/CliVhdInspector.cs` (`UntrustedLocation`) | 219 + part of 718 | `GetSecurityInfo`/ACL walk, SIDs |
| Job object, child process | `Core/JobObject.cs`, rest of `CliVhdInspector.cs` | 132 + about 400 | `SetInformationJobObject`, process creation |
| File handle information (hard-link and final-path checks) | `Core/FileHandleInfo.cs`, `DiskOwnership.cs` | 101 + 286 | `GetFileInformationByHandle` and similar |
| Hyper-V socket client | `Guest/HvSocketEndPoint.cs`, part of `GuestClient.cs` | 57 + part of 449 | `AF_HYPERV` |
| Windows guest agent | `Agent/*` | 695 | runs inside a guest |

**Portable logic** (pure functions and data; ports to any language):

| Piece | Where | Lines |
|---|---|---:|
| Policy parse, narrow, tiers, limits | `Core/Policy.cs`, `Broker/PolicyMerge.cs`, `BrokerConfig.cs` | 251 + 39 + 218 |
| Path policy string logic | `Core/PathPolicy.cs` | 319 |
| Provision rules, switch policy | `ProvisionRules.cs`, `SwitchPolicy.cs` | 229 + 143 |
| Operation layers over the backend interface | `DiskOperations*.cs`, `ConfigOperations.cs`, `NetworkOperations.cs`, `ThumbnailOperations.cs` (includes the PNG encoder), `TransferOperations.cs` | 635 + 234 + 113 + 172 + 181 |
| Backend interface, models, in-memory backend, catalog, JSON | `IHyperVBackend.cs`, `Models.cs`, `OpCatalog.cs`, `Json.cs` | 715 + 339 + 142 + 34 |
| WMI sequencing decisions with no WMI calls | `Wmi/StorageLogic.cs`, `NetworkLogic.cs`, `ImportLogic.cs`, `SwitchLogic.cs` | 203 + 106 + 114 + 141 |
| Audit log format and rotation, approvals, rate limiting, event hub | `AuditLog.cs`, `ApprovalStore.cs`, `ApprovalOps.cs`, `BadRequestLimiter.cs`, `VmEventHub.cs` | 655 + 359 + 170 + 60 + 306 |

These are about 6,600 lines before the Windows-touching parts of the same files. The audit log does file I/O and the approval summary is text formatting, so both port, but the audit file's durability behaviour (append, flush, rotation, fail closed) must be re-proven on Windows.

**Protocol** (wire formats that must stay byte-compatible):

- Guest frames: `Guest/Protocol.cs` (146), `GuestSessionTable.cs` (297), and the Linux agent in C (`agent-linux/hyperward-agent.c`), which already stands outside .NET.
- Broker JSON lines: `OpCatalog`, `BrokerModels.cs` (288), `BrokerTransport.cs` (353), and the Python `broker.py` (375).
- The C ABI itself: 40 exports, strings as UTF-8 with `hw_free`, errors as codes plus `hw_last_error_message`. `python/hyperward/_native.py` (524) declares every signature and hard-codes `ABI_VERSION = 13`.

**Tests as oracle**: three layers, with very different reuse (section 5).

## 4. The options

### A. Rust WMI layer behind the existing C ABI, replacing nativecim only

Shape: the C# `HyperWard.Wmi` and `HyperWard.Native` stay. `NativeCim` is replaced by a Rust `cdylib` (or static library) that C# calls through a small C ABI, **or** the Rust layer is exposed as `IHyperVBackend`'s implementation through function pointers.

Note this does not fit neatly: `WmiBackend*.cs` (2,332 lines) calls `NativeCim` types (`MiInstance`, `MiSession`) directly, so replacing nativecim means either keeping a C#-shaped wrapper over a Rust C ABI (a rewrite of the 1,121-line nativecim plus an adapter) or porting `WmiBackend` to Rust too (which makes it option B for the WMI half). The honest minimum "A" is: **Rust nativecim with the same public shape, consumed by unchanged C#**. That buys nothing at runtime and costs a native dependency in a NativeAOT build. It is useful as a spike and as the first step of B or C, not as an end state. **Judgment.**

**Which Rust base: windows-rs, the `wmi` crate, or the MI API directly?**

What the primary sources say about the hard part, embedded instances:

- `DefineSystem`'s `SystemSettings` is declared `string`, "an embedded instance of the Msvm_VirtualSystemSettingData class", and `ResourceSettings` is `string[]` of embedded instances. `ModifyResourceSettings.ResourceSettings` is likewise "an array of strings that contain an embedded instance". (verified, Microsoft Learn, DefineSystem and ModifyResourceSettings pages.) So over **any** API the parameter is text, not an object handle. nativecim's finding that Hyper-V wants CIM-XML strings and rejects instance handles matches this (`D:\code\nativecim\docs\design.md`, step 2).
- Over COM, `IWbemServices::ExecMethod` takes an `IWbemClassObject` of `__PARAMETERS` built from `GetMethod` + `SpawnInstance`, and the caller sets each property with a VARIANT (verified, ExecMethod and "Creating Parameters Objects" pages). Setting a string property is easy.
- The hard part is producing the CIM-XML text of an instance you built. `IWbemClassObject::GetObjectText` renders **MOF**, not CIM-XML (verified, GetObjectText page), and its only flag is `WBEM_FLAG_NO_FLAVORS`. `IWbemObjectTextSrc::GetText` "creates a textual representation ... for example, an XML representation" (verified in outline; its format constants, `WMI_OBJ_TEXT_CIM_DTD_2_0` and `WMI_OBJ_TEXT_WMI_DTD_2_0`, are from my memory and are **not verified**, and so is the claim that .NET's `GetText(TextFormat.WmiDtd20)` calls it). **This is the first thing the spike must settle**: which text format Hyper-V accepts for each embedded parameter, and that the COM route can emit it. The MI route already has a working answer (MI's XML serializer, reached through the `mi_clientFT_V1` data export), proven on a real host by nativecim's spike (`DefineSystem` 38 ms, `ModifyResourceSettings` 5 ms, `DestroySystem` 4 ms plus a job, one throwaway VM).

| Base | Evidence | Verdict |
|---|---|---|
| **windows-rs `IWbemServices`** | `ExecMethod` and `GetObject` exist in `windows::Win32::System::Wmi` with the signature `ExecMethod(&self, &BSTR, &BSTR, WBEM_GENERIC_FLAG_TYPE, Param<IWbemContext>, Param<IWbemClassObject>, Option<*mut Option<IWbemClassObject>>, Option<*mut Option<IWbemCallResult>>) -> Result<()>` (verified, windows-docs-rs). The page does not name the cargo feature; likely `Win32_System_Wmi` (inference). Presence of `IWbemObjectTextSrc` in the bindings is **not verified**. VARIANT and SAFEARRAY handling is manual. | Best COM base if the text-format question resolves. Every typed value is a VARIANT you build by hand. |
| **`wmi` crate** | `exec_class_method` and `exec_instance_method` state "Arrays, Options, unknowns, and nested objects cannot be passed as input parameters". `exec_method(object_path, method, Option<&IWbemClassWrapper>)` is lower level, with `get_object().get_method().spawn_instance()` to build input (verified, docs.rs). It is serde-based and thin over windows-rs. | Fine for read queries. Not a base for this workload: the typed method helpers refuse arrays, and `Msvm_*` methods are full of arrays. You would use its low-level path and gain little over windows-rs. |
| **Rust FFI over the MI API (`mi.h`)** | The repository's own nativecim does exactly this in C#: function tables, `MI_Application_InitializeV1`, `MI_XML` through a data export. windows-rs's README does not mention `mi.h` coverage, so bindings would be hand-written (352 lines of structs in `Interop/Mi.cs` as the model). | **Lowest-risk port**, because it reuses a path proven on a real host and avoids the CIM-XML question. Cost: hand-written `unsafe` FFI. |

Recommendation inside A: port nativecim's MI approach first (it is the known-good behaviour), and treat the COM route as an alternative to evaluate only if the MI dependency is a problem.

Risks: a second native module in the C# NativeAOT build (packaging, ABI, two allocators) for no end-user gain. Effort (**judgment**, agent-sessions of one focused working session each): MI FFI plus session, query and invoke: 2 to 3; instance decode and serializer: 1 to 2; port nativecim's 358 lines of tests: 1; hooking C# `WmiBackend` to it: 1 to 2. About 5 to 8.

### B. Full Rust core with the same C ABI, so Python, MCP and tests keep working

Shape: Rust `cdylib` named `hyperward_native.dll`, exporting the same 40 `hw_*` symbols at ABI version 13. Python is untouched because `_native.py` binds by name, signature and version.

**Ports** (mechanical, about 6,600 portable lines plus 564 of WMI logic): policy, path policy, provision and switch rules, operation layers, the in-memory backend, models, JSON, catalog, audit log, approvals, event hub. serde and `serde_json` replace `System.Text.Json`; one decision is strict parsing ("typed requests refuse unknown members", `Json.cs`), which needs `deny_unknown_fields` and tests, not defaults.

**Rewritten with Windows bindings**: the whole WMI backend (2,414 lines plus nativecim's 1,121, see A), file-handle checks, job objects, ACL walks.

**Does not move**: the Python layer, the MCP server, the Linux C agent, the PowerShell scripts, `HyperWard.Agent` unless the owner wants it moved too (runs in guests, so a Rust build there is a separate question; it also needs `AF_HYPERV`/vsock behaviour verified).

**Risks**
- The broker is a separate C# executable and keeps its own C# `Core`. Under B alone, the DLL and the broker would run two implementations of policy. The Python parity test reads C# sources as text (`test_parity.py`, "reads the C# files as text"), so it would need rewriting.
- Cdylib versus NativeAOT: both are native DLLs with no runtime to install. I did **not** measure a Rust cdylib size here. Rust links the CRT statically if told to, so it should be no bigger than the C# DLL (the research doc cites about 2 MB for NativeAOT); treat as an expectation, not a fact. A panic must never cross `extern "C"`; use `catch_unwind` at every export. The same applies to C# today in a different form (unhandled exception policy).
- Strict and lenient behaviours in the C# code were found by review and mutation sweeps (`docs/mutation-sweep.md` lists hundreds of killed mutants). A rewrite starts that history again.

Effort (**judgment**): Windows-free core port 5 to 7 sessions (policy and paths 2, rules and operations 2, in-memory backend and catalog 1, audit/approvals/events 1 to 2); Windows file-handle, job and ACL pieces 2 to 3; WMI per A, 5 to 8; the C ABI exports and string ownership 1 to 2; test re-expression per section 5, 6 to 10. Total roughly 20 to 30.

### C. Rust broker and policy with a C# or Rust WMI helper

Shape: the broker (named pipe, caller identity, policy merge, audit, approval) becomes Rust, and WMI stays out of process: either the existing C# `Wmi` assembly in a helper executable, or Rust per A.

This is where the security argument is strongest and the Windows risk is highest. What the C# broker does today (read from `BrokerServer.cs`): builds a `PipeSecurity` that denies the network SID and allows named SIDs; identifies the caller by impersonation after the first read, with `RunImpersonated(SafeAccessTokenHandle.InvalidHandle, ...)` for the handler; a separate admin pipe for operators (`BuildAdminSecurity`, Administrators and service account only); an ACL walk of the config file and every ancestor (`ConfigLoader`).

Rust side, from sources I checked: tokio's `ServerOptions::create_with_security_attributes_raw` is `unsafe`, takes a raw `SECURITY_ATTRIBUTES` pointer, and `reject_remote_clients` exists (verified, docs.rs tokio). So the pipe can be created with a custom DACL, but **you build the security descriptor yourself** (`ConvertStringSecurityDescriptorToSecurityDescriptor` or manual ACE building through windows-rs). Impersonation APIs (`ImpersonateNamedPipeClient`, `OpenThreadToken`, `GetTokenInformation`, `RevertToSelf`) are plain Win32 calls available through windows-rs, but I did not verify each binding in this session. Impersonation is per-thread, so an async runtime that moves a task between threads between impersonate and revert is a **correctness bug waiting to happen**; the C# code has the same hazard and handles it by doing the work inside `RunImpersonated`. In Rust this must be a dedicated thread or a synchronous section, with a test.

A C# helper for WMI keeps the unverified WMI code unchanged and shrinks what must be re-proven, but adds a process boundary, a private protocol, and a second privileged executable to ACL and install. A Rust WMI path avoids the helper but is A.

Effort (**judgment**): pipe server, SIDs and DACL building 2 to 3; impersonation, token groups, admin-pipe rule 2; config ACL walk and location screen (also in `CliVhdInspector`) 2; policy merge, audit, approvals, rate limit, events 3 to 4; service host (SCM, `--service`) 1; helper boundary 1 to 2; re-expressing broker tests 4 to 6. Total 15 to 20 without the Rust WMI layer.

### D. Status quo (C# NativeAOT core, C# broker)

Nothing to port. Costs: the owner dislikes C#, the nativecim dependency was a sibling checkout (a `ProjectReference` into `D:\code\nativecim`, `Wmi.csproj`; folded into `nativecim/` on 2026-12-06), and NativeAOT limits what .NET APIs are safe (System.Management cannot be used, `dotnet/runtime#61960`). Benefits: 800 test declarations, ABI 13, a verified spike on a real host, and every unverified Hyper-V sequence (disks, adapters, switches, import) is written once.

## 5. Test strategy: using the oracles you already have

There are three oracles and they differ a lot.

1. **Python suite (231 tests, about 6,200 lines): reusable through the C ABI, mostly.** `conftest.py` loads the DLL by path (`HYPERWARD_NATIVE_DLL`, with an escape hatch for a build in a writable folder) and sets policy by environment. Pointing it at a Rust `hyperward_native.dll` works for every test that goes through `NativeLibrary`. Excluded: tests that run `hyperward-broker.exe --fake --test-hooks` (they test the broker, so they are the oracle for options C and B-with-a-Rust-broker only if the Rust broker accepts the same flags), `test_parity.py` (reads C# source text), and `test_real_provision.py` (needs Hyper-V). The C ABI is the strongest seam in the repository: **ABI version 13 plus `hw_*` signatures are already a contract and Python asserts it.**
2. **C# tests (800 declarations, 16,970 lines): not reusable against Rust.** `HyperWard.Core.Tests` has `InternalsVisibleTo` and constructs `BrokerServer`, `Policy`, `PathPolicy` and the backends directly. Under B or C these tests either stay as the oracle for the *remaining* C# (D, A) or must be re-expressed. The fuzz tests (`PolicyFuzzTests`, `PathPolicyFuzzTests`, `JsonFuzzTests`, `CliVhdInspectorFuzzTests`) generate inputs from seeded generators. A cheap, high-value re-use: **differential testing**. Port the generators (or dump their inputs) and drive both DLLs through ctypes, asserting identical JSON out. That uses C# as the oracle for the Rust port, rather than copying tests.
3. **Real host**: `scripts/verify-provision.ps1`, `scripts/verify-broker.ps1` and `docs/real-host-verification.md`. None has been run by someone with rights. This is the only oracle for the WMI sequences, and it is the same cost in any language.

Plan for B: port module by module behind a Cargo feature that selects, per export, the Rust or the C# implementation (the C# DLL loaded side by side), run Python and differential tests, then flip the exports. **Judgment.** The mutation-sweep catalogue (`docs/mutation-sweep.md`) is useful as a list of behaviours to retest in Rust, not as tests.

## 6. What the C# choice cost, and what it bought

**Cost** (from the tree and docs, not from opinion):
- WMI under NativeAOT was not available off the shelf: `System.Management` cannot be trimmed or AOT-compiled, which led to writing nativecim (1,121 lines of function-table FFI plus 358 test lines) before any hyperward code could list a VM. The research doc offered WmiLight or source-generated COM as alternatives; nativecim chose MI.
- A sibling-checkout dependency (`D:\code\nativecim`, since folded into `nativecim/`) rather than a package.
- A toolchain requirement (.NET 10 SDK, Visual Studio C++ tools for NativeAOT).
- Reflection-free JSON and AOT rules constrain the code.
- The owner dislikes the language and expected Rust. That is a real cost to motivation and review, but not one I can measure.

**What it bought:**
- Speed to a broad, tested surface: 147 commits since 2026-11-07, 40 ABI exports, a broker with approval, audit and per-caller policy, 800 test declarations and a documented mutation sweep. Those exist in C# today.
- Mature, first-party APIs for the exact things that are hardest to get right: `PipeSecurity`, `FileSystemSecurity` and SID translation, `WindowsIdentity.RunImpersonated`, `NamedPipeServerStream`. In Rust the equivalents are raw Win32 calls with manual descriptor building.
- A NativeAOT DLL that works from Python without a runtime, proven by the Python suite (213 passed in the last count, `docs/plan.md`).

Neither list says Rust would be a mistake. It says Rust is a rewrite of working, partly unverified code, in exchange for a language preference and a possible reduction in unsafe-by-default surface in the privileged broker. Memory safety of the broker is a real argument; C# is also memory safe, and the unsafe parts here are P/Invoke and function-pointer code (`JobObject.cs`, `Mi.cs`), which would be `unsafe` in Rust too.

## 7. Recommendation and first spike

**Recommendation (judgment):** do not start B or C yet. Run a single time-boxed spike that retires the largest risk, the embedded-instance WMI call from Rust. If it succeeds, take C (Rust broker and policy, WMI by Rust per A) as the target, because that is where memory safety matters and where the owner's preference lands, and keep the Python suite plus differential tests as the oracle. If it fails or is awkward, A reduces to "stay with MI via hand FFI" and D remains the default. Until then D stands; the repository's own plan lists everything as `written` rather than `verified`, so adding a rewrite on top of unverified code doubles the unknowns.

**Spike: list VMs and call one embedded-instance method from Rust against `root\virtualization\v2`.** A throwaway crate outside this repository (or under `spikes/`), no product code. Steps, in order:

1. Connect: `CoInitializeEx`, `CoInitializeSecurity`, `IWbemLocator::ConnectServer("ROOT\\virtualization\\v2")`, `CoSetProxyBlanket`. Print the `Msvm_ComputerSystem` rows. Prove, as nativecim did, that without rights `Msvm_VirtualSystemManagementService` returns an **empty** result instead of an error, and that the Rust code reports that.
2. Read: call `GetSummaryInformation` with `RequestedInformation` as a `uint32[]` (SAFEARRAY of VT_I4/VT_UI4 in a VARIANT) and decode `SummaryInformation` as an array of embedded objects. This proves arrays in and arrays of objects out (`SettingData` is an array of references; see the signature in the GetSummaryInformation page).
3. Write, the real risk: on a throwaway VM, call `ModifyResourceSettings` with a `string[]` holding one embedded `Msvm_MemorySettingData` (change `VirtualQuantity`), built from `GetObject(...)`/`Clone()`, serialised to the text form the provider accepts, with `ExecMethod`. The spike's report must say **which text format worked** (MOF from `GetObjectText`, `IWbemObjectTextSrc` CIM-XML or WMI-XML, or the MI serializer), what the provider returned for each wrong one, and that `ReturnValue` 0 or 4096 plus a job came back and the new memory value read back.
4. Then `DefineSystem` with `SystemSettings` (`Msvm_VirtualSystemSettingData` as a string), a reference parameter handled, and `DestroySystem` to clean up, plus polling the job to completion.

**What it must prove**: the text format; arrays of strings and of references in and arrays of objects out; the job-polling loop; that failures carry the provider's error text (`GetErrorInfo`); that COM initialisation on a worker thread does not break (the broker serves many connections on threads; WMI COM state is per apartment). **What it need not prove**: performance, the full backend, the broker.

**How a human runs it** (I cannot): on the Hyper-V host, from an elevated prompt or an account in Hyper-V Administrators (UAC filtering restricts the class otherwise, per the Microsoft pages above), `cargo run --release` with the throwaway VM's name; the program creates its own scratch VM, prints each step's HRESULT, `ReturnValue`, text format and timings to stdout, and deletes the VM even on failure. Output goes to a file they paste back, the way `docs/real-host-verification.md` collects results. Effort: 2 to 3 sessions to write, one human run. **Judgment.**

Optional second spike, if C is chosen: a Rust named-pipe server with a custom DACL, `ImpersonateNamedPipeClient`, token-group read and `RevertToSelf` on a dedicated thread, driven by the existing `test_broker.py` pipe tests. It needs no Hyper-V rights, so I could run it here. It is where the most security-relevant bugs would hide.

## 8. Sources

All read 2026-12-03.

- DefineSystem: https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/definesystem-msvm-virtualsystemmanagementservice
- ModifyResourceSettings: https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/modifyresourcesettings-msvm-virtualsystemmanagementservice
- GetSummaryInformation (also shows the C# sample): https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/getsummaryinformation-msvm-virtualsystemmanagementservice
- IWbemServices::ExecMethod: https://learn.microsoft.com/en-us/windows/win32/api/wbemcli/nf-wbemcli-iwbemservices-execmethod
- Creating Parameters Objects in C++: https://learn.microsoft.com/en-us/windows/win32/wmisdk/creating-parameters-objects-in-c--
- IWbemClassObject::GetObjectText (MOF output, `WBEM_FLAG_NO_FLAVORS` only): https://learn.microsoft.com/en-us/windows/win32/api/wbemcli/nf-wbemcli-iwbemclassobject-getobjecttext and https://learn.microsoft.com/en-us/windows/win32/api/wbemcli/ne-wbemcli-wbem_text_flag_type
- IWbemObjectTextSrc: https://learn.microsoft.com/en-us/windows/win32/api/wbemcli/nn-wbemcli-iwbemobjecttextsrc
- windows-rs `IWbemServices`: https://microsoft.github.io/windows-docs-rs/doc/windows/Win32/System/Wmi/struct.IWbemServices.html
- windows-rs README: https://github.com/microsoft/windows-rs
- `wmi` crate `WMIConnection`: https://docs.rs/wmi/latest/wmi/struct.WMIConnection.html
- tokio named pipe `ServerOptions`: https://docs.rs/tokio/latest/tokio/net/windows/named_pipe/struct.ServerOptions.html
- In this repository: `docs/plan.md`, `docs/phase0.md`, `docs/research/HyperV library Python dotnet interop.md`, `docs/mutation-sweep.md`, `D:\code\nativecim\docs\design.md`.

Not verified from a primary source in this session: the `IWbemObjectTextSrc` format constants; whether `IWbemObjectTextSrc` and `ImpersonateNamedPipeClient` are present in the current windows-rs bindings; the windows-rs cargo feature name for WMI; Rust cdylib size; any effort figure.
