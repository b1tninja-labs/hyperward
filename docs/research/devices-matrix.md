# Devices and interfaces: a decision per class

Workstream D of `docs/plan.md`. The deliverable is a decision per device class, not code. Written 2026-12-02 from `docs/research/usb-and-devices.md` (the route research), `docs/policy.md` (the tiers and the path and switch policies), `docs/provision-design.md` (what the provision tier already refuses) and `docs/plan.md`.

## How to read the evidence column

The words are `plan.md`'s: **verified** is checked against a primary source or on a real host, **reported** is from a secondary source, **open** is unchecked or unknown.

- Nearly every **verified** below is inherited from `usb-and-devices.md`, whose author read the Microsoft Learn pages listed in its Sources section and ran read-only commands on the live host on 2026-12-02. This document re-read none of those pages. Treat inherited verified as "recorded as verified, one hop away", and re-read the page before it carries weight in code.
- What this document checked itself: the `primarysource` USB-IF corpus contains the CCID 1.1 specification (so the smart card reader class can be cited), and it holds no FIDO or HID class document that a search for "FIDO HID device" reaches.
- **Microsoft Open Specifications text is not available through `primarysource`.** `plan.md` already says the `openspecs` collection lists the catalog but has no synced text, and this session's MCP surface exposes no `openspecs_*` tool. So every statement about MS-RDPEWA, MS-RDPEUSB, MS-RDPEDYC, MS-RDPECLIP, MS-RDPBCGR and the Hyper-V socket transport is at best reported. None is verified here, and none is guessed.
- No RFC or ITU document governs these routes (USB/IP is a Linux kernel protocol, not an RFC), so `rfc_*` and `itu_*` were not used.

## What "guests the project supports" means

Today: **Windows guests only**. The in-guest agent exists only for Windows, and `plan.md` lists Linux guests as not decided. Where a route works for Linux in principle it is noted, but it does not make the route supported.

## Decision table

| Class | Route and Hyper-V or RDP feature | Supported guests | Tier | Host risk | Decision | Evidence |
|---|---|---|---|---|---|---|
| FIDO2 key, passkey | WebAuthn redirection in an RDP session: MS-RDPEWA over a dynamic channel, answered by the RDP client's local authenticator. Hyper-V part: Enhanced Session over HvSocket (`Set-VM -EnhancedSessionTransportType`, built in provision step 4) | Windows guest with Remote Desktop Services; guest policy "Do not allow WebAuthn redirection" must not be Enabled. Linux: not supported | New tier `rdp-session`, decided in workstream C (see below). Not `provision`, not `guest-exec` | None to the host's devices: the key stays on the client. Risk is to the user: an agent-driven session can cause assertions for any site the guest browses. A touch is still required | **Document only** now; **build** only when `rdpkit` speaks the channel | Guest policy and the Windows-security-prompt test: verified (AVD, Windows 365 and Dev Box pages only; applying it to Hyper-V guests is open). MS-RDPEWA existence, revision 3.0 dated 2026-03-30 and its purpose: verified from the spec landing page. Contents of 3.0 (GetCredentials, GetAuthenticatorList): reported. Legal values of `EnhancedSessionTransportType` and the HvSocket service id: open |
| Smart card, PIV reader | Enhanced Session smart card redirection (RDP). Separately, the reader over USB/IP | Windows, as above | `rdp-session` for redirection | Same as FIDO: PIN and certificate use happen on the client | **Document only** | Redirection listed on the VMConnect page: verified. CCID class text is citable in the `primarysource` USB corpus (`usb-ccid-1-1`); the redirection protocol is not. RDP smart card channel details: open |
| Generic USB device through RDP | Enhanced Session "USB devices" and "supported plug and play devices" (client side choice in VMConnect or `mstsc`). Host switch: `Set-VMHost -EnableEnhancedSessionMode` (built, `host_set`) | Windows guest, RDS enabled, Windows 10 or Server 2016 minimum | The host switch is `provision` (already). Per-device choice is out of scope: it is a client option | A host-wide switch, which is why `host_set` is already refused to a VM-scoped caller. No device is chosen by hyperward | **Document only**; the host switch is already built | Page requirements and the cmdlet: verified. Generation 1 versus 2: open (the page does not say). MS-RDPEUSB behaviour: open |
| Generic USB device through USB over IP | `usbipd-win` on the host binds the device, a usbip client in the guest attaches. Not a Hyper-V feature | The README claims Hyper-V guests, but Microsoft's walk-through covers WSL 2 only. A Windows guest client (for example usbip-win2) was not read. Linux guest: plausible, unproven | None: it is host software outside Hyper-V, so hyperward's native library cannot enforce a tier on it | Highest of the USB routes. A persistent bind (survives reboot), an installer firewall rule admitting the local subnet on TCP 3240, a GPL-3.0 service running with admin rights, and a raw device exposed to anything that can reach the port | **Out of scope.** Document the route and the risk, never install, bind or wrap it. See the decision on the "Not decided" item below | usbipd-win README claims, admin-bound persistence, port 3240 and firewall rule: verified (README read). Works for a Hyper-V guest: open |
| USB mass storage | (a) Copy through a VHDX that hyperward can already create and attach (built, provision step 2, under the path policy). (b) Enhanced Session drive redirection (RDP client choice). (c) Physical disk passthrough: offline the disk, `Add-VMHardDiskDrive -DiskNumber` | Windows and Linux for (a) and (c); (b) Windows only | (a) `provision`, built. (b) out of scope. (c) see decision | (c) hands the guest raw block access to a physical disk; a wrong disk number exposes the host's data. The existing design already refuses it | (a) **built**. (b) **out of scope**. (c) **out of scope for now**, a change from the research doc | Cmdlet and offline requirement: verified. `provision-design.md` rule 7 (never accept pass-through physical disks, `AllowFullSCSICommandSet` stays off the allow-list, citing `msvm-virtualsystemsettingdata`): verified. Generation limits for (c): open |
| Physical disk passthrough (any bus) | Same as (c) above | Same | Would need its own gate, not `provision` | As above | **Out of scope** until a device allowlist exists (below) | As above |
| GPU, shared (GPU-P) | `Add-VMGpuPartitionAdapter` and the partition VRAM, encode, decode and compute parameters; host side `Get-` and `Set-VMHostPartitionableGpu`. SR-IOV backed | Server 2025 host: Windows 10 and later, Windows 10 Enterprise multi-session and later, Windows Server 2019 and later, and Ubuntu 18.04, 20.04, 22.04. For this project: Windows guests only. Windows 11 client host: open | `read` for inventory; `provision` to attach and detach on a VM; the host-wide `Set-VMHostPartitionableGpu` is `provision` with no VM, so a VM scope refuses it (the `host_set` pattern) | Lowest of the hardware routes: hardware-backed isolation is the documented model and the guest holds a partition, not the device. Partition size is a resource-exhaustion lever, so partition limits belong in `HYPERWARD_POLICY_LIMITS`. A GPU cannot be both DDA and partitionable | **Build** (after the real-host settings sequence for disks and adapters is captured, since it depends on the same unverified RASD plumbing), but only after a scratch test on real SR-IOV hardware | Server 2025 page, cmdlets, supported GPU list, live-migration requirements: verified. Cmdlets present on the Windows 11 host: verified (host). Client Hyper-V GPU-P support: open. WMI class names: open (none read) |
| GPU, whole (DDA) | `Dismount-VMHostAssignableDevice`, `Add-VMAssignableDevice`, plus `Set-VM -AutomaticStopAction TurnOff -GuestControlledCacheTypes -LowMemoryMappedIoSpace -HighMemoryMappedIoSpace`. Reverse with `Remove-VMAssignableDevice` and `Mount-VMHostAssignableDevice` | Windows 10 and later, Server 2016 and later; Gen 1 or 2; Linux per Microsoft's Linux page. For this project: Windows only | **New tier `device-assign`** (see below) | High. The device leaves the host, can be wedged until reset, and a DDA guest can update device firmware. `-Force` bypasses the warning when no vendor mitigation driver exists. While attached the VM loses save and restore, live migration, dynamic memory and clustering, so `vm_power` save and checkpoint-with-memory fail on it | **Build last**, after GPU-P, behind the new tier and a device allowlist. Never accept `-Force` from a tool argument | Whole procedure, restrictions, `-Force` warning, cmdlets on the host: verified. Server-class hardware requirement (native PCIe control, ACS): verified. Whether a Windows 11 client host supports it at all: open |
| NVMe or other PCIe device | DDA, as above | As above | `device-assign` | As above, plus a storage device the host may still need | **Out of scope** until a human-named device allowlist exists; then the same path as GPU DDA | Microsoft supports two DDA classes (graphics adapters, NVMe); everything else needs a vendor statement: verified |
| Whole USB controller | DDA of a USB controller; the only route that makes a host-plugged FIDO key a real USB device in the guest | As DDA. Vendor support for USB controllers is not assured | `device-assign` | Strands every device behind the controller, possibly the host's own keyboard and mouse. The practical host-input point is open; it follows from the isolation model | **Out of scope** (document only). Reconsider only if a named, tested controller exists | Support class limits: verified. Host input stranding: open |
| Serial port to named pipe | `Set-VMComPort -Number 1 or 2 -Path <pipe>`, `Get-VMComPort`; optional `-DebuggerMode` | Gen 1 and Gen 2 both take it. Windows guests; the same port is the natural console for a Linux guest, which is not supported yet | Configuration: `provision`. Reading or writing the pipe: new host-side capability, see below | Any process that can open the pipe sees the console. A `\\server\pipe\name` path sends guest serial data to another machine, and vmms would authenticate to it with the host's credentials (the same reasoning that makes the path policy refuse UNC). `-DebuggerMode` opens a debug channel | **Build** the configuration for a local pipe only; refuse remote pipe paths and refuse `-DebuggerMode` (consistent with `DebugPort` already being off the `vm_modify` allow-list). Reading the pipe: not decided here | Cmdlet parameters and remote pipe syntax: verified. `Get-VMComPort` on the host: verified. Generation limits: open. WMI representation: open |
| Webcam, microphone, audio | Enhanced Session audio redirection (client option); webcam through USB/IP or RDP | Windows, Enhanced Session | None | Privacy: camera and microphone feeds should not be switched on by an agent | **Out of scope** | Audio listed as redirectable: verified. Webcam redirection: open (absent from the page's list) |
| Clipboard, printers, drives (RDP resources) | Enhanced Session redirection and MS-RDPECLIP | Windows, Enhanced Session | `rdp-session`, per channel | Clipboard is a data channel in both directions; drives expose the client's drive letters | **Document only**; revisit with `rdpkit` as per-channel allowlist entries, off by default | Listed on the VMConnect page: verified. MS-RDPECLIP behaviour: open |

## Tier decisions

The existing tiers are independent grants, not a ladder (`policy.md`). Two new tiers are proposed, each because an existing tier cannot express the risk, and each is only a name until its workstream builds something.

### `rdp-session` (new, owned by workstream C)

Reason: an RDP session is a sign-in. `guest-exec` exists to run commands in a guest without handing it credentials (the Hyper-V socket agent). A session that carries a user's credentials, a screen, input and redirected channels is a different power, and `plan.md` workstream C already says it "needs its own policy tier and credential handling". The research doc suggested reusing `guest-exec`; that is overruled by the plan, which is the later and more specific statement. Redirected channels (WebAuthn, smart card, USB, clipboard, drives, audio) are then entries in a per-channel allowlist inside this tier, empty by default, in the way `HYPERWARD_POLICY_SWITCHES` defaults to `private` only. Nothing in workstream D is built under this tier until `rdpkit` can speak the channel.

### `device-assign` (new, owned by workstream D)

Reason: the research doc proposed `provision` plus an environment flag (`HYPERWARD_POLICY_DDA=1`) rather than a tier. Sharpened here: because tiers are independent grants, a separately granted tier is the existing mechanism for "this caller may do `provision` things, but not this one", and it needs no new kind of switch. Taking a physical device from the host is unlike creating a VM: it changes the host, not just a VM that can be deleted. Concretely:

- DDA calls require `device-assign` and do not accept `provision` as a substitute.
- Add `HYPERWARD_POLICY_DEVICES`, an allowlist of device location paths or instance ids, modelled on `HYPERWARD_POLICY_PATHS` and `_SWITCHES`. **Unset means none, so every DDA call is refused**, like paths.
- The VM scope applies, so a caller scoped to one VM cannot assign a device to another.
- `-Force` is never accepted from a tool argument.
- Un-assigning a device (return it to the host) needs `device-assign` too, not only `operate`, since a half-assigned device can strand the host.
- Reading the inventory (`Get-VMAssignableDevice`, `Get-VMHostAssignableDevice`, `Get-VMHostPartitionableGpu`, `Get-VMComPort`) is `read`; it changes nothing.

Whether to ship this as a tier or as a flag is a one-line difference in `Policy`; the allowlist is the part that matters.

GPU-P stays in `provision`: the guest holds a partition, the boundary is hardware-backed, and the worst case is resource exhaustion that a limits cap bounds.

### Serial pipe access

Configuring a COM port is `provision`. Reading what a guest writes to its console pipe is a new host-side capability that observes a guest without credentials, which is `guest-exec` in character (the pipe can also be written, driving a console login). It is not decided here. If a Linux guest channel is chosen later (`plan.md` lists vsock agent, SSH or the serial console as options), this is the same decision.

## The "Not decided" item: USB over IP

The item asks whether USB over IP is in scope at all, or only documented.

**Recommendation: out of scope for hyperward to build, install or wrap; document the route and its risk only.** Close the item.

Reasons, in order of weight:

1. It is not a Hyper-V feature. The native library speaks to vmms; it cannot enforce a tier on a third-party GPL service, so any policy hyperward stated about it would be false.
2. The bind persists across reboots and the installer's firewall rule opens TCP 3240 to the local subnet (verified, README). An agent that can bind a device has changed the host's network exposure after the session ends.
3. Whether it works for a Hyper-V guest is open: the README claims it, no worked procedure was found, and a Windows guest client was not read.
4. The cases it would serve are covered by the other rows or are consciously not offered: a security key by RDP redirection (once `rdpkit` exists), storage by a VHDX, a controller by DDA behind the allowlist.

What would reopen it: a scratch-VM run that settles item 3 above, and a decision that hyperward may manage a host service. Until both, nothing in the library should name `usbipd`.

## Conflict with the research doc, resolved

`usb-and-devices.md` recommends supporting passthrough disk attach "behind refusals" under `provision`. `provision-design.md` (written afterwards, rule 7) says pass-through physical disks are never accepted, and keeps `AllowFullSCSICommandSet` off the `vm_modify` allow-list. The provision design wins: it is the document that shipped code follows, and a refusal that exists today should not be reversed by a research note. Passthrough disk attach moves to out of scope until a device allowlist and the `device-assign` tier exist; if it returns, it returns under that tier, not under `provision`.

## Order of work, if any of this is built

1. Capture the real-host settings sequence for disks and adapters (already the first open item of workstream A), because GPU-P and COM port configuration share the RASD plumbing.
2. COM port configuration (local pipe only): the smallest change, no hardware, no credentials.
3. GPU-P: after a scratch test on real SR-IOV hardware.
4. `device-assign`, the device allowlist and GPU DDA: last.
5. Everything RDP-shaped waits for `rdpkit`.

## Claims that remain open

- MS-RDPEWA 3.0 contents; every other RDP channel spec (MS-RDPEUSB, MS-RDPECLIP, MS-RDPEDYC, MS-RDPBCGR): the Open Specifications text is not in `primarysource`.
- Legal values of `Set-VM -EnhancedSessionTransportType`, the HvSocket service id and the handshake. `Get-Help` on the host returned no values.
- Whether WebAuthn redirection reaches a Hyper-V Enhanced Session guest (documented for AVD, Windows 365 and Dev Box only).
- Whether `usbipd-win` works for a Hyper-V guest, and the Windows guest client.
- Generation 1 versus 2 limits for generic USB redirection, passthrough disks, GPU-P and COM ports.
- Windows 11 client support for GPU-P and DDA.
- Any `Msvm_*` class name or property for DDA, GPU-P or COM ports. None has been read, so no code may name one.
- Whether a USB controller under DDA strands the host's input devices.
- Webcam redirection over Enhanced Session.
- Whether the CTAP HID transport matters to any decision here: no HID or FIDO document is in the `primarysource` USB corpus.

Every inherited verified claim should be re-read at its Microsoft Learn page before code depends on it.
