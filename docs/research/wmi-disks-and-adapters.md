# WMI v2 sequences for a VM's disks and adapters

Research for the code in `src/HyperWard.Wmi/WmiBackend.Storage.cs` and `WmiBackend.Network.cs`. Date: 2026-12-02.

**Status of everything below: written from Microsoft's pages, not run.** The account that wrote this is not in Hyper-V
Administrators, so no sequence was executed. Each claim is marked **verified** (read on a Microsoft page, URL given) or
**open** (not on a Microsoft page, or not settled by one). "Verified" means the page says it, not that Hyper-V behaves so on a
real host.

Pages used (all read during this research):

- W1 `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/msvm-storageallocationsettingdata`
- W2 `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/msvm-resourceallocationsettingdata`
- W3 `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/addresourcesettings-msvm-virtualsystemmanagementservice`
- W4 `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/removeresourcesettings-msvm-virtualsystemmanagementservice`
- W5 `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/modifyresourcesettings-msvm-virtualsystemmanagementservice`
- W6 `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/msvm-syntheticethernetportsettingdata`
- W7 `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/msvm-ethernetportallocationsettingdata`
- W8 `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/querying-networking-objects` (Microsoft's C# sample)
- W9 `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/msvm-resourcepool`
- W10 `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/msvm-virtualethernetswitch`
- W11 `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/msvm-virtualsystemsettingdatacomponent`
- W12 `https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/storage-classes`
- B1 `https://learn.microsoft.com/en-us/archive/blogs/taylorb/attaching-a-vhd-to-a-vm-using-the-hyper-v-wmi-v2-namespace` (Hyper-V program manager, 2013; PowerShell)
- B2 `https://learn.microsoft.com/en-us/archive/blogs/taylorb/adding-a-network-adapter-to-a-vm-using-the-hyper-v-wmi-v2-namespace`
- B3 `https://learn.microsoft.com/en-us/archive/blogs/taylorb/connecting-a-vm-network-adapter-to-a-switch-using-the-hyper-v-wmi-v2-namespace`

B1 to B3 are archived blog posts by a Microsoft program manager, hosted on learn.microsoft.com. They are the only worked
sequences found; the Win32 reference pages (W-pages) give signatures and property meanings but no disk or adapter sequence.

## 0. Common mechanics

| Claim | Status | Source |
| --- | --- | --- |
| A VM's resources are `Msvm_ResourceAllocationSettingData` (RASD) derivatives hanging off the VM's `Msvm_VirtualSystemSettingData` (VSSD) through `Msvm_VirtualSystemSettingDataComponent` (GroupComponent = VSSD, PartComponent = RASD). | verified | W11; W8 walks it from the RASD side (`GetRelated("Msvm_VirtualSystemSettingData", "Msvm_VirtualSystemSettingDataComponent")`); B1 walks it from the VSSD side (`GetRelated("Msvm_ResourceAllocationSettingData")`). |
| The VM's current VSSD is reached from `Msvm_ComputerSystem` through `Msvm_SettingsDefineState`. The code instead picks the VSSD whose `InstanceID` is exactly `Microsoft:<vm guid>` (the realized one, as the existing settings code does) and associates from it with `ASSOCIATORS OF {Msvm_VirtualSystemSettingData.InstanceID="Microsoft:<guid>"} WHERE ResultClass = <class>`. | association verified, the `InstanceID`-keyed WQL form **open** | B1 and B3 for `Msvm_SettingsDefineState`; the WQL form is not on a page. |
| `Msvm_StorageAllocationSettingData` derives from `CIM_StorageAllocationSettingData`, not from `Msvm_ResourceAllocationSettingData`, so controllers (RASD) and drives and disks (storage allocation) are listed by separate associator queries. | verified from the MOF header in W1 and W2; B1 queries the IDE controller as a RASD. That one association query returns both classes is **not** assumed. | W1, W2, B1 |
| `AddResourceSettings(AffectedConfiguration REF, ResourceSettings string[], out ResultingResourceSettings REF[], out Job REF)` on `Msvm_VirtualSystemManagementService`. Returns 0, 1 not supported, 2 failed, 3 timeout, 4 invalid parameter, 4096 job started. `ResourceSettings` holds one embedded RASD-derived instance per string. | verified | W3 |
| `RemoveResourceSettings(ResourceSettings REF[], out Job REF)`. Returns 0 to 5 (5 invalid state) and 4096. The parameter is an **array of references**. | verified | W4 |
| `ModifyResourceSettings(ResourceSettings string[], ...)`: the `InstanceID` of each embedded instance picks the setting to change. | verified | W5 |
| The embedded instance is a CIM-XML string, passed in a string array. The existing code already does this (`ToCimXml`, and `CreateVirtualHardDisk`'s hand-written instance). | verified for the method; whether Hyper-V accepts a **hand-written instance holding only a few properties** is **open**. B1 to B3 clone the pool's default RASD (primordial pool, `Msvm_AllocationCapabilities` via `Msvm_ElementCapabilities`, then the `Msvm_SettingsDefineCapabilities` row with `ValueRole` 0, whose `PartComponent` is the default) and edit it. | B1 to B3 |
| Each resource type has exactly one primordial pool. | verified | W9 ("all resource pools are primordial, and there is exactly one pool for each specific type of resource") |
| `Parent` and `AddressOnParent` "describe the controller relationship as well as the ordering of devices on a controller". `Parent` is a string holding an object path. | verified | W1, W2; B1 and B3 assign a WMI object to `Parent`, which PowerShell turns into its path string. |
| The exact path string to write into `Parent` and `HostResource` (`\\.\root\virtualization\v2:<Class>.InstanceID="...\\..."`, backslash and quote escaped). The samples let PowerShell produce it from an object. | **open**: the code builds it by hand. |  |
| `ResultingResourceSettings` is filled when `AddResourceSettings` returns 4096. | **open**: B3 says the object returned by the add is the new setting, but its call returned synchronously. The code does not rely on it: it lists the VM's settings before and after the add and takes the one that is new. |  |

## 1. Enumerate a VM's disks

| Claim | Status | Source |
| --- | --- | --- |
| `ResourceType` values: 5 IDE Controller, 6 Parallel SCSI HBA, 10 Ethernet Adapter, 17 Disk Drive, 31 Logical Disk, 33 Ethernet connection. | verified | W1, W2 |
| `ResourceSubType` of the virtual hard disk setting is `Microsoft:Hyper-V:Virtual Hard Disk`, with `ResourceType` 31. | verified | W1 (HostResource note), B1 |
| `ResourceSubType` of the drive is `Microsoft:Hyper-V:Synthetic Disk Drive`. | verified | B1 |
| `ResourceSubType` of the IDE controller is `Microsoft:Hyper-V:Emulated IDE Controller`, `ResourceType` 5, with `Address` 0 naming the first. | verified | B1 |
| Chain: a disk (type 31) has `Parent` = its drive; the drive has `Parent` = its controller and `AddressOnParent` = the slot. | verified for the attach direction (B1 sets exactly these); reading the same properties back is the same data. | B1, W1 |
| `AddressOnParent` is a **string**. `Address` of the controller is a string. | verified | W1, W2 |
| The VHD path is `HostResource[0]` of the disk setting. B1 assigns `HostResource = @($vhdPath)`, a plain file path. | writing verified; the form it reads back in (plain path vs object path) is **open**. | W1, B1 |
| Disk size and kind are not on these settings; they belong to the file (`Msvm_VirtualHardDiskSettingData`, via `GetVirtualHardDiskSettingData`, whose parameters are unverified). The code reports them as null, which `DiskInfo` allows. | design decision | |
| Differencing create: `CreateVirtualHardDisk(VirtualDiskSettingData)` takes one embedded `Msvm_VirtualHardDiskSettingData`; `Type` 4 is Differencing, `Format` 3 VHDX, `ParentPath` is a read/write string. Re-read 2026-12-03. Whether `MaxInternalSize` must be absent for a child is not stated; the code leaves it out. | written from the pages, not run | W1 |
| Read-only attach (re-read 2026-12-03): `Access` is listed read-only on `Msvm_StorageAllocationSettingData`; neither the `AddResourceSettings` page nor the `Msvm_ResourceAllocationSettingData` page has any property or note about attaching read-only. Still not written. | open | W1 |
| Read-only attach is `Access`. `Access` exists on the storage class with values Unknown 0, Readable 1, Writeable 2, Read/Write Supported 3, and is listed read-only. Whether a disk attached read-only reads back as 1, and how to set it on add, is **open**. The code reports `ReadOnly = (Access == 1)` and refuses `ReadOnly = true` on attach with `NOT_IMPLEMENTED`. | open | W1 |
| The controller slot counts (2 on IDE, 64 on SCSI). | **open**: not read on any page. The code uses them to pick a free slot; the host will refuse a bad one. | |
| Generation 1 has IDE controllers; generation 2 has SCSI only. | **open**: not on the pages read. The code defaults to ide for generation 1 and scsi otherwise (as `InMemoryBackend` does) and, if the VM has no IDE controller, refuses. | |

Code: `ReadDisks` (storage settings of subtype Virtual Hard Disk, joined to drives and controllers by `InstanceID` taken from
the `Parent` paths). The disk's `Id` is the disk setting's `InstanceID` (`Microsoft:<vm>\<guid>\...`), as
`provision-design.md` planned.

## 2. Attach a VHDX

Microsoft's sequence (B1), IDE only, VM name looked up by `ElementName`:

1. Clone the default setting of the `Microsoft:Hyper-V:Synthetic Disk Drive` pool. Set `Parent` = the IDE controller, `AddressOnParent` = 0. `AddResourceSettings(VSSD, clone.GetText(2))`; keep `ResultingResourceSettings` (the new drive).
2. Clone the default of the `Microsoft:Hyper-V:Virtual Hard Disk` pool. Set `Parent` = the drive from step 1, `HostResource = @(path)`. `AddResourceSettings(VSSD, clone.GetText(2))`.

The code does the same two adds with hand-written settings (`ResourceType`, `ResourceSubType`, `Parent`, `AddressOnParent` /
`HostResource`), and listing the VM's settings before and after to find each new setting.

| Claim | Status | Source |
| --- | --- | --- |
| Two steps: add the drive, then add the disk with the drive as `Parent`. | verified | B1 |
| SCSI is the same two steps with a SCSI controller as the drive's `Parent`. | **open**: B1 covers IDE only, and a reader's comment in B1 asks for SCSI and is unanswered. The `Parent`/`AddressOnParent` relationship is described generically in W1, W2, and W12 says the SCSI controller also hosts drives that host the media. | W12, B1 comments |
| The VM must be Off to attach. | The `IHyperVBackend` contract says so, and the code checks `EnabledState` first. Whether Hyper-V would also refuse is **open**; hot-adding to a SCSI controller of a running VM is a different, unexamined case. | |
| Controller to use: an existing controller of the requested type (`ResourceType` 5 or 6). | verified types | W2 |
| If the VM has no SCSI controller, add one: a RASD with `ResourceType` 6 and the SCSI controller pool's subtype. The code reads that subtype from the host (`SELECT ResourceSubType FROM Msvm_ResourcePool WHERE ResourceType = 6 AND Primordial = TRUE`, exactly one row required) because no Microsoft page spells it. W2 writes the subtype once without colons (`Microsoft Synthetic SCSI Controller`), and the colon form `Microsoft:Hyper-V:Synthetic SCSI Controller` appeared only in a third-party libvirt patch, not on any Microsoft page. | the pool query form is **open**; the pool's existence and uniqueness is verified (W9) | W2, W9 |
| An IDE controller cannot be added. | The code never adds one; it refuses if none exists. | |
| `ResourceType` of the drive setting is 17. | The value is listed (W1 "Disk Drive (17)", and W2's HostResource note calls 17 "Disk" for a physical drive subtype). It is **open** whether the synthetic drive's own setting carries 17. B1 never writes it (it inherits it from the cloned default). | W1, W2 |
| Making the file first (`create` block) goes through the existing `CreateVirtualHardDisk` code. | unchanged | existing |
| If the disk add fails after the drive add, the empty drive stays. Removing it needs `RemoveResourceSettings`. The error message says so. | design decision | |

## 3. Detach

| Claim | Status | Source |
| --- | --- | --- |
| `RemoveResourceSettings` takes an array of **references** to the RASDs to remove. | verified | W4 |
| Remove the disk setting, the drive setting, or both. | **open**: no page says whether removing a drive removes its disk child, or whether removing only the disk leaves an empty drive. | |
| `nativecim` (`MiInstance`) had a scalar reference (`AddReference`) and a string array (`AddStringArray`) but no reference-array parameter; `AddReferenceArray` now exists on branch `claude/ref-array`. The array layout is from `mi.h` (`MI_ReferenceA`, line 900; `MI_Value` union member `referencea`); the copy semantics of `AddElement` from its header comment (copies unless `MI_FLAG_BORROW`). | layout and local round trip verified; Microsoft's MI web pages for `MI_Instance_AddElement` were not read here, and Hyper-V's acceptance is **open** | `mi.h` in Windows SDK 10.0.26100.0, nativecim `docs/design.md` |

**Result: `DetachDisk` is written, not run.** nativecim now has `MiInstance.AddReferenceArray` (branch `claude/ref-array`; an
`MI_ReferenceA` is `{ MI_Instance** data; MI_Uint32 size; }` in `mi.h` line 900, added as `MI_REFERENCEARRAY`, and `AddElement`
copies it; checked against the real `mi.dll` by a round-trip test that needs no Hyper-V). `DetachDisk` checks as
`InMemoryBackend` does (unknown VM, unknown disk id, VM not Off, in that order), then removes the **disk setting** and then its
**drive setting** in two `RemoveResourceSettings` calls, because the drive's `AddressOnParent` is what the slot code reads, so
a leftover empty drive would hold the slot. Two calls because no page says whether removing a drive also removes its disk or
how Hyper-V orders an array; if the second call fails the error says the empty drive stays. Each reference is the setting
queried again by `InstanceID` (`SELECT * FROM <class> WHERE InstanceID = ...`) and passed whole, as the services and VMs
passed to `AddReference` already are. **Open:** that Hyper-V accepts such an instance as an element of the reference array
(as opposed to a minimal key-only instance), and everything about the sequence on a real host. A failed disk add after the
drive add now tries to remove the new empty drive.

## 4. Adapters

### 4.1 List

| Claim | Status | Source |
| --- | --- | --- |
| A VM's synthetic adapters are the `Msvm_SyntheticEthernetPortSettingData` settings related to its VSSD. | verified | B3 (`$VSSD.GetRelated("Msvm_SyntheticEthernetPortSettingData")`) |
| `ElementName` is the adapter's display name (B3 matches `"Network Adapter"`). `ResourceType` 10, `ResourceSubType` `Microsoft:Hyper-V:Synthetic Ethernet Port`. | verified | W6, B2, B3 |
| `Address` of the port setting is its MAC address ("For example, the MAC address of a Ethernet port"). Its textual form (separators) and whether it is set before first power-on is **open**. | meaning verified, format open | W6 |
| A port's connection is an `Msvm_EthernetPortAllocationSettingData` (EPASD) related to the VSSD; its `Parent` is the port setting; `ResourceType` 33. | verified | W7, W8 (`DeterminePortType`: Parent class `Msvm_SyntheticEthernetPortSettingData` means a VM adapter; the EPASD is reached through `Msvm_VirtualSystemSettingDataComponent`), B3 |
| The switch: `HostResource[0]` of the EPASD is a path to an `Msvm_VirtualEthernetSwitch`. The sample inspects `HostResource[0]`'s class name (`Msvm_ComputerSystem` internal, `Msvm_ExternalEthernetPort` external), and B3 assigns the switch object itself. | verified | W7, W8, B3 |
| The switch's keys are `CreationClassName` (always `Msvm_VirtualEthernetSwitch`) and `Name` (a GUID), the id the backend already lists. W10 marks only `InstanceID` as Key in its qualifiers; the `CreationClassName,Name` path is the CIM_System key convention and the existing `Msvm_ComputerSystem` path uses it. | **open** | W10 |
| `EnabledState` of the EPASD: 2 enabled, 3 disabled; "for an active configuration is always 2". Not used to read the connection; a disabled EPASD with a `HostResource` is treated as connected. | verified, behaviour **open** | W7 |
| Emulated (legacy) adapters are `Msvm_EmulatedEthernetPortSettingData`. **Update 2026-12-05:** now added and listed (`adapter_kind` legacy, generation 1 only); see `docs/provision-design.md` and `docs/wmi-desk-verification.md`. | design decision, superseded | W8 names the class |

### 4.2 Add an adapter

Microsoft's sequence (B2): clone the default of the `Microsoft:Hyper-V:Synthetic Ethernet Port` pool, set
`VirtualSystemIdentifiers = [Guid]::NewGuid().ToString("B")`, `ElementName = "Network Adapter"`, `StaticMacAddress = $false`,
then `AddResourceSettings(VSSD, setting.GetText(2))`. The code writes exactly those properties plus `ResourceType` and
`ResourceSubType`. (**open**: the minimal-instance question of section 0.)

### 4.3 Connect

Microsoft's sequence (B3): clone the default of the `Microsoft:Hyper-V:Ethernet Connection` pool (an EPASD), set `Parent` =
the adapter's `Msvm_SyntheticEthernetPortSettingData`, `HostResource` = the `Msvm_VirtualEthernetSwitch`, then
`AddResourceSettings(VSSD, epasd.GetText(2))` on `Msvm_VirtualSystemManagementService`. The code does this for an adapter that
has no connection yet.

| Claim | Status | Source |
| --- | --- | --- |
| Connecting is an **add** of an EPASD, not a change to the port setting (whose `HostResource` "is always set to Null"). | verified | W6, B3 |
| Re-connecting an adapter that already has an EPASD, or disconnecting it. | **not an add**: B3's comment thread says the add works only if the adapter was never connected and "we need RemoveResourceSettings" (unanswered). `HostResource` of the EPASD is listed read-only with no `ModifyResourceSettings` exception (unlike the storage `HostResource`, W1), so a modify is not grounded either. The code removes the EPASD with `RemoveResourceSettings` and, for a new switch, adds a fresh one. That this works is **open**. | W7, B3 comments |
| The switch is referenced by the path of its `Msvm_VirtualEthernetSwitch` instance in `HostResource[0]`. | verified | W7, B3 |

**Result (written, not run):** `ConnectNic(vm, nic, switch)` does nothing when the adapter is already on that switch (or when
asked to disconnect an adapter that is not connected); removes the EPASD when there is one; and then adds a fresh EPASD when a
switch was asked for. The check order is unchanged (VM, adapter, VM Off, switch). If the add fails after the removal the error
says the adapter is now not connected.

### 4.4 Remove

`RemoveResourceSettings` with the adapter's `Msvm_SyntheticEthernetPortSettingData` and, when it has one, its EPASD. **`RemoveNic`
is written, not run**: after the VM, adapter and state checks it removes the EPASD first and then the adapter, in two calls, so
the code does not depend on whether removing the adapter cascades to its connection (no page says). The reference array is
sent with nativecim's `AddReferenceArray`, with the same open question as section 3. `AddNic` with a switch now tries to
remove the new adapter if connecting it fails.

## 5. Unverified points, for the first real-host run

1. Whether a hand-written embedded instance with few properties is accepted by `AddResourceSettings`. The fallback is Microsoft's own sequence: clone the pool default and edit (`ToCimXml` plus a way to set array properties such as `HostResource`, which nativecim cannot set on an existing element).
2. The exact object-path string for `Parent` and `HostResource`.
3. Whether `ResultingResourceSettings` is filled on a job (the code does not need it).
4. SCSI attach (B1 shows IDE only), and the SCSI controller pool query.
5. Whether a generation 2 VM from `DefineSystem` has a SCSI controller (the code adds one if it does not).
6. What `Access` reads for a read-only disk; `HostResource` read-back form; MAC `Address` format.
7. Slot counts.
8. Whether an EPASD with an empty `HostResource` exists for a disconnected adapter (the code treats "no switch path" as disconnected either way).
9. Removing a drive versus its disk (section 3); whether Hyper-V accepts a whole queried instance as an element of the
   `ResourceSettings` reference array that `AddReferenceArray` sends; whether removing an adapter cascades to its connection;
   whether remove-then-add is the way to move an adapter to another switch.

Suggested capture, from the design's own plan: build a VM with Hyper-V Manager, dump `ASSOCIATORS OF` its VSSD for the three
result classes, and compare each property named here against the dump before the first write call.
