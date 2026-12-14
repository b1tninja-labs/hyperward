# Compile the C# core native, and generate Python

**Recommendation: keep C# as the single source of truth, write the core so it is NativeAOT-compatible, and ship Python as a NativeAOT DLL with a generated ctypes layer and a typed Python facade.** In this design, Python calls the same typed operations NuGet consumers call. pythonnet stays as a plan-B backend, used only if a Phase 0 spike shows that WMI cannot be driven under NativeAOT.

Here is why this route wins over the others:

- **No .NET runtime for Python users.** A NativeAOT library "doesn't require a .NET runtime to be installed" ([MS Learn](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/libraries)).
- **No CLR conflicts.** It avoids pythonnet's one-runtime-per-process conflicts.
- **One wheel.** A single `py3-none-win_amd64` wheel covers every Python 3 version.
- **Proven in production.** Microsoft now ships NativeAOT C# addons inside C# Dev Kit ([.NET Blog](https://devblogs.microsoft.com/dotnet/writing-nodejs-addons-with-dotnet-native-aot/)).

The price is real, and it reshapes the earlier design:

- **System.Management cannot run under NativeAOT** ([dotnet/runtime#61960](https://github.com/dotnet/runtime/issues/61960)), and hosting PowerShell in-process is effectively off the table. The core therefore reaches WMI through WmiLight or source-generated COM.
- **PowerShell Direct runs in a child `pwsh` worker.**
- **A guest agent over Hyper-V sockets carries real terminals.** The agent is now a core component, not an add-on.

On privilege, **no built-in "Hyper-V Users" group exists.** The only built-in group is Hyper-V Administrators, and Microsoft says it is "not intended to be a security boundary from full Administrators" ([MSRC](https://www.microsoft.com/en-us/msrc/windows-security-servicing-criteria)). Real least privilege therefore needs a broker service or a JEA endpoint. That broker is a privilege mechanism inside the library, not the Python binding contract, so it does not bring back the JSON-RPC design the user rejected. Pure Python over WMI is a credible alternative. It is the right choice only if NuGet consumers and the C# MCP SDK's Tasks support do not matter.

## A C# core still wins, but only as an AOT-clean library

The user wants two things that pull against each other: Python ergonomics, ideally a binding generated from the C# code, and a C# core. The evidence shows that the five candidate bridges differ less in API ergonomics than in **what they force the core to give up**.

| Option | What Python users install | What the C# core may use | Async and threads | Binding generation | Verdict |
|---|---|---|---|---|---|
| pythonnet 3.2.1 over C# | pythonnet plus a separately installed .NET 10 runtime | Everything (System.Management, MMI, PowerShell SDK) | No Task→asyncio bridge; GIL release during calls unverified | Stub generators for pythonnet exist | Plan B |
| NativeAOT C ABI + ctypes | One self-contained wheel | AOT-safe code only (WmiLight or source-generated COM; no in-process PowerShell) | ctypes releases the GIL; callbacks via `user_data` | No off-the-shelf tool; custom Roslyn generator | **Recommended** |
| Pure Python (pywin32/comtypes over WMI) | pywin32 or comtypes | n/a (no C#) | `to_thread` plus COM init per thread | Native Python | Credible if C# consumers do not matter |
| CSnakes | n/a | n/a | n/a | Generates C# from Python | Wrong direction |
| IronPython 3 | n/a | n/a | n/a | n/a | Not viable (targets Python 3.4) |

**pythonnet is healthier than its reputation, but structurally awkward for this job.** Releases resumed after a 17-month gap: 3.1.0 shipped in May 2026 and 3.2.1 in October 2026, covering CPython 3.11 to 3.15 and free-threaded 3.14t ([PyPI](https://pypi.org/project/pythonnet/); [releases](https://github.com/pythonnet/pythonnet/releases)). Its strength is that the core keeps full .NET: CIM, System.Management and the PowerShell SDK all work in-process, because the code is JIT-compiled.

Its weaknesses all hit an agent library directly:

- **No self-contained runtime.** Self-contained CoreCLR deployments are not supported, so every Python user must install the .NET 10 runtime separately ([pythonnet #1634](https://github.com/pythonnet/pythonnet/issues/1634); [docs](https://pythonnet.github.io/pythonnet/python.html)).
- **Runtime selection is one-shot per process.** On Windows the default is .NET Framework, so a harness that has already imported `clr` cannot switch to CoreCLR ([pythonnet/__init__.py](https://raw.githubusercontent.com/pythonnet/pythonnet/master/pythonnet/__init__.py)). A second CoreCLR initialization fails with 0x80131022 ([dotnet/runtime#12018](https://github.com/dotnet/runtime/issues/12018)).
- **No asyncio bridge.** A native bridge from .NET `Task` to asyncio has been an open issue since 2018 ([#604](https://github.com/pythonnet/pythonnet/issues/604)).
- **Vendors fork it.** Ansys and McNeel maintain their own forks rather than track upstream ([ansys-pythonnet](https://github.com/pyansys/ansys-pythonnet)).

For a library that will be imported into long-lived agent harnesses alongside unknown other packages, the process-global runtime choice is the single worst property.

**The NativeAOT C ABI flips the trade-off.** The export mechanism is stable and documented: methods marked `[UnmanagedCallersOnly(EntryPoint=…)]` become plain C exports. The hard rules are:

- signatures must be blittable;
- exceptions must be caught at every export, because an unhandled one kills the host process;
- the DLL can never be unloaded ([MS Learn interop](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/interop); [dotnet/samples](https://github.com/dotnet/samples/blob/main/core/nativeaot/NativeLibrary/README.md)).

.NET 11 tightens this further: a non-blittable signature now fails fast with an exception that cannot be caught ([MS Learn interop](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/interop)).

ACadSharp.Python proved the packaging in October 2026. It ships a NativeAOT `py3-none-win_amd64` wheel with a "ctypes object bridge with explicit handle ownership", and its native tests pass with Python.NET absent ([PyPI acadsharp-native](https://pypi.org/project/acadsharp-native/); [PR #1](https://github.com/wieslawsoltes/ACadSharp.Python/pull/1)). It also ships a pythonnet backend alongside the native one. That is precedent for the plan-B arrangement recommended here.

**The crux is API compatibility, not the ABI.** These are the facts the core design must respect:

- **System.Management** depends on built-in COM. The trimming fix for it is milestoned "Future" ([#61960](https://github.com/dotnet/runtime/issues/61960)), and built-in COM is "incompatible with NativeAOT and IL trimming" ([MS Learn](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/comwrappers-source-generation)).
- **PowerShell hosting** is described by PowerShell maintainers as "pretty heavily reflection dependent" ([PowerShell discussion #17025](https://github.com/PowerShell/PowerShell/discussions/17025)).
- **Microsoft.Management.Infrastructure** has no documented AOT status.

That leaves two viable WMI paths. The first is **WmiLight**, which is MIT-licensed, has claimed NativeAOT support since v5.0.0, and covers queries, method calls and events ([WmiLight](https://github.com/MartinKuschnik/WmiLight)). The second is hand-written `IWbemServices` bindings on the COM source generator. Those interfaces derive from `IUnknown`, which suits a generator that supports only `IUnknown` interfaces ([MS Learn](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/comwrappers-source-generation)).

Neither path has been shown to handle Hyper-V's embedded-instance parameters (`DefineSystem`, `ModifyResourceSettings`), and no public Hyper-V-under-NativeAOT example exists. **That is the one risk that must be retired first.**

**"Generate the Python binding from C#" requires a small custom generator.** No mature tool emits ctypes bindings or `.pyi` stubs from C# exports. UniFFI, BoltFFI and Interoptopus all start from Rust. DNNE generates C headers but hosts a non-AOT runtime ([DNNE](https://github.com/AaronRobinsonMSFT/DNNE)). One project, tschk/equilibrium, shows the header half as a one-off build step rather than a reusable package ([equilibrium PR #13](https://github.com/tschk/equilibrium/pull/13)).

The workable design is a Roslyn incremental generator. It reads a curated `[PyExport]` surface in a thin `HyperV.Native` project and emits three files: a C header, a `_bindings.py` with every `argtypes` and `restype` declared, and Python dataclasses plus `.pyi` stubs mirroring the C# DTO records. The exports must live in that top-level project, because exports in referenced assemblies are not emitted ([MS Learn interop](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/interop)).

Inside the boundary, the proven pattern is the one from nativeaot-interop-showcase ([repo](https://github.com/EdwinBekaert/nativeaot-interop-showcase)):

- opaque handles backed by `GCHandle`;
- UTF-8 strings;
- status codes plus a message lookup;
- frees owned by the library;
- one permanent callback that routes completions by `user_data`.

Complex DTOs cross the boundary as source-generated System.Text.Json payloads. **This is a serialization detail, not a JSON-RPC contract.** The contract is the set of C# record types. Python users get generated dataclasses and never see JSON. And because every Python type comes from the C# types, the two languages cannot drift apart.

**Pure Python is the honest alternative, and it should be steelmanned.** pywin32 312 (June 2026) and comtypes 1.4.17 (September 2026) are maintained, with current wheels ([pywin32](https://pypi.org/project/pywin32/); [comtypes](https://pypi.org/project/comtypes/)). A Python core avoids a native build, a generator and an AOT spike. It loses four things:

- NuGet consumers;
- the C# MCP SDK's shipped Tasks extension, which the Python SDK says is "not implemented yet" ([What's new in v2](https://py.sdk.modelcontextprotocol.io/whats-new/));
- schema validation of tool arguments, which the Python SDK removed in v2 ([What's new in v2](https://py.sdk.modelcontextprotocol.io/whats-new/));
- shared types with a guest agent, which must be a compiled binary anyway.

PyMI is faster, but it publishes only a cp311 wheel ([PyPI PyMI](https://pypi.org/project/PyMI/)), and the old `wmi` package last shipped in 2020 ([PyPI WMI](https://pypi.org/project/WMI/)). If the project were Python-only, pure Python would win. Because the user wants a C# core and NuGet reach, it does not. **CSnakes solves the opposite problem**: it embeds Python in .NET, and custom classes come back as opaque `PyObject` ([CSnakes limitations](https://tonybaloney.github.io/CSnakes/v1/community/limitations/)). **IronPython 3 still targets Python 3.4** ([ironpython3](https://github.com/IronLanguages/ironpython3)).

## Map Hyper-V Manager onto six tiers of MCP tools

The product scope is "an MCP equivalent of Hyper-V Manager, plus guest access built for agents". The user's requirements set a tier for each Hyper-V Manager surface, and those tiers line up with the WMI v2 methods the core must wrap. `Msvm_VirtualSystemManagementService` covers define, modify, destroy, snapshot, import, export, KVP and `GetVirtualSystemThumbnailImage` ([MS Learn](https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/msvm-virtualsystemmanagementservice)). Long-running work returns a `Msvm_ConcreteJob` that the caller polls, and `RequestStateChange` drives the power actions ([RequestStateChange](https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/requeststatechange-msvm-computersystem)).

| Hyper-V Manager surface | MCP shape | Tier |
|---|---|---|
| VM list, checkpoint tree, details pane, switches, disks, host settings | Resources plus `list_*` and `get_*` tools | read |
| Start, shut down, turn off, save, pause, resume, reset, checkpoint, revert | Action tools returning job handles | operate |
| VMConnect | `console_screenshot` (WMI thumbnail), `console_key`, `console_type_text`, `console_mouse`, `console_ctrl_alt_del` (via `Msvm_Keyboard` and the synthetic mouse, as hyperv-console-mcp does ([repo](https://github.com/maiconzeraxd/hyperv-console-mcp))) | console |
| New VM wizard; VM settings (firmware and boot, Secure Boot and TPM, CPU, memory, disks, DVD, NIC VLAN, MAC spoofing, DHCP and router guard, integration services, checkpoint type, auto start and stop); Virtual Switch Manager; Edit Disk; Import and Export | Provision tools | provision (External switches add the network tier) |
| Delete VM, delete disk, move | Dry run returns a single-use plan token bound to the caller and an argument digest | destructive |
| Hyper-V host settings | Admin-only, or deferred | admin |
| Not in Hyper-V Manager: guest exec, files, processes, terminals | Session and process tools | guest-exec |
| Not in Hyper-V Manager: golden images, differencing clones, policy, audit | Image and clone tools; policy file and audit log | provision |

Console input is its own tier. Typing into a logged-in desktop is guest code execution in all but name, and the thumbnail is untrusted content that reaches the model. Remote hosts come later. They need WinRM or CIM sessions and Kerberos, and the existing remote-management tooling shows that this brings its own authorization problems ([Virtual PC Guy comments](https://learn.microsoft.com/en-us/archive/blogs/virtual_pc_guy/allowing-non-administrators-to-control-hyper-vupdated)).

## No "Hyper-V Users" group exists, so build one on a broker

**Windows has exactly one built-in Hyper-V delegation group: Hyper-V Administrators**, introduced with Windows 8 and Server 2012 ([Virtual PC Guy](https://learn.microsoft.com/en-us/archive/blogs/virtual_pc_guy/allowing-non-administrators-to-control-hyper-vupdated)). That conclusion rests on the absence of any reference to a "Hyper-V Users" group in every source reviewed, not on an explicit Microsoft denial.

The group is all-or-nothing. Commenters on Microsoft's own post note that the 2008-era ability to "stop, start and connect" without "alter" was removed in 2012 (same source). The AzMan role store that provided that ability stopped working with the v2 WMI namespace ([MS Q&A](https://learn.microsoft.com/en-us/answers/questions/2125492/authorization-manager-for-hyper-v); [Armstrong](https://learn.microsoft.com/en-us/archive/blogs/virtual_pc_guy/setting-up-non-administrative-control-of-hyper-vupdated)).

Microsoft treats the group as admin-equivalent. A 2020 escalation from the group to SYSTEM was declined for servicing because the group "is not considered a security boundary". The attack replaced a VHDX with a hard link, and VMMS then reset the file's ACL as SYSTEM ([decoder.cloud](https://decoder.cloud/2020/01/20/from-hyper-v-admin-to-system/)). Other routes, such as crafted VHDX files parsed by kernel drivers, keep appearing ([STAR Labs CVE-2025-54098](https://starlabs.sg/advisories/25/25-54098/)). Membership also fails in practice in some setups:

- Practitioners report needing WMI Execute rights on top of membership ([Broadcom KB 439322](https://knowledge.broadcom.com/external/article/439322/converting-hypev-vms-failing-with-permis.html)).
- VM folder ACLs must include the group ([MS Learn troubleshooting](https://learn.microsoft.com/troubleshoot/windows-server/virtualization/troubleshoot-hyper-v-virtual-machine-creation)).
- New membership can need a full sign-out or reboot before it takes effect ([Virtual PC Guy comments](https://learn.microsoft.com/en-us/archive/blogs/virtual_pc_guy/allowing-non-administrators-to-control-hyper-vupdated)).

The design consequence is that "run without full admin" has three distinct meanings. The library should support all three explicitly.

**Mode 1, direct: the user is a Hyper-V Administrators member and the process is not elevated.** This avoids UAC prompts and limits accidental damage, but it is not a security control. The library should detect membership by SID rather than by the localized group name. The SID S-1-5-32-578 is believed correct but unverified. On failure, the library should return a typed `NotHyperVAdmin` error, because PowerShell Direct's own error for this case is misleading: "doesn't resolve to any virtual machine" ([PowerShell Direct](https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/powershell-direct)).

**Mode 2, brokered: this is the real "Hyper-V Users" answer.** A Windows service installed once with UAC runs the same C# core as a virtual service account (`NT SERVICE\hvbroker`) that is a member of Hyper-V Administrators. The installer creates local groups, for example `Hyper-V Users` (read and console), `Hyper-V Operators` (operate) and `Hyper-V Provisioners`. The broker identifies each caller through the pipe and maps the caller's SID and group memberships to tiers in the admin-owned policy file.

This improves on the hypervm-mcp design, which runs as LocalSystem and authorizes a single installing user rather than individual operations ([hypervm-mcp](https://github.com/heavycaffeiner/hypervm-mcp)). Its hardening rules carry over unchanged:

- binaries live in an admin-only directory;
- arguments are never interpolated into script text;
- guest credentials are held only by the service.

On top of those, the broker adds:

- `PIPE_REJECT_REMOTE_CLIENTS` and `FILE_FLAG_FIRST_PIPE_INSTANCE` on the pipe;
- canonicalized VHD and ISO paths restricted to allowlisted roots, which directly blocks the hard-link vector.

**Mode 3, JEA: an OS-enforced backstop.** JEA is the only Microsoft-documented way to give a non-admin user specific operations with parameter validation. `RunAsVirtualAccountGroups = 'Hyper-V Administrators'` keeps the per-session virtual account out of local Administrators ([JEA session configurations](https://learn.microsoft.com/en-us/powershell/scripting/security/remoting/jea/session-configurations)). It needs WinRM and a local listener, and its safety depends entirely on path-free, narrowly validated role functions. Exposing `New-VHD -Path` or `Enter-PSSession -VMName` hands back admin rights.

**Windows Sandbox is the only truly unprivileged backend.** It is designed for ordinary users, allows one instance and discards state on close ([WSB FAQ](https://learn.microsoft.com/windows/security/application-security/application-isolation/windows-sandbox/windows-sandbox-faq)). It is worth offering as a separate "no Hyper-V rights" mode.

**The broker does not reopen the binding question.** Python always calls the same in-process native library. In direct mode, the library calls WMI itself. In brokered mode, it forwards each operation over the pipe to the broker, which runs the identical core. The pipe protocol is generated from the same C# interfaces and versioned in lockstep with each build. It is a private transport, not a public contract that anyone writes clients against.

## Guest sessions need a channel layer and a real guest agent

PowerShell Direct is the zero-install path into Windows guests, and its limits determine the rest of the design. It works "regardless of network configuration". It needs a host-side Hyper-V Administrator and valid guest credentials, because VMs "don't give the host implied administrator access" ([PowerShell Direct](https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/powershell-direct)). Persistent `New-PSSession` sessions support two-way `Copy-Item -ToSession/-FromSession`, while Copy-VMFile copies host-to-guest only ([PowerShell Direct](https://learn.microsoft.com/en-us/virtualization/hyper-v-on-windows/user-guide/powershell-direct); [Copy-VMFile](https://learn.microsoft.com/en-us/powershell/module/hyper-v/copy-vmfile)). Copy-VMFile also needs the Guest Service Interface integration service, which is off by default ([Petri](https://petri.com/performing-out-of-band-file-copies-to-hyper-v-virtual-machines/)). It should be treated as equivalent to guest admin.

Because the core cannot host PowerShell under NativeAOT, PowerShell Direct runs in a **persistent `pwsh` worker process** that the core owns. The worker receives arguments as structured stdin data and never as script text, which is hypervm-mcp's injection-safe pattern ([hypervm-mcp](https://github.com/heavycaffeiner/hypervm-mcp)). The worker holds one `PSSession` per guest session.

The MCP 2026-07-28 revision removes protocol sessions and uses "explicit, server-minted handles passed as ordinary tool arguments" ([MCP changelog](https://modelcontextprotocol.io/specification/2026-07-28/changelog)). Security guidance adds that servers **must not** treat possession of a handle as authentication ([MCP security best practices](https://modelcontextprotocol.io/specification/draft/basic/security_best_practices)). Session handles are therefore opaque, expire after an idle timeout, and are bound to the caller's identity. In brokered mode that identity is the pipe client's SID, re-checked on every call.

**PowerShell Direct carries PowerShell streams, not a terminal.** Interactive console programs generally behave badly over PowerShell remoting. That claim is unverified and needs a prototype. A real terminal requires a pseudo-terminal inside the guest: ConPTY on Windows or a pty on Linux. Only an in-guest process can create one.

That makes the **guest agent a core component**: a small, signed NativeAOT binary for Windows and Linux guests that listens on a Hyper-V socket. The relevant facts about the channels:

- Hyper-V sockets are stream-only and work with Windows 10/Server 2016+ guests and Linux guests built with `CONFIG_HYPERV_VSOCKETS` ([Make your own integration services](https://learn.microsoft.com/en-us/virtualization/hyper-v-on-windows/user-guide/make-integration-service)).
- The host must register each service GUID under an admin-only registry key, which is a one-time installer step.
- Linux vsock ports map onto the GUID template `XXXXXXXX-facb-11e6-bd58-64006a7986d3`.
- When no agent can be installed, Linux guests fall back to a COM port mapped to a named pipe with `Set-VMComPort` ([Linux best practices](https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/best-practices-for-running-linux-on-hyper-v)).

Writing the agent in C# NativeAOT lets it share protocol types with the host core. That is one more reason the core language stays C#.

The library therefore defines an `IGuestChannel` abstraction with four implementations. Each one states what it can do:

| Channel | Guest OS | Exec | Pty | Files | Install needed |
|---|---|---|---|---|---|
| PowerShell Direct (pwsh worker) | Windows | Yes | No | Both directions via session | None; guest credentials |
| hvsocket agent | Windows, Linux | Yes | Yes (ConPTY / pty) | Both directions | Agent plus host GUID registration |
| SSH over hvsocket | Linux (and Windows OpenSSH) | Yes | Yes | SFTP | sshd configured for vsock (unverified) |
| Serial console pipe | Linux | Line-based only | Raw console | No | Kernel `console=ttyS1` |

PowerShell Direct also serves as the **bootstrap channel** that installs the agent into Windows guests.

Above the channels sits one process object with this interface:

- `start(argv, pty, cwd, env)` returns a handle.
- Stdout and stderr go to separate ring buffers with sequence numbers and byte offsets. In pty mode there is one combined stream.
- Control calls are `write_stdin`, `close_stdin` (EOF), `signal`, `resize` and `wait`.
- Decoding is explicit (UTF-8, or the Windows console code pages).
- A headless terminal emulator provides `terminal_screen`, a rendered view for TUI programs.

The MCP layer exposes `guest_exec` (run to completion with separate stdout, stderr and exit code, a timeout and cancellation) alongside `process_start`, `process_read(handle, cursor)`, `process_write`, `process_signal`, `process_resize`, `process_close` and `terminal_screen`. Long operations report progress through the Tasks extension.

Readiness waiters (`wait_ready`) block until the heartbeat integration service responds, a KVP-reported IP appears, or PowerShell Direct or the agent answers after boot or revert. Human take-over uses an access-controlled local named pipe that a terminal client can attach to.

Safety rules for this layer:

- Stdin writes count as guest-exec tier.
- Transcripts go to the audit log with secrets redacted.
- Output is capped and returned in a field labeled untrusted.
- Idle timeouts and concurrency limits apply to every session.
- Closing a session kills all of its processes.
- Password prompts are answered only through a credential-reference tool backed by Windows Credential Manager, never with literal secrets in arguments.
- In-guest JEA is optional, since PowerShell Direct supports it ([PowerShell Direct](https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/powershell-direct)).

On the Python side, the facade wraps the native callback in an `asyncio.Future` resolved through `call_soon_threadsafe`, and maps cancellation to a cancel export. These are the same lessons pythonnet users learned the hard way in [#604](https://github.com/pythonnet/pythonnet/issues/604).

## A bigger project: a native, typed WMI/CIM layer

The AOT problem is not specific to Hyper-V, and it points to a gap that may justify its own project. **The dependency on Microsoft-shipped interfaces cannot be avoided.** VMMS exposes Hyper-V management only through its WMI provider in `root\virtualization\v2`, with HCS covering only ephemeral compute ([MS Learn](https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/msvm-virtualsystemmanagementservice); [HCS](https://learn.microsoft.com/en-us/virtualization/api/hcs/reference/hcscreatecomputesystem)). What can be avoided is the dependency on Microsoft's *managed wrappers*, and those wrappers are where the trouble lies:

- **System.Management** depends on built-in COM interop, which NativeAOT does not support, and the fix is milestoned "Future" ([dotnet/runtime#61960](https://github.com/dotnet/runtime/issues/61960)).
- **Raw WMI COM** (`IWbemServices` and its relatives) can be driven through source-generated COM. However, it needs hand-written `VARIANT` and `SAFEARRAY` handling, and documentation does not show built-in support for those types ([MS Learn](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/comwrappers-source-generation)).
- **The MI .NET wrapper** (`Microsoft.Management.Infrastructure`) has no documented AOT status.

**Verified:** Windows ships a native C client API for WMI/CIM, the Management Infrastructure (MI) API. It consists of the header `mi.h`, the import library `Mi.lib` and the runtime `Mi.dll`, and is available on Windows 8 / Server 2012 and later. The entry point is `MI_Application_InitializeV1`, followed by `MI_Application_NewSession` and related calls ([MI_Application_InitializeV1](https://learn.microsoft.com/en-us/windows/win32/api/mi/nf-mi-mi_application_initializev1); [MI API reference](https://learn.microsoft.com/en-us/windows/win32/api/mi/)). **The MI C API avoids COM entirely.**

**Unverified (coordinator's recollection, not checked in this research):** after initialization, most MI calls go through function-pointer tables on the handles (`application->ft`, `session->ft`) defined inline in `mi.h`. A binding would therefore call function pointers rather than many DLL exports. That suits NativeAOT through `delegate* unmanaged` and suits Python through ctypes. PyMI is an existing Python extension over the same MI API, and it describes itself as wrapping it through a C++ layer ([PyMI](https://github.com/cloudbase/PyMI)). That shows the API can be bound from outside .NET.

**The bigger need (inference):** two pieces that would replace the old `mgmtclassgen.exe`, which was tied to System.Management:

- a NativeAOT-compatible, trimming-safe CIM client for .NET built over `Mi.dll`;
- a schema-driven code generator that reads WMI class definitions (`Msvm_*` and any other namespace) and emits typed C# classes plus typed Python bindings and stubs.

One shared core, a C ABI over MI, could serve both C# and Python through the same generator pattern described earlier. The project would benefit every Windows management area that is reached through WMI, including storage, networking, BitLocker, Defender and Hyper-V. The Hyper-V library would become its first consumer. It would also turn the Phase 0 WMI risk from a vendor-library bet (WmiLight) into an owned layer.

The risks are concrete:

- **MI behavior with Hyper-V embedded-object parameters is unverified.** These are the `EmbeddedInstance` strings passed to `DefineSystem` and `ModifyResourceSettings`.
- **No benchmarks** compare MI with COM WMI or with WmiLight.
- **Scope grows.** A general CIM generator is a larger, longer project than a Hyper-V library.

The pragmatic sequencing is to run an MI spike *in parallel with* the WmiLight spike in Phase 0, keep it behind the same backend interface, and spin it out as a standalone project only if it handles embedded instances cleanly.

## Revised architecture and roadmap

Where this design differs from the earlier report, this design takes precedence.

**Python binding.** The earlier report sent Python through a pipe client. Python now gets an **in-process generated binding** over the NativeAOT core. The binding is generated by a Roslyn generator from `[PyExport]` C# records and methods, and a typed `hyperv` package on PyPI adds an E2B-style `Sandbox` facade on top.

**WMI access.** The earlier report kept CIM and PowerShell co-located in one .NET process. That is no longer possible. The core is `IsAotCompatible`, reaches WMI through a backend interface implemented over WmiLight or source-generated `IWbemServices`, and runs PowerShell only in an out-of-process worker. pythonnet over a JIT build of the same assembly remains a documented fallback.

**Broker.** The broker now exists to delegate privilege. It is reached through the library, not exposed as a contract.

**Guest agent.** The agent moves from Phase 3 to the critical path, because terminals depend on it.

The MCP server stays in C#, as a self-contained exe on the C# SDK with the Tasks extension.

| Phase | Window | Exit criteria |
|---|---|---|
| 0. Spikes | Weeks 0–4 | (1) `DefineSystem` and `ModifyResourceSettings` with embedded instances working under PublishAot through WmiLight, or else through source-generated COM, or the pythonnet fallback is triggered; (2) the generator emits a header, ctypes bindings and `.pyi` for 5 operations; (3) measure interactive-program behavior over PowerShell Direct; (4) verify the Hyper-V Administrators SID, non-elevated behavior and `RunAsVirtualAccountGroups` on 24H2 and Server 2025; (5) record DLL size and cold-start time; (6) in parallel, a minimal MI C API backend (`Mi.dll` via `delegate* unmanaged`) running the same embedded-instance calls, benchmarked against WmiLight |
| Optional parallel track: typed CIM layer | Months 1–6 | If spike (6) succeeds: an AOT-safe .NET CIM client over MI, and a generator from WMI class schemas to typed C# and Python, with `Msvm_*` as the first namespace; Hyper-V core switches to it behind the backend interface; spin out as its own project once a second namespace (for example storage) is generated |
| 1. Read and operate | Months 1–3 | Core inventory, power actions and checkpoints with job polling and observed-state re-reads; policy file and hash-chained audit log; C# MCP server with read and operate tiers, read-only by default; `hyperv` wheel v0 |
| 2. Console and guest exec | Months 3–5 | Thumbnail screenshots, keyboard, mouse, type-text and Ctrl+Alt+Del; pwsh worker with PowerShell Direct sessions, `guest_exec`, readiness waiters, two-way files with host path allowlists, Credential Manager references |
| 3. Agent, terminals, broker | Months 5–8 | NativeAOT guest agent (Windows ConPTY, Linux pty) over hvsocket; process and terminal tools; serial fallback; human attach pipe; `hvbroker` virtual-account service with installer-created Hyper-V Users and Operators groups |
| 4. Provision and destructive | Months 8–11 | New VM, settings, switches, Edit Disk, import and export; golden images and differencing clones; plan-token deletes with quarantine; optional JEA endpoint generator |
| 5. Fleet | Months 11+ | Remote hosts, SSH over hvsocket channel, harness adapters (OSWorld, Cua), external security review |

## Conclusion

The binding debate turns out to be a debate about what the core is allowed to depend on. Choosing NativeAOT forces the healthy discipline the earlier design lacked:

- no reflection-heavy PowerShell inside the core;
- an explicit WMI layer;
- a typed export surface that can generate Python mechanically.

It also makes the guest agent and the Python wheel the same kind of artifact: self-contained native binaries built from one C# codebase. The risk is concentrated in a single four-week spike on embedded-instance WMI calls under AOT. If that spike fails, the fallback (pythonnet plus a required .NET runtime) is worse for users but costs no rewrite.

On privilege, the useful reframing is that Windows will never provide a "Hyper-V Users" group, so the library must provide one: installer-created groups, enforced by a broker whose policy engine is the only real boundary. In the end, the honest marketing claim is not "runs without admin" but "**lets non-admins do exactly what the policy allows, and audits it**".
