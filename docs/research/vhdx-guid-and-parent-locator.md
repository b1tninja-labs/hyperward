# VHDX GUID encoding and the parent locator

Status: research note and audit, 2026-12-04. Read from the served Open Specifications text (`openspecs_read`) and from the sibling `vhdkit` repository (read-only, commit 21e5fc8). Nothing here was run on a Hyper-V host by this note; the "observed" statements are vhdkit's own records of Windows-written files and are cited as such, not re-verified here.

## What the specification fixes

- **Header GUIDs.** The header (`openspecs:MS-VHDX§2.2.2`) holds `FileWriteGuid`, `DataWriteGuid` and `LogGuid`, 16 bytes each. `FileWriteGuid` identifies the file's contents and must change on every open before the first modification; `DataWriteGuid` identifies the user-visible data and must change before any change a guest could observe; a zero `LogGuid` means no log to replay. The file type identifier (`openspecs:MS-VHDX§2.2.1`) is the 8-byte signature `vhdxfile` at offset 0 plus an optional UTF-16 creator string that must not influence behaviour.
- **Virtual Disk ID.** A metadata item, "a GUID that specifies the identification of the disk" (`openspecs:MS-VHDX§2.6.2.3`).
- **Byte order is not stated by MS-VHDX.** The region table calls its identifier "a GUID in binary form" (`openspecs:MS-VHDX§2.2.3.2`) and the format section says only that multibyte values are little-endian unless stated otherwise (`openspecs:MS-VHDX§2`). The layout that applies is the MS-DTYP packet GUID, `openspecs:MS-DTYP§2.3.4.2`: `Data1` (4 bytes), `Data2` and `Data3` (2 bytes each) little-endian, `Data4` eight bytes in order. This is the mixed-endian layout, so the stored bytes of `8B7CA206-4790-4B9A-B8FE-575F050F886E` begin `06 A2 7C 8B 90 47 9A 4B`.
- **String forms.** The curly-brace form is `{` + the RFC 4122 text + `}` (`openspecs:MS-DTYP§2.3.4.3`). The parent locator stores its linkage values as a lowercase braced string (`openspecs:MS-VHDX§2.6.2.6.3`), UTF-16 encoded.
- **Observation, not specification.** vhdkit's `docs/sources.md` ("Real-image check", 2026-12-03) records seven real VHDX files (WSL swap disks and a Docker data disk) whose BAT and metadata region GUIDs are in the packet form, which closes the byte-order question for the region table. Its "Windows-written images" entry (2026-12-04) records nine `New-VHD` files, differencing child and grandchild included. Those are that repository's own records; this note did not repeat them.

## The parent locator

`openspecs:MS-VHDX§2.6.2.6` and `§2.6.2.6.3` say: the item is a locator-type GUID plus key/value pairs; the only type defined is `B04AEFB7-D19E-4A81-B789-25B8E9445913`; entries are UTF-16 with no escaping.

| Key | Meaning |
| --- | --- |
| `parent_linkage` | MUST be present; the parent's `DataWriteGuid` at the time the child was created. |
| `parent_linkage2` | A second acceptable parent `DataWriteGuid`. The served text reads "can't be present", which contradicts the Appendix A note on why it exists; vhdkit treats it as optional and Windows writes it (all zero when unused). Unverified wording. |
| `relative_path` | Parent path relative to the child file, `\` separated, may contain `..`. |
| `volume_path` | `\\?\Volume{guid}\...`, no drive letter. |
| `absolute_win32_path` | Spec: begins `\\?\`, then a drive letter or UNC share. vhdkit observed a plain `D:\...` path in Windows-written files. |

Rules: at least one path key MUST be present; an implementation evaluates them in the order `relative_path`, `volume_path`, `absolute_win32_path`, and on a successful open updates stale ones; on opening the parent it MUST check the parent's `DataWriteGuid` against `parent_linkage` or `parent_linkage2`.

**Which key a child's parent path should be taken from.** None alone. Hyper-V tries them in the order above and uses the first that opens, so the file Hyper-V actually opens can be reached through any of them, depending on which exist on disk at attach time. A check that validated only one key (for example `relative_path`) would let a child carry an in-root relative path and an out-of-root absolute or volume path; if the relative target is missing or later replaced, Hyper-V falls through to the other. Every key present has to be treated as a candidate.

## How hyperward uses this

- **JSON contract.** `vhdkit-cli inspect` prints `virtual_disk_id`, `data_write_guid`, `file_write_guid` as lowercase 8-4-4-4-12 text (`guid_text` in `vhdkit-cli/src/main.rs`, from the packet layout), `parent_paths` (every present path, in spec evaluation order, from `VhdxParent::candidates`), `parent_entries` (all keys and values), and `parent_linkage` / `parent_linkage2` as GUID text or null. `CliVhdInspector.ParseCore` requires strict 36-character GUID text, validates `parent_entries`, `parent_linkage` and `parent_linkage2`, and maps `parent_paths` to `VhdInfo.ParentPaths`. This is consistent with the specification: the text form is the one the specification prints, and GUIDs are only compared as text of one canonical form, so the stored byte order does not leak into hyperward.
- **All path keys are checked.** `DiskOperations.Walk` iterates every entry of `ParentPaths`, resolves each (relative ones against the child's directory), requires it inside the roots through `PathPolicy`, requires it to exist and walks it. The one-key risk above is therefore covered, provided the CLI keeps listing all keys. A test already covers an out-of-root parent (`CliVhdInspectorTests`, `childout`).
- **Not compared: parent linkage.** `parent_linkage` and `parent_linkage2` are validated as GUIDs but not compared with the parent's `DataWriteGuid` (`docs/phase0.md`). Hyper-V performs that check itself on attach; hyperward does not need it for containment, since every candidate path is walked anyway.
- **WMI and in-memory backends.** No code under `src/HyperWard.Wmi` or the in-memory backend compares VHD identifiers; the only identity consumer is the loop check in `DiskOperations.Walk`. A statement elsewhere that the WMI backend compares identifiers when attaching was not found in the source.

## Defect found and fixed

`VhdInfo.Identity` was `virtual_disk_id:data_write_guid`, and `Walk` treats a repeated identity on the chain as a loop. vhdkit recorded that Windows gives a differencing child the same Virtual Disk ID and the same header `DataWriteGuid` as its parent; only `FileWriteGuid` differs. Two differencing disks in one chain therefore had equal identities, and a genuine Windows chain of depth two or more was refused as "the parent chain loops". vhdkit hit the same defect in its own chain guard and now uses the `FileWriteGuid`. Hyperward now uses `virtual_disk_id:data_write_guid:file_write_guid`; copies of one file still collide, and the path-based key still catches everything else. Tests: `ADifferencingChainWhoseFilesShareDiskIdAndDataWriteGuidIsNotALoop` and `TheIdentityNamesTheFileWriteGuidToo` failed before the change.

## Open items (nothing changed)

- **`volume_path` and spec-form `\\?\` paths are refused.** `PathPolicy` accepts only `X:\...` paths, so a `volume_path` (which Windows writes, per vhdkit's observation) fails the containment check and the whole chain is refused, even when the relative path is in-root. It fails closed, but it probably refuses real Hyper-V differencing disks. Mapping a volume GUID to a root is a policy decision, not a defect fix; ignoring the key would be unsafe because Hyper-V can fall through to it.
- **Stale absolute paths.** Hyperward requires every candidate to exist. A child whose `absolute_win32_path` is stale (the pair was moved) is refused although Hyper-V would use the relative path and repair the stale one.
- **Spec text on `parent_linkage2`** ("can't be present") should be confirmed against the original document; the inspector accepts both.
- **No host verification is claimed.** The `docs/plan.md` item about the GUID byte order should be read with vhdkit's records: the byte order is observed on real images there; what remains unconfirmed on the hyperward side is an end-to-end run of a Hyper-V-made differencing chain through `CliVhdInspector`.
