# Sources

Written 2026-12-06. The specification and documentation sources hyperward relies on, with what is known about how each was read.
Nothing here was re-read for this file: every entry is taken from the document that recorded the reading (named in the Where
recorded column), and where that document does not say how a page was read, this file says so rather than guessing. Rows in
`ROADMAP.md` cite this file. `primarysource` refs such as `openspecs:MS-RDPEWA§2.1` are the form the MCP tools take.

Three kinds of reading, and what each is worth:

- **Served by `primarysource` and read by ref.** The text came from a local index through `openspecs_read` (or another
  `primarysource` tool) and can be re-read the same way. These are the only sources whose wording a row may rely on.
- **Web-read.** Fetched from the web by a session's fetch tool. The research documents mark such pages "fetched" or "read"
  (**V**) but none records whether the tool returned the raw page or a summary of it. The workspace rule (bootkit's
  `src.recheck`) is that a web fetch is summarised until it is re-read raw, so every web-read source below is **summarised until
  rechecked**. Row `src.recheck-learn` in `ROADMAP.md` is that recheck.
- **Local or repository.** A file on disk, a sibling repository, a live WMI introspection of the machine that wrote the code.
  Read directly, but it describes one machine or one commit, and is dated.

## Served by primarysource and read

| Source | Refs read (and date) | Used for | Where recorded | Caveat |
|---|---|---|---|---|
| [MS-RDPEWA] WebAuthn Virtual Channel Extension | `openspecs:MS-RDPEWA` §1.3, §1.4, §1.5, §1.7, §2.1, §2.2.1, §6 (2026-12-04) | Channel name `WebAuthN_Channel`, reliable in-order transport, command numbers (5 to 9, 12), 24H2 and Server 2025 gating | `docs/plan.md` "What the passkey question turned up"; `docs/research/rdp-over-hvsocket.md` | §7 (change tracking) not read, so the March 2026 revision date stays reported. The table spells command 9 two ways; the wire value is the identity. |
| [MS-RDPEDYC] Dynamic Virtual Channel Extension | `openspecs:MS-RDPEDYC` §1.3.1, §1.3.3.1, §2.1, §2.2.2.1, §3.3.3.2 (2026-12-04) | How a DVC is opened (DYNVC_CREATE_REQ and RSP), carried in `DRDYNVC` | `docs/research/rdp-over-hvsocket.md` | Outline read; other sections not. |
| [MS-RDPBCGR] Basic Connectivity and Graphics Remoting | `openspecs:MS-RDPBCGR` §1.3.1.1, §2.2.1.1, §2.2.1.1.1, §2.2.1.2.1, §2.2.1.2.2, §3.2.5.3.2, §3.3.5.3.1, §3.3.5.3.2, §5.4.2.1, §5.4.5.1, §5.4.5.2 (2026-12-04) | X.224 negotiation, security protocol flags, licensing phase | `docs/research/rdp-over-hvsocket.md` | Read for the lab probe and the research only; no hyperward code implements RDP (the codec is `rdpkit`). |
| [MS-RDPEPS] Pre-Connection PDU | `openspecs:MS-RDPEPS` §1.3, §1.6, §2.1, §2.2.1.1, §2.2.1.2, §3.1.5.2, §3.2.5.1, §5.1, §6 notes 1 to 10 (2026-12-04) | The pre-connection PDU and the Hyper-V blob, route A | `docs/research/rdp-over-hvsocket.md`; `scripts/lab/rdp_probe.py` | The service id for a Windows guest is documented nowhere read. |
| [MS-CSSP], [MS-RDPELE] | `openspecs:MS-CSSP` §1.3, §2.1; `openspecs:MS-RDPELE` §1.3, §3.2.5.3 (2026-12-04) | NLA and licensing background for the same research | `docs/research/rdp-over-hvsocket.md` | Background only. |
| [MS-VHDX] and [MS-DTYP] | `openspecs:MS-VHDX` §2.2.2, §2.2.3.2, §2.6.2.3, §2.6.2.6, §2.6.2.6.3; `openspecs:MS-DTYP` §2.3.4.3 (2026-12-04) | Header GUIDs, virtual disk id, parent locator keys, string form of a GUID | `docs/research/vhdx-guid-and-parent-locator.md` | MS-VHDX does not state the byte order of a GUID in binary form (open owner decision D13). |
| [MS-KPS] Key Protection Service | `openspecs:MS-KPS` §1, §2, §3 to §9 (2026-12-04; first pass saw 51 of 94 pages, the rest after the sync) | Whether the Host Guardian Service documents a Hyper-V key protector interface | `docs/provision-design.md` (the 2026-12-04 bullets) | Defines an HTTP service, not a Hyper-V WMI interface: it settles nothing about `NewByGuardians`. |
| [MS-HGSA] Host Guardian Service: Attestation | `openspecs:MS-HGSA` (113 of 113 pages indexed, 2026-12-04) | Same question | `docs/provision-design.md` | Says nothing about `ModifySecuritySettings`, `TpmEnabled` or a protector-before-TPM order. |
| [MS-WMI], [MS-WMIO], [MS-DCOM] | `openspecs:MS-WMI` §1.3, §2 up to 2.2.13.1 first, the remainder after the sync; [MS-WMIO] outline; [MS-DCOM] 177 of 177 (2026-12-04) | The binary DCOM encoding of objects and `uint8[]` | `docs/provision-design.md` | They define the wire encoding of the remote protocol; they do not mention the text form Hyper-V accepts for an embedded instance, so row `wmi.embedded-cimxml` stays open. |
| [MS-ERREF] | `openspecs:MS-ERREF` §2.1.1 seen in a search (2026-12-04) | Search hit only (`FVE_E_PROTECTOR_EXISTS`, unrelated) | `docs/provision-design.md` | Not read for hyperward's error mapping. |
| [MS-HVRS], [MS-RSVD], [MS-VSOD], [MS-HRL] | Indexed pages searched for `protector` and `TPM`, no match (2026-12-04) | Negative result only | `docs/provision-design.md` | A search result, not a reading of the documents. |
| [MS-VMMP] Hyper-V Management Protocol | **Not published**: absent from the `primarysource` catalogue (a complete catalogue) and a 404 at its Learn address (2026-12-04) | Would have anchored the Hyper-V WMI methods | `docs/plan.md`; `docs/provision-design.md` | This is why Hyper-V WMI behaviour rests on Learn pages and one machine (below). Owner decision D22 asks whether to sync about 6000 more pages. |
| USB-IF CCID 1.1 (`usb` collection) | Present in `primarysource` (2026-12-02) | Citing the smart card reader class in the devices matrix | `docs/research/devices-matrix.md` | The same note found no FIDO or HID class document in that corpus. |

## Web-read (summarised until rechecked)

All Hyper-V WMI v2 reference pages are under `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/`. They were first read
by web fetch on 2026-12-02 to 2026-12-06, and re-read raw on 2026-12-13 ("Raw re-read of the Hyper-V WMI v2 pages" below), so
the `hyperv_v2` rows of this table are no longer summarised. The other rows are.

| Source | What was read | Where recorded | Caveat |
|---|---|---|---|
| Hyper-V WMI v2 method pages: `definesystem-`, `modifyresourcesettings-`, `modifysystemsettings-`, `destroysystem-`, `addresourcesettings-`, `removeresourcesettings-`, `getvirtualsystemthumbnailimage-`, `exportsystemdefinition-`, `importsystemdefinition-`, `realizeplannedsystem-`, `modifyservicesettings-` `msvm-virtualsystemmanagementservice`; `createvirtualharddisk-msvm-imagemanagementservice`; `definesystem-` and `destroysystem-msvm-virtualethernetswitchmanagementservice`; `msvm-securityservice-modifysecuritysettings`, `-getkeyprotector`, `-setkeyprotector`, `-restorelastknowngoodkeyprotector` | Method signatures, return-value tables, parameter types (the pages tagged P1 to P22 in the desk check) | `docs/wmi-desk-verification.md` ("Pages used"); `docs/research/wmi-disks-and-adapters.md` (W1 to W9) | A page is documentation, not behaviour: "match" in the desk check means the code agrees with the page. 41 rows stay unconfirmed. |
| Hyper-V WMI v2 class pages: `msvm-virtualsystemsettingdata`, `-memorysettingdata`, `-processorsettingdata`, `-securitysettingdata`, `-ethernetportallocationsettingdata`, `-syntheticethernetportsettingdata`, `-emulatedethernetportsettingdata` and `-emulatedethernetport` (read 2026-12-05), `-virtualethernetswitchsettingdata`, `-virtualethernetswitch`, `-externalethernetport`, `-guestnetworkadapterconfiguration` and `-settingdatacomponent` (read 2026-12-06), `-storageallocationsettingdata`, `-virtualharddisksettingdata`, `-concretejob`, `-computersystem`, `-plannedcomputersystem`, `-resourcepool`, `-virtualsystemmanagementservicesettingdata`, `-virtualsystemexportsettingdata` | Property names, types, key marks, the `ResourceSubType` strings | `docs/wmi-desk-verification.md` (P9 to P38) | The `ResourceSubType` string for the emulated port conflicts between P35 and P25 (row `wmi.legacy-subtype`). P30 marks `InstanceID` "always Null" while the code looks jobs up by it (row `wmi.job-semantics`). |
| `querying-networking-objects` (Microsoft's C# sample, P34) and Windows-classic-samples `CreateSwitch.cs`, `ConnectVmToSwitch.cs` (raw GitHub files, 2026-12-04) | How `Parent` and `HostResource` are written and read | `docs/wmi-desk-verification.md` "Object-path rows" | The raw sample files are the closest thing to a raw read; they show a form, not that the provider accepts a hand-written key. |
| Archived Microsoft blog posts (B1 to B3: attaching a VHD, adding a network adapter, connecting an adapter to a switch, v2 namespace, PowerShell) | The disk and adapter WMI sequences | `docs/research/wmi-disks-and-adapters.md`; `docs/wmi-desk-verification.md` | 2013 PowerShell, secondary. |
| Learn: should-i-create-a-generation-1-or-2-virtual-machine (G1) and the `Add-VMNetworkAdapter` cmdlet page (C1), 2026-12-05 | PXE with a legacy adapter is generation 1 only; `-IsLegacy` | `docs/wmi-desk-verification.md` | PowerShell and planning pages, not WMI. |
| Learn: `hgsclientwmi` pages (`MSFT_HgsGuardian.NewByGenerateCertificates`, `MSFT_HgsKeyProtector.NewByGuardians`) | The HGS key protector route | `docs/provision-design.md` | Recorded "as named in the task brief"; the pages were **not re-read** in the pass that wrote `HgsWmiClient`. |
| Learn: Hyper-V sockets, enhanced session, `Set-VM -EnhancedSessionTransportType`, GPU-P, USB and device pages | Platform facts for the research notes | `docs/research/rdp-client-evaluation.md`, `usb-and-devices.md`, `rdp-over-hvsocket.md`, `devices-matrix.md` | The Hyper-V socket service id for a Windows guest is not documented where looked. |
| Learn: MS-RDPEWA, MS-RDPEUSB, MS-RDPEDYC landing pages (revision numbers) | Revisions: RDPEWA 3.0 (2026-03-30), RDPEUSB 19.0, RDPEDYC 21.0 | `docs/research/rdp-client-evaluation.md` | MS-RDPEUSB and MS-RDPECLIP were not read through `primarysource`, so claims about them stay reported. |
| Linux: lkddb and kernelconfig listings and Debian Kconfig for `HYPERV_VSOCKETS` / `hv_sock`; Microsoft's Linux Integration Services page; distro package pages; a Launchpad bug (Ubuntu loads `hv_sock` via `/etc/modules`) | Whether a Linux guest can host a vsock agent | `docs/research/linux-guests.md` | Per-distro `=m` or `=y` state is **open for every distro** (no source states it). |
| FreeRDP (`rdpewa.h`, 3.25.0 release), IronRDP, Unit 42 write-up of the WebAuthn channel | Who implements MS-RDPEWA; the wrongly named channel | `docs/research/rdp-client-evaluation.md`; `docs/plan.md` | Secondary. The Unit 42 name `Microsoft::Windows::RDP.Webauthn` appears nowhere in the specification pages read. |
| ~~jscarle/HyperV.NET `VMMS.internal.cs`, `VMMS.public.cs` (MIT)~~ **withdrawn 2026-12-10, not a primary source** | Was cited as a secondary account of the TPM key protector order | `docs/provision-design.md` (the 2026-12-04 bullet still names it, marked) | The owner's rule is primary sources only, so nothing in this repository rests on it. The order it described was tried on a host on 2026-12-10 and did not work, so it is not relied on. |
| Microsoft's own WMI libraries, read raw from the repositories (2026-12-10): `microsoft/openvmm` `petri/src/vm/hyperv/hyperv.psm1` (`New-CustomVM`, the TPM block, and the `SecureBootTemplateId` property it passes to `DefineSystem`) and `microsoft/wmi` `pkg/virtualization/core/security/service/securityservice.go` (`SetKey`) | What Microsoft's code does for a TPM and a secure boot template | `docs/real-host-verification.md` "The TPM and secure boot probes on a host (2026-12-10)"; `docs/provision-design.md` | `petri` sets `TpmEnabled` on the VM's associated `Msvm_SecuritySettingData` and calls `ModifySecuritySettings` with it, with **no** key protector call at all, and passes `SecureBootTemplateId` to `DefineSystem`. `microsoft/wmi`'s `SetKey` builds a `SetKeyProtector` parameter list and then overwrites it with a second list of one parameter named `KeyProtector` carrying the same embedded instance, which does not match the method's documented signature (`SecuritySettingData` plus `KeyProtector`). Neither is a fix for the crash, and `microsoft/wmi` is not a second witness of the order. |
| Learn: `Set-VMSecurity`, `Set-VMKeyProtector`, `Set-VMFirmware`, `Get-VMFirmware` cmdlet pages (2026-12-10) | What the Hyper-V cmdlets accept for the TPM and the secure boot template | `docs/real-host-verification.md` "The TPM and secure boot probes on a host (2026-12-10)" | `Set-VMSecurity` has **no** `-TpmEnabled` parameter on this host (only `-EncryptStateAndVmMigrationTraffic` and `-VirtualizationBasedSecurityOptOut`), so no documented cmdlet turns a TPM on. `Set-VMFirmware -SecureBootTemplate` takes a word and refuses a GUID; `-SecureBootTemplateId` takes the GUID. |
| Learn: `Msvm_SecurityService.ModifySecuritySettings` re-read raw (2026-12-10, `updated_at` 2021-01-07) | The signature and the return values | `docs/real-host-verification.md` "The TPM and secure boot probes on a host (2026-12-10)" | The page documents one parameter, `SecuritySettingData` (a string), and one output, `CIM_ConcreteJob`; the return table is the usual 0, 1, 2, 3, 4, 5, 6, 4096 and the two reserved ranges. It says nothing about what the embedded instance must carry. |
| The Hyper-V network boot research note (generation 1 vs 2 network boot, boot order in the WMI v2 provider, lab network) | The boot settings came from it | `D:\code\pxekit\docs\research\hyperv-network-boot.md` (another repository, **not read for this file**; its own sources are unknown here) | Cited by `docs/plan.md` and `docs/provision-design.md`; the pxekit repository is local only (D24). |

## Local and repository sources

| Source | Status | Where recorded |
|---|---|---|
| Live WMI introspection of the author's machine (class metadata of `Msvm_SecurityService`, `MSFT_HgsGuardian`, `Msvm_SecuritySettingData`; `Mi.dll`) | One machine (`Mi.dll` 10.0.26100.1 is the build `D:\code\CimSharp\docs\sources.md` records); read-only | `docs/provision-design.md`; `docs/wmi-desk-verification.md`; `nativecim/docs/design.md` |
| The same machine's HGS store and the TPM probes of 2026-12-10: `root\Microsoft\Windows\Hgs` (`MSFT_HgsGuardian` with one guardian named `UntrustedGuardian`, `MSFT_HgsKeyProtector` with `NewByGuardians`, `Grant`, `Revoke`, `ConvertToByRawBytes`), `Cert:\LocalMachine\Shielded VM Local Certificates` | One machine, Windows 11 build 26300 (`UBR` 9974), `vmms.exe` file version 10.0.26100.8115 | `docs/real-host-verification.md` "The TPM and secure boot probes on a host (2026-12-10)" | The certificates and the guardian are host state that outlives the probe VMs; they were left in place. |
| `mi.h` from the Windows SDK 10.0.26100.0 | Local header, not served by any `primarysource` collection; the pin (version and hash) is recorded in `D:\code\CimSharp\docs\sources.md`, not here | `nativecim/docs/design.md` |
| Phase 0 spikes and the real-host runs on the author's machine | The only runs on Hyper-V: list, power, checkpoints, one throwaway VM's DefineSystem, ModifyResourceSettings and DestroySystem, guest processes over a Hyper-V socket, the broker for reads | `docs/phase0.md` |
| `vhdkit-cli` contract (`vhdkit-cli inspect --max-bytes N --max-entries N <path>`, one JSON line, exit codes) | The sibling Rust repository `vhdkit` (local branch `vhdkit-cli`, commit `f2b7501` for the 2026-12-02 run; commit `21e5fc8` for the 2026-12-04 audit). Five tests ran against the real binary on images vhdkit's own builder wrote, **not** on a Hyper-V-made VHDX | `docs/phase0.md` "CliVhdInspector"; `docs/research/vhdx-guid-and-parent-locator.md`; `tests/HyperWard.Core.Tests/RealVhdkitCliTests.cs` |
| `rdpkit` repository (`D:\code\rdpkit`, private `b1tninja-labs/rdpkit`): its `PLAN.md`, `ROADMAP.md`, `docs/notes/hyperv-transport.md` | Summarised in `docs/plan.md` workstream C; the transport note was **not read** by the session that wrote `docs/research/rdp-over-hvsocket.md` | `docs/plan.md`; `docs/research/rdp-over-hvsocket.md` |
| `pxekit` (`D:\code\pxekit`, local only) | A scaffold; `docs/research/hyperv-network-boot.md` is its research | `docs/plan.md` |
| `CimSharp` (`D:\code\CimSharp`, private `b1tninja-labs/CimSharp`) | The renamed `nativecim`; the in-tree `nativecim/` is its mechanism-only copy | `nativecim/README.md`; `D:\code\CimSharp\PLAN.md` |

## Not read, and not in any corpus

| Source | Where it would be | Status |
|---|---|---|
| [MS-VMMP] | Learn open specifications | Not published (above). |
| DMTF DSP0004, DSP0200, DSP0201 | dmtf.org | Not in any `primarysource` collection (`D:\code\CimSharp\docs\sources.md` records the same gap). The hand-written CIM-XML for `BootOrder` and for the export settings follows the shape `MI_XML` produces and Microsoft's pages describe, not a DSP0201 reading. |
| Microsoft Learn `windows/win32/hyperv_v2` as a corpus | learn.microsoft.com | `primarysource`'s `msdocs` collection holds only some of these pages (the table under "Raw re-read" says which), and no method page of the management services. |
| Microsoft Learn "Management Infrastructure" reference | learn.microsoft.com | Same gap as CimSharp's `src.learn-mi`. |
| MS-RDPEUSB and MS-RDPECLIP | Open specifications | Not read in the 2026-12-04 pass (sync of about 6000 more pages, D22). |
| CTAP2 and WebAuthn Level 3 for the passkey redirection payload | `fido` and `w3c` collections now exist | Not read for hyperward; the redirection is a payload hyperward never parses. |
| RFCs | `rfc_*` tools | **No RFC is a spine of this project**, so there is no `docs/rfc-map.md`. RFC 4122 is named only through MS-DTYP §2.3.4.3 and was not read here. |

## What was read raw

Raw means the page text itself, not a summary of it. Here that is only: the `openspecs` pages in the first table (read by
ref from the local index), the raw GitHub files of the Windows-classic-samples (2026-12-04), the repository files, the live
WMI class metadata of one machine, and the `hyperv_v2` pages re-read on 2026-12-13 (below). The rest of "Web-read" (blogs,
cmdlet and planning pages, `hgsclientwmi`, research-note pages) was not re-read and stays summarised unless its row says raw.

## Raw re-read of the Hyper-V WMI v2 pages (2026-12-13)

**How they were read.** Each page was fetched from `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/<page>` with
`curl` and the header `Accept: text/markdown`, which makes Learn itself answer with the page as Markdown (HTTP 200,
`text/markdown`, no redirect). A second pass the same day returned identical bytes for all 43. No model was between the server and the file. The sha256 is of the response bytes as saved; the
copies are not committed (Microsoft's terms of use). `updated_at` is the value in the page's own front matter. It predates
2026-12-02 on every page, so none reports a change since the first reading.

**The `msdocs` column.** `primarysource` held a copy of some pages, retrieved 2026-12-06; its sha256 (from `msdocs_info`) is
given beside today's. Each has the same `updated_at` as today's fetch, but only the emulated port setting page has the same
bytes. Why the others differ was not determined.

| Page | `updated_at` | Bytes | sha256, fetched 2026-12-13 | `msdocs` sha256, retrieved 2026-12-06 |
|---|---|---|---|---|
| `definesystem-msvm-virtualsystemmanagementservice` | 2021-01-07 | 3829 | `99ba666290e8b4927734ea1ae4940465e71c77c14295f71d46b4b5bbea4c17b2` |  |
| `modifyresourcesettings-msvm-virtualsystemmanagementservice` | 2021-04-27 | 2686 | `79782356c6af45c3d31b8b3ace76501b3823175f103e43c293ba89eda2de73e5` |  |
| `modifysystemsettings-msvm-virtualsystemmanagementservice` | 2021-01-07 | 2052 | `f2acdfc86b5b83b26347e170a85d5fc822e498d7eafc8e8a62c2e7f1d22d5386` |  |
| `destroysystem-msvm-virtualsystemmanagementservice` | 2021-01-07 | 4238 | `a4f40072af78e10be679dfb1d253ace892ee14521950d9b1009dee33399802bb` |  |
| `addresourcesettings-msvm-virtualsystemmanagementservice` | 2021-01-07 | 2727 | `7a416b8cf1c47731f84572266a4655f9b84a8a120a7167e2d691ec4eb48c4455` |  |
| `removeresourcesettings-msvm-virtualsystemmanagementservice` | 2021-01-07 | 2168 | `bfbfaada3eefc21eedfea8f19eb95b6579b9064f21d417053cc2595187fdf7cf` |  |
| `getvirtualsystemthumbnailimage-msvm-virtualsystemmanagementservice` | 2021-01-07 | 12806 | `72774954b3473f7d6ebdf2d5a4b3aaa4cec3c91d0c50ab8fb16be2a87c86d7c4` |  |
| `exportsystemdefinition-msvm-virtualsystemmanagementservice` | 2021-01-07 | 3023 | `85073decd568c1d6fe90fc7ec7b1d5f8cc056201c42ed4edc693e9aa7e049358` |  |
| `importsystemdefinition-msvm-virtualsystemmanagementservice` | 2021-01-07 | 3408 | `1b54d5b289e16720eb1adad4cd9591e05f1085719714f0d4fbd0479cb3a17e1f` |  |
| `realizeplannedsystem-msvm-virtualsystemmanagementservice` | 2021-01-07 | 4849 | `9786a3a8a4ae26de8ed1e86d0d49d5cb33a207c65b203c4e753eb5663703f09b` |  |
| `modifyservicesettings-msvm-virtualsystemmanagementservice` | 2021-04-27 | 2447 | `993471c7a89a6463973f924a75efd5e1b651971d6e0c9fc12b12838602f9d44a` |  |
| `createvirtualharddisk-msvm-imagemanagementservice` | 2021-01-07 | 2093 | `86e98afb38e550cc6d10040dd774d3a29f089d5b6959fdc4cd514c2d32eb5878` |  |
| `definesystem-msvm-virtualethernetswitchmanagementservice` | 2021-01-07 | 2760 | `f042b8f1301c226d39110ffd3cea800d4d443f2811e081a376e9ae32630e17f5` |  |
| `destroysystem-msvm-virtualethernetswitchmanagementservice` | 2021-01-07 | 1776 | `692f4387167ea875b603f22537b305696b91e6c09ecf415ba84fcc4882419389` |  |
| `msvm-securityservice-modifysecuritysettings` | 2021-01-07 | 1701 | `3ced89f3748badecbd8438e2dc1ba828ed59f8eb457952fcc565a9c05643b1b0` | `660441d22296c62965f963af677196a3ecb8bfdfb2aff58bcad6c9b1589b7f6c` |
| `msvm-securityservice-getkeyprotector` | 2021-01-07 | 1763 | `99664c1d45e33405b2a7d7b8faac4b631a2d8ee8f0eb65ba830b52cbd205c8ca` | `452053288e5170e3c2f188c80c59133de6eaa9225c912b81f396c387488922e4` |
| `msvm-securityservice-setkeyprotector` | 2021-04-27 | 2071 | `16f1650a7d90a42f2e594091c552a16b2f7505d28474523301aa4e8ceae285f7` | `e5552ac5fd6faf47c89ddfadba72934dd7a6c92e89369195292760bdd66285f9` |
| `msvm-securityservice-restorelastknowngoodkeyprotector` | 2021-01-07 | 1964 | `41e67e90670e90b0f95f8cf6f77f9cf465e276b285a8f611e1d5672a6cf2e8c8` |  |
| `msvm-securityservice` | 2021-01-07 | 2109 | `9a57b940ee7fa4878c713d63438ca8edcd9cf5190f439651a57c21b5f9626b69` | `95cbce27c6ff0ef27c685885a1412f3e7e98a5743e59dfccbb6f324a6762ca03` |
| `msvm-virtualsystemsettingdata` | 2021-01-07 | 25727 | `296c4838a75f185ebd4d80917d9d883c9a188594cb2303d728f5bbd4ef7779b3` | `cbdfac0077fbc87faf18fa7ca4e2114802fb2f62816a82f9c50f1303e69613c9` |
| `msvm-memorysettingdata` | 2024-01-03 | 14580 | `951e54ee33786bec35c8a26c7b73b76057afcffb5aac0d15a26a11ab3733b64b` | `56c0298440fbd0d5aa7c9b1c08c2c2a9e17e8622dc613ba9a024464803d6dd38` |
| `msvm-processorsettingdata` | 2021-01-07 | 12658 | `b2d775d4fed28c42c3ca3fa20ea855e747fa53573b6f22414e0814120ce53f20` | `0ca0dc1e2a9b385996a622e795373de4c3dffc929142f306170f68d6d4ac5353` |
| `msvm-securitysettingdata` | 2021-01-07 | 3258 | `a37fb7e1eb38e35b49abe3ec988d31fb8dfacac5f277ab0302b6eae3c247d3ad` | `2f1e45516489050d941d82085891848f4593e30f854b2f49df114c007608c8ed` |
| `msvm-ethernetportallocationsettingdata` | 2021-01-07 | 13087 | `0a6dca34e8aab8790e04ada57ab9605eddd3a2470f84a303efac420359c5402c` | `1312be8ff985d7836ba81a242bfded54092b88de760b922f1cbb6f8ec0dc4366` |
| `msvm-syntheticethernetportsettingdata` | 2021-01-07 | 13145 | `39460911ac33eca14b4bcb359e9b0f328d429c3bcd72eb08dff669ff61cd7616` | `7bcf0822e972da303b2071b9d0678796ca3b6bad20e49de04b22f6974f798957` |
| `msvm-emulatedethernetportsettingdata` | 2025-06-14 | 13652 | `ec1c13777f8ba808ea81c1e071d7c74a6a111b948b55e23474b6e0f0038ab236` | same |
| `msvm-emulatedethernetport` | 2021-01-07 | 25839 | `9ec8f48a87c6e1130831b4a95a8bec5e9a28ca62332c03db7d156edfbbd6c99d` |  |
| `msvm-virtualethernetswitchsettingdata` | 2021-01-07 | 11127 | `fd895f93c5f8c02b070d38bdcc084688f37e0ed1c8b74051e8f53a1d879a8e28` |  |
| `msvm-virtualethernetswitch` | 2021-01-07 | 16249 | `4ac6fbd89c89615604658a7743ef2f6ea3a5327961c6eeaf2187029b90460ebb` | `709edca416531d7d70ca55e2d57a774e493011c7d67d50d04335e6b8d64066ec` |
| `msvm-externalethernetport` | 2021-01-07 | 27209 | `8f044e8fa7ee76b264315d7d398559517e05eee4b7fc9599aeec795419a58dca` | `cc6d879c1eef0c12a931f5075bf5624a100355d2b4930ac53635e8987f605f71` |
| `msvm-guestnetworkadapterconfiguration` | 2021-01-07 | 3872 | `ed2de7a1df1d69abbacef95e2f67f50f1883ae37edb5a480cd4ca0ce525a469f` |  |
| `msvm-settingdatacomponent` | 2021-01-07 | 2941 | `65c757bd5560ad2bd30e978d28301a1735fdc96153d93cfc308004573c5f94fb` |  |
| `msvm-storageallocationsettingdata` | 2021-01-07 | 21008 | `525daa7814d4d2daa409d5411ae42a81def0be03aee453dbec4f6639a1af9ca9` |  |
| `msvm-virtualharddisksettingdata` | 2021-01-07 | 7136 | `86990450f3211edf4e73a2a9a83f0c300eba1cc8f6b43aa801160fcff92b1fb9` |  |
| `msvm-concretejob` | 2025-06-14 | 24466 | `6d9ec6b6e3278fd0a680992c4e874cf050308d4db0b4e274bbff6418dfade353` | `a73527da5610f21bafdf11fd7c6fec68535b4f4bffe2d28c7eda3086862b62ab` |
| `msvm-computersystem` | 2021-08-25 | 30155 | `7a231b1bc4fe26a6656ff45bbc86d8f9c98bf071841bc70895bfbdbd7f4fb27f` | `7a06063c42dd4250605cb07f1519c72212fbb57068dc195c1d16aa1cf762c499` |
| `msvm-plannedcomputersystem` | 2021-01-07 | 21799 | `2a96711625a3d5b22b27a7dbd3c76b2598a31df0a6b72253a05f8dc45345cca5` |  |
| `msvm-resourcepool` | 2021-01-07 | 12636 | `f1052c6962cf244e79549ad4196be527e524d32e4fb7fdb06aed9db2a95fe763` |  |
| `msvm-virtualsystemmanagementservicesettingdata` | 2021-01-07 | 11841 | `0a7371ba8193ac4c95a921994a770507ddef923ed47ecb88959ed6746b277ccc` |  |
| `msvm-virtualsystemexportsettingdata` | 2021-01-07 | 9125 | `4364a89552801c28b82d7949566cdcd0d5db28db3433e5d9fb4b9c192e97d68c` |  |
| `msvm-resourceallocationsettingdata` | 2021-01-07 | 13821 | `b3f2aff19bd40a9b77f5b3c18fc79dad201ed808f9c6047fe5df5b0f4583d7d1` |  |
| `msvm-bootsourcesettingdata` | 2021-01-07 | 4495 | `a91a8aacbc93b9ebe4a9659a917866b62abd61333e332b6bd410b08623567240` | `6a91b41c751c61b8818d79e7e76034eac7a91d5a0294eae4a257deaf1dc25598` |
| `querying-networking-objects` | 2025-03-12 | 23047 | `08d45964e48abc31ccc6b7251b50d8493be61520880bce14e669ccaf377041b1` | `e4358d9d22c09cf849f3917bf585dcb5e6ff8ed8f792f9cac5e9e3b68287e8ae` |

The comparison of these pages with the desk check is in `docs/wmi-desk-verification.md` "Raw re-read and host records".

## Virtual DVD drives (2026-12-06)

The four Learn pages named here are in the raw re-read above. On 2026-12-06 everything in this section was read through a web fetch or `gh api`, none through `primarysource`, and none run: the Learn pages `msvm-storageallocationsettingdata`, `msvm-resourceallocationsettingdata`, `msvm-virtualsystemsettingdata` and `msvm-bootsourcesettingdata`; Microsoft's code in `microsoft/openvmm`, `microsoft/wmi` and `microsoft/Windows-classic-samples` (files and commits in `docs/wmi-desk-verification.md`). The ISO inspector's contract is `isokit`'s `src/bin/isokit.rs` (local sibling, commit `a3908d2`), and its output was compared with a build of that commit on a hand-made two-descriptor volume.

## Console input (2026-12-13)

Read raw from Microsoft Learn with `curl -H "Accept: text/markdown"` under `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/` (the last row is under `.../win32/inputdev/`), each answering 200 `text/markdown`; `primarysource`'s msdocs collection had none of them. The pages are not committed. The TypeScancodes page is `msvm-keyboard-typescancodes`, not `typescancodes-msvm-keyboard` (404).

| Page | updated_at | Bytes | sha256 |
|---|---|---|---|
| `msvm-keyboard` | 2022-08-04 | 20471 | `fb052b1c64396264cc4c2a479061be19c6dd9595a6f90ffa82b49e419ba5e801` |
| `msvm-syntheticmouse` | 2021-01-07 | 20533 | `6d055162a8cc00c0e0b5966022d4e4ebb631369b57804d038e077994cc46c735` |
| `msvm-videohead` | 2021-01-07 | 19769 | `8003aaeb5394c55d1a304c5287d1ac09fb2f9d651f376f309641f3ab9337c298` |
| `presskey-msvm-keyboard` | 2021-01-07 | 8952 | `33fb51e0d817b5268db2bc6666e9b5804f205a3359709cbdff2ea68940752979` |
| `releasekey-msvm-keyboard` | 2021-01-07 | 2173 | `4add5ba682322f59380fe71d83b201a3dac6ff19c0b2918e3174c55d40410a25` |
| `typekey-msvm-keyboard` | 2021-01-07 | 1939 | `e831bd816c52968a90e5c81fc3a0c7415d47d0f1bd795e66344759c93dce3b48` |
| `iskeypressed-msvm-keyboard` | 2021-01-07 | 2384 | `c426d11ae2722592289f2265ad7c72f77ccf17a28e8c7fcbe2d24e13b9206779` |
| `typetext-msvm-keyboard` | 2021-01-07 | 8875 | `bea6ec8729e8eac142df3fca5f5019ec307d477504e361f9cfca043ad45f2d88` |
| `typectrlaltdel-msvm-keyboard` | 2021-01-07 | 1648 | `733566b04f6a5ac147c55b68ccc1fe36632f3b8293172ac6a2498f4a5a0cd391` |
| `msvm-keyboard-typescancodes` | 2022-08-04 | 1790 | `d88e7495900b64e29e7648a3f58a51c8983c23b8d84b72054cfeb1db1a1f21eb` |
| `getbuttonstate-msvm-syntheticmouse` | 2021-04-27 | 2017 | `a358ce558ae8a3a38d142c98c78d2fa23f9b4a0608fa4df9e7d72f4848609625` |
| `setbuttonstate-msvm-syntheticmouse` | 2021-04-27 | 1979 | `e86f38dd5babec20c4c712a001e61b3fc7179a250e8f69cd6581bbb96a3c23fd` |
| `clickbutton-msvm-syntheticmouse` | 2021-01-07 | 13160 | `09c5df24f978b03b830ac1f42ec2d93e03d2684094bb5b176524c2a84743fdf7` |
| `setabsoluteposition-msvm-syntheticmouse` | 2021-01-07 | 2076 | `5654d34dc05371005eb7c1fd4a1a2a3145066139b0308716c09b7b665a1d58e7` |
| `setscrollposition-msvm-syntheticmouse` | 2021-01-07 | 1935 | `5c36e2b0b8fb4015942449ec97549c767b40def1a9807c897ca1ab8b17622658` |
| `virtual-key-codes` | 2025-10-17 | 10702 | `0fe0846f150c02c89c4f57a94e9a927bd13862b905b2a982a3d51d7302092cc7` |

What they say that the code relies on:

- Every method page lists the same codes: 0 success, 4096 job started, 32768 to 32778 failures. None of these methods has a `Job` output parameter (read with `Get-CimClass` on this host, read-only), so anything but 0 is a failure here.
- `TypeText`: at most 512 ASCII characters, or 256 to 512 Unicode characters depending on surrogate pairs; 1 means characters that could not be translated (reported as `INVALID_ARGUMENT`).
- `PressKey`, `ReleaseKey`, `TypeKey` take a virtual-key code; VK_SHIFT, VK_CONTROL and VK_MENU are mapped to the left keys. `TypeKey` is a press and a release.
- `TypeScancodes` takes `uint8[]`; no scan code set and no maximum is stated.
- `ClickButton`'s button index starts at 1; no page says which number is which button.
- `SetAbsolutePosition` takes `sint32` positions "in pixels"; the origin is not stated. `SetScrollPosition` takes a relative `sint32`; direction and units are not stated.

Read on this host with `Get-CimInstance` and `Get-CimAssociatedInstance` (nothing changed, nothing sent): a running VM's `Msvm_ComputerSystem` associates directly to one `Msvm_Keyboard`, one `Msvm_SyntheticMouse` (5 buttons) and one `Msvm_VideoHead`; a VM that is not running associates to none.
