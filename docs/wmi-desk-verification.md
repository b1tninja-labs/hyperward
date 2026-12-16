# WMI backend: desk verification against Microsoft's pages

Date read: **2026-12-03**. This is a **desk check only**. Nothing here was run on a Hyper-V host, and "match" means the code agrees with what a Microsoft page says, not that Hyper-V behaves so. Every operation in `src/HyperWard.Core/OpCatalog.cs` marked `written` stays `written`.

That is the state of 2026-12-03. Some rows below have since been settled by host runs: "Raw re-read and host records (2026-12-13)" lists which.

Result column: **match** (the page says what the code does), **mismatch** (the page says otherwise; the fix and its test are named), **unconfirmed** (no page settles it, or the pages conflict; the code is unchanged).

## Pages used

All under `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/` unless noted. Slugs are what follows that prefix.

| Tag | Slug |
| --- | --- |
| P1 | `definesystem-msvm-virtualsystemmanagementservice` |
| P2 | `modifyresourcesettings-msvm-virtualsystemmanagementservice` |
| P3 | `modifysystemsettings-msvm-virtualsystemmanagementservice` |
| P4 | `destroysystem-msvm-virtualsystemmanagementservice` |
| P5 | `addresourcesettings-msvm-virtualsystemmanagementservice` |
| P6 | `removeresourcesettings-msvm-virtualsystemmanagementservice` |
| P7 | `getvirtualsystemthumbnailimage-msvm-virtualsystemmanagementservice` |
| P8 | `exportsystemdefinition-msvm-virtualsystemmanagementservice` |
| P9 | `msvm-virtualsystemexportsettingdata` |
| P10 | `importsystemdefinition-msvm-virtualsystemmanagementservice` |
| P11 | `realizeplannedsystem-msvm-virtualsystemmanagementservice` |
| P12 | `createvirtualharddisk-msvm-imagemanagementservice` |
| P13 | `msvm-virtualharddisksettingdata` |
| P14 | `definesystem-msvm-virtualethernetswitchmanagementservice` |
| P15 | `destroysystem-msvm-virtualethernetswitchmanagementservice` |
| P16 | `modifyservicesettings-msvm-virtualsystemmanagementservice` |
| P17 | `msvm-virtualsystemmanagementservicesettingdata` |
| P18 | `msvm-virtualsystemsettingdata` |
| P19 | `msvm-memorysettingdata` |
| P20 | `msvm-processorsettingdata` |
| P21 | `msvm-securityservice-modifysecuritysettings` |
| P22 | `msvm-securityservice-getkeyprotector` |
| P23 | `msvm-securitysettingdata` |
| P24 | `msvm-ethernetportallocationsettingdata` |
| P25 | `msvm-syntheticethernetportsettingdata` |
| P26 | `msvm-virtualethernetswitchsettingdata` |
| P27 | `msvm-virtualethernetswitch` |
| P28 | `msvm-externalethernetport` |
| P29 | `msvm-storageallocationsettingdata` |
| P30 | `msvm-concretejob` |
| P31 | `msvm-computersystem` |
| P32 | `msvm-plannedcomputersystem` |
| P33 | `msvm-resourcepool` |
| P34 | `querying-networking-objects` (Microsoft's C# sample) |
| P35 | `msvm-emulatedethernetportsettingdata` (read 2026-12-05) |
| P36 | `msvm-emulatedethernetport` (read 2026-12-05) |
| G1 | `https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/plan/should-i-create-a-generation-1-or-2-virtual-machine-in-hyper-v` (read 2026-12-05) |
| C1 | `https://learn.microsoft.com/en-us/powershell/module/hyper-v/add-vmnetworkadapter` (read 2026-12-05) |
| P37 | `msvm-guestnetworkadapterconfiguration` (read 2026-12-06) |
| P38 | `msvm-settingdatacomponent` (read 2026-12-06) |
| B4 | `https://learn.microsoft.com/en-us/archive/blogs/taylorb/setting-guest-ip-addresses-from-the-host` (archived blog, PowerShell; read 2026-12-06) |
| B1 | `https://learn.microsoft.com/en-us/archive/blogs/taylorb/attaching-a-vhd-to-a-vm-using-the-hyper-v-wmi-v2-namespace` (archived 2013 blog, PowerShell) |
| B2 | `https://learn.microsoft.com/en-us/archive/blogs/taylorb/adding-a-network-adapter-to-a-vm-using-the-hyper-v-wmi-v2-namespace` |
| B3 | `https://learn.microsoft.com/en-us/archive/blogs/taylorb/connecting-a-vm-network-adapter-to-a-switch-using-the-hyper-v-wmi-v2-namespace` |

Pages `msvm-securityservice` (class page, to find the method slugs P21 and P22) and the older research note `docs/research/wmi-disks-and-adapters.md` (the same pages, read 2026-12-02) were also used.

## Shared mechanics (every op below goes through these)

| Element | Doc | Result | Note |
| --- | --- | --- | --- |
| Return value 0 done, 4096 job started, anything else an error | P1 to P8, P10 to P12, P14 to P16, P21, P22 | match | Every page repeats this. |
| Job state 7 Completed; 8 Terminated, 9 Killed, 10 Exception | P30 | match | `WaitForMethod` waits while the state is below 7 and fails at 8 or above. |
| Job `ErrorDescription` string | P30 | match | Used as the detail in the message. |
| Job `ErrorCode` run through the method's return-value table | P30 | unconfirmed | P30 calls it "a vendor-specific error code" (uint16). Feeding it to `MethodFailure` with the Management family (1 to 6) is a guess; only the description text is dependable. |
| Job state 11 (Service) treated as failure | P30 | unconfirmed | P30 describes 11 as a vendor-specific state for problem resolution, not a failure. `WaitForMethod` fails at any state of 8 or more. |
| Job found by `Msvm_ConcreteJob.InstanceID` | P30 | unconfirmed | P30 says `InstanceID` is "always set to Null" and marks `Name` as the key. The verified ops (power, checkpoints; `docs/phase0.md`) already look jobs up this way on a real host, so this is a defect in the page, not in the code. |
| Return-value families | P1 to P8, P10 to P12, P14 to P16, P21, P22 | match | After the fixes below. `WmiBackend.FamilyOf` now records the family of each method named by these pages. |

## Per operation

### get_vm_settings

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `Msvm_VirtualSystemSettingData`: `VirtualSystemSubType` (`Microsoft:Hyper-V:SubType:1/2`), `SecureBootEnabled` (boolean), `SecureBootTemplateId` (string), `EnhancedSessionTransportType` (uint16, 0 VMBus Pipe, 1 Hyper-V Socket) | P18 | match | Names, types and values agree. The transport property exists from Windows 10 1803. |
| `Msvm_MemorySettingData.VirtualQuantity` is megabytes (`byte * 2^20`), `Msvm_ProcessorSettingData.VirtualQuantity` is a core count | P19, P20 | match | |
| `Msvm_SecuritySettingData.TpmEnabled` | P23 | match | Windows 10 1703 or later. |
| `ASSOCIATORS OF {Msvm_VirtualSystemSettingData...} WHERE ResultClass = Msvm_MemorySettingData` | P19 (example) | match | The page's example uses this form from the realized setting. |
| Realized setting chosen by `InstanceID` equal to `Microsoft:<vm guid>` and device settings by that prefix plus a backslash | P18, P24 | unconfirmed | P18 says `InstanceID` is opaque. P18's own way to pick the realized setting is `VirtualSystemType = Microsoft:Hyper-V:System:Realized`, which `list_vms` (verified) uses. |
| `InstanceID`-keyed path text inside `ASSOCIATORS OF {...}` | none | unconfirmed | The page examples pass an object, not hand-written key text. |

### get_thumbnail

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `GetVirtualSystemThumbnailImage(TargetSystem REF, WidthPixels uint16, HeightPixels uint16, out ImageData uint8[])` | P7 | match | Names, types and RGB 565 output agree. |
| Return values 0, 4096, 32768 to 32778 | P7 | match | Default (32768) family. |
| `TargetSystem` is the realized `Msvm_VirtualSystemSettingData` | P7 | unconfirmed | The page's sample reaches the setting through `Msvm_SettingsDefineState`; the code uses the `InstanceID` match above. The page says it "may represent either the current instantiation ... or ... a snapshot". |
| `ImageData` is returned in the output (and on the job when 4096) | P7 | unconfirmed | The sample reads it from the output only. nativecim now decodes `MiType.UInt8Array` to `byte[]` (`MiInstance.cs`), so the old note about a missing decoder was stale and has been reworded. |
| Pixel byte order | P7 (VBScript sample) | unconfirmed | The sample reads little-endian (its multiplier is `&HFF`, which looks like a typo for 256). |

### create_vm

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `DefineSystem(SystemSettings string, ResourceSettings string[], ReferenceConfiguration REF, out ResultingSystem REF, out Job REF)` | P1 | match | Code sends `SystemSettings` only. |
| `DefineSystem` return values 0 to 4, 4096 | P1 | match | Management family. |
| `ElementName` up to 100 characters | P18 | match | |
| `VirtualSystemSubType` set at define time | P18 | unconfirmed | P18 lists it read-only. The spike (`docs/phase0.md`) defined a generation 2 VM this way. |
| `ModifyResourceSettings(ResourceSettings string[])`, `InstanceID` selects the setting | P2 | match | Whole queried instance is sent back with a changed `VirtualQuantity`, the same shape as P19's example. |
| `ModifyResourceSettings` return values 0 to 6, 4096 | P2 | match | Management family. |
| `ModifySystemSettings(SystemSettings string)`, "contains the modified aspects", `InstanceID` identifies the setting | P3 | match | Supports sending only `InstanceID` plus the changed properties. Return values 0 to 6, 4096. |
| `SecureBootEnabled`, `SecureBootTemplateId` are changed through the modify method | P18 | match | |
| `ModifySecuritySettings(SecuritySettingData string)`; return values 0 to 6, 4096 | P21 | match | Management family. |
| `GetKeyProtector(SecuritySettingData string, out KeyProtector uint8[])` | P22 | match | |
| `GetKeyProtector` return values | P22 | mismatch, fixed | Page lists 0, 4096, 32768 to 32778; code asked for the Management family. Now `FamilyOf("GetKeyProtector")`. |
| A key protector must exist before `TpmEnabled` can be set | P21, P23 | unconfirmed | Neither page says so; the code does it as the cmdlet does. Follow-up 2026-12-04: still no Microsoft page says so. The only evidence is a secondary one: the MIT-licensed HyperV.NET library sets `TpmEnabled` on the embedded setting, then `SetKeyProtector`, then `ModifySecuritySettings`, in one creation flow (see provision-design.md, TPM follow-up). Not a statement of a requirement. |
| TPM, re-read 2026-12-04: `SetKeyProtector(SecuritySettingData string, KeyProtector uint8[], out Job)`; return values 0, 4096, 32768 to 32778 | `msvm-securityservice-setkeyprotector` | unconfirmed | Signature documented, but the page defines no format for the blob and no way to make a new local protector, so a pure-WMI create is not implementable without guessing. The code keeps `Set-VMKeyProtector -NewLocalKeyProtector` for creation and does not call `SetKeyProtector`. Follow-up 2026-12-04: the blob is the `RawData` property (`uint8[]`) of the documented `MSFT_HgsKeyProtector` class (`root\Microsoft\Windows\Hgs`, HgsClientWmi), which has a documented static method `NewByGuardians` that creates one; Microsoft still publishes no byte layout. So a pure-WMI create exists in principle (`MSFT_HgsGuardian.NewByGenerateCertificates`, `MSFT_HgsKeyProtector.NewByGuardians`, `SetKeyProtector`), but that it equals what `-NewLocalKeyProtector` produces is unconfirmed. Status unchanged. Follow-up 2026-12-04 (openspecs): [MS-KPS] 1.1 and 2.2.2.3 to 2.2.2.14 define the HGS `Protector` XML (wrappings, transport-key and guardian signatures, base64 DER certificates), but nothing read says the `uint8[]` of `SetKeyProtector` or `RawData` is that structure or gives a build procedure; [MS-HGSA] is attestation only; [MS-KPS] sections 3 to 9, [MS-WMIO] and most of [MS-WMI] were not yet indexed. Status unchanged. Follow-up 2026-12-04 (openspecs, after the sync): [MS-KPS] 3.1.5.1.1.1, 3.1.5.1.1.3, 3.2.4.1, 3.2.5.1 (RollTransportKey: "owned by the original Owner, and Key Protection Service will be the Guardian"), sections 4 and 5.1 ("None") and Appendix B (section 7: Windows 10 v1703 and later; four footnotes, all "not supported earlier than 1803") were read: no mention of Hyper-V, vTPM, `Msvm_*`, `RawData`, `SetKeyProtector` or a local key protector, and no statement that the `Protector` XML is the `uint8[]` blob. Not addressed by the text, so the mapping stays unconfirmed. Status unchanged. |
| TPM: `RestoreLastKnownGoodKeyProtector(SecuritySettingData string, out Job)` | `msvm-securityservice-restorelastknowngoodkeyprotector` | unconfirmed | Restores a previous protector; cannot create one. Not called. |
| TPM: `TpmEnabled` set through `ModifySecuritySettings` | P21, P23 | unconfirmed | Method and property are documented; nothing says a protector must exist first or that `TpmEnabled` alone is enough. Unchanged. Follow-up 2026-12-04: live class metadata on this machine lists `ModifySecuritySettings(SecuritySettingData string In Required, Job Out)` and `TpmEnabled` on `Msvm_SecuritySettingData` carrying only `read` and `Required` qualifiers (no `write`), which is the usual listing for these classes. Secondary evidence (HyperV.NET, MIT) writes `TpmEnabled` through `ModifySecuritySettings`. Still unverified on a host. Openspecs check 2026-12-04: [MS-KPS] (sections 1 and 2) and [MS-HGSA] say nothing about `ModifySecuritySettings`, `TpmEnabled` or a protector-before-TPM ordering; [MS-WMIO] (object and array encoding) was not indexed and [MS-WMI] only partly (1.3 says its DCOM payload is serialised per [MS-WMIO]; the `ExecMethod` sections were not downloaded), so the serialisation rules are not confirmed by a spec. Status unchanged. Follow-up 2026-12-04 (openspecs, after the sync): still nothing on `ModifySecuritySettings`, `TpmEnabled` or ordering in [MS-KPS] and [MS-HGSA]. [MS-WMI] 3.1.4.3.22 and 3.2.4.2.5 and [MS-WMIO] 2.3.3, 2.2.71, 2.2.79, 2.2.82 were read: method inputs and outputs are instances of `__PARAMETERS` classes, embedded objects are a heap reference to an object block, arrays are a counted `Encoded-Array`, `uint8` is one octet. That is the binary DCOM encoding; neither spec mentions CIM-XML or WMI DTD text, so the text rule for embedded instances is not confirmed by a spec and rests on `phase0.md:141`. Status unchanged. |
| TPM, opt-in route `HYPERWARD_TPM_KEY_PROTECTOR=wmi`: `MSFT_HgsGuardian.NewByGenerateCertificates`, `MSFT_HgsKeyProtector.NewByGuardians` (output `RawData` uint8[]), then `SetKeyProtector` and `ModifySecuritySettings` | `hgsclientwmi` pages; jscarle/HyperV.NET `VMMS.internal.cs` | unconfirmed | Written, unverified on a host; equivalence to `Set-VMKeyProtector -NewLocalKeyProtector` unconfirmed. No longer blocked on nativecim (cdcbd72: `InvokeStatic`, `AddInstance`, `AddInstanceArray`): `HgsWmiClient` makes the calls, passing `AllowUntrustedRoot=true` and the guardian as embedded `Owner` and omitting `AllowExpired` and `Guardian[]` as HyperV.NET does, so which of those two the provider needs is unconfirmed. Tested without a host: the sequence through fakes, the WQL, the parameter sets (real mi.dll, read back through the snapshot) and the `RawData` reading; not tested: the native calls against the provider (none on this machine), that it accepts the embedded `Owner`, and that `RawData` decodes from a live output (see `provision-design.md`). Openspecs follow-up 2026-12-04: [MS-WMI] 3.1.4.3.22 says `strObjectPath` names "the class or instance that implements the method" and is silent on static methods; no spec read ([MS-KPS], [MS-HGSA], [MS-WMI], [MS-WMIO]) defines `MSFT_HgsKeyProtector`, `NewByGuardians` or which of `Owner`, `Guardian[]`, `AllowUntrustedRoot`, `AllowExpired` are required, so that question is unchanged (Learn page and HyperV.NET only). [MS-KPS] 1.1 gives owner and guardian vocabulary (at least one owner, zero or more guardians), consistent with `Owner` required and `Guardian[]` optional, an inference only. Status unchanged. |
| `DestroySystem(AffectedSystem REF)` for cleanup | P4 | match | Return values 0 to 5, 4096; page says the VM must be off or saved. |
| Generation 2 only for secure boot | P18 | match | |

### modify_vm

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| Memory, processors, secure boot, template, TPM | see create_vm | match | Same calls. |
| `EnhancedSessionTransportType` as uint16, 0 or 1 | P18 | match | |
| Changes only on an Off VM | none | unconfirmed | A policy choice of this backend, not a documented limit. |
| `NetworkBootPreferredProtocol` uint16, 4096 IPv4 and 4097 IPv6, read/write | P18 (2026-12-05 re-read) | match | Written through `ModifySystemSettings`. |
| `NetworkBootPreferredProtocol` is generation 2 only | P18 and the generation comparison page | unconfirmed | The WMI page names no generation; the refusal on generation 1 rests on the generation page (IPv4 and IPv6 network boot listed for generation 2). |
| `BootOrder` uint16[4], read/write, four values each set and distinct; 0 floppy, 1 CD-ROM, 2 IDE hard drive, 3 PXE boot, 4 SCSI hard drive, 5 to 65535 reserved | P18 | match | Pinned in `BootDevicesTests`. The core completes a partial request from the current order so the host always receives four distinct values. |
| `BootOrder` belongs to generation 1 (BIOS) | P18 and the pxekit research note | unconfirmed | The page does not say so; the generation 2 refusal rests on Microsoft's 2013 blog ("old properties such as BootOrder are not used by a generation 2 VM"). |
| `BootOrder` and `NetworkBootPreferredProtocol` changeable through `ModifySystemSettings` | P3, P18 | unconfirmed | The page says only "Read/write"; unlike `SecureBootTemplateId` it names no method. |
| Hand-written CIM-XML with `PROPERTY.ARRAY TYPE="uint16"` for `BootOrder` | none | unconfirmed | nativecim has no uint16-array writer. Form tested in `WmiDeskVerificationTests` only; whether Hyper-V accepts it is a host question. |
| `BootSourceOrder` string[] (generation 2): the strings and the method that writes it | P18 | unconfirmed, not implemented | The page defines neither. A generation 2 `boot_order` is `NOT_IMPLEMENTED`. |
| Boot order and protocol change only on an Off VM | none | unconfirmed | hyperward's rule, not a documented limit; measure the state matrix on a host. |
| `SecureBootTemplateId` ids for the words `microsoft_windows` and the like | none | unconfirmed | Not on any page; the code requires the host's ids in `HYPERWARD_SECURE_BOOT_TEMPLATES`. |

### get_host_settings

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `Msvm_VirtualSystemManagementServiceSettingData.EnhancedSessionModeEnabled` (boolean), `DefaultVirtualHardDiskPath` (string) | P17 | match | `EnhancedSessionModeEnabled` needs Windows 8.1 or later. |

### set_host_settings

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `ModifyServiceSettings(SettingData string)`, "modified aspects of the existing service" | P16 | match | Embedded `Msvm_VirtualSystemManagementServiceSettingData`; P17 says its properties are read-only except through this method. |
| `ModifyServiceSettings` return values | P16 | mismatch, fixed | Page lists 0, 4096, 32768 to 32778; code asked for the Management family. Now `FamilyOf("ModifyServiceSettings")`. |
| Embedded instance identified by `InstanceID` (`Microsoft:<host>`) | P17 | match | |
| Backend writes `false` when the patch names no value | P17 | unconfirmed | Not a page question. The core layer (`ConfigOperations.SetHost`) refuses an empty patch first, so only a caller that skips it could reach it. |

### create_vhd

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `CreateVirtualHardDisk(VirtualDiskSettingData string)` | P12 | match | |
| `Msvm_VirtualHardDiskSettingData`: `Type` (uint16: 2 Fixed, 3 Dynamic, 4 Differencing), `Format` (uint16: 2 VHD, 3 VHDX), `Path`, `ParentPath`, `MaxInternalSize` (uint64, bytes) | P13 | match | Pinned in `WmiDeskVerificationTests`. |
| `CreateVirtualHardDisk` return values | P12 | match | 0, 4096, 32768 to 32779. |
| 32779 meaning | P12 vs P10 | mismatch, fixed | P12 says 32779 is "File not found"; P10 says "File in Use". The code mapped every 32779 to "a file is in use" (InvalidState). Create now maps it to NotFound, import keeps InvalidState. |
| `MaxInternalSize` left out for a differencing disk | P13 | unconfirmed | The page does not say whether the child's size must be absent. |
| Hand-written embedded instance (types as written above) | P12, P13 | unconfirmed | The method takes an embedded instance; whether Hyper-V accepts this exact text is a host question. |
| Fixed and dynamic created as VHDX regardless of the path's extension | P13 | unconfirmed | Format 3 is VHDX; a `.vhd` path with Format 3 is not addressed. |

### list_vm_disks

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `ResourceType` 17 Disk Drive, 31 Logical Disk, 5 IDE Controller, 6 Parallel SCSI HBA | P29 | match | Pinned in `WmiDeskVerificationTests`. |
| Disk subtype `Microsoft:Hyper-V:Virtual Hard Disk` with `ResourceType` 31 | P29 | match | |
| Drive subtype `Microsoft:Hyper-V:Synthetic Disk Drive`, IDE controller subtype `Microsoft:Hyper-V:Emulated IDE Controller` | B1 | match | Only the archived blog quotes these; the reference pages do not. |
| `Parent`, `AddressOnParent` (string), `HostResource` (string[], first element used) | P29 | match | |
| `Access` values 0 Unknown, 1 Readable, 2 Writeable, 3 Read/Write Supported | P29 | match | |
| `ReadOnly` reported as `Access == 1` | P29 | unconfirmed | No page says how an attached read-only disk reads back. |
| The form `HostResource[0]` reads back in (plain path or object path) | P29, B1 | unconfirmed | B1 writes a plain path. |
| Slot counts 2 (IDE) and 64 (SCSI); IDE only on generation 1 | none | unconfirmed | Not on any page. |
| `Microsoft:Hyper-V:Synthetic DVD Drive` subtype | S3, S4 (2026-12-06) | match | Microsoft's code; no reference page spells it. |
| Drive settings are `Msvm_ResourceAllocationSettingData`, the disk in a drive `Msvm_StorageAllocationSettingData` | S3, S5 (2026-12-06) vs B1 | mismatch, fixed | The code read and added disk drives as storage settings. S3 reads drives from the resource class and S5 takes a drive's default from it; a comment in B1 calls the drive default a storage setting. Both classes are now read, and a drive is added as a resource setting. The first host run (`docs/real-host-verification.md`) failed at exactly this point; the fix has not been run there. |

### attach_vm_disk

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `AddResourceSettings(AffectedConfiguration REF, ResourceSettings string[], out ResultingResourceSettings REF[], out Job REF)` | P5 | match | One embedded setting per string, as sent. |
| `AddResourceSettings` return values 0 to 4, 4096 | P5 | match | Management family. |
| Two adds: a drive with `Parent` = controller and `AddressOnParent`, then a disk with `Parent` = drive and `HostResource` = path | B1 | match | Same sequence. |
| SCSI controller subtype read from the one primordial `Msvm_ResourcePool` of `ResourceType` 6 | P33 | match | "exactly one pool for each specific type of resource". |
| Hand-written minimal settings instead of a clone of the pool's default | B1 | unconfirmed | B1 clones the primordial pool's default (`Msvm_SettingsDefineCapabilities`, `ValueRole` 0) and edits it. Whether Hyper-V fills the other properties itself is a host question. |
| `VirtualSystemIdentifiers` on a SCSI controller | B2 | unconfirmed | B2 shows this identifier for a network adapter only. |
| Object-path text written into `Parent` | P29, B1, S2 | match (form) | B1 assigns the queried controller or drive object to `Parent`, which PowerShell turns into the object's path string; S2 writes `syntheticAdapter.Path.Path`. The form is the full provider path (`\\host\root\virtualization\v2:Class.Key="value"`). For a setting class the only key is `InstanceID`, which is what `SettingPath` writes. Still unconfirmed: that the host part `.` is accepted where the samples carry the real host name. See "Object-path rows". |
| `ResultingResourceSettings` not relied on | P5 | match | The code lists settings before and after. |
| Attach read-only refused (`NOT_IMPLEMENTED`) | P29 | match | `Access` is read-only and no method page sets it. |

### detach_vm_disk

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `RemoveResourceSettings(ResourceSettings REF[], out Job REF)`; return values 0 to 5, 4096 | P6 | match | Management family; the parameter is an array of references. |
| A queried instance passed as a reference element through `AddReferenceArray` | P6, N1 | unconfirmed | P6 says only "an array of references". nativecim passes `MI_REFERENCE` with the target instance for the single `AddReference` (`DestroySystem`'s `AffectedSystem`, verified on a host, N1), and `MI_ReferenceA` is an array of the same instance pointers, so the array form is the same mechanism. That is an argument, not a host result; nativecim's own notes say Hyper-V accepting the array is not verified. The code looks each setting up again and refuses unless exactly one row matches, so it cannot name a different object than the one asked for. See "Object-path rows". |
| Remove the disk, then the drive, in two calls | P6 | unconfirmed | No page says whether removing a drive removes its disk. |

### list_vm_dvd_drives, add_vm_dvd_drive, insert_vm_dvd, eject_vm_dvd, remove_vm_dvd_drive

Read 2026-12-06. S3 is `microsoft/openvmm` `petri/src/vm/hyperv/hyperv.psm1` (commit `ef7b729`), S4 `microsoft/Windows-classic-samples` `Samples/Hyper-V/ResourcePools/cs/ResourceUtilities.cs` (commit `434f600`), S5 `microsoft/wmi` `pkg/virtualization/core/virtualsystem/virtualmachine.go` and `core/service/dvddrive.go`. All are Microsoft's code, not reference pages.

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| DVD drive: `ResourceType` 16, subtype `Microsoft:Hyper-V:Synthetic DVD Drive` | P29, S3, S4 | match | The type is on the reference page; the subtype only in code. |
| ISO: `ResourceType` 31, subtype `Microsoft:Hyper-V:Virtual CD/DVD Disk` | P29, S3, S4, S5 | match | P29 names it. |
| Insert: `AddResourceSettings` with `Parent` = drive and `HostResource` = the path | P5, S3, S5 | match | P29 also allows changing `HostResource` through `ModifyResourceSettings`; not used, a full drive is refused. |
| Eject and remove: `RemoveResourceSettings` of the ISO setting, then of the drive | P6, S3, S5 | match (form) | The reference-array question is the one in "detach_vm_disk". |
| Hand-written minimal settings | S3, S5 | unconfirmed | Both clone the pool's default setting. Whether Hyper-V fills the rest is a host question. |
| A drive on SCSI for generation 2 and IDE for generation 1 | S5 | unconfirmed | S5 picks by generation; no reference page states the rule. A SCSI DVD drive on generation 1 is not refused here. |
| Media change on a running VM | none | unconfirmed, refused | hyperward requires Off. |
| The form `HostResource[0]` reads back in | P29 | unconfirmed | As for disks. |
| Generation 2 `BootSourceOrder` write | S6, P18 | write confirmed, still not implemented | S6 (`Generation2VM/cs/SetBootOrder.cs`) uses `ModifySystemSettings`. `Msvm_BootSourceSettingData` (read 2026-12-06) gives `BootSourceType` Drive, Network or File and a `FirmwareDevicePath`, and nothing that says which entry is a given DVD drive. |

### list_vswitches

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `Msvm_VirtualEthernetSwitch.Name` (GUID), `ElementName` | P27 | match | |
| `Msvm_VirtualEthernetSwitchManagementService` as the service | P14, P15 | match | |

### create_vswitch

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `DefineSystem(SystemSettings, ResourceSettings[], ...)` on `Msvm_VirtualEthernetSwitchManagementService` | P14 | match | `SystemSettings` is a required `Msvm_VirtualEthernetSwitchSettingData`; `ResourceSettings` are port allocation settings; null means a switch with no ports (the private switch). |
| Return values 0 to 4, 4096 | P14 | match | Management family. |
| Port `ResourceType` 33 (always) | P24 | match | Pinned in `WmiDeskVerificationTests`. |
| Only the first element of `HostResource` is used | P24 | match | |
| Internal port: `HostResource` names the host `Msvm_ComputerSystem`; external: an `Msvm_ExternalEthernetPort` | P34 | match | The sample tells them apart by the path's class name. |
| Host row found by `Caption = 'Hosting Computer System'` | P31 | match | |
| `ElementName` of the switch setting | P26 | match | |
| Port subtype `Microsoft:Hyper-V:Ethernet Connection` on a switch port | B3 | unconfirmed | B3 uses it for a VM's connection setting; no page gives the subtype for a switch's own port. |
| Host path built from `CreationClassName` and `Name` | P31, S1 | unconfirmed (leans match) | P31 marks `InstanceID` as the key, yet the same `CreationClassName="Msvm_ComputerSystem",Name="<guid>"` key text is what the verified VM operations pass in `ASSOCIATORS OF {...}` (`WmiBackend.cs`), so the page's `Key` marks do not describe the key text the provider accepts. S1 writes `hostComputerSystem.Path.Path`, i.e. whatever path the provider reports. The read-back in `VerifyCreated` refuses a port that does not name the host. See "Object-path rows". |
| Adapter path built from `CreationClassName`, `DeviceID`, `SystemCreationClassName`, `SystemName` | P28, S1 | unconfirmed | P28 marks only `InstanceID` as `Key`, but lists all four logical-device properties (`SystemCreationClassName` fixed to `Msvm_ComputerSystem`, `CreationClassName` fixed to `Msvm_ExternalEthernetPort`). S1 writes `externalAdapter.Path.Path`; P34 reads the class from `HostResource[0]` and builds a `ManagementObject` from the text. No page prints a path for this class. The read-back in `VerifyCreated` requires the stored `HostResource` to name this adapter's `DeviceID` and otherwise undoes the switch. See "Object-path rows". |
| Adapter matched by `Name` | P28, P34, S1 | unconfirmed | `Name` exists; P28 does not say it is the name a user sees. The sample finds the adapter through its own helper (`FindExternalAdapter`), and P34 prints `ElementName` as the adapter's display name. `FindAdapter` refuses zero or several matches. |

### delete_vswitch

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `DestroySystem(AffectedSystem REF)` on the switch service; return values 0 to 5, 4096 | P15 | match | Management family. |
| What happens to adapters still connected | none | unconfirmed | Not on the page. |

### list_vm_nics

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `Msvm_SyntheticEthernetPortSettingData`: `ResourceType` 10, `ElementName`, `Address` (string) | P25 | match | |
| `Msvm_EthernetPortAllocationSettingData.Parent` (the adapter), `HostResource[0]` (the switch) | P24, B3 | match | |
| Connection settings reached from the VM's setting data | P34 | match | The sample relates them through `Msvm_VirtualSystemSettingDataComponent`. |
| Guest addresses: `Msvm_GuestNetworkAdapterConfiguration.IPAddresses` (read-only `string[]`) | P37 | match | "configured on the network adapter within the guest operating system". **Written, not run on a host.** |
| `Msvm_SettingDataComponent` joins the port setting (`GroupComponent`, synthetic or emulated) to that class (`PartComponent`) | P38, B4 | match | B4 walks it from a synthetic port setting. No read of an emulated port's configuration is shown anywhere. |
| The `ASSOCIATORS OF` text for it, with the port's `InstanceID` and its backslash escaped as the key | none | unconfirmed | B4 uses `GetRelated`, not WQL. A failing query yields no addresses, so a wrong form is silent: the first host run must see an address. |
| The guest fills the class through its data exchange (KVP) integration service; empty without it | none | unconfirmed | The `SetGuestNetworkAdapterConfiguration` pages tie writing to KVP; no page read says how or when reading is filled. What a stopped VM holds is unknown, so only a Running one is asked. |

### add_vm_nic

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| Subtype `Microsoft:Hyper-V:Synthetic Ethernet Port`, `ResourceType` 10 | P25 | match | |
| `VirtualSystemIdentifiers` as a `{GUID}` string, `ElementName`, `StaticMacAddress` false | B2, P25 | match | B2 uses `[Guid]::NewGuid().ToString("B")`. |
| `AddResourceSettings` | P5 | match | See attach_vm_disk. |
| Hand-written minimal instance instead of a cloned default | B2 | unconfirmed | As for disks. |
| MAC read back at add time | P25 | unconfirmed | `Address` is read-only; whether it is filled before the VM first starts is not stated. |

#### add_vm_nic with `adapter_kind` legacy (emulated adapter, generation 1)

Read 2026-12-05. Code: `WmiBackend.Network.cs` `AddNic`, `NetworkLogic.PlanAdd`, `KindOf`, `RequireKind`. **Written, not run on a host.**

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| The setting class for a legacy adapter is `Msvm_EmulatedEthernetPortSettingData` ("the configured state of an emulated Ethernet adapter"), `ResourceType` 10 | P35 | match | Same `ResourceType` as the synthetic class. |
| `ResourceSubType` sent: `Microsoft Emulated Ethernet Port` | P35, P25 | **unconfirmed (conflict)** | P35's MOF and its property text give `Microsoft Emulated Ethernet Port` ("always set to"). P25 gives `Microsoft:Hyper-V:Synthetic Ethernet Port`, so the two pages use different styles, and a search found no page with `Microsoft:Hyper-V:Emulated Ethernet Port`. P35 was updated 2025-06 and P25 in 2021, so neither is obviously the stale one. The code sends P35's own string and refuses a `BackendFailure` if the provider rejects it or answers with the other class; the first host run settles it. |
| `AddResourceSettings` carries one embedded `CIM_ResourceAllocationSettingData` for the new resource | P5 | match | Same call as the synthetic adapter. |
| The emulated class has no `VirtualSystemIdentifiers` and no `DeviceNamingEnabled`, so neither is sent | P35 vs P25 | match | Both properties are on P25 only. |
| `StaticMacAddress` sent as false (dynamic MAC) | P35 | match (leans) | P35's MOF shows `StaticMacAddress = TRUE` as the class default, and says the property is read-only but "can be changed by using ModifyResourceSettings"; the code sends false explicitly at add time. Whether the provider honours a value on a hand-written instance is **unconfirmed**. |
| `Address` (MAC) of a legacy adapter, read back | P35 | unconfirmed | As for the synthetic adapter: read-only, and not said to be filled before the VM first starts. |
| A legacy adapter is not available to generation 2 | P36, G1 | match | P36: "This class is not available to generation 2 virtual machines." G1: PXE with a legacy adapter is generation 1 only, and the generation 2 replacement for the legacy adapter is the synthetic adapter. The code refuses `legacy` unless `VirtualSystemSubType` parses to generation 1 (an unreadable generation is refused too), with `INVALID_ARGUMENT`, before the state check. |
| A legacy adapter may be added only while the VM is Off | none | unconfirmed | No Microsoft page read states a VM-state rule for adding an emulated adapter. The code requires Off, as it does for a synthetic adapter (a stricter rule than any page states). A 2013 blog reported by the pxekit research note says adding or removing a legacy adapter needs the VM off; that blog was not read here. |
| Connecting a legacy adapter: a connection setting with `Parent` = the emulated port's setting, `HostResource[0]` = the switch | P34, P24 | match | P34's `DeterminePortType` treats a port allocation whose `Parent` is an `Msvm_EmulatedEthernetPortSettingData` as a virtual-machine port, the same as a synthetic parent. The parent path is built from the port's own class name. |
| `RequireConnectedTo` read-back after the connection is added | P24 | match | Unchanged: it reads the port's connection settings by `Parent`, whatever the port's class. |
| Listing finds a legacy adapter by querying `Msvm_EmulatedEthernetPortSettingData` as its own `ResultClass` | none | unconfirmed | No page says an ASSOCIATORS query for the synthetic class also returns the emulated one (or the reverse), so each class is queried separately. |
| Which adapter a Gen1 VM PXE boots from, and the boot order that puts it first | G1, C1 | out of scope | G1 says PXE boot by a legacy adapter works on generation 1; setting the boot order is another operation. C1: `Add-VMNetworkAdapter -IsLegacy` is the PowerShell route; it states no state or generation rule. |
| Limit on the number of legacy adapters | none | unconfirmed | Not enforced by the code. |

#### add_vm_nic with `mac_address` (static MAC address)

Read 2026-12-16. Code: `WmiBackend.Network.cs` `AddNic`, `MacAddresses.Normalize`. **Written, not run on a host.**

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `Address` is a `string` property of both port classes, "the MAC address of a Ethernet port" | P25, P35 | match | Both pages list it as read-only, as they list every property; the embedded instance of `AddResourceSettings` is what carries it. Whether the provider takes it there is **unconfirmed**. |
| `StaticMacAddress` is a `boolean` of both classes ("Specifies if the MAC address is static") | P25, P35 | match | Sent `true` with `Address`, `false` otherwise. |
| Format of `Address` sent: 12 upper-case hex digits, no separators | none | **unconfirmed** | No page read states the format. The code normalizes every accepted spelling to that form and, after the add, compares the read-back `Address` (separators ignored) with it; a difference is a `BACKEND_FAILURE` that names the adapter as added. |
| Multicast and all-zero addresses are refused by hyperward before the host is asked | none | design | The first octet's low bit set is a group address; the rule is hyperward's own, not a Hyper-V statement. |

### connect_vm_nic

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| Connection setting: `ResourceType` 33, subtype `Microsoft:Hyper-V:Ethernet Connection`, `Parent` = the adapter's setting, `HostResource` = the switch | B3, P24 | match | |
| `HostResource` is not changed by `ModifyResourceSettings` | P24, P2 | match | Unlike P29 for storage, P24 gives no such note, so remove and add is the documented-by-omission route. |
| Switch path built from `CreationClassName` and `Name` | P27, S2 | unconfirmed (leans match) | P27 marks `InstanceID` as `Key` and derives from `CIM_ComputerSystem`, as `Msvm_ComputerSystem` does (P31), whose `CreationClassName` plus `Name` text works on a host. S2 writes `ethernetSwitch.Path.Path`. Now checked after the add: `NetworkLogic.RequireConnectedTo` re-reads the port's connection settings and refuses unless exactly one names the requested switch. See "Object-path rows". |
| Remove then add to re-point an adapter | P6, B3 | unconfirmed | B3's comments report that re-plugging is not shown; no page does it. |

### remove_vm_nic

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `RemoveResourceSettings` with the connection, then the adapter | P6 | match | Return values and parameter as above. |
| Order and whether the adapter removal also removes its connection | P6 | unconfirmed | Not on the page. |

### export_vm

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `ExportSystemDefinition(ComputerSystem REF, ExportDirectory string, ExportSettingData string, out Job REF)` | P8 | match | |
| Return values | P8 | mismatch, fixed | Page lists 0, 4096, 32768 to 32778; code asked for the Management family. Now `FamilyOf("ExportSystemDefinition")`. |
| VM must be powered off or saved | P8 | match | |
| `Msvm_VirtualSystemExportSettingData`: `CopyVmStorage`, `CopyVmRuntimeInformation`, `CreateVmExportSubdirectory` (boolean) | P9 | match | |
| `CopySnapshotConfiguration` type | P9 | mismatch, fixed | Page: uint8. Code sent a uint16. The export setting is now written by `ExportSettingXml` as `TYPE="uint8"`. |
| `CopySnapshotConfiguration` values 0 ExportAllSnapshots, 1 ExportNoSnapshots | P9 | match | Pinned in `WmiDeskVerificationTests`. |
| `CreateVmExportSubdirectory` false puts the files in the directory asked for | P8, P9 | match | P8: true makes a subdirectory per VM. |
| Hand-written embedded instance accepted | P8, P9 | unconfirmed | As for the VHD. |
| The service creates a missing export directory | none | unconfirmed | The code creates it itself first. |

### import_vm

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `ImportSystemDefinition(SystemDefinitionFile, SnapshotFolder, GenerateNewSystemIdentifier boolean, out ImportedSystem REF, out Job REF)` | P10 | match | `ImportedSystem` is returned only when it completes synchronously. |
| Return values 32768 to 32779 | P10 | match | Image family; 32779 is "File in Use" here. |
| `SnapshotFolder` omitted when not given | P10 | unconfirmed | The page does not mark it optional. |
| Planned system found through `Msvm_AffectedJobElement` of the import job | P11 (analogous) | unconfirmed | P11's sample does this for realize; P10 has no sample. The code falls back to a before and after list of `Msvm_PlannedComputerSystem`. |
| `Msvm_PlannedComputerSystem.Name` is the key; planned setting types `Microsoft:Hyper-V:System:Planned` and `Microsoft:Hyper-V:Snapshot:Planned` | P32, P18 | match | |
| `RealizePlannedSystem(PlannedSystem REF, out ResultingSystem REF, out Job REF)`; return values 32768 to 32778 | P11 | match | |
| Realized VM found through the job's `Msvm_AffectedJobElement` to `Msvm_ComputerSystem` | P11 (sample) | match | |
| `DestroySystem` on a planned system | P4 (sample) | match | The page's own sample removes a planned VM. |
| Walking the planned system's settings with `ASSOCIATORS OF {VSSD...}` and refusing by class name | none | unconfirmed | Same form as get_vm_settings; the class-name fragments are this backend's policy. |

### delete_vm

| Method or element | Doc | Result | Note |
| --- | --- | --- | --- |
| `DestroySystem(AffectedSystem REF)`; return values 0 to 5, 4096 | P4 | match | Management family. |
| VM must be off or saved | P4 | match | Code requires Off or Saved. |
| Associated resource definitions are removed with the VM | P4 | match | |
| Removes a VM that has checkpoints; leaves every disk file | P4 | unconfirmed | The page says resource definitions go; it does not mention files or checkpoints. |

## Object-path rows (read 2026-12-04)

Pages and sources, read 2026-12-04: P27, P28, P31 and P34 again (the `Key` marks and the code that reads `HostResource`); P6; N1 is `D:\code\nativecim\docs\design.md` and `src/NativeCim/MiInstance.cs` (read only); S1 is Microsoft's `CreateSwitch.cs` and S2 is `ConnectVmToSwitch.cs`, both under `https://github.com/microsoft/Windows-classic-samples/tree/main/Samples/Hyper-V/Networking/cs` (raw files, the same sample set P34 is taken from).

| Row | Evidence | Result |
| --- | --- | --- |
| What goes into `Parent` and `HostResource` | S1: `portToCreate["HostResource"] = new string[] { hostComputerSystem.Path.Path }` and `externalAdapter.Path.Path`. S2: `connectionSettingsToAdd["Parent"] = syntheticAdapter.Path.Path`, `["HostResource"] = new string[] { ethernetSwitch.Path.Path }`. P34 reads them back with `new ManagementPath(text).ClassName` and `new ManagementObject(text)`. B1 assigns an object to `Parent`. | **match (form)**: both properties hold the full object path text the provider reports for the target. The code writes that shape. |
| Key properties of the path text | P27, P28 and P31 each print `Key` on `InstanceID` only. The same page for `Msvm_ComputerSystem` (P31) says `InstanceID` is its key, yet `CreationClassName` plus `Name` is the key text the verified VM operations use. So the page's `Key` marks do not tell which key text the provider accepts. P28 lists the four logical-device keys as ordinary properties. | **still unconfirmed** for `Msvm_ExternalEthernetPort` (no page or sample prints one) and for `Msvm_VirtualEthernetSwitch`; **leans match** for `Msvm_ComputerSystem`. Not marked verified. |
| Reference form for `AddReferenceArray` | P6 (array of references), N1 (the single `AddReference` is host-verified; the array passes the same instance pointers, and nativecim says the provider's acceptance is not verified and what a key-only instance serializes to is unknown). | **still unconfirmed**. The code sends full queried instances, so the keys are the provider's own. |
| Remove a drive and its disk | P6 says nothing. | **still unconfirmed**; the code removes the disk, then the drive, in two calls. |

### Fail-closed change

The one place a wrong key could have gone unnoticed was connecting an adapter to a switch: the switch path is hand-written, and nothing read the result back. `NetworkLogic.RequireConnectedTo` now runs after the add in `AddNic` and `ConnectNic`. It re-reads the port's `Msvm_EthernetPortAllocationSettingData` rows and refuses with `BACKEND_FAILURE` unless exactly one has the port as `Parent` and its `HostResource[0]` parses to the requested switch's GUID. A connection stored under a different key form therefore fails loudly instead of being reported as connected; the existing failure handling in `AddNic` then removes the adapter it added. This can refuse a connection that worked but was stored under an `InstanceID`-keyed path; that is the safe direction, and the message names what was found. Tests: `ConnectReadBack_AcceptsExactlyOneConnectionNamingTheRequestedSwitch` and `ConnectReadBack_RefusesWhatWasNotAskedFor` in `WmiDeskVerificationTests.cs`. The external switch and internal switch creation paths already had a read-back (`SwitchLogic.VerifyCreated`); `RemoveResources` already refuses unless exactly one row matches each setting. No code form was changed, because no page shows the current form to be wrong.

## Raw re-read and host records (2026-12-13)

Nothing was run for this section. It reads the pages raw (`docs/sources.md` "Raw re-read", with a sha256 each) and the host runs already recorded in `docs/real-host-verification.md`.

**What was compared with the raw pages.** The method signatures and return-value codes of the eighteen method pages; the `ResourceSubType` strings; the `Key` marks of `Msvm_ComputerSystem`, `Msvm_VirtualEthernetSwitch` and `Msvm_ExternalEthernetPort`; the export setting and virtual hard disk property types; `BootOrder`; the storage, drive and connection `ResourceType` numbers; the job states, `ErrorCode` and `InstanceID`. No difference from the claims above was found. Not every line of every page was read.

| Row | Looked at | Result |
| --- | --- | --- |
| `wmi.object-paths`, virtual switch | `scripts/verify_provision.py` S3.07 and S3.08 ask `Get-VMNetworkAdapter` for the switch name after `connect_nic`; both are in the 2026-12-12 run with no failure ("Import, and fixed memory") | **settled on a host** for `Msvm_VirtualEthernetSwitch`: `CreationClassName` plus `Name` with the host part `.` is accepted. |
| `wmi.object-paths`, host computer system | X01 (internal switch) passed on 2026-12-12 | **settled on a host** for the `Msvm_ComputerSystem` path written for an internal switch. |
| `wmi.object-paths`, external adapter | X02 was skipped in every recorded run; the class page still marks only `InstanceID` as `Key` | **still unconfirmed**. |
| `wmi.reference-array` | S2.08 (passed 2026-12-06 and 2026-12-12) removes the disk, then the drive; S3.11 (2026-12-12) removes a connection, then an adapter; X10 (DVD drives) passed 2026-12-12. All go through `RemoveResources`, which calls `AddReferenceArray` | **settled on a host**: a queried instance is accepted as a reference element, and a drive and its disk come off in two calls. Every call site passes one setting, so a longer array has never been sent. |
| `wmi.uint8-array`, output | X07 passed on 2026-12-12 after `ImageData` was found to carry a 4-byte big-endian count ahead of the pixels | **settled on a host** for the thumbnail output. |
| `wmi.uint8-array`, the rest | X07 checks the PNG's size, not its colours; X05 is off; the `SetKeyProtector` call of 2026-12-10 that returned 4096 was hand-made PowerShell, not this backend | pixel byte order, `RawData` output and `KeyProtector` input **still unconfirmed**. |
| `wmi.legacy-subtype` | P35 and P25 re-read raw: the two strings are unchanged. No recorded run adds a legacy adapter, and neither verify script has a step for one | **still unconfirmed**. |
| `wmi.bootsourceorder` | `Msvm_BootSourceSettingData` re-read raw: `BootSourceType` and `FirmwareDevicePath`, nothing that names the device an entry is. P18 still says only "Read/write" for `BootSourceOrder`. No recorded run reads either | **still unconfirmed**. |
| `wmi.job-semantics`, `ErrorCode` and state 11 | P30 re-read raw: "vendor-specific" for `ErrorCode` and for state 11, unchanged. No host record gives a failed job's state or code | **still unconfirmed**. |
| `wmi.job-semantics`, job found by `InstanceID` | P30 still says `InstanceID` is always Null. `WaitForMethod` (`WmiBackend.cs`) treats a query that returns no row as a finished job, so a lookup that never matched would also let the power and checkpoint operations pass. No record says a job row was seen | **still unconfirmed**. This corrects the "Shared mechanics" note above: the verified operations do not by themselves show that the lookup finds the job. |

## Fixes made, each with a test

All tests are in `tests/HyperWard.Core.Tests/WmiDeskVerificationTests.cs`.

1. **Return-value family of ExportSystemDefinition, ModifyServiceSettings and GetKeyProtector.** Their pages list 32768 to 32778, but the call sites asked for the Management family (1 to 6). The two families share every code above 32768, so nothing broke in practice, but the intent was wrong. `WmiBackend.FamilyOf(method)` now records the family each page documents and these three call sites use it. Test: `ReturnValueFamily_MatchesTheMethodPage`.
2. **32779 for CreateVirtualHardDisk.** P12 says "File not found", P10 says "File in Use". New `MethodFamily.ImageFileNotFound`, used by the create path, maps 32779 to NotFound. Test: `CreateVirtualHardDisk_32779_IsFileNotFound_ButImportSystemDefinition_32779_IsFileInUse`.
3. **CopySnapshotConfiguration type.** P9 declares uint8; the export setting was built with nativecim's `AddUInt16` (there is no scalar uint8). `WmiBackend.ExportSettingXml` writes the instance by hand with `TYPE="uint8"` for 0 or 1. Test: `ExportSettings_CopySnapshotConfigurationIsUint8_AllSnapshotsIs0_NoSnapshotsIs1`.

Also pinned, with no code change: the ResourceType numbers and storage subtypes (P29), the switch port `ResourceType` 33 and string-array `HostResource` (P24), and the differencing disk's `Type` 4, `Format` 3 and `ParentPath` (P13).

A stale comment in `WmiBackend.Thumbnail.cs` (nativecim could not decode `uint8[]`) was reworded, because `MiInstance.cs` now maps `MiType.UInt8Array` to `byte[]`.

## Not changed, worth a host run first

- Hand-written embedded instances for adapters, controllers, drives and disks (B1 to B3 clone the pool default instead).
- The key properties of `Msvm_ExternalEthernetPort` and `Msvm_VirtualEthernetSwitch` paths (the reference pages list `InstanceID` as the key while the code builds CIM logical-device keys), the `AddReferenceArray` reference form, and the host part `.` of written paths. The form of the text in `Parent` and `HostResource` is now a match (see "Object-path rows").
- Re-pointing an adapter by remove and add.
- Job `ErrorCode` meaning (P30 says vendor-specific).
