# Management GUI (workstream E)

An MCP-era counterpart to Hyper-V Manager for a person, as a **client of the broker**. The GUI process holds no Hyper-V rights; it runs as the signed-in user, is listed in the broker config by SID, and everything it does is a broker request checked against that user's policy. This document compares the technologies, says what the broker lacks, defines the first screens, and recommends one option.

Evidence labels: **repo** claims cite a file read for this document. External claims are **verified** (the URL was fetched and read) or **unverified** (search snippet, secondary source, or general knowledge, not read at the source).

## What a GUI can call today

Read from `src/HyperWard.Broker/BrokerServer.cs`, `BrokerClient.cs`, `BrokerConfig.cs`, `Program.cs`:

- Transport: a local named pipe, one JSON object per line each way. The pipe ACL names the listed callers and denies network clients; caller identity is read from the connection with `RunAsClient`, never from the request; the policy is the first config entry whose SID the token carries (`BrokerConfig.PolicyFor`).
- Requests (as of 2026-12-02; this section was first written when the broker had only the first seven): `whoami`, `list_vms`, `vm_power` (start, shutdown, turn_off, save, pause, resume, reset), `list_checkpoints`, `create_checkpoint`, `apply_checkpoint`, `delete_checkpoint`, the provision requests (`get_vm_settings`, `create_vm`, `modify_vm`, `delete_vm`, `get_host_settings`, `set_host_settings`, `create_vhd`, `list_vm_disks`, `attach_vm_disk`, `detach_vm_disk`, `list_vswitches`, `create_vswitch`, `delete_vswitch`, `list_vm_nics`, `add_vm_nic`, `connect_vm_nic`, `remove_vm_nic`, `export_vm`, `import_vm`) and the guest requests (`guest_open`, `guest_hello`, `guest_start`, `guest_read`, `guest_write`, `guest_resize`, `guest_kill`, `guest_close`). There is **no `start_vm`**: it was replaced by `vm_power`.
- Replies: `{"ok":true,"result":...}` or `{"ok":false,"code":N,"error":"..."}`, with the stable `ErrorCode` numbers from `src/HyperWard.Core/Models.cs` (3 is `PolicyDenied`, 9 is `InvalidState`).
- Concurrency: each connection is served by its own task, but a connection handles one request at a time and `BrokerServer.Handle` runs the backend call synchronously. `SetPower` waits for the Hyper-V job to finish (`IHyperVBackend.cs`), so a request can take seconds and nothing reports progress. A connection idles out after 5 minutes.
- `whoami` returns `caller`, `server`, `tiers` and `vms` (the VM scope, or null). It does not yet return `matched`, limits, paths or switches.
- Audit is an `Action<string>` callback. `Program.cs` points it at `Console.Error` with a timestamp. The lines are free text, not persisted, not queryable, and in service mode stderr goes nowhere useful. An allowed request is logged after it completes.
- Not present: any event or subscription, any thumbnail or console operation, any audit operation. The Python MCP server uses the broker when `HYPERWARD_BROKER_PIPE` is set, through the Python broker client `hyperward.broker` (`docs/mcp.md`, "Through the broker"); `python/hyperward/_native.py` is the in-process DLL, the other door.
- Building blocks: `HyperWard.Core` is `IsAotCompatible` (`HyperWard.Core.csproj`), `HyperWard.Native` is the NativeAOT C ABI DLL, `HyperWard.Broker` is an ordinary `net10.0-windows` exe (not AOT, uses `System.ServiceProcess`). `BrokerClient` lives inside that exe project, so any other client must either copy it or have it moved into a library first. Target framework for everything is `net10.0-windows` (`Directory.Build.props`).

**Consequence for fit.** The C ABI is the wrong door for a GUI. Calling `hw_*` loads the policy and the Hyper-V access into the GUI's own process, which is exactly what workstream E forbids (`docs/policy.md`: the in-process guard "is not a security boundary"). So NativeAOT and the C ABI constrain nothing about the GUI; they only matter for the pieces that the GUI shares: the request/reply records in `HyperWard.Core` and a broker client library.

## Options compared

| | WinUI 3 / Windows App SDK | WPF | Localhost web UI | TUI | Python GUI |
|---|---|---|---|---|---|
| Language fit | C#, can reference `HyperWard.Core` and a client library directly | same | server in Python or C#; UI in HTML/JS (a third language) | Python (Textual) or C# | Python |
| NativeAOT | Supported since Windows App SDK 1.6 with `PublishAot` and CsWinRT 2.1.1 or later (**verified**, release notes 1.6). WebView2 projections were not AOT compatible in that release (**verified**). Not needed here. | Not supported in the shipped framework; only a community fork found (**unverified**, search results). Not needed here. | Server can be NativeAOT: ASP.NET Core has Native AOT support since .NET 8 with some features missing (**verified**, .NET Native AOT overview). A Python server needs no AOT. | n/a | n/a |
| Reaches the broker | Direct `NamedPipeClientStream`, caller is the GUI process | same | Server process connects to the pipe; the **browser** does not, so the pipe's identity check sees the server process, not the page | Direct pipe | Pure-Python pipe client needed (the existing binding is the in-process DLL, the wrong door) |
| Packaging | MSIX (single-project MSIX supports only one executable per package, **verified**) or unpackaged; unpackaged self-contained via `WindowsAppSDKSelfContained` (**unverified**, conflicting pages on single-file) | Plain `dotnet publish`; needs .NET desktop runtime or self-contained | Server exe plus static assets; no UI install | Python environment or frozen exe | PyInstaller-style freeze, plus Qt or Tk libraries |
| Accessibility | UI Automation built in; standard controls expose names and states (**unverified**, general knowledge) | UI Automation, mature (**unverified**, general knowledge) | HTML semantics, ARIA live regions, browser zoom (**unverified**, general knowledge) | Screen readers track the cursor on a text grid; reports describe modern TUIs as hard to use with NVDA, and Windows Terminal exposes UI Automation for its buffer while the legacy console host is weaker (**unverified**, search snippets only) | Qt maps to UI Automation on Windows; Tk is weak (**unverified**, general knowledge) |
| Thumbnails and later console view | Image control, fine | fine | `<img>`/canvas, fine | Needs a graphics protocol; poor | fine |
| Events (push) | Background connection, marshal to UI thread | same | Server-sent events or WebSocket from the server | Background task | Thread plus queue |
| Effort for the first three screens | High (new toolchain: Windows App SDK, XAML, MSIX or self-contained story, UI tests are hard) | Medium | Medium; low for the server, but adds a token/CSRF layer and a JS front end | Low | Medium; the broker client duplicates what workstream B needs for MCP anyway |

### WinUI 3

Closest to Hyper-V Manager in look and behavior, native UI Automation, and the only option that shares C# records and the broker client with the rest of the repo without a translation layer. Costs: the Windows App SDK runtime and packaging story, XAML tooling, and a heavier build that the repo does not have today (the solution is plain SDK-style projects). NativeAOT is available but not worth turning on: the GUI is not the thing that has to be small or start fast, and AOT adds trimming constraints on XAML binding for no benefit here. Use `x:Bind` and avoid reflection-based binding so the option stays open.

### WPF

Same language fit and a simpler deployment than WinUI 3, but it is the older stack, and the AOT question is moot because it would be a framework-dependent or self-contained JIT app. It is the fallback if the Windows App SDK packaging cost is not acceptable.

### Localhost web UI

Cheapest way to a good-looking, accessible, easily-themed UI, and the one that could later be pointed at another machine. The cost is a **trust-model change**. The broker sees one identity per pipe connection. A web UI makes that identity "the web server process", while the *actors* are whatever can talk HTTP to it: other local users on a shared machine, any page in the user's browser (CSRF), and DNS rebinding against a loopback listener. All of that is manageable with standard measures (bind 127.0.0.1 on a random port, a per-launch secret presented as a header and not a cookie, Host and Origin checks, no CORS, no state-changing GET, a strict content security policy), but each is something the native options simply do not have. These measures are general web-security practice, **unverified** against a source for this document. A web UI is also a third language in a repo that is C# plus Python.

### TUI

Lowest effort, and fine for SSH sessions, but it cannot show thumbnails, and the accessibility evidence found is poor (see the table). A good fit for a power-user companion, not for "an equivalent of Hyper-V Manager".

### Python GUI over the existing binding

The existing binding (`python/hyperward/_native.py`) calls the DLL in-process. A GUI built on it would run the Hyper-V calls itself, holding the rights it must not hold, or would fail with `ACCESS_DENIED` for an ordinary user (`docs/phase0.md`, spike 1). So "Python GUI over the binding" is only viable as "Python GUI over a **new** pure-Python broker client". That client is needed anyway by workstream B (a broker transport for the MCP server), so its cost is shared, which makes this option cheaper than it looks. What remains is the toolkit: Qt (PySide6) is capable, Tk is not accessible enough, and freezing a Qt app adds weight and licensing questions (**unverified**).

## What the broker must add

In order of need for the first screens:

1. **Policy detail in `whoami`.** `vms` (the VM scope, or null for any) has since been added; still to add: `matched` (the config SID entry that granted the policy, since the first match wins and a user in two entries would otherwise be puzzled). The GUI uses this to show tiers and scope (below). Small: `Policy.VmScope` already exists.
2. **Change notification.** Without it the GUI must poll `list_vms`. Add a `subscribe` op that turns the connection into a push stream of lines such as `{"event":"vm_state","vm":"...","state":"Running"}`, `{"event":"checkpoint","vm":"...","kind":"created|applied|deleted"}`, `{"event":"vm_added|vm_removed"}`. Use a **separate connection**, push-only after the reply, so a long `vm_power` on the request connection never blocks events and the server loop needs no multiplexing. The first implementation can be a broker-side poll of `WmiBackend.ListVms` (three WMI reads, per `docs/phase0.md`) diffed against the last result, shared by all subscribers, which works with the existing backend and needs no WMI eventing. WMI eventing may replace it later: a search found documentation that `Msvm_ComputerSystem` raises `__InstanceModificationEvent` for `EnhancedSessionModeState`, but did **not** confirm it for `EnabledState`, so this is **unverified** and has to be measured on a host before relying on it. Events about a VM go only to a caller whose policy allows read (read is never VM-scoped, per `docs/policy.md`). Events caused by the GUI's own request still arrive, which is what keeps several windows in step.
3. **Thumbnails.** Add `get_thumbnail` (`vm`, `width`, `height`) backed by `Msvm_VirtualSystemManagementService.GetVirtualSystemThumbnailImage`. Facts from the method page (**verified**, learn.microsoft.com, fetched): inputs are a reference to the VM's `Msvm_VirtualSystemSettingData`, `WidthPixels` and `HeightPixels` as `uint16`; the output `ImageData` is **raw RGB 565** bytes; the method may return a job (4096) that has to be waited on; access may be restricted by UAC filtering. Return `{width, height, format:"rgb565", data:<base64>}` and let the client convert; cap width and height in the broker (for example 640 by 480, about 600 KB raw). Not documented in the page and so to be measured: what an Off or Saved VM returns, and how the image is scaled to a size whose aspect ratio differs from the VM's. **Policy decision needed:** a thumbnail shows guest screen contents, which is more sensitive than inventory, and `docs/research/HyperV library Python dotnet interop.md` already argues console access is its own tier. Do not put it under `read` by default. Recommended: a new tier `console` (view, later input) that is VM-scoped like the other non-read tiers. This changes `docs/policy.md`, which lists five tiers, so it is a decision for the broker owner, not something the GUI can assume. The image is untrusted data from a guest: decode it as pixels only, never as text.
4. **Structured, queryable audit.** Replace the free-text callback with a record `{time, caller, caller_sid, op, vm, tier, decision, code, message}` appended to a file the broker owns (and the callers cannot write), plus a bounded in-memory ring, and an `audit` op returning the last N entries for the **calling user only**, requiring `read`. Seeing other users' entries needs an explicit config flag that does not exist (`BrokerConfig` has `sid`, `tiers`, `vms`, `limits`, `paths` and `switches`), so it is out of the first cut. Log the request before the backend call as well as the outcome, so a crash mid-operation leaves a trace; today an allowed request is recorded only after it has finished.
5. **Optional precondition on writes.** An `expect_state` field on `vm_power` (and `expect_checkpoint_parent` on checkpoint writes) that fails with `InvalidState` if the world moved since the GUI drew it. Hyper-V Manager has the same stale-view problem; the broker is the one place that can close it. Nice to have, not required for the first screens.
6. **A client library.** Move `BrokerClient` out of the exe into a small library (for example `HyperWard.Broker.Client`, referencing `HyperWard.Core`). Add async calls, a `Subscribe` that yields events, and typed results over `VmInfo` and `CheckpointInfo`. It stays AOT-compatible if it sticks to `JsonNode` or source-generated contexts like `HyperWardJsonContext`.

Operational note: the 5-minute idle limit means a subscription needs a periodic `{"event":"ping"}` from the broker, and the GUI must reconnect with backoff and re-list on reconnect, since events carry no sequence numbers in the first cut. A reconnect re-listing everything is the correctness fallback for any missed event.

## First screens

1. **Connection and policy banner** (always visible). Calls `whoami`. Shows the signed-in Windows account, the broker account, the tiers granted, and the VM scope. See "What the GUI must show about policy". If the pipe is missing, show "broker not running" with the service name; if the OS refuses the pipe (`UnauthorizedAccessException`, the unlisted-user case in `docs/phase0.md`), show "this account is not in the broker configuration" and stop; do not retry in a loop.
2. **VM list.** Columns match `VmInfo` (name, state, generation, assigned memory, uptime), live through the subscription. Toolbar: Start, Shutdown, Save, Pause, Resume (state-aware), and a "More" menu with Turn off and Reset. A thumbnail column or hover preview appears when `console` exists and is granted. Selecting a VM opens its detail pane.
3. **VM detail and checkpoints.** Left: state and the same actions. Right: the checkpoint tree built from `ParentId` (`CheckpointInfo`), with Create, Apply, Delete. A checkpoint is addressed by id; show the name and the creation time, never trust the name to be unique (`Models.cs` says so).
4. **Activity and audit.** The GUI's own operations in flight (the request connection is busy for the duration of a job) and history from `audit`, with denials in a distinct, text-labelled style (not by color alone).

Later, not in the first cut: console view and input (needs workstream C or the thumbnail path), provision wizards (workstream A), guest terminal.

## What the GUI must show about policy

- **Tiers granted**, by the names in `TierNames` (`read, operate, provision, guest-exec, destructive`), as an explicit list. Tiers are independent grants, not a ladder (`docs/policy.md`), so do not draw them as a slider or imply that `destructive` includes `operate`.
- **VM scope.** "Any VM" or the list of VMs by name with id, noting that read is never limited by scope. A VM outside the scope still appears in the list, with its actions disabled and the reason shown. A scope entry whose VM no longer exists is shown by id so it is visible, not silently dropped.
- **Why a control is unavailable.** MCP hides tools that are not granted (`docs/mcp.md`); a person is better served by seeing them disabled with a reason, "Needs tier operate" or "VM not in your scope", exposed to assistive technology as the control's help text, not only a tooltip. This is presentation only. The broker still enforces every request, and a `POLICY_DENIED` reply (code 3) must be shown verbatim in the activity pane. It names the operation and what was missing, per `policy.md`.
- **Staleness.** The policy comes from the broker config, which is read at broker start. If the broker restarts with a changed config, the GUI sees it only on reconnect; re-run `whoami` on every reconnect and refresh the banner and every control.
- **What it is not.** Do not claim a guarantee in the UI beyond what `policy.md` says: the boundary is the broker, and a person in Hyper-V Administrators bypasses it anyway.

## Confirming destructive actions

The confirmation is a usability and mistake-prevention measure. It is not a control; the broker's check is.

- **Two levels.** (a) Actions that lose state: `turn_off`, `reset`, `apply_checkpoint` (all marked destructive in `docs/mcp.md`; apply discards the running state because a running VM is turned off first, per `docs/phase0.md`). One dialog. (b) The `destructive` tier: `delete_checkpoint` today, and later delete VM or disk. The dialog requires typing the VM name, because the damage is not recoverable from the GUI.
- **Dialog content:** the verb as the button label ("Turn off", "Delete checkpoint", never "OK"), the VM name and short id, and the consequence in plain words taken from the backend semantics: "Running state will be lost", "Changes in this checkpoint merge into the next one" (delete, per `IHyperVBackend.cs`). Focus starts on Cancel. Escape cancels. No "don't ask again".
- **Freshness.** Re-read the VM state just before showing the dialog and again when it closes; if it changed, say so and do not proceed. When the optional `expect_state` precondition exists, send it.
- **No automatic retry.** A write is not idempotent. If the pipe breaks mid-request, re-list and show the resulting state instead of re-sending.
- **Visible outcome.** Every write ends in a result row in the activity pane (success, or the code and message), which also feeds the audit view.
- **Accessibility of the dialog.** It must be modal, announce its title and consequence on open, and put the typed-name field and the destructive button in the keyboard order, with the destructive button disabled until the name matches.
- **Bulk actions** (several VMs at once) are a later feature; each VM in a bulk action needs its own listed consequence and the typed confirmation applies to the count, not a single VM name.

## Recommendation

**WinUI 3, unpackaged first, as a plain JIT app (no `PublishAot`), written in C#, built on a new `HyperWard.Broker.Client` library extracted from `BrokerClient`.**

Reasons:
- The C ABI and NativeAOT do not constrain the GUI; the shared surface is `HyperWard.Core` (already AOT-compatible) and the broker protocol, both of which a C# client uses without translation.
- The GUI's identity is its own process, so the broker's pipe ACL and `RunAsClient` identity model stays intact and meaningful. The web option weakens that model, and the Python option reimplements the client.
- UI Automation comes with the platform, which is the strongest accessibility story among the options that can show thumbnails.
- It is the closest in shape to Hyper-V Manager, which is what the workstream is for.

Honest costs: the highest effort of the five, a new toolchain and packaging story in a repo that has none, and UI-level tests that are hard to automate. Mitigate by keeping view models free of UI types and testing them against `InMemoryBackend` through a real broker pipe, the way `BrokerTests.cs` does.

Sequence: broker additions 1, 2 and 4 plus the client library first (each is testable without a GUI), then the three screens, then `console` and thumbnails.

### What would change the recommendation

- **Remote hosts or other machines as clients** (the GUI on a laptop managing a server): choose the **web UI**, and treat it as a separate project with its own authentication, since the pipe identity no longer reaches the person. That also changes the broker trust model and needs its own design.
- **The Windows App SDK toolchain or packaging proves too costly** (signing, runtime, build agents): fall back to **WPF**; the client library and view models carry over.
- **No C# UI experience on the team and a speed requirement:** a **Python Qt** client over a new pure-Python broker client, which is shared with workstream B anyway. Revisit if the Python broker transport lands first.
- **Thumbnails and console prove unnecessary for the first users:** a **TUI** becomes competitive for effort, though the accessibility evidence against it stands.
- **The `console` tier is refused:** the thumbnail screen drops out and the web and native options converge on equal footing.

## Open items

- Measure `GetVirtualSystemThumbnailImage` on a real host: Off and Saved VMs, a non-16:9 size, time to return, and behavior for a non-elevated Hyper-V Administrators member (the page warns of UAC filtering).
- Measure whether `__InstanceModificationEvent` on `Msvm_ComputerSystem` fires for `EnabledState` changes, and what it costs, before replacing the poll-and-diff.
- Decide the `console` tier, and whether audit visibility across users ever exists.
- Verify, at the source, the unverified claims above about accessibility support per toolkit before committing to them in a design review.

## Sources

- Verified: .NET Native AOT deployment overview, https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/ (limitations, ASP.NET Core AOT support).
- Verified: Windows App SDK 1.6 release notes, https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/release-notes/windows-app-sdk-1-6 (`PublishAot` support, CsWinRT 2.1.1, WebView2 not AOT compatible).
- Verified: Single-project MSIX, https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/single-project-msix (one executable per package).
- Verified: GetVirtualSystemThumbnailImage, https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/getvirtualsystemthumbnailimage-msvm-virtualsystemmanagementservice (RGB 565, job return, UAC filtering remark).
- Unverified (search snippets only): WPF and Native AOT (community fork at github.com/lezzi/wpfaot, Avalonia XPF docs), unpackaged WinUI single-file publishing, Hyper-V WMI event behavior (Msvm_ComputerSystem class page), TUI accessibility on Windows (microsoft/terminal issue 13666 and secondary articles).
