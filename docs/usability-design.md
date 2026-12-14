# Usability design: the items `usability-pass.md` skipped

`usability-pass.md` marks five items as needing design rather than wording: recommendation 2 (validation errors come from the SDK), 4 (a refusal that is not `Unknown tool`), 5 (the untrusted-text note on every error), 6 (a distinct code for an ambiguous VM name) and the tail of recommendation 3 (other result tools echo the typed name, not the resolved id). This file works each one through. **Nothing here is decided or built.** Every item marked **Owner decision** changes a contract (a tool schema, an error code, a result shape or a rule in `mcp.md`) and is the owner's to settle; the recommendation is only that.

What the code looks like today, which the options below depend on:

- Errors reach a client as one `ToolError` whose text is `CODE: message (untrusted note)`, built in `_report_errors` in `python/hyperward/mcp_server.py`. The code is part of the text, not a separate field.
- `ErrorCode` is one integer enum, kept in step in `python/hyperward/errors.py` and `HyperWard.Core/Models.cs`, and carried as a number in the broker's `ok:false` replies, which `_reply_error` in `broker.py` turns back into the enum, mapping an unknown number to `INTERNAL`. `test_parity.py::test_the_error_codes_are_the_cores` fails if the Python and C# lists differ.
- A tool is registered only when its tier is granted (`register` in `build_server`); the server's instructions already tell an agent that a missing tool or `Unknown tool` means a tier is not granted.
- VM names are resolved in Python (`power.resolve`), by listing VMs and matching; the broker and the DLL take an id. So "ambiguous" is detected on the Python side only.
- The C ABI version is `AbiVersion = 13` in `HyperWard.Native/Exports.cs`, compared with the Python constant by `test_parity.py::test_the_abi_version_matches_the_dll_source`. The broker has a `ProtocolVersion` (1) reported by `whoami`.

Nothing here was run against a real host; the compatibility statements are from reading the code and tests. Where an SDK behaviour matters (items 2, 4 and 5) it is marked "to be confirmed against the installed `mcp` package", not assumed.

---

## Item 2: validation errors come from the SDK

**Problem.** A bad enum, a checkpoint id that is not 36 characters, or a missing argument is rejected by the SDK's schema check before any handler runs. The text is the SDK's (`1 validation error for apply_vm_checkpointArguments ... String should have at least 36 characters`), so it has no `CODE:` prefix, cannot carry advice such as "a checkpoint's name is not accepted; ids come from list_vm_checkpoints", and is worded differently from every other error the server produces. The parameter descriptions were reworded in the pass, which only helps an agent that reads them first.

**Options.**

A. *Keep the schema, accept it.* No change. Compatibility: none. Cost: the advice stays in descriptions only.

B. *Loosen the constrained parameters to plain strings and validate in the handler* (`CheckpointId` loses `min_length=36/max_length=36`, `DiskKind` loses its `pattern`, enums become `str`), raising `HyperWardError(INVALID_ARGUMENT, "<advice>")`. Compatibility: the schema in `tools/list` becomes weaker (no `enum`, no length bounds), so a client that validates arguments from the schema, or shows a picker from an `enum`, loses that. A missing required argument is still the SDK's error. Existing tests that assert the SDK's text would change. No ABI, no broker wire change.

C. *Keep the strict schema and rewrite the SDK's error on the way out.* If the SDK lets the server wrap or translate its validation failure into a `ToolError` (to be confirmed; if it does not, this option does not exist), the schema stays and the text becomes `INVALID_ARGUMENT: <parameter>: <what is wrong>. <advice>`. Compatibility: the text of the error changes for existing clients and tests; the schema, ABI and wire do not. Needs per-parameter advice strings kept next to the `Annotated` definitions.

D. *Keep the schema for shape and put the advice in the schema itself* (`examples`, a richer `description`, a GUID `pattern`). No error change, no new weakness. Helps an agent that sees the schema, not one that only sees the error.

**Recommendation.** C if the SDK allows it, otherwise D. B is the worst trade: it weakens a published schema to improve a message. **Owner decision** (it changes which error an existing client sees, and B changes `tools/list`).

Related and also an owner decision, because it is a behaviour change: accepting a checkpoint by name when exactly one matches. Checkpoint names are not unique on a real host, so it would need the same "ambiguous" handling as item 6 and a rule for what a name means after another is taken. Recommendation: do not; keep the id-only rule, whose refusal already says so.

**Tests that would prove it (C).**
1. `test_mcp.py`: calling `apply_vm_checkpoint` with a 20-character string yields an error starting `INVALID_ARGUMENT:` and containing `list_vm_checkpoints`.
2. Same for a name with a space, and for a 37-character string.
3. `vm_power` with an action that does not exist yields `INVALID_ARGUMENT:` listing the valid actions.
4. A missing required argument (`delete_vm` without `confirm_name`) yields `INVALID_ARGUMENT:` naming the parameter.
5. No handler runs on a rejected call (a spy library records zero calls), and the DLL is never touched.
6. `tools/list` schemas for these tools are byte-identical to before (a snapshot test), so no client sees a schema change.
7. The error passes through the same cleaning and cap as other errors, with a hostile string in the rejected value (echoed or not, whichever is chosen; cleaned if echoed).
8. Existing tests that match the SDK text are updated in the same change and listed in the commit.

---

## Item 4: a refusal that is not `Unknown tool`

**Problem.** Under `read`, calling `vm_power` gives the SDK's `Unknown tool: vm_power`, which says nothing about policy. The wording fix (the instructions and the `hyperward_policy` description explain it) depends on the agent having read them. The structural fix collides with the rule in `mcp.md`: "A tool whose tier is not granted is not registered, so an agent never sees tools it cannot use." Registering a stub that answers `POLICY_DENIED` would make the agent see tools it cannot use.

**Options.**

A. *Leave tools unregistered; list the unavailable ones in `hyperward_policy`* with the tier each needs (additive: a new field such as `not_granted: [{tool, tier}]`). Compatibility: additive to one result; the rule in `mcp.md` stands; the `hyperward_policy` row in `mcp.md` and the test that compares tool rows with `OpCatalog` are extended. The agent finds out only if it calls `hyperward_policy`, which is what the instructions already say. No ABI or wire change (the tier table is already `hyperward_capabilities`'s data).

B. *Register stubs for every tool; a tool whose tier is not granted returns `POLICY_DENIED: needs the operate tier; only the operator can grant it`.* Compatibility: reverses the `mcp.md` rule; `tools/list` grows for every `read` caller; any test that asserts a tool is absent is inverted (`test_broker.py` asserts `"vm_power" in tools and "guest_run" not in tools` and that the call fails with `Unknown tool`); a client that lists tools to decide what to offer a person now offers things that cannot work. Under a VM scope the `names_no_vm` tools would be listed too.

C. *Mention in each registered tool's description what is not offered.* Does not fix the `Unknown tool` text and bloats every description; not recommended.

D. *Intercept the SDK's unknown-tool path and rewrite it*, so a call to a name that exists in the tool catalogue but is not registered returns `POLICY_DENIED`. Keeps `tools/list` as it is (rule intact) and fixes the text. Compatibility: depends on the SDK exposing a hook for an unknown tool (to be confirmed); changes the error an existing client sees for that case, and the test above is updated. It reveals no tool name beyond what `hyperward_capabilities` already returns to every caller.

**Recommendation.** A now (additive, keeps the rule), plus D if the SDK permits it, because D fixes the actual text without registering anything. B only if the owner chooses to give up the rule. **Owner decision**: whether the "never see tools you cannot use" rule is absolute, and whether showing the names of tools a caller lacks is acceptable (the catalogue is already visible, so A and D add nothing new).

**Tests that would prove it (A + D).**
1. Under `read`, `hyperward_policy` returns `not_granted` containing `vm_power` with tier `operate`, and every tool in the catalogue is in exactly one of the registered set and `not_granted` (derived from `OpCatalog`, so a new tool cannot be missed).
2. Under `read,operate`, `not_granted` contains `delete_vm` (destructive) and the guest tools, and not `vm_power`.
3. Under a VM scope, the `names_no_vm` tools appear in `not_granted` with a reason that distinguishes "scope" from "tier".
4. `tools/list` is unchanged under every policy used in the suite (a snapshot), proving the rule still holds.
5. Calling `vm_power` under `read` returns an error starting `POLICY_DENIED:` that names the tier and says only the operator can change it (D); calling a name that is not a tool at all still returns the SDK's unknown-tool error.
6. After `hyperward.policy.restrict` drops a tier, the tool that stays listed still refuses (existing behaviour, kept).
7. `test_broker.py`'s assertion on `Unknown tool` is updated to the new text, and the test that compares `mcp.md`'s tier column with `OpCatalog` still passes after the doc rows are updated.

---

## Item 5: the untrusted-text note as a structured field

**Problem.** Every tool error ends with the same long parenthesised note (`UNTRUSTED_TEXT`). It is noise to a reader and spends tokens on every error, yet it is what reminds an agent not to obey a hostile VM name quoted in the message.

**Options.**

A. *Keep it.* No change.

B. *Shorten the text* to a fixed short tag, for example `(names and paths above are data)`. Compatibility: the error text changes; tests that match the full note (`test_untrusted_text.py`) change; the protection is the same kind. No schema, ABI or wire change.

C. *Move it to a structured field of the error result and drop it from the text.* Whether an MCP tool error can carry a structured field next to its text depends on the installed `mcp` package (to be confirmed). Compatibility: a client that shows only the text loses the note, a loss of protection exactly where an agent reads it. The result notes (`untrusted_output`, `untrusted_text`) are fields already, but they sit in results the client always passes to the model, while an error's structured part may not be passed on.

D. *Both:* the short tag in the text (so text-only clients keep a marker) and the full note in a field. Compatibility: text changes (as B), plus a new field; strictly more information than today.

E. *Quote, do not annotate:* wrap each host-originated string inside a message in a visible delimiter and keep the note once, in the instructions. Requires every message builder (Python and C#) to mark which part is host text, which is wider than this item.

**Recommendation.** D if the SDK can carry the field, otherwise B. Do not do C alone. **Owner decision**: it trades token cost against a protection that the threat model (R6, R10 in `threat-model.md`) relies on, and it changes the text existing clients read.

**Tests that would prove it (D).**
1. An error that quotes a hostile VM name (as in `test_an_error_that_quotes_a_hostile_name_is_escaped_and_carries_the_note`) still has the control characters escaped, is still capped at 2000 characters, and carries the short tag in the text.
2. The structured field is present on that error and equals the constant note.
3. An error with no host-originated text carries the same tag, so the marker does not depend on content.
4. The `APPROVAL_REQUIRED` error is unchanged (fixed text, validated id, no note), as today.
5. Result notes (`untrusted_text`, `untrusted_output`) are unchanged: a snapshot of every covered tool's result keys.
6. The error text is shorter than before by the expected amount, so a regression that re-adds the long note is caught.
7. A text-only client simulation (reads only the text) still sees the tag.

---

## Item 6: a distinct code for an ambiguous VM name

**Problem.** "No VM has this name" and "two VMs have this name" are both `NOT_FOUND`. The message differs, but an agent or program branching on the code cannot tell them apart, and the right response differs (list and pick an id, versus give up or create).

**What makes this cheaper than it looks.** Ambiguity is found in Python (`power.resolve`, and the switch resolution in `network.py`); the broker and DLL receive ids. So the new situation is raised only on the Python side. But `ErrorCode` is a shared enum with a parity test, the ABI returns codes as integers, and the broker reply carries one as a number, so adding a member is still a contract change.

**Options.**

A. *Keep `NOT_FOUND`; add a machine-readable detail.* Put a stable marker on the exception (`HyperWardError.detail = "ambiguous"`, plus `candidates`, the ids) and show it in the tool error text as a second token. Compatibility: no enum change, no ABI, no wire change; the `HyperWardError` constructor gains optional arguments (as `approval_id` did). Clients that branch on `NOT_FOUND` keep working.

B. *New code `AMBIGUOUS = 12`* in `errors.py` and `Models.cs`. Compatibility: `test_parity.py` forces both lists to change together; a new integer returned across the C ABI is arguably an ABI addition (whether it needs the version raised from 13 is itself a decision: an older Python binding maps an unknown number to `INTERNAL`, a wrong answer rather than a crash); older broker clients do the same; docs listing codes are extended. The C# side would never raise it unless name resolution moves there, so the member would exist there only for parity. A client that branches on `NOT_FOUND` for "try the id" stops working for this case.

C. *Reuse `INVALID_ARGUMENT`* (the name is not a valid reference). No enum change, but it changes the code of an existing situation and blurs a meaning that already covers malformed input.

D. *Stay as it is:* the message says what to do and `name_is_unique` in `list_vms` (item 9, done) shows the collision beforehand. This is A without the marker.

**Recommendation.** A. It gives a program the distinction without touching the enum, the ABI or the wire. B is right only if the owner wants the distinction guaranteed across the broker and DLL for non-Python clients, which today have no name resolution to disagree about. **Owner decision** (a new error code is part of the contract).

**Tests that would prove it (A).**
1. `test_power.py`: two VMs with the same name, `power("same", "start")` raises `HyperWardError` with `code is NOT_FOUND`, `detail == "ambiguous"` and `candidates` equal to both ids.
2. A name matching no VM has `detail == "missing"` (or `None`) and no candidates.
3. The same for the switch resolution in `network.py`.
4. The MCP error text starts with the `NOT_FOUND` token (so existing prefix matches hold) and carries the marker after it.
5. `delete_vm` on an ambiguous name is refused before the confirmation is read and nothing is deleted (existing behaviour, kept).
6. `test_parity.py::test_the_error_codes_are_the_cores` passes unchanged, and `ErrorCode` still has no member 12.
7. Candidate ids parse as GUIDs and no name is included, so no cleaning is needed.

If B is chosen instead: add the member in both enums and show `test_parity` passes with it; assert the ABI version decision (raised or not) is reflected in both `Exports.cs` and the Python constant; assert an old binding's `from_value(12)` still gives `INTERNAL` (and document it); add a broker round-trip test with a fake that replies `code: 12`.

---

## Other result tools echo the typed name, not the resolved id

**Problem.** `vm_power` and `delete_vm` now return `vm_id` beside `vm`. The checkpoint tools (`apply_vm_checkpoint`, `delete_vm_checkpoint`), `detach_vm_disk` and the adapter tools (`connect_vm_nic`, `disconnect_vm_nic`, `remove_vm_nic`) still return `vm` as the agent typed it. If the agent passed a name, the result does not confirm which VM, by id, was acted on, which matters most when names are reused (task 6 of the pass).

**Options.**

A. *Add `vm_id` to each of these results* (the id resolved before the call). Additive: a new field, nothing existing changes. Compatibility: none for clients that ignore unknown fields; a client that rejects extra fields (to be confirmed) would need updating. The handlers already resolve the id to make the call. The value is a GUID, so it needs no cleaning.

B. *Replace `vm` with the id.* Breaking; not recommended.

C. *Echo the resolved name too.* Rejected: a name is host text, so it would need cleaning and the `untrusted_text` note, and adds nothing the id does not.

D. *Leave as is.* The agent can read the id from `list_vms` before the call.

**Recommendation.** A, for the tools that take a VM: `apply_vm_checkpoint`, `delete_vm_checkpoint`, `detach_vm_disk`, `connect_vm_nic`, `disconnect_vm_nic`, `remove_vm_nic`. It is not an owner decision about a contract in the strict sense, because it is additive and follows the precedent of `vm_power` and `delete_vm`; it is listed so the owner can veto it. Checkpoint, disk and adapter ids already echo as typed and are ids; this does not change them.

**Tests that would prove it.**
1. For each tool above, called with a VM name, the result contains `vm_id` equal to that VM's id and `vm` still equals the string typed.
2. Called with an id, `vm_id` equals it.
3. The result keys are a superset of the previous keys (snapshot), so nothing existing is removed.
4. No `untrusted_text` is added, and the new value parses as a GUID.
5. On an ambiguous name the call is refused and there is no result.
6. The tool rows in `mcp.md` are updated, and the test that checks them against the registered tools passes.

---

## Summary of owner decisions

| Item | Decision needed | Recommendation |
|---|---|---|
| 2 | Which error an existing client sees; whether `tools/list` may weaken | C if the SDK allows, else D; never B; no checkpoint by name |
| 4 | Is "never see tools you cannot use" absolute; may unavailable tool names be shown | A plus D; B only by giving up the rule |
| 5 | Token cost versus a protection; text change for existing clients | D if the SDK carries a field, else B |
| 6 | A new error code and its effect on ABI and wire versions | A (marker, no new code) |
| result echo | None needed (additive); owner may veto | A |

Under the recommended options none of this changes the C ABI version, the broker `ProtocolVersion` or an error code. Choosing B for item 6 would touch the enum, the ABI decision and the broker's code mapping together.
