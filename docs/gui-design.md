# Management GUI: design spec (workstream E)

Status (2026-12-06): **the first milestone of the GUI is built** in WPF (section 9): the shell, the connection and policy banner, a placeholder for each other screen, the VM list (3.2) and a Connect action. It has run against the in-memory backend only, and no screen reader has been used with it. The broker operations in section 5, items 1 to 4 and 6 (the full `whoami`, `capabilities`, `audit_tail`, `subscribe` and the `expect_state` precondition) **are built** (see "Built, and the defaults chosen" below), and so is the client library `HyperWard.Broker.Client` (section 2, item 7 of section 5). It turns `docs/research/management-gui.md` (options, evidence labels, the first four screens) into a spec a later build can follow, and extends it to the provision operations that landed after that research (`docs/provision-design.md`, steps 1 to 6). Read the research doc for the evidence behind the technology comparison; this file does not repeat it.

Rules that do not change: the GUI runs as the signed-in user, holds no Hyper-V rights, is listed in the broker config by SID, and does everything through one broker request per action. Presentation of policy (disabled buttons, hints) is a convenience; the broker's check is the only control.

**One exception, added 2026-12-13: the console window (section 10)** talks to Hyper-V directly with the user's own Windows rights, as `vmconnect` does. It needs those rights, and the broker's policy and audit do not see it.

## 1. Technology: comparison and recommendation

| | WPF | WinUI 3 | Localhost web UI | TUI | Python Qt |
|---|---|---|---|---|---|
| Shares C# records and a broker client with the repo | yes | yes | server only | partly | no, needs a new client |
| New toolchain in the repo | none (SDK-style project, `net10.0-windows`) | Windows App SDK, XAML tooling, MSIX or self-contained story | HTML/JS plus a token and Origin layer | none | Qt, freezing |
| Broker sees the real user | yes | yes | no, it sees the web server process | yes | yes |
| Accessibility | UI Automation, mature | UI Automation | good, but a browser stack | weak on Windows | Qt only |
| Thumbnails later | yes | yes | yes | poor | yes |
| Effort for the screens below | medium | high | medium plus security work | low | medium |

**Recommendation: WPF, C#, a plain JIT app, on a new `HyperWard.Broker.Client` library, with all behavior in UI-free view models.**

This differs from the research doc, which recommended WinUI 3. The research's own costs decide it: the screens here are tables, forms and dialogs, which WPF does with no new toolchain, and the research names WPF as the fallback for exactly the packaging cost it lists for WinUI 3. Both give native UI Automation and the same trust model. Because every rule below lives in view models and the client library, moving to WinUI 3 later is a rewrite of XAML only. If the owner prefers WinUI 3 for look and feel, nothing else in this spec changes. (That WPF's current themes look close enough to Hyper-V Manager is general knowledge, **unverified**.)

Not chosen: a web UI, unless clients on other machines are required (then it is a separate project with its own authentication); a TUI or Qt only if the team has no C# UI experience.

### Owner decisions

1. WPF (recommended) or WinUI 3. Everything below is the same either way. **Taken (2026-12-06, owner): WPF.**
2. Whether the `console` tier exists (thumbnails and screenshots show guest screen contents). The console slot stays empty until it does.
3. Whether the GUI may show other users' audit entries (default: calling user only). **Built with the default:** `audit_tail` returns only the caller's own records. To flip it, add a separate operation with its own tier (a new tier or `destructive`-style grant) rather than loosening `audit_tail`; today the file itself is the operator's view.
4. Whether the broker reports implementation status per operation (section 5, item 2). **Built, yes:** `capabilities`, from one table in code (`OpCatalog.cs`), so the GUI does not carry a table that drifts.
5. Scope of v1: screens 3.1 to 3.3 and 3.9 only, or the provision screens 3.4 to 3.8 as well. They are specified here but most are unverified on a real host.

## 2. Architecture

- **`HyperWard.Broker.Client`** (**built**, `src/HyperWard.Broker.Client`, references only `HyperWard.Core`, `IsAotCompatible`): `BrokerClient` moved out of the broker exe, which now references the library (the broker's own `--client`, `--pending`, `--approve` and `--deny` use it, and so do the tests; there is one client, not a test copy). One async method per op in section 4 (every row of `OpCatalog.All`, checked by a test that sends each one), returning the `HyperWard.Core` records (`VmInfo`, `VmSettings`, `CheckpointInfo`, `DiskInfo`, `SwitchInfo`, `NicInfo`, `ExportInfo`, `HostSettings`) and, for the broker's own ops, `WhoAmI`, `BrokerCapabilities` and `AuditPage`. All JSON goes through the source-generated `HyperWardJsonContext` or explicit `JsonNode` reads, so it is trim and NativeAOT safe.
  - **Errors.** A reply `{"ok":false,"code":N,"error":"..."}` becomes a `BrokerException`, a subclass of `HyperWardException` (which was unsealed for this), so code written against the in-process library catches it unchanged. `APPROVAL_REQUIRED` (11) carries `ApprovalId` and `ApprovalSummary`. A pipe nobody serves, or one that closes mid-call, is `DISCONNECTED`; an account the pipe's access list excludes is `ACCESS_DENIED` (the GUI's "this account is not in the broker configuration": stop, no retry loop). A malformed reply is `INTERNAL`.
  - **Connection.** The pipe is opened at `TokenImpersonationLevel.Identification` (tested from the server side), so the broker learns who is calling and cannot act as them. Frames are the Python client's: one UTF-8 JSON object per line each way, replies capped at 64 MiB. Each connection serves one request at a time; the client keeps up to four idle ones, so a long call (a guest read, a power action) does not hold up another thread, and drops one idle longer than 240 seconds (the broker closes at five minutes). **No retry, ever:** a connection that fails mid-call is `DISCONNECTED`, and so is a call cancelled by its token (the connection is closed), because the request may have taken effect; the view model re-lists before deciding. `guest_write` is split into 32 KiB pieces, and a `guest_read` that times out returns null.
  - **Admin pipe.** `BrokerAdminClient` has `PendingAsync`, `ApproveAsync` and `DenyAsync` for the separate `<pipe>-admin` pipe. It is for an operator's tool: an ordinary caller cannot open that pipe (`ACCESS_DENIED`), and no GUI screen uses it (section 4, `docs/plan.md` owner decision 5).
  - Blocking `Call`, `Send` and `Connect` remain for command-line tools and tests; do not use them on a UI thread.
- **View models** (**built**, `src/HyperWard.Gui.ViewModels`; UI-free, in their own project): hold state, enablement and the reason text, and the confirmation flow. Tested against a real broker pipe over `InMemoryBackend`, the way `BrokerTests.cs` works.
- **The WPF app** (**built**, `src/HyperWard.Gui`, `hyperward-gui.exe`): bindings and layout only.
- Two connections: a request connection (one request at a time; `vm_power` waits for the Hyper-V job, so it can take seconds) and, once `subscribe` exists, a push-only event connection (`subscribe`, section 5 item 4: the connection answers once with a snapshot and then only pushes). A GUI that cannot subscribe (cap reached, an older broker without the op in `capabilities`) falls back to polling `list_vms` every few seconds and after every write. The broker idles a connection out after 5 minutes: reconnect, then re-run `whoami` and `list_vms`.
- Long calls show a busy row in the activity pane and disable only the controls for the same VM.

## 3. Screens

Every screen has the same two behaviors: a control the caller cannot use is **disabled with a reason** (section 6), and every write ends in one row in the activity pane with the broker's code and message verbatim.

### 3.1 Connection and policy banner (always visible)

Calls `whoami` (built: the caller's whole policy) and `capabilities` (built: every operation's tier and status, which drives the badges and the disabled controls). Shows caller, broker account, tiers and VM scope, limits, allowed paths, allowed switches, and whether existing disks are trusted or read by an inspector. Pipe missing: "broker not running". `UnauthorizedAccessException` on connect: "this account is not in the broker configuration"; stop, no retry loop. Detail in section 6.

### 3.2 VM list

`list_vms`. Columns from `VmInfo`: name, state, generation, assigned memory, uptime. Toolbar enablement by state: Start, Shutdown, Save, Pause, Resume; "More": Turn off, Reset. A thumbnail column is reserved for the console slot (3.10). The row menu opens the detail screens and the delete flow. **New VM** and **Import** buttons live here.

### 3.3 VM detail and checkpoints

`get_vm_settings`, `list_checkpoints`. Left: state and power actions. Right: checkpoint tree by `ParentId`; Create (optional name, at most 100 characters, no control characters), Apply, Delete. Checkpoints are addressed by id, never by name. Apply is a level 1 confirm; Delete is level 2 (section 7).

### 3.4 Create VM (provision)

Form for `CreateVmRequest`: name (1 to 100 characters), generation (1 or 2), memory MB, processors, secure boot (generation 2 only). Pre-validate against the caps from the `whoami` limits (defaults 8192 MB, 4 processors, 20 VMs). No TPM or secure boot template field: both are `NOT_IMPLEMENTED`, so do not draw them. Not offered at all to a caller with a VM scope (it names no VM, so every call is refused).

### 3.5 VM settings (provision)

`get_vm_settings`, then `modify_vm` with only the changed fields: memory MB, processors, secure boot (all need the VM off), enhanced session transport (`vmbus` or `hvsocket`), and, written 2026-12-05 and unverified on a host, `network_boot_protocol` (generation 2) and `boot_order` (generation 1; a generation 2 `boot_order` is `NOT_IMPLEMENTED`, see `docs/provision-design.md`). Show the host's enhanced session mode beside it (`get_host_settings`), with a host toggle (`set_host_settings`) marked "affects every VM on the host" and hidden under a VM scope. After a write, display the settings the broker returns, not the form: the core fails with `BACKEND_FAILURE` if the host did not apply a field.

### 3.6 Disks (provision)

`list_vm_disks`; Create disk (`create_vhd`: path, size GB, dynamic or fixed; fixed only if the policy names a `disk_gb` cap); Attach (`attach_vm_disk`, optionally creating the file; controller and location optional; read-only checkbox); Detach (`detach_vm_disk`, by the opaque disk id; the file stays). The VM must be off. The path field is a **root picker plus a relative name**, built from the allowed roots, so a user cannot type an outside path; the broker still checks. Files end in `.vhdx`; differencing disks are not offered.

The same screen manages DVD drives and ISO media: `list_vm_dvd_drives`; Add (`add_vm_dvd_drive`, controller and location optional); Insert (`insert_vm_dvd`, an empty drive only; the path is a root plus a relative name ending in `.iso`); Eject (`eject_vm_dvd`); Remove drive (`remove_vm_dvd_drive`). Drives are addressed by the opaque drive id. The VM must be off and every change sends `expect_state`.

### 3.7 Switches and adapters (provision)

Host-level list: `list_vswitches`, Create (`create_vswitch`, type `private` only in practice), Delete (`delete_vswitch`, destructive, refused while adapters use it). Per VM: `list_vm_nics`, Add (`add_vm_nic`), Connect or Disconnect (`connect_vm_nic`; omitting `switch` disconnects), Remove (`remove_vm_nic`). The VM must be off. The connect choices are limited to switches the switch policy allows; if none is allowed, say so. `SwitchInfo.Type` is null on the real backend: show "type unknown", not a guess.

### 3.8 Export and import (provision)

Export: `export_vm` with a directory under an allowed root that does not exist yet, copy storage (default on), include checkpoints (default off); VM Off or Saved. Show `ExportInfo`, including the definition file the export wrote (`definition_path`), and offer it as the import path: a button fills the import directory and file name and clears the snapshot folder, and sends nothing. When the broker reports null, say the file could not be identified and offer nothing; the same when the path is not below a directory `whoami` named or holds characters that would be escaped on screen. Import: `import_vm` with a definition path and optional snapshot folder under the roots; always makes a new VM id; not offered under a VM scope. A `POLICY_DENIED` that mentions a storage path means the definition points outside the roots: show it verbatim and say the planned VM was discarded.

### 3.9 Policy and audit

Policy: the banner's data in full, as a read-only page: tiers (an unordered list, never a slider; tiers are independent grants), scope, limits, roots, switches. Audit: the last N entries of the calling user (`audit_tail`, built): time, op, ids, outcome code. The records hold no VM name, tier or message, so the screen joins the ids to the VM list and shows the code name. Denials carry the text "Denied" (code 3), not only a color. Page with `next_before`; show `corrupt_lines` when it is above zero. When `enabled` is false the broker keeps no audit file and the screen shows only the current session's activity pane.

### 3.10 Console slot (reserved)

An empty placeholder pane in the VM detail and a thumbnail column in the list, hidden unless the broker reports a `console` tier and the caller holds it. Backed by `get_thumbnail` (built, ABI 13, read tier; see section 5, item 5) and, for input, by `rdpkit` (workstream C). Image data from a guest is untrusted: decode as pixels only.

## 4. Operations by screen

All names are `case` labels in `BrokerServer.Handle` and rows of `OpCatalog.All`. "Missing" means the broker does not have it. Reads need `read` unless the table says otherwise; `whoami` and `capabilities` need no tier, so a caller with no grant can still learn that. The operator's approval commands (`--pending`, `--approve`, `--deny`) are not in this table on purpose: they exist only on the broker's separate admin pipe, which a GUI running as a caller cannot open (`docs/policy.md`, "Operator approval"). No screen approves anything; whether one ever should is an owner decision (`docs/plan.md`).

| Screen | Op | Tier | Notes |
|---|---|---|---|
| 3.1 | `whoami` | none (a caller's own policy) | **Built.** Returns `caller`, `server`, `tiers`, `vms` (the VM scope, or null), `matched`, `limits` (`memory_mb`, `processors`, `vms`, `disk_gb`, `fixed_disks`), `paths`, `switches` (`types`, `ids`), `trust_existing_disks`, `vhd_inspector` (boolean), `broker_version`, `protocol_version` |
| 3.1, all | `capabilities` | none | **Built.** `protocol_version` and `ops`: per op `op`, `tier` (null for none), `names_vm`, `status` (`verified`, `written`, `not_implemented`), `unimplemented` (refusing features) |
| 3.2 | `list_vms` | read | the snapshot; `subscribe` keeps it current (fall back to polling when `subscribe` is refused) |
| 3.2 | `list_vm_nics` | read | Connect only: the guest-reported `ip_addresses` offered for the viewer (section 9) |
| 3.2, 3.3 | `vm_power` (`action`: start, shutdown, turn_off, save, pause, resume, reset) | operate | `vm` is a GUID; optional `expect_state` (see the next row) |
| 3.2, 3.3, 3.5 to 3.8 | optional `expect_state` on every operation that changes one VM | unchanged | **Built.** `expect_state`: `Running`, `Off`, `Saved`, `Paused` or `Transitioning`, spelled as `list_vms` spells them. Taken by `vm_power`, `create_checkpoint`, `apply_checkpoint`, `delete_checkpoint`, `modify_vm`, `export_vm`, `delete_vm`, `attach_vm_disk`, `detach_vm_disk`, `add_vm_nic`, `connect_vm_nic`, `remove_vm_nic`; `capabilities` marks each with `expect_state: true`. Any other operation refuses the field. A mismatch is `INVALID_STATE` (code 9) and nothing changes |
| 3.3 | `list_checkpoints` | read | |
| 3.3 | `create_checkpoint`, `apply_checkpoint` | operate | |
| 3.3 | `delete_checkpoint` | destructive | |
| 3.4 | `create_vm` | provision, no VM | `request`: `CreateVmRequest` |
| 3.3, 3.5 | `get_vm_settings` | read | |
| 3.5 | `modify_vm` | provision | `request`: `VmPatch` |
| 3.5 | `get_host_settings` | read | |
| 3.5 | `set_host_settings` | provision, no VM | `HostPatch` has `enhanced_session_mode` only |
| 3.6 | `list_vm_disks` | read | |
| 3.6 | `create_vhd` | provision, no VM | |
| 3.6 | `attach_vm_disk`, `detach_vm_disk` | provision | detach by `disk` id |
| 3.6 | `list_vm_dvd_drives` | read | |
| 3.6 | `add_vm_dvd_drive`, `insert_vm_dvd`, `eject_vm_dvd`, `remove_vm_dvd_drive` | provision | `drive` id; all take `expect_state` |
| 3.7 | `list_vswitches`, `list_vm_nics` | read | |
| 3.7 | `create_vswitch` | provision, no VM | |
| 3.7 | `delete_vswitch` | destructive, no VM | `switch` id |
| 3.7 | `add_vm_nic`, `connect_vm_nic`, `remove_vm_nic` | provision | `nic` id; `connect_vm_nic` without `switch` disconnects |
| 3.8 | `export_vm` | provision | |
| 3.8 | `import_vm` | provision, no VM | |
| 3.2 | `delete_vm` | destructive | request field `name` is the `confirm_name` |
| 3.9 | `audit_tail` | read | **Built.** The caller's own records only, newest first; `limit` (1 to 200, default 50), `before` (a `seq`); reply `records`, `next_before`, `corrupt_lines`, `enabled` |
| 3.2 | `subscribe` | read | **Built.** Streaming: one reply, then pushed event lines on the same connection (section 5, item 4). Takes no members. Reply: `poll_ms`, `queue`, `vms` (the snapshot, cut to the caller's VM scope) |
| 3.10 | `get_thumbnail` | read (stand-in for a `console` tier) | **Built.** `vm`, optional `width` (1 to 640, default 320) and `height` (1 to 480, default 240); reply `vm_id`, `width`, `height`, `format` (`png`), `data` (base64, at most 1 MiB decoded) |

Not needed and deliberately absent: deleting disk files, moving VM paths, internal or external switches, TPM.

## 5. What the broker must add

### Built, and the defaults chosen

Items 1 to 3 below are built. Each open owner decision got the default this design stated, recorded here so the owner can flip it:

| Decision | Default chosen | Where to flip it |
|---|---|---|
| Whose audit entries the GUI may read (owner decision 3) | The calling user's own only. `audit_tail` matches the record's `sid` to the caller's user SID; other callers' entries, and the broker's `start` and `warning` lines (which carry the config path), are never returned | `AuditLog.ReadOwn` and `BrokerServer.AuditTail`; anything wider is a new op with its own tier, not a looser `audit_tail` |
| Whether the broker reports status per op (owner decision 4) | Yes, a `capabilities` op, no tier needed (it is the same text for every caller) | `OpCatalog.All`, the only place a status is set |
| Tier for `audit_tail` | `read`, never limited by a VM scope | `BrokerServer.Handle`, and the tier column of `OpCatalog.All` (a test ties them) |
| Tier for `whoami` and `capabilities` | None, as `whoami` already was: a caller with no grant still needs to learn that | the same |
| `audit_tail` limit | Default 50, at most 200; a larger value is clamped, a smaller one is refused | `BrokerServer.DefaultAuditTail`, `MaxAuditTail` |
| Fields an audit record exposes | `ts`, `seq`, `phase`, `rid`, `op`, `ids`, `code`, `outcome`, `result_id`; not `caller`, not `sid` | `AuditLog.Exposed` |
| `status` of the broker's own `whoami`, `capabilities`, `audit_tail` | `written`: `verified` stays what `docs/phase0.md` shows on a real host (list, power, checkpoints, guest) | `OpCatalog.All` |
| Detail of "who matched" | A count (`matched`), not entry names or SIDs | `BrokerServer.Whoami` |

In order of need. Items 1 and 2 are needed before the provision screens are useful; the research doc details items 3 to 6.

1. **`whoami` returns the whole policy. BUILT.** It returns `vms` (scope or null), `matched` (how many config entries merged into the caller's policy; the number, never which entries), and the provision data the forms need: `limits`, `paths`, `switches`, plus `trust_existing_disks`, whether a disk inspector is configured (a boolean, never its path), and the broker's own version and protocol version (`OpCatalog.ProtocolVersion`, independent of the C ABI). It reveals nothing about other callers or where the config file is.
2. **Implementation status per op. BUILT** as the separate `capabilities` op, from the one table `OpCatalog.All` in `src/HyperWard.Core/OpCatalog.cs` (also exported by the DLL as `hw_capabilities`, ABI 12). Tests fail if a `case` in `BrokerServer.Handle` has no row, a row has no case, a row's tier is not the tier the broker enforces, or a tool tier in `docs/mcp.md` disagrees.
3. **Structured audit and an `audit_tail` op. BUILT** (the research doc's item 4, less the "log before the backend call too" half, which the `started` records already do for destructive and provision ops). Details in `docs/policy.md`.
4. **`subscribe`** push events (research doc item 2). **BUILT.** The wire shape is below.
5. **`get_thumbnail`. BUILT** under the `read` tier (ABI 13; `ThumbnailOperations` in Core, `WmiBackend.Thumbnail.cs`), with the `console` tier **not** created. The research doc recommended a separate tier because a thumbnail shows guest screen contents, which is more sensitive than inventory; the build puts it under `read` on request, so **every `read` grant now includes seeing a VM's screen, within the VM scope** (and `read` is never limited by a VM scope, so a caller scoped to one VM can still see the screen of any VM: `get_thumbnail` is checked like the other named reads, `Require(Tier.Read, vm)`, which passes for any VM. If that is not acceptable, the `console` split is the fix). To split it out later, change the one `Tier.Read` in `ThumbnailOperations.Get` and the row in `OpCatalog.All`, add the tier to `Policy`, and update `docs/policy.md`. Limits: 640 by 480 at most (raw 614,400 bytes), the PNG at most 1 MiB; a reply whose size does not match its pixels is discarded. The backend returns raw RGB 565 (Microsoft's page), converted to an 8-bit RGB PNG in managed code (`ThumbnailOperations.EncodePng`, no image library). Every request is audited like any read (op and VM id; never the image). Unmeasured on a real host: pixel byte order (little-endian assumed), what an Off or Saved VM returns, the scaling to a different aspect ratio, and the time to return.
6. **`expect_state` precondition** on writes (research doc item 5). **BUILT**, on every operation that changes one VM; details below. (`expect_checkpoint_parent`, the research doc's second precondition, is not built.)
7. **`HyperWard.Broker.Client`** library, as above (research doc item 6). **BUILT.** `SubscribeAsync` starts the subscription; `ReadEventAsync` reads pushed lines and can be cancelled (added with the GUI), `ReadEvent` is the blocking form, and `SendRaw` writes a raw line. `VmPowerAsync` and `DeleteVmAsync` have overloads that send `expect_state`; the other operations that take it have no typed overload yet. The Python client has `BrokerLibrary.subscribe()` (a dedicated connection, a read timeout, a stop) and an `expect_state` argument on every operation the table marks; see `docs/mcp.md`.

### `subscribe`: the wire shape

The frame protocol is one JSON object per line, one reply per request, so `subscribe` is the one operation that does not end after its reply. It is marked `streams: true` in `capabilities`.

1. The client opens a connection (a dedicated one: this is the GUI's second connection, section 2) and sends `{"op":"subscribe"}`. The request takes no other member; any other member is `INVALID_ARGUMENT`.
2. The broker checks the `read` tier (never limited by a VM scope) and the caller's subscription cap, then answers with the ordinary reply `{"ok":true,"result":{"poll_ms":2000,"queue":256,"vms":[...]}}`. `vms` is the snapshot in `list_vms` shape (id, name, state, generation, memory, uptime), and the events that follow are relative to exactly that snapshot: it and the baseline for later changes come from the same poll, under one lock, so no change falls between them and none is repeated.
3. From then on the connection only receives. Each line is an event, never a reply, and has no `ok` member:

   ```
   {"event":"vm","seq":1,"change":"state","vm":"<guid>","name":"web","state":"Running","previous":"Off"}
   {"event":"vm","seq":2,"change":"added","vm":"<guid>","name":"db","state":"Off"}
   {"event":"vm","seq":3,"change":"removed","vm":"<guid>","name":"db","state":"Off"}
   {"event":"vm","seq":4,"change":"renamed","vm":"<guid>","name":"db2","state":"Off"}
   ```

   `seq` counts from 1 per subscription. `previous` appears on `state` only. `state` is one of the values `list_vms` reports (`Transitioning` is reported like any other). Uptime and memory are not events: they change on every poll and the snapshot already has them. Two changes between polls are reported as the one difference the poll saw, so a VM that went `Off`, `Running`, `Off` inside one interval is not reported at all.
4. The subscription ends, and the connection is closed, when the client closes it (the only way to unsubscribe), when the client sends any further line (the broker answers `{"ok":false,"code":9,...}` first), when the subscriber falls behind or stalls, or when the broker stops. A broker-side end is preceded by `{"event":"closed","reason":"overflow"|"stalled"|"shutdown"}`, best effort. After any end the client reconnects and starts again from a fresh snapshot; there is no resume, because a client that missed events cannot be repaired by sending some of them.

How it is built, and why each part is shaped for the policy model:

| Property | Decision |
|---|---|
| Source | `VmEventHub` polls `IHyperVBackend.ListVms()`, one poll per `poll_ms` (default 2 s) however many subscribers there are, and no poll while there are none. WMI event notification is a later optimization behind the same wire shape; it needs the real-host measurements in "Open items". |
| Scope | An event is offered only for a VM the caller's policy covers: an unscoped caller gets every VM, a caller with a VM scope gets the VMs it names, in the snapshot and in the events (it is not told when a VM it does not name is created or deleted). This is stricter than `list_vms`, which `read` never limits by scope. |
| Information | An event holds id, name, state and the previous state, all of which `list_vms` returns. No settings, paths, disks, networks, guest data or identity of whoever caused the change. A test checks the key set. |
| Bound | Each subscriber has a queue of 256 events (`BrokerConfig.SubscriberQueueEvents`). A full queue closes that subscriber with reason `overflow`; it is never grown and it never slows the poll or another subscriber. A write that does not finish in 10 s closes it with `stalled`. |
| Cap | 2 subscriptions per caller (`max_subscriptions_per_caller` in the config, 1 to 16), counted by the caller's user SID over all its connections. The next is `POLICY_DENIED` and leaves the connection usable for ordinary requests. |
| Audit | The open is an ordinary `outcome` record for op `subscribe`; the end is a record with `phase` `ended`, the same `rid`, `reason` and the number of `events` written. Events are not audited one by one: they carry nothing beyond `list_vms` and would fill the file. `audit_tail` returns both records (`phase`, `rid`, `op`, as for any record). |
| Teardown | The slot is released when the connection ends for any reason, including the broker stopping and a client that vanished. |

### `expect_state`: the precondition

The research doc's problem: the GUI drew a VM as `Running`, a person or another tool changed it, and a delete or power click now acts on a picture that is no longer true. A request may carry `"expect_state":"Running"`; the broker then checks the VM's state at call time and refuses with `INVALID_STATE` (code 9), changing nothing, if it differs.

- **Typed and strict.** The value is one of `Running`, `Off`, `Saved`, `Paused`, `Transitioning`, exactly as `list_vms` spells them. Other spellings (`running`), `Unknown`, `null`, a number or an array are `INVALID_ARGUMENT`, not guessed. Only the operations the table marks `expect_state: true` accept it; every other operation refuses the member instead of ignoring it, because a guard the caller believed in and the broker dropped is worse than none. A request that repeats the member is refused like any repeated member.
- **Tier unchanged.** The tier and the VM scope are checked first, exactly as without the field, so a caller that may not do the operation learns nothing from the field. A caller that has `operate` but no `read` gets a mismatch error that does not say what the state is.
- **Order.** Policy, then the state check, then the operation. The state check and the change run under a per-VM lock, so two callers going through this broker cannot both pass a check against the same state and then both act (a test sends 16 racing `turn_off` requests with `expect_state` `Running` and sees exactly one reach the backend). The lock is one of 64 stripes chosen by VM id, so it cannot grow with the ids a caller sends, and it is held only around changes to a VM, never reads. It does not stop Hyper-V Manager, PowerShell or a guest from changing the VM between the check and the change: the window is small, and the backend's own state checks (starting a running VM is `INVALID_STATE`) remain the last line.
- **Approval and audit.** The field is part of the request, so an operator approving a held request sees it in the summary, and a request with a different `expect_state` is a different request that needs its own approval. A refused precondition is an ordinary audited outcome after the `started` record.

## 6. Policy denials and the unverified state

**Denials.** A `POLICY_DENIED` (code 3) reply is shown verbatim: the broker's message names the operation and what was missing. The activity row has the code name, the op, the VM name and the message. Other refusals read differently and are worded by code (always the code name plus the broker's message, never a generic "failed"):

| Code | Typical cause here | GUI treats it as |
|---|---|---|
| 3 `POLICY_DENIED` | tier missing, VM outside scope, path outside roots, switch not allowed, cap exceeded | "Not allowed" |
| 11 `APPROVAL_REQUIRED` | the caller's config holds this tier or operation for a person to approve (`docs/policy.md`) | "Waiting for an operator": show the broker's id and summary verbatim; no retry loop; the operator approves on the admin pipe and the identical request is then sent again by the person |
| 1 `INVALID_ARGUMENT` | bad name, wrong `confirm_name`, unknown field | a form error |
| 9 `INVALID_STATE` | VM not off, switch in use | "Wrong state"; refresh and show the state |
| 10 `ALREADY_EXISTS` | name, file or directory taken | a form error |
| 6 `NOT_IMPLEMENTED` | the real backend does not do this yet | "Not available on this host", **not** a failure |
| 4, 5, 99 | host or backend | an error row; re-list, do not retry |

**Pre-emptive disabling.** From `whoami` and `VmInfo.State`, a control is disabled with a reason, set as the control's accessible help text and not only a tooltip: "Needs tier provision", "VM is not in your scope", "VM must be off", "No allowed directory is configured". This is presentation only. Reads, including the whole list, are never limited by scope, so out-of-scope VMs are listed with write controls disabled.

**Unverified on a real host.** The broker now reports status through `capabilities` (item 2), so the GUI reads it and carries no table of its own; each screen shows a badge from the op's `status`. The table below is the same content, kept for reading, taken from `docs/plan.md` and `docs/phase0.md`. A `not_implemented` status disables a control; a non-empty `unimplemented` list (today `read_only`, `secure_boot_template` and `boot_order_generation_2`) disables just that option.

- **Verified on a real host:** list, power, checkpoints (3.2, 3.3); since 2026-12-12 also create VM, disks, DVD drives, adapters, export, import, delete VM and thumbnails (`docs/real-host-verification.md`; the operations, not the GUI screens).
- **Still `written`:** modify VM, host settings, list/create/delete switch, `subscribe`.
- **`NOT_IMPLEMENTED` on the real backend:** read-only attach; naming a secure boot template; a generation 2 `boot_order` (re-read from `OpCatalog` 2026-12-05: 38 operations, 14 `verified`, 24 `written`, none `not_implemented`; the refused parts are the per-operation `unimplemented` lists). Internal and external switches are written, not refused. The legacy `adapter_kind` and the boot settings have not run on a host.

The badge reads "Provision: not yet verified on a real host" in the screen header, and the first use of a written-but-unrun op shows a one-time notice "This operation has not been verified on a real Hyper-V host. Use a scratch VM." The notice is not a confirmation and does not replace one. A control for an op known to be `NOT_IMPLEMENTED` is disabled with that reason, not hidden, so a person sees what is coming. Remove a badge by changing the table once the matching `HYPERWARD_REAL_HYPERV=1` run passes.

## 7. Destructive-action confirmation

A mistake-prevention measure, not a control. Three levels, by consequence:

| Level | Operations | Dialog |
|---|---|---|
| 0 | Start, Resume, Create checkpoint, create, attach, add, export, import, other setting changes | none (the result row is the record) |
| 1 | `vm_power` turn_off, reset; `apply_checkpoint`; `detach_vm_disk`; `eject_vm_dvd`, `remove_vm_dvd_drive`; `connect_vm_nic` (it replaces a connection) and disconnect; `remove_vm_nic`; `modify_vm` of the transport; `set_host_settings` | one confirm with the consequence |
| 2 | `delete_vm`, `delete_checkpoint`, `delete_vswitch` | confirm, and **type the exact name** (VM, checkpoint or switch name) |

Flow for every level 1 and 2 action:

1. Re-read the target (`list_vms` or the relevant list) just before the dialog. If its state differs from what the user saw, say so and stop.
2. Dialog: the title is the verb ("Delete virtual machine"); the body names the VM (name and short id) and the consequence in plain words from the backend semantics:
   - turn off or reset: "Running state is lost."
   - apply checkpoint: "The VM is turned off first and the running state is lost."
   - delete checkpoint: "Changes merge into the next checkpoint."
   - delete VM: "The VM is removed. Disk files stay on the host." Say whether checkpoints go with it only after the real-host run records it (`phase0.md`: unverified).
   - delete switch: refused while adapters use it; none are changed.
   - detach disk: "The disk file stays."
   - eject ISO, remove DVD drive: "The ISO file stays."
3. Level 2: a text box; the destructive button stays disabled until the box equals the name exactly (case-sensitive, the core's rule). For `delete_vm` the same text is sent as `name`; the broker re-checks it against the VM's current name, so a stale id deletes nothing. Delete VM is offered only for Off or Saved VMs, with a "Turn off first" link for the rest (a separate level 1 action, never chained).
4. Focus starts on Cancel; Escape cancels; the button label is the verb, never "OK"; no "do not ask again".
5. Send one request. No automatic retry: if the pipe breaks, re-list and show the resulting state.
6. A result row in the activity pane (success, or code and message), which later feeds the audit view.
7. Accessibility: modal, announces title and consequence on open, the typed-name field and the action button in the tab order.

Bulk actions are later; each VM would list its own consequence and the typed text would be the count.

## 8. Build order

1. `HyperWard.Broker.Client` (**done**, tested against an in-process broker over a real pipe with the in-memory backend) and the view-model project, with the existing ops (**done** for the shell and the VM list, section 9).
2. Broker changes 1 to 3 (`whoami`, `capabilities`, `audit_tail`): **done**, each tested without a GUI.
3. Screens 3.1, 3.2, 3.3, 3.9: the research doc's first cut, on verified operations. All four are built (in memory only).
4. Screens 3.4 to 3.8 behind the status table, as the real-host runs for each provision step pass.
5. `subscribe` (**done**), then `console` and 3.10.

## 9. First milestone: what is built

Built 2026-12-06. Tests: `tests/HyperWard.Gui.Tests`, the view models against a real broker pipe over `InMemoryBackend`. The app was also started once against `hyperward-broker --fake --test-hooks` and driven through UI Automation: broker absent then present, a start made by another client arriving in the list, pause, resume, turn off (cancelled, then confirmed), the delete dialog (button disabled until the name was typed, then cancelled), the activity pane, two placeholder screens and the broker killed. Nothing ran on Hyper-V, and **no screen reader (Narrator, NVDA) was used**.

Screens 3.3, 3.6 and 3.7 were driven the same way later, against the same fake broker. 3.3: checkpoint create, apply (cancelled, then confirmed), delete with the typed name, a VM changed behind the screen before a dialog, a name that is too long, turn off, leaving the screen and returning. 3.6: create and attach a disk, detach, add a DVD drive, a relative name with `..`, a missing ISO, insert, eject (cancelled, then confirmed), remove, a running VM. 3.7: create a private switch, add, connect, disconnect and remove an adapter, delete a switch while in use and then free, a running VM. Then the broker was stopped. Not driven: a caller with fewer tiers or a VM scope (view-model tests only), the fixed-size, read-only, controller and location choices. Found and fixed: after a view was left and re-entered, the buttons of the VM list and 3.3 were drawn but missing from the UI Automation tree (their `ItemsControl` is now `ButtonsControl`; its peer is corrected below); the VM combo boxes announced a type name for each VM; 3.7 blamed the policy when the host had no switches; and its connect dialog spoke of replacing a connection that did not exist. The audit page's buttons got the same `ButtonsControl` change and were not driven then.

Screens 3.8 and 3.9 were driven on 2026-12-13, against `hyperward-broker --fake --test-hooks` on a private pipe. 3.8: choose the VM and directories, export, leave the screen and return, Use as import path, import (first with no definition file on disk, because the fake backend writes none, then with one put there), an existing export folder, `..`, a full path and illegal characters as the folder name, `..`, a wrong extension and a missing snapshot folder on import, a folder name with U+202E (shown escaped, not offered as the import path), the broker stopped, and the broker restarted with a read-only caller, a scope holding the VM, a scope without it and no directories. 3.9: Refresh, Load older to the end, leaving and returning, the broker stopped and restarted with the screen open, a corrupt line in the audit file and a read-only caller. Not driven: an import refused for storage outside the roots ("The planned VM was discarded"), Copy storage and Include checkpoints set to anything but their defaults, a held approval, and a broker with no audit file (view-model tests cover the first and the last). Found and fixed: `ButtonsControl` returned no peer, and WPF then gave it the stock list peer anyway, so every button still sat in a data item named after `UiAction` (on the VM list, 3.3 and 3.9); it now has a plain element peer outside the control view. An empty cell of the activity and audit tables was announced with a type name, and now reads "Empty". Load older said there were no older entries before anything had been read.

| Part | State |
|---|---|
| 3.1 banner | Built: broker not running (retried), account not allowed (not retried), caller, broker account, tiers, scope |
| 3.2 VM list | Built, except the thumbnail column (it waits on a `console` tier). "Turn off first" is a link beside Delete, shown to a caller who could delete the VM were it off or saved; it is the ordinary turn off with its own confirmation and deletes nothing. The link was driven through UI Automation |
| 3.9 | Built: the policy page, and the audit table (added after the milestone; in memory only), read when the screen opens and on Refresh, 50 records a page with Load older, no filtering because `audit_tail` has none; driven through UI Automation as above |
| 3.3 VM detail and checkpoints | Built (2026-12-06), tested against the in-memory backend only (`VmDetailTests.cs`) and driven through UI Automation as above. It shows the VM selected in the list, with the list's power actions; the checkpoint list is re-read on opening, after a write, on a state or name change and on Refresh, because no event reports checkpoint changes |
| 3.4, 3.5 | Built since (no longer placeholders): the create form, checked with `ProvisionRules` and the `whoami` caps, and the settings form, which sends only changed fields with `expect_state` (typed overload `ModifyVmAsync`), asks before a transport or host change, and picks its VM from the list. In memory only; started once against `--fake` and read through UI Automation |
| 3.6, 3.7 | Built: disks, DVD drives and ISO media, and switches and adapters. In memory only; driven through UI Automation as above |
| 3.8 | Built (no longer a placeholder). A path is a directory from `whoami` plus typed text; the broker alone checks it. In memory only; driven through UI Automation as above. The definition file an export wrote is shown and offered as the import path (added 2026-12-13). Missing from the broker: browsing export directories, and job progress |
| 3.10 | Not drawn: there is no `console` tier |
| 3.6, 3.7 | Built after the first milestone, replacing their placeholders: every change to a VM sends `expect_state`; new switches are private only; view-model tests and the UI Automation run above |

Behaviour decided while building, within sections 2 to 7:

- The list is always `list_vms`; a `subscribe` event means "list again". A caller with a VM scope is also polled, because its events cover only its own VMs. Without a subscription (cap reached) the list is polled.
- Every power action and delete sends `expect_state`, level 0 ones included.
- VM names and broker messages are shown through `DisplayText.Clean`, the rules of the MCP server's `_clean`. Delete is disabled for a name with characters that would be escaped, because it could not be typed.
- In a confirmation, Cancel has the focus and is the default button, so Enter in the name box cancels.

**Connect** (not in sections 3 to 7) starts an external viewer, rdpkit's `rdpwin`, for a running VM: `--viewer <path>`, else `HYPERWARD_GUI_VIEWER`, else `rdpwin.exe` beside the program (never the `PATH`); disabled with that reason when there is none. The command line is `--host <address>` (`[address]:3389` for IPv6), one argument each, no shell. `RDP_USER`, `RDP_DOMAIN` and `RDP_PASSWORD` are removed from the viewer's environment, so it asks for the account itself, and no certificate option is passed, so it shows the fingerprint. The address is chosen or typed by the person in an editable list. The list holds the `ip_addresses` of the VM's adapters (`list_vm_nics`, read), asked for when Connect is pressed. It is labelled **guest-reported**: it is the guest's own claim and untrusted. Nothing is filled in and nothing connects by itself. A chosen address passes the same check as a typed one: only a literal IP address is accepted, and loopback is not offered. The list is empty, and the address is typed, when the guest reports nothing, the read fails (one activity row) or the caller may not use `list_vm_nics` (it is then not asked). The WMI read behind it has never run on a host. The command line was read from `rdpwin`'s source on an unmerged rdpkit branch (commit `2144aa2`); **the viewer has not been started from this GUI**.

To publish: `dotnet publish src/HyperWard.Gui -c Release`. It is a JIT app (no trimming, no Native AOT), needs no package beyond the .NET desktop runtime, and nothing else in the repository references it.

## 10. The console window

Added 2026-12-13, so that no `vmconnect` is needed (the GUI never started it; this window is what it would have been for). `docs/threat-model.md` B6 has the security side.

**Get the library.** It is rdpkit's `tools/rdpvm-ffi` (x64, ABI 1) and is not in this repository:

    scripts\build-console-dll.ps1 -RdpkitPath <rdpkit checkout>

The script builds it and copies `rdpvm_ffi.dll` beside the Debug build of the GUI (`-Configuration Release` or `-Destination <directory of hyperward-gui.exe>` for another). An override, `--console-dll` or `HYPERWARD_GUI_CONSOLE_DLL`, is taken only from a place that only administrators can change, unless `HYPERWARD_ALLOW_UNSAFE_DLL=1`; the copy beside the program wins. Without the library the GUI starts as before and **Console** is disabled with the reason.

**Use.** Select a running VM and press **Console** (also in the row menu and on the VM detail screen). One window per VM; it connects at once in basic mode, which needs nothing in the guest. Disconnect, tick **Enhanced session** and Connect for the enhanced one, which the guest must support. **Cancel** stops a connect. **Ctrl+Alt+Del** sends that chord, or Ctrl+Alt+End in an enhanced session. While the screen has the focus every key goes to the guest, by scan code, so the guest's layout applies; **Ctrl+Alt+Left** releases the keyboard. Windows key chords and Alt+Tab stay with this computer. The picture is scaled to fit, and held keys and buttons are released when the window loses focus.

**Type clipboard.** Types this computer's clipboard text into the guest as characters, for a password or a command that cannot be pasted there. Line breaks inside it are Enter and line breaks at the end are left off; more than 4096 characters is refused. The clipboard is read only when the button is pressed, and the text is not logged.

**Sound.** An enhanced session plays the guest's sound on this computer's default playback device, once somebody is signed in (the server agrees no sound format before that). **Sound** turns it off and on while connected; the basic console has no sound channel. It needs a `rdpvm_ffi.dll` with audio (rdpkit 6289b2d or later); with an older one the box is disabled. Only PCM of ordinary rates, sizes and channel counts is played, and when more than about 140 ms is already waiting to be played, the start of the next block is skipped to bring it back to 80 ms. Nothing is recorded, and the microphone is not sent.

**Certificate.** The connection goes to `127.0.0.1` on the port in `ListenerPort` (2179) and pins a certificate that this computer's Hyper-V service records under `HKLM` (threat model B6); `--console-pin <SHA-256>` pins one you name instead. Nothing is remembered between runs.

**Verified, and not.** On 2026-12-13 and 14 the window, opened from a harness around it, was connected to one Windows Server VM: screen, keys, left click and drag worked, clipboard text typed into the enhanced session's sign-in box arrived, and sound was heard after signing in. Not tried: opening it from the running GUI, right and middle buttons, the wheel, and typing the clipboard into the basic console. The library needs rdpkit 4aa0d41 or later, or a sign-in can end the enhanced session. Tests use a fake library, and, when `HYPERWARD_GUI_CONSOLE_DLL` names a built DLL, the real one against a listener of the test's own. No screen reader has been tried, and the guest's screen has no accessible content.

**Not built.** Cursor shapes, clipboard, the microphone, device redirection, resizing the guest's desktop (1024 by 768 is asked for), Num and Caps Lock synchronisation, the horizontal wheel, touch, full screen.

## 11. Look: theme, icons and the mark

Added 2026-12-14 on a93a95c. Nothing in a view model changed: this is XAML, two converters and artwork.

**Theme.** `App.xaml` merges WPF's own Fluent theme (`PresentationFramework.Fluent`, part of the .NET 10 desktop runtime, so no package) and then `Theme/Theme.xaml`. Fluent follows the Windows light, dark and high-contrast setting, and the app's own drawing uses only that theme's brushes (text, card, divider, and the success, caution, critical and neutral status brushes), so it follows too. `Theme.xaml` holds the spacing, the type styles (page title, section title, hint, field label), the card, the action button, the notes and the table styles; a view names a style and sets no colour or font size of its own. Table styles there are based on Fluent's by key (`DefaultDataGridStyle` and its row and cell styles): based on "the style for the type" from that file they found the old Windows theme, and the rows stayed white in the dark theme.

**Icons.** `Theme/Icons.xaml` is the whole set, as path geometry on a 16 unit grid: 38 outline icons for actions and screens (`Icon.*`), 6 filled shapes for VM states (`State.*`) and 6 for outcomes (`Mark.*`). They were drawn for this project; no icon font or icon pack is used and none may be added without its license recorded here. `Theme/Glyphs.cs` maps an action's id, a screen's section and an outcome to a name in that file; an id it does not know gets no icon, which is harmless. A button's icon is beside its label and never instead of it.

**State is never colour alone.** Each VM state and each outcome has its own shape (a triangle for Running, two bars for Paused, a ring for Off, an arrow onto a line for Saved; a tick, a barred circle, a triangle and a cross for done, refused, caution and failed) and the word is always beside it. In a selected table row the shape takes the colour of the selected text. A removal's trash icon is red, and the button still says what it removes and still asks.

**Kept.** Every automation id and name, every access key, the order of the tab key within a form, the confirmations (Cancel is still the default button), the "not yet verified on a real host" badge and the guest-reported label of the Connect dialog. Compared on 2026-12-14 by dumping the UI Automation tree of each screen before and after: no id of the application's own was lost (the scroll bar's parts differ, they are the theme's). One stop was added to the tab order: the bar between the screen and the activity pane, which the arrow keys move.

**Empty, waiting and failed.** An empty table says so in its own area (no VMs, no disks, no adapters, no checkpoints, no activity, no audit entries), a bar moves under the banner while the broker is looked for, and an error is a red mark with the broker's words beside it, verbatim as before.

**The mark.** `assets/hyperward-mark.svg` (and `-small` for 24 pixels and under): a shield around a rounded square with a core, the guarded machine. `assets/hyperward-logo.svg` and `-dark.svg` add the name. All of it is original work under the repository's MIT license and is no vendor's logo. `scripts\build-icon.ps1` renders the two marks into `src/HyperWard.Gui/Assets/hyperward.ico` (16, 20, 24, 32, 40, 48, 64 and 256 pixels) with WPF, needing no other tool; run it again after changing a mark. The wordmark uses the system's sans-serif font and embeds none.

**High contrast and text size (2026-12-16, written, not seen).** The app's brushes were already the theme's dynamic brushes. The one fixed-colour drawing, the mark in the title bar, now has a second drawing in `SystemColors` brushes (`Brand.Mark.Contrast`), which `Appearance.FollowContrast` puts on it while `SystemParameters.HighContrast` is on. The console's black guest screen stays black on purpose. Windows' "Text size" setting (`HKCU\Software\Microsoft\Accessibility\TextScaleFactor`, 100 to 225) is not followed by WPF, so `Appearance.Apply` scales the main window and the two dialogs' content by it with a layout transform, which also scales the fixed column widths and heights, and grows the window to match within the work area. The arithmetic (`TextScale`, in the view models) has 16 tests; the registry read, the transform and the contrast switch are XAML and code that no test runs. The console window is not scaled, because its guest screen maps the mouse by position. The factor is read when a window is made, so a change shows at the next dialog and the next start. None of this has been rendered or seen on Windows in a contrast theme or at a larger text size.

**Verified, and not.** Looked at on 2026-12-14 on one computer (Windows 11 build 26300, 150 % scaling) against the in-memory backend: every screen, both confirmations, the Connect dialog and the console window without a connection, with VMs and without, in the light and the dark theme, as pictures of the application's own windows. Not verified: high contrast (the theme's high-contrast dictionary loads and the windows draw with it, but Windows was never put into a contrast theme), any screen reader, any scaling other than 150 %, a narrow window, Windows 10 or Windows Server, right-to-left, and anything on Hyper-V. The accent colour is the user's Windows accent and was seen with one.

## Open items

- Real-host runs for provision steps 1 to 6 decide which badges go away (`docs/plan.md`, workstream A).
- Measure thumbnails and WMI event behavior (`docs/research/management-gui.md`, Open items).
- The accessibility claims per toolkit in the research doc remain unverified.
