# Port mirroring: design note

Status: design only (2026-12-16). Nothing here is built, no `OpCatalog` entry exists, no status is changed, and no Hyper-V call was made to write it. Row: `pxe.port-mirror` in `ROADMAP.md`. Every WMI detail is tagged **[read]** (read by tool, page named), **[inference]** or **[unverified]**.

## 1. Purpose

A private switch has no host adapter, so host capture (`pktmon`) cannot see it (`docs/pxe-lab-topologies.md` section 4). Port mirroring copies the frames of one VM's adapter (the source) to another VM's adapter (the destination) on the same switch, so a capture guest can record a lab segment. The operation configures the two ports; it captures nothing.

## 2. What could and could not be read

| Page or source | Result |
|---|---|
| `msdocs:msvm-ethernetportallocationsettingdata` | Read. No mirror member. It has `RequiredFeatures` (read/write string array, "feature identifiers that represent all the features that are required for a port") and `RequiredFeatureHints`. |
| `msdocs:msvm-virtualsystemmanagementservice` section Methods | Read. `AddFeatureSettings`, `ModifyFeatureSettings`, `RemoveFeatureSettings` exist, each "of a virtual machine Ethernet connection". The per-method pages (parameters, return values, job behaviour) are **not in the msdocs corpus**; not read. |
| `msdocs:hyperv-v2-querying-networking` | Read earlier by the code (`NetworkLogic.FeatureQuery`): the association `Msvm_EthernetPortSettingDataComponent` from the port allocation to `Msvm_EthernetSwitchPortFeatureSettingData` subclasses, and the class name `Msvm_EthernetSwitchPortSecuritySettingData` appear in the sample. The sample text returned by search did not show a mirror property. |
| `Msvm_EthernetSwitchPortSecuritySettingData` class page | **Could not be read**: `msdocs` reports it not imported. |
| Any mirror-specific class (a search for `Msvm_EthernetSwitchPortMirrorSettingData`, `MirrorMode`, `PortMirroring`) | `msdocs_search` returned no match. |
| `cimschema_*` | The DMTF schema has no Hyper-V class; a search for `mirror` returned only storage replication terms, and `Msvm_EthernetPortAllocationSettingData` is not there. Nothing usable. |
| `Set-VMNetworkAdapter -PortMirroring None/Source/Destination` | Recorded in `docs/pxe-lab-topologies.md` section 2 as read raw 2026-12-14; not re-read here (the cmdlet page is not in the msdocs corpus). |

Consequence: the property that carries the mirror mode is **[unverified]**. `docs/pxe-lab-topologies.md` section 2 says `MonitorMode` 0, 1, 2 "on the same security class" (`Msvm_EthernetSwitchPortSecuritySettingData`); that cell's source is the raw read of 2026-12-14, and this note could not confirm the property name or the value mapping (0 None, 1 Destination, 2 Source is the cmdlet's order reversed or not: **the mapping of 1 and 2 to Source and Destination is not established**). The first real-host step must be a read-only dump of that class's properties and values on a VM that has the PowerShell mirror mode set by the owner, not a write.

## 3. Proposed operations

Two operations, mirroring the read/write split of `pxe.port-features-read` and `pxe.port-security`.

1. **Read: no new operation.** Extend `list_vm_nics` with an additive `port_features.mirror_mode` member: `"none"`, `"source"`, `"destination"` or `"unknown"` (any unmapped value reads `unknown`, as `vlan_mode` does). Tier `read`, already the tier of `list_vm_nics`. JSON member additions do not change the ABI number.
2. **Write: `set_vm_nic_port_mirroring`** (name proposed; owner may prefer `set_vm_nic_mirror`). Request:

```json
{ "vm": "lab-capture", "nic": "Network Adapter", "mode": "destination", "expect_state": "Off" }
```

`mode` is `none`, `source` or `destination`; `vm` and `nic` follow `connect_vm_nic`; `expect_state` is optional as for the other adapter operations. Result echoes `vm`, `vm_id`, `nic`, `mode` and adds `switch` (the adapter's current switch, or null if disconnected) and `previous_mode`. The call is idempotent: setting the mode already present is a success that changes nothing.

Tier: **`provision`**, because it changes one adapter's settings, as `connect_vm_nic` does. `pxe.port-security` asks whether weakening isolation needs a grant of its own; mirroring is the same kind of question (a destination adapter receives other VMs' frames, a confidentiality exposure) and is raised again as open question 1. No tier implies another: the operation does not require `read` implicitly, and a policy listing only `provision` still cannot list adapters to find the names (policy.md: tiers are independent, a listed tier is exact). A mode `none` is not treated as less privileged: it uses the same tier.

Not in the first cut: setting a source and a destination in one call. A lab sets two adapters, so two calls; pairing is the caller's. The call does not look at the other end.

## 4. Backend sketch

All **[unverified]**, to be settled by the read-only dump in section 2.

- Find the adapter's port allocation setting (`Msvm_EthernetPortAllocationSettingData`) as `connect_vm_nic` already does; find its security feature setting through `Msvm_EthernetPortSettingDataComponent` (`NetworkLogic.FeatureQuery`, already used for `list_vm_nics`).
- If a security feature setting is attached: copy it, set the mirror property, and call `Msvm_VirtualSystemManagementService.ModifyFeatureSettings` **[read: the method exists; parameters not read]**.
- If none is attached (the default adapter reads as all-default in the real read of 2026-12-16 because the code treats no row as default): create one and call `AddFeatureSettings` **[read: exists; parameters not read]**. Whether the default feature setting instance is obtained from a "default" `Msvm_...SettingData` (as the PowerShell cmdlets do) is **[unverified]**.
- `mode none` on an adapter with the setting: `ModifyFeatureSettings` with the mode cleared, not `RemoveFeatureSettings`, because removal would also drop DHCP guard, router guard and MAC spoofing set on the same class **[inference: the three share the security class per the topologies note]**.
- Because the same class holds `AllowMacSpoofing`, `EnableDhcpGuard` and `EnableRouterGuard`, a write must be read-modify-write so a mirror change does not reset a guard, and a future `pxe.port-security` write must not reset the mirror mode. A test pins this both ways (section 8).
- Whether the call needs the VM Off, or works on a running VM, is **[unverified]**; the in-memory backend will follow `expect_state` only. The first host run decides whether the op documents "any state".

## 5. ABI and surface

No export is needed: operations travel as JSON through the existing generic call, so **the ABI number (17) does not change** and `OpCatalog.ProtocolVersion` is unchanged by an additive op. Adding it later touches `OpCatalog.All` (status `written`), the broker dispatch, `docs/mcp.md`, the Python binding and MCP tool; the test that compares these tables will force all of them in one change. This note does none of that.

## 6. Interaction with the lab's capture (pcapkit)

- The mirror destination is an adapter on a **capture guest**; capture happens inside that guest, by whatever it runs (for example `tcpdump` or the lab's own tool writing pcap files). hyperward neither starts nor reads it. Starting a capture in the guest would be `guest-exec`, not this operation, and is not designed.
- `pcapkit` (a sibling project; its state was not re-measured for this note, `PORTFOLIO.md` of 2026-12-06 called it a skeleton with no writer, and its tree has since grown) is on the consuming side: it would read pcap files the capture guest wrote. Nothing in hyperward depends on it.
- The destination adapter should usually have DHCP guard and router guard On and be given no address: a capture adapter that answers DHCP or sends frames pollutes the lab segment. Those writes are `pxe.port-security`, not this op.
- Mirroring copies frames at the switch. A guest NIC receiving mirrored frames needs promiscuous capture inside the guest; a VLAN-tagged lab (setup 6) may or may not deliver the tags to the destination **[unverified]**.
- Capture fidelity is not claimed: offload, dropped frames under load and whether the host copies both directions are **[unverified]** until a real run compares the mirror capture with the server's own log.

## 7. Failure modes (proposed result codes use existing codes where they exist)

| Case | Behaviour |
|---|---|
| VM or adapter not found | `NOT_FOUND`, as `connect_vm_nic`. |
| Adapter not connected to a switch | The setting may be written, but mirroring is meaningless; proposal: refuse `INVALID_STATE` for `source` and `destination`, allow `none`. |
| Source and destination on different switches | The pair is never validated by the op (it sets one end). A `list_vm_nics`-based check is the caller's; the docs say the ends must share a switch **[read: topologies note]**. A later `verify` helper could compare the two reads. |
| Two destinations on one switch, or a source and destination on one VM | Whether Hyper-V refuses is **[unverified]**; the op passes the backend's error through as `BACKEND_ERROR`-style failure and does not pre-check. |
| Destination on a VM that is a boot server | Allowed; the caller's decision. |
| VM running when Hyper-V needs it Off | `INVALID_STATE` with the state, by `expect_state`. |
| Legacy (emulated) adapter | Whether mirror mode applies to an emulated adapter is **[unverified]**; the first cut refuses `legacy` with `INVALID_ARGUMENT` unless the host run shows it works. |
| Setting rejected, a job fails | Report the job error as other `Msvm` jobs do; read back and report `mode` actually in force. |
| Mode already as asked | Success, `previous_mode` equal to `mode`. |
| Disconnect, delete or snapshot revert later | Revert may restore an older mode; `apply_vm_checkpoint` interaction is **[unverified]**. Deleting the switch removes the port. Callers re-read with `list_vm_nics`. |

The op always reads back after writing and reports the observed mode; it does not assume.

## 8. Test plan (in-memory backend, no host)

Add a mirror mode to the fake backend's per-adapter port features (default `none`). Tests, to be written with the implementation:

1. Round trip: set `destination` on one adapter and `source` on another on one switch; `list_vm_nics` reports both; set `none`; reports `none`.
2. Idempotence: setting the same mode twice succeeds and `previous_mode` equals `mode`.
3. Preserves others: with DHCP guard and MAC spoofing set (through the fake's setter), a mirror write leaves them unchanged; and the reverse for a port-security write.
4. Policy: refused without `provision` (`read` plus `operate` is not enough); allowed with `provision` alone; `list_vm_nics` without `read` still fails, showing no implication.
5. `expect_state` mismatch gives `INVALID_STATE` and no change.
6. A disconnected adapter refuses `source` and `destination`, accepts `none`.
7. Unknown `mode` string is `INVALID_ARGUMENT`; an unknown VM or adapter is `NOT_FOUND`.
8. Catalog consistency: the op is in `OpCatalog.All`, broker dispatch and `docs/mcp.md` (the existing comparison test), status `written`.
9. Mapping tests for the WMI logic with hand-made rows (as `WmiNetworkLogicTests.MapPortFeatures_*`): value to word, unknown value to `unknown`. These pin only the inferred mapping and say so.
10. Python and MCP: the JSON member is passed through and the tool lists the op.

No test here may claim the Hyper-V behaviour; the row stays `written` until a real-host run in `docs/real-host-verification.md`'s format. Real runs would use the run's own prefixed VMs on a private switch the run created (host-safety rule), after the owner agrees to a write run.

## 9. Open questions for the owner

1. Tier: is `provision` right, or does mirroring (which exposes other VMs' traffic to a guest) need a grant of its own, decided together with `pxe.port-security`? Default proposed here: `provision`.
2. Name: `set_vm_nic_port_mirroring` or a shorter one; and whether read stays inside `list_vm_nics` (proposed) or gets its own operation.
3. Is a one-call "mirror switch segment into VM X" helper wanted (it would set several sources and one destination), or only the single-adapter primitive?
4. Which real-host steps are allowed: a read-only dump of the security class on a VM whose mirror mode the owner sets by hand, then a write run on run-owned VMs on a run-owned private switch?
5. Should the op refuse a destination adapter that has no DHCP guard On (a hardening rule), or leave that to the caller?
6. Should the first cut refuse a legacy adapter, or wait for the host run to decide?
7. Is guest-side capture start (`guest-exec`) in scope of the lab, or is capture always started by the lab runner outside hyperward?

## 10. What was not established

The mirror property name and values; the `AddFeatureSettings` and `ModifyFeatureSettings` parameters and whether they need the VM Off; whether an emulated adapter can mirror; Hyper-V's behaviour for two destinations on one switch; VLAN tag delivery to the destination; and the checkpoint interaction. Each is listed above as **[unverified]**.
