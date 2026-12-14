# USB and device routes into a Hyper-V guest

Workstream D of `docs/plan.md`. The output is a decision per device class, not code. Researched 2026-12-02.

Every claim is marked **V** (verified: a page I read this session, URL in the Sources list, or a read-only check on the live host) or **U** (unverified: from memory or a secondary snippet, not confirmed in a primary source). Where a claim is V from the live host, it says "host".

## Short answer

- Hyper-V has no host-side USB passthrough for a guest. Microsoft documents no cmdlet that attaches a USB device (V for absence in the pages read below; the host's Hyper-V module has no `*USB*` cmdlet either, V host). Every USB route is one of: RDP redirection, USB over IP, a whole-controller DDA, a disk attach (storage only), or a vendor tool.
- Security keys and passkeys work through WebAuthn redirection inside an RDP session (MS-RDPEWA), not through USB. This needs an RDP client on the user's own desktop; hyperward is not that client today.
- DDA and GPU-P are the only two device routes Hyper-V itself configures, and both are `provision`-class host changes with real blast radius.

## Matrix

| Device class | Route | Guests and generation | Host requirement | Configured by | Guest credentials | Agent-driven risk | Proposed tier |
|---|---|---|---|---|---|---|---|
| FIDO2 / passkey key | WebAuthn redirection in an RDP session (Enhanced Session or normal RDP) | Windows guest with Remote Desktop Services; RDP client on Windows 10+/Server 2016+ for Enhanced Session (V). WebAuthn redirection is documented for AVD, Windows 365 and Dev Box (V); applying it to Hyper-V is **U** | Client machine holds the key; guest policy "Do not allow WebAuthn redirection" must not be Enabled (V) | Guest policy (not a Hyper-V setting); `Set-VM -EnhancedSessionTransportType` exists on this host (V host), its values and Hyper-V use are **U** | Yes: the RDP session is a sign-in | The agent would trigger user-presence prompts on the real key; a prompt is a human touch, so it cannot self-approve, but it can harvest assertions for any site the guest browses. Needs an RDP client (workstream C) | New `rdp-session` is not needed if it reuses `guest-exec` plus a credential handler; do **not** put it under `provision` |
| Generic USB device | Enhanced Session "USB devices" and "supported plug and play devices" redirection (V) | Windows guest running at least Windows 10 / Server 2016 with RDS enabled (V). Generation 1 vs 2: **U** (the page does not say; the earlier plan note says Gen 2) | Host: Enhanced session mode policy and setting on (V). Client: VMConnect machine at least Windows 10 / Server 2016 (V) | Host: `Set-VMHost -EnableEnhancedSessionMode` (V; host currently True, V host). Device choice is a VMConnect or `mstsc` client option (V) | Yes (sign-in) | Redirects whatever the user ticks; a tool must not choose devices on its own | Host switch: `provision`. Per-connection device choice: out of tool scope |
| Generic USB device | USB over IP: `usbipd-win` on the host, a usbip client in the guest | usbipd-win README says it shares USB devices "including Hyper-V guests and WSL 2" (V), but its documented walk-through covers WSL 2 and generic Linux clients only (V). A Windows guest client is **U** (third-party, e.g. usbip-win2; not read) | Windows 10 x64/ARM64 or Server 2019 1809+ (V); a TCP port 3240 path from guest to host and the installer's firewall rule that admits local subnets (V); GPL-3.0 (V) | Not Hyper-V at all: `usbipd bind` (admin, persistent) then the guest runs `usbip attach` (V) | No (guest client is configured separately) | Binding exposes a raw device to anything on the local subnet that can reach port 3240. Persistent bind outlives the session (V) | Not a hyperward tier: it is host software outside Hyper-V. If ever wrapped: `provision` for bind, and `guest-exec` for the guest side |
| USB storage | Disk attach: offline the physical disk, then pass it through as a SCSI/IDE disk | Windows and Linux; Gen 1 and 2 (passthrough disk on SCSI is the usual form, **U** on generation limits) | Disk must be offline on the host (V: `-DiskNumber` is "the disk number of the offline physical hard drive") | `Add-VMHardDiskDrive -DiskNumber` (V); host-side `Set-Disk -IsOffline` (**U**, not fetched). `Add-VMHardDiskDrive` exists on this host and has `-DiskNumber` (V host) | No | Gives the guest raw block access to a physical disk; a wrong disk number hands a guest the host's data disk | `provision` for the attach; `destructive` for the offline step if it touches a mounted volume. Refuse disks with a system or boot volume |
| USB storage | Enhanced Session drive redirection ("Drives", V) | Same as generic USB above | Same | VMConnect client option (V) | Yes | Exposes the client's drive letters to the guest | Out of tool scope |
| Smartcard / PIV reader | Enhanced Session smart card redirection (V) | Windows guest, RDS enabled; the page lists "Sign in to the virtual machine by using a smart card" (V) | As generic USB (Enhanced Session) | VMConnect/RDP client option (V) | Yes (that is the point: card sign-in) | PIN prompts and cert use occur on the client. Same harvesting concern as FIDO | Same as FIDO |
| Smartcard / PIV reader | USB over IP of the reader | WSL page names "accessing a smartcard reader" as a usbipd scenario (V, WSL only) | As above | As above | No | Raw CCID access to the card from the guest | Not a tier; document only |
| Webcam / audio | Enhanced Session audio redirection (V); webcams are not in the page's list of local resources (V by absence), so webcam redirection is **U** | Windows guest as above | Enhanced Session | VMConnect client option (V) | Yes | Microphone and camera feeds are privacy-sensitive; do not let an agent turn them on | Out of tool scope |
| Webcam | USB over IP | As generic USB | As above | usbipd (V) | No | As above | Not a tier |
| GPU, shared | GPU-P (GPU partitioning) | Server 2025 host: guests Windows 10+, Windows 10 Enterprise multi-session+, Windows Server 2019+, Ubuntu 18.04/20.04/22.04 (V). Generation: **U** | SR-IOV capable GPU on the supported list (A2, A10, A16, A40, L2, L4, L40, L40S, RTX Pro 6000 Blackwell Server Edition, Radeon PRO V710) (V); IOMMU DMA bit tracking CPU for live migration (V); NVIDIA vGPU software 18.x or later for live migration (V) | `Add-VMGpuPartitionAdapter` (V; also `Get-`, `Set-`, `Remove-VMGpuPartitionAdapter`, V as related links); host side `Get-VMHostPartitionableGpu`, `Set-VMHostPartitionableGpu` (V host). Min/Max/Optimal partition VRAM, encode, decode, compute parameters (V). A GPU cannot be both DDA and partitionable (V) | No | Hardware-backed isolation via SR-IOV is the documented model (V). Partition size is a resource-exhaustion lever; partitions are auto-assigned, not chosen (V) | `provision` |
| GPU, whole | DDA | Windows 10+, Server 2016+; Linux per Microsoft's Linux page; Gen 1 or 2 (V) | Server class hardware with native PCIe control and ACS; legacy INTx devices unsupported (V). Host Server 2016+ (V) | `Set-VM -AutomaticStopAction TurnOff -GuestControlledCacheTypes -LowMemoryMappedIoSpace -HighMemoryMappedIoSpace`, `Dismount-VMHostAssignableDevice`, `Add-VMAssignableDevice`; reverse with `Remove-VMAssignableDevice`, `Mount-VMHostAssignableDevice` (V). All present on this host (V host) | No | Whole device incl. firmware update. Microsoft: use only where tenants are trusted; `-Force` bypasses the warning when no vendor mitigation driver exists (V). VM loses save/restore, live migration, dynamic memory, clustering (V) | `provision`, plus a hard gate: refuse `-Force` unless the policy names it. See "New tier?" |
| Serial port | COM port to a host named pipe | Gen 1 and Gen 2 both expose COM1 and COM2 (the cmdlet takes Number 1 or 2, V); generation limits **U** | None beyond Hyper-V | `Set-VMComPort -Number {1,2} -Path \\.\pipe\Name` (V), `Get-VMComPort` (V host). Local or `\\server\pipe\name` remote (V). `-DebuggerMode` On/Off (V) | No | Any process able to open the pipe sees the console. A pipe path pointing at a remote server sends guest serial data off-host | `provision` to configure; reading the pipe is a separate, new host-side capability and would be `guest-exec`-class |
| Whole PCIe or USB controller | DDA | As GPU DDA. Microsoft supports two classes, graphics adapters and NVMe storage; others "likely work" with vendor statements (V) | As GPU DDA, plus the controller must not hold the host's own keyboard, mouse or boot disk (**U** as a practical note; from the isolation model) | As GPU DDA (V) | No | Passes the whole USB controller and every device behind it. This is the only route that makes a host-plugged FIDO key visible to the guest as a real USB device; the guest then owns its raw HID traffic. Vendor support for USB controllers is not assured (V) | `provision` with the same gate as GPU DDA |

## Route notes

### Enhanced Session and RDP redirection

- The VMConnect page lists display, audio, printers, clipboard, smart cards, USB devices, drives and supported plug and play devices as redirectable (V). Requirements: host policy and setting on, VMConnect on Windows 10 / Server 2016 or newer, a guest running RDS at the same minimum (V).
- `Set-VMHost -EnableEnhancedSessionMode` is documented (V). `Set-VM -EnhancedSessionTransportType` exists on this host (V host) but is absent from the Server 2025 `Set-VM` reference page I read (V: its syntax block lacks it, while it also lacks `BatteryPassthroughEnabled` and `HighMemoryMappedIoBaseAddress`, which the host has). So the documentation lags the module. The legal values and the HvSocket service id are **U**; read them from the host with `Get-Help` before coding, never from memory.
- WebAuthn redirection is spec'd as MS-RDPEWA: "provides a way for a user to do WebAuthn operations over the RDP protocol", the server sends a request and the client talks to platform and cross-platform authenticators (V). The spec page lists revision 3.0 dated 2026-03-30, major, after 2.0 (2024-04-23) and 1.0 (2022) (V). What revision 3.0 added (the plan reports GetCredentials and GetAuthenticatorList) is **U** until the PDF or the diff is read.
- A Microsoft page documents the guest-side policy "Do not allow WebAuthn redirection" (Remote Desktop Session Host > Device and Resource Redirection) and the `redirectwebauthn:i:<value>` property, for AVD, Windows 365 and Dev Box (V). Its test: a Windows Security prompt appears on the local device (V). The most restrictive of policy and property wins (V).
- A third-party write-up (Unit 42, not read here) says newer API versions are only on Windows 11 25H2 and later (**U**).

### USB over IP

- usbipd-win is a Windows host-side service plus CLI. Bind needs admin and persists; attach is not persistent (V). The installer opens TCP 3240 to local subnets (V).
- Microsoft's WSL page documents only the WSL 2 path (V). The project README claims Hyper-V guests (V), but I found no worked Hyper-V guest procedure (V by absence in the two pages read). A Hyper-V guest needs a usbip client reaching the host over a guest network. Whether the default switch or a private switch allows that is **U**. Treat "works for Hyper-V guests" as plausible but unproven here: do not claim it until someone runs it on a scratch guest.
- Security shape for an agent: it widens the host's network attack surface and persists bindings across reboots. It is a host install, not a Hyper-V feature, so hyperward cannot enforce its tier through the native library.

### DDA

- Microsoft supports two classes (graphics adapters, NVMe); everything else needs vendor support (V). Required: server-class hardware, Native PCI Express Control, ACS (V). Gen 1 or 2 VMs; Windows 10+/Server 2016+ guests (V).
- Restrictions while a device is attached: no VM save/restore, no live migration, no dynamic memory, no HA cluster (V). The existing `vm_power` save operation and checkpoint-with-memory paths will therefore fail on such VMs; hyperward should report the reason rather than a raw error.
- Clustered DDA with GPU pools is a separate Microsoft page (V by link). Server 2025 Datacenter is required for clustered GPU VMs per a Tech Community post surfaced in search (**U**, snippet only).

### GPU-P

- GPU-P uses SR-IOV for a hardware-backed boundary (V). Live migration with GPU-P begins with Windows Server 2025 (V); it falls back to TCP/IP with compression (V). Intended for standalone servers; clustering for unplanned downtime needs Server 2025 Datacenter (V).
- Mixed GPU vendors or models in a cluster are unsupported (V). You can configure through Windows Admin Center or PowerShell; Microsoft recommends Windows Admin Center because it validates homogeneity (V).
- On the Windows 11 client, `Add-VMGpuPartitionAdapter` and `Get-VMHostPartitionableGpu` exist on this host (Windows 11 build 10.0.26300, V host). Whether client Hyper-V officially supports GPU-P is **U**: the Microsoft page above is the Windows Server page.

## Server 2025 and Windows 11 changes

| Change | Status |
|---|---|
| GPU-P live migration, with CPU, GPU and driver requirements | V (GPU partitioning page) |
| GPU-P supported guests incl. Ubuntu 18.04/20.04/22.04 | V |
| `Add-VMGpuPartitionAdapter` in the Server 2025 module reference | V |
| `Set-VMHost -EnableEnhancedSessionMode` remains the documented host switch | V |
| MS-RDPEWA revision 3.0 dated 2026-03-30 | V (date and class only; contents U) |
| `Set-VM -EnhancedSessionTransportType`, `-BatteryPassthroughEnabled`, `-HighMemoryMappedIoBaseAddress` exist on a Windows 11 build 10.0.26300 host but are not on the Server 2025 reference page | V host / V by absence |
| Generation 2 default, dynamic processor compatibility, clustered GPU VMs (DDA and GPU-P) | **U**: only from a search snippet naming Tech Community and trade press |
| Passkey redirection changes in Windows 11 24H2/25H2 | **U** (third-party) |

I did not find a Microsoft page saying Windows 11 client Hyper-V changed its device story. Do not assert one.

## Cmdlets and WMI classes

- Cmdlets I confirmed present on this host (`Get-Command -Module Hyper-V`): `Add-VMAssignableDevice`, `Remove-VMAssignableDevice`, `Get-VMAssignableDevice`, `Dismount-VMHostAssignableDevice`, `Mount-VMHostAssignableDevice`, `Get-VMHostAssignableDevice`, `Add/Remove/Get/Set-VMGpuPartitionAdapter`, `Get/Set-VMHostPartitionableGpu`, `Get/Set-VMPartitionableGpu`, `Get-VMComPort`, `Set-VMComPort`, `Add-VMHardDiskDrive` (with `-DiskNumber`). There is no USB cmdlet.
- **Msvm_\* classes: none are named in this document.** I tried one Microsoft Learn URL for a DDA class and got a 404, so I have not verified any class name. Use the cmdlets above until a class is read on Microsoft's WMI reference.

## Policy tiers

Existing tiers: `read`, `operate`, `provision`, `guest-exec`, `destructive` (`docs/policy.md`).

- Inventory of assignable devices, GPU partitionable status, COM port config: `read`. `Get-VMAssignableDevice`, `Get-VMHostAssignableDevice`, `Get-VMHostPartitionableGpu`, `Get-VMComPort` change nothing.
- GPU-P attach, COM port pipe, enhanced session host switch, passthrough disk attach: `provision`.
- DDA: `provision` is too weak on its own. It removes a host device from the host, can bind it to the VM until the guest's firmware is touched, and `-Force` is a documented security downgrade (V). Add **one** mechanism, not a tier: DDA calls require `provision` **and** an explicit policy flag (for example `HYPERWARD_POLICY_DDA=1`), and `-Force` is never accepted from a tool argument. A new tier is justified only if the flag proves hard to express; I would not add one yet.
- Anything involving a user's credential, an RDP session or a key prompt: `guest-exec` plus the credential handling that workstream C already requires. Do not widen `guest-exec` to cover the bring-your-own-client case silently.
- Stopping a VM to detach, or reverting a VM that has a DDA device: `operate`/`destructive` as today. `vm_power` save and checkpoint apply must return a readable "VM has an assigned device" error (V basis: DDA restrictions).

## Decisions

| Device class | Decision | Reasons |
|---|---|---|
| FIDO2 / passkey key | **Document only** now; revisit with `rdpkit` | The route is RDP, which hyperward does not speak. No host-side Hyper-V attach exists (V). Support depends on workstream C and on reading MS-RDPEWA 3.0. Hyperward's job today: document the guest policy and the host switch, and report them in `read`. |
| Generic USB | **Document only** | No Hyper-V cmdlet (V). Enhanced Session redirection is a client choice; USB over IP is outside Hyper-V and unproven for Hyper-V guests here. |
| USB storage | **Support the disk-attach route as part of the provision tier, behind refusals** | `Add-VMHardDiskDrive -DiskNumber` is a first-class cmdlet (V). Require the disk to be offline and refuse any disk with a system, boot or mounted volume. The agent should never pick a disk number from a guess. |
| Smartcard / PIV | **Document only** | Same RDP dependency as FIDO; sign-in use implies guest credentials. |
| Webcam / audio | **Out of scope** | Client-side redirection with privacy risk and no Hyper-V configuration surface. |
| GPU-P | **Support** (`read` for inventory, `provision` for attach) | Documented cmdlets (V), hardware-backed isolation (V), and Server 2025 live migration makes it worth managing. Gate on the GPU support list; verify on a scratch VM with real hardware first. |
| GPU DDA | **Support behind the extra gate**, after GPU-P | Cmdlets are documented (V), but the restrictions and `-Force` risk are real (V). Record the VM restrictions in errors. |
| Serial COM to pipe | **Support** configuration (`provision`) | Two documented parameters, no credentials (V). Reading the pipe is a separate feature and not part of this decision. |
| Whole PCIe / USB controller | **Document only** | Microsoft supports only GPU and NVMe classes under DDA (V). A USB controller is vendor-dependent and can strand host input devices. Allow it only through the same gate as GPU DDA, and only after a human names the device. |
| USB over IP | **Document only** | Third-party host service with a persistent bind and an open TCP port, outside the native library (V). Not proven for Hyper-V guests. |

## Open items to close before any code

1. Read MS-RDPEWA 3.0 (PDF or diff) and record what changed since 2.0.
2. Run `Get-Help Set-VM -Parameter EnhancedSessionTransportType` and an actual HvSocket enhanced-session connect on a scratch guest to learn the legal values; the documentation page does not list the parameter.
3. Try usbipd-win with a Windows guest client on a scratch VM to settle "does it work for Hyper-V guests".
4. Read a Microsoft WMI page for any DDA or GPU class before naming one in code.
5. Confirm GPU-P support on a Windows 11 client host from a Microsoft page, or leave it unsupported.

## Sources

Read this session (V):
- https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/plan/plan-for-deploying-devices-using-discrete-device-assignment
- https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/deploy/deploying-graphics-devices-using-dda
- https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/gpu-partitioning
- https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/learn-more/use-local-resources-on-hyper-v-virtual-machine-with-vmconnect (redirected to the use-local-resources-virtual-machine-connection page)
- https://learn.microsoft.com/en-us/powershell/module/hyper-v/set-vm (Server 2025 moniker)
- https://learn.microsoft.com/en-us/powershell/module/hyper-v/set-vmhost
- https://learn.microsoft.com/en-us/powershell/module/hyper-v/set-vmcomport
- https://learn.microsoft.com/en-us/powershell/module/hyper-v/add-vmgpupartitionadapter
- https://learn.microsoft.com/en-us/powershell/module/hyper-v/add-vmharddiskdrive
- https://learn.microsoft.com/en-us/azure/virtual-desktop/redirection-configure-webauthn
- https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpewa/
- https://learn.microsoft.com/en-us/windows/wsl/connect-usb
- https://github.com/dorssel/usbipd-win
- Live host, read-only: `Get-Command -Module Hyper-V`, `Get-Command Set-VM`, `Get-Command Add-VMHardDiskDrive`, `Get-VMHost`, `Get-Help Set-VM -Parameter EnhancedSessionTransportType` (no values returned).

Not read, used only as a pointer (U): the Tech Community GPU partitioning posts and TechTarget article from a search, the Unit 42 WebAuthn write-up, and the usbipd-win FAQ page (fetch returned the wiki home page only).
