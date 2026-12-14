# Usability pass: the MCP server, driven as a newcomer agent

What a first-time agent finds when it drives `hyperward-mcp` with nothing but the tool list, the tool and parameter descriptions and the server's instructions. The point is to find friction that costs an agent a turn: an error that does not say what to do next, a description that sends it to a tool that does not exist, a refusal it cannot tell from a bug.

## Method

A small MCP client script started `python -m hyperward.mcp_server` over stdio, with the fake backend and the test hooks (the in-memory host described in `quickstart.md`), under the policy each task needed. It then attempted twelve realistic tasks the way a newcomer would: read the descriptions, make the obvious call, and recover from errors using only what the error said. The same kind of script was run before and after the wording changes; "before" is what an agent got at the start of this pass, "after" is what it gets now.

**Limits of the pass.** Everything here ran against the fake backend. It does not model Hyper-V's timing, writes no files, has one VM and no guest, and its `shutdown` completes at once. So the findings are about wording and flow, not about what a real host says. The messages that come from Hyper-V itself (WMI failures) were not seen.

Findings are marked **fixed** (wording changed in this pass) or **open** (needs a design decision, listed at the end).

## The twelve tasks

### 1. Find a VM

*Descriptions said:* `list_vms` "lists the virtual machines ... with their power state"; every VM parameter is "VM name or id (GUID)".
*Tried:* `list_vms`, then `get_vm_settings` by name, then by a name that is not there (`web01`).
*Before:* `NOT_FOUND: 0 VMs named 'web01'`. It says nothing was found, not what to do; an agent that did not start with `list_vms` had no hint that it exists.
*After:* `NOT_FOUND: No VM is named 'web01'. Names are matched exactly, case included; list_vms shows the current names and ids.` **fixed.** The server's instructions now say to start with `list_vms`, and the VM parameter says names must match exactly and that an id is the way out of a duplicate.

### 2. Shut a VM down safely

*Descriptions said:* `vm_power` lists the actions; `shutdown` is graceful and "returns when the guest accepts it".
*Tried:* `shutdown` on the Off VM, `start`, `shutdown`, `list_vms`.
*Errors:* `INVALID_STATE: Cannot shutdown a VM that is Off.` States the problem and the state; the next step (read `list_vms`) is implied. The description now says an action that does not fit the VM's state is refused with `INVALID_STATE` and to read the state with `list_vms`.
*Friction left:* the success result is `{"vm": "fake-vm", "action": "shutdown", "done": true}`. `done: true` reads as "the VM is off", and on a real host it is not: it is the guest accepting the request, and the VM may be Running for seconds. **Fixed in the description** (it now says so and to check `list_vms`); the result itself is **open** (recommendation 3).

### 3. Build a lab: a VM, a disk and a switch

*Descriptions said:* `create_vm` makes a powered-off VM with no disks and no adapter; `attach_vm_disk` "attaches ... making the file first if `create_size_gb` is given"; `create_vswitch` makes a private switch; `add_vm_nic` takes a switch.
*Tried:* `create_vm`, `attach_vm_disk` with a path only, again with `create_size_gb`, `create_vswitch`, `add_vm_nic` with the switch *name*, then on a running VM.
*Errors:*
- Attach of a file that does not exist. Before: `NOT_FOUND: <path> does not exist.` After: the same, plus "To make a new disk and attach it in one call, pass create_size_gb; or make it first with create_vhd." **fixed.**
- `add_vm_nic` on a Running VM: `INVALID_STATE: Adapters are added only to a VM that is Off, and this one is Running.` Clear; the next step (turn it off) follows. The tool descriptions already said the VM must be powered off; they now say "turn it off first".
- `create_vhd` did not say that it attaches nothing, and `attach_vm_disk`'s description did not say the file must pre-exist. **fixed.**

The adapter's `switch` parameter accepted the name `labnet`: names work where exactly one switch has them, and the description now says "id or exact name, from list_vswitches".

### 4 and 5. Snapshot before a risky change, then roll back

*Descriptions said:* `create_vm_checkpoint` "takes a checkpoint ... so it can be reverted to later"; `apply_vm_checkpoint` reverts to "a checkpoint". The `checkpoint` parameter was "Checkpoint id (GUID) from **list_checkpoints**".
*Tried:* take a checkpoint named `before upgrade`; revert passing the *name*; revert with the returned id; delete it; revert to the deleted one.
*Errors:*
- The parameter description sent an agent to `list_checkpoints`, which is the library function, not a tool; the tool is `list_vm_checkpoints`. **fixed.**
- Passing the name was rejected by the SDK's schema check before the server ran: `1 validation error for apply_vm_checkpointArguments / checkpoint / String should have at least 36 characters`. That says what is wrong with the string but not that a name is the wrong kind of thing. The parameter description now says a checkpoint's name is not accepted and that the id is in the result of `create_vm_checkpoint`; the message text itself is the SDK's, so it stays **open** (recommendation 2).
- Revert to a deleted or foreign checkpoint. Before: `NOT_FOUND: VM <id> has no checkpoint <id>.` After: plus "Checkpoint ids come from list_vm_checkpoints; a name is not accepted." **fixed.**

### 6. Rename confusion: stale names and ids

There is no rename tool, so the confusion is the neighbours of it: a name that changed hands, and ids that do not.
*Tried:* make `web`, checkpoint it, delete it, make `web` again (a new id), revert to the old checkpoint; then `WEB`, `web ` (trailing space) as a VM and as `confirm_name`.
*Errors:* the revert fails `NOT_FOUND: VM <new id> has no checkpoint <old id>` (now with the advice above), which shows the agent that the name now means a different VM. `WEB` and `web ` fail with the "no VM is named" text, which says matching is exact and case-sensitive. `confirm_name` with a trailing space fails `INVALID_ARGUMENT: confirm_name does not match the current name of VM <id>; nothing was deleted. Read the name from list_vms and pass it exactly, case included.` Before it ended after "nothing was deleted." **fixed.**
*Not shown:* the error does not say what the current name is. That is deliberate (the confirmation is the point), and `list_vms` shows it.

### 7. Ask for something the policy denies

Three shapes, because an agent meets all of them:

- **The tool is not offered.** Under `read`, calling `vm_power` gives `Unknown tool: vm_power`. This is the SDK's text and says nothing about policy. Mitigation **fixed in wording**: the server's instructions now say that a missing tool or an `Unknown tool` error means the host has not granted that tier, that only the operator can change it, and to call `hyperward_policy` to see what is granted; `hyperward_policy`'s description says the same. Whether an agent reads the instructions is not under our control, so the structural fix is **open** (recommendation 4).
- **The tool is offered and the call is refused.** Before: `POLICY_DENIED: Policy denies vhd_create: C:\temp\a.vhdx is outside the allowed directories.` The agent cannot tell whether to pick another path or give up, and the older no-directory and switch messages said "Set HYPERWARD_POLICY_PATHS ..." / "Set HYPERWARD_POLICY_SWITCHES ...", which tells the *agent* to edit the operator's configuration. After, every such message says what the agent can do and that only the operator can change the rest: "Use a path inside one of them; only the operator can add directories (HYPERWARD_POLICY_PATHS, or "paths" in the broker config)." The same for a tier not granted, a switch type or a limit ("Ask for 8192 MB or less; only the operator can raise the limit."). **fixed.**
- **The VM is outside the policy's scope.** `POLICY_DENIED: Policy denies start: VM <id> is outside the VMs this policy covers.` plus the operator note. Clear.
*Still not known to the agent:* *which* directories, switches and limits are allowed. Nothing tells it before it fails (recommendation 1).

### 8. Ask for a VM that does not exist

By name: see task 1. By id: before `NOT_FOUND: No VM <id>.`, after "... list_vms shows the VMs that exist." **fixed.**

### 9. An ambiguous name

Hyper-V allows two VMs with the same name, and the fake backend produces one by importing a definition whose file name matches. Before: `NOT_FOUND: 2 VMs named 'fake-vm'`. That is the same code as "no such VM", and says nothing of what to do. After: `NOT_FOUND: 2 VMs are named 'fake-vm', so the name is ambiguous. Pass one of their ids (list_vms shows them) instead of the name.` **fixed.** The code is still `NOT_FOUND` (recommendation 6). `delete_vm` on an ambiguous name is refused the same way, before any confirmation is read, so it cannot delete the wrong one.

### 10. A destructive call without `confirm_name`

*Descriptions said:* `delete_vm` "Deletes a VM that is off or saved", and `confirm_name` is "The VM's current name, exactly as listed".
*Tried:* no `confirm_name`; an empty one; a wrong one; a running VM with the right name.
*Errors:* a missing or empty `confirm_name` is the SDK's schema error (`Field required`), which names the parameter. A wrong name is the message in task 6; a running VM is `INVALID_STATE: A VM is deleted only when it is Off or Saved, and this one is Running. Turn it off first.` (already good). The description now opens with the requirement ("Needs confirm_name, the VM's exact current name from list_vms, so a wrong id deletes nothing") so the agent knows before it calls. **fixed.** `delete_vm_checkpoint` and `delete_vswitch` fail with the same kind of advice for an unknown id or name.

### 11. Import with bad paths

*Tried:* a relative path, a path outside the allowed directories, one with `..`, one that does not exist, `.vmcx`, and an export whose directory exists.
*Errors:* relative: `INVALID_ARGUMENT: A path is an absolute local path such as C:\dir\file` (grammar fixed: "must be"). Outside the directories: the advice above. `..`: `A path has a segment Windows does not treat as an ordinary name: '..'.` Missing: `NOT_FOUND: <path> does not exist.` `.vmcx`: `A definition file ends in .xml or .exp.` Exporting into an existing directory: `ALREADY_EXISTS: <dir> already exists, and nothing here exports over something.` All say what is wrong. **Not fixed:** the `.vmcx` case. The README's real-export layout names a `.vmcx` file, which the import then refuses, so an agent that exports and imports on a real host would hit it (recommendation 7). The `import_vm` description now says the definition lives in a directory `export_vm` made, and the `export_vm` description says the export contains the definition.

### 12. Run a guest command

*Descriptions said:* `guest_run` needs "the hyperward agent in the guest".
*Tried:* `guest_run`, `guest_open` (the VM has no agent in the fake backend), `guest_read` on a process that was never started; and `guest_run` under a policy without `guest-exec`.
*Errors:* before, `BACKEND_FAILURE: The requested address is not valid in its context. hv:<vm>/<service> (AddressNotAvailable)`, a raw socket error that points at nothing. After: the same text plus "The guest could not be reached: the VM must be running and have hyperward-agent installed and listening (scripts/install-agent.ps1)." **fixed.** `guest_read` of an unknown process now adds where process ids come from; an unknown session says to open one with `guest_open` and that sessions end after 15 minutes idle. Without the tier it is `Unknown tool` (task 7).

## What changed

Wording only; no error code, tool name or parameter name changed, and the untrusted-text cleaning and the note appended to every error are untouched.

- `python/hyperward/mcp_server.py`: the server's instructions; the VM and checkpoint parameter descriptions; the descriptions of `hyperward_policy`, `list_vms`, `vm_power`, `create_vm_checkpoint`, `apply_vm_checkpoint`, `delete_vm` (and its `confirm_name`), `export_vm`, `import_vm`, `list_vswitches`, `create_vhd`, `attach_vm_disk`, `add_vm_nic` and `guest_run`; the unknown guest session and process messages.
- `python/hyperward/power.py`, `network.py`: no VM or switch with that name, and the ambiguous case, say what to do.
- Later, the additive recommendations (1, 3, 7 and 9, below) were done: new fields only, no code, tool name, parameter name or existing field changed.
- C# (`HyperWard.Core`, `HyperWard.Wmi`, `HyperWard.Native`): the policy refusals (tier, directory, switch type and id, limits) say only the operator can change them and what the caller can do; `delete_vm`'s `confirm_name` messages; "no such checkpoint", "no such VM" and "no such switch"; a missing disk file; a path that is not absolute; a guest that could not be reached.

## What still needs design, not wording

The options, compatibility impact, recommendations and test lists for items 2, 4, 5, 6 and the result-echo remainder of 3 are worked out in `usability-design.md`; none is decided there.

Each recommendation below is marked done or still needing design. The numbering is the one the first version of this pass used. The additive ones are done; the others change a code, a schema or a wire format and are not.

1. **Tell the agent the policy's parameters up front. Done.** `hyperward_policy` (and `hyperward.policy.get()`) also returns `limits`, `paths`, `export_paths`, `switches` and `trust_existing_disks`, and behind a broker `approval_may_be_required` and `approval_ops`. In broker mode they come from `whoami`, which gained `export_paths` and `approval_ops`; in DLL mode `hw_policy_get` returns the same policy fields (it has no approval). Existing fields are unchanged and every string is cleaned. Still the operator's choice: the paths are now visible to the agent, which is an information-disclosure decision the operator makes by granting the caller a policy; there is no setting to hide them.
2. **Validation errors come from the SDK. Still needs design.** A bad enum, a short id or a missing argument is reported as pydantic text with a link, before the server runs, so it has no code and cannot carry advice. Fixing it means taking those parameters as plain strings and validating in the handler, which weakens the schema in `tools/list` and changes which error an existing client sees. Related: accepting a checkpoint by name when one matches is a behaviour change, and checkpoint names are not unique on a real host.
3. **`vm_power`'s result. Done.** It still echoes `vm`, `action` and `done`, and adds `vm_id`, `state` (read back after the call) and, for `shutdown`, a `note` that the guest may still be shutting down. It does not wait, and `done` keeps its meaning (the call was accepted). `delete_vm` now also returns `vm_id`, resolved before the delete (additive). Resolving names in the other results (checkpoint and adapter tools echo the typed name) is not done.
4. **A policy refusal that is not an `Unknown tool`. Still needs design.** Listing the tools that are not offered, with the tier each needs, in `hyperward_policy` would be additive, but registering stubs that return `POLICY_DENIED` defeats the "never see tools you cannot use" rule in `mcp.md`, and neither choice has been made.
5. **The fixed untrusted-text note on every error. Still needs design.** Moving it into a structured field keeps the protection and cuts the noise, but clients that show only the text lose it, and the error text is what existing clients and tests read.
6. **A distinct code for "ambiguous". Still needs design.** Both "no such name" and "two VMs share it" are `NOT_FOUND`. A new code is part of the contract and the broker wire format, so it is not additive. `list_vms` now makes the collision visible beforehand (recommendation 9), which is the additive half.
7. **`.vmcx` versus `.xml`/`.exp`. Done as a correction of the text.** The README's export layout named a `.vmcx` definition that import refuses. The text now says import takes only `.xml` and `.exp`, that exporting from and importing into a real host has not been run (import was `NOT_IMPLEMENTED` when this was written, and is written since 2026-12-03) (nothing of a real export's contents has been seen). Making the real round trip work is still engineering, not wording.
8. **The guest tools were only exercised for their errors. Open.** The fake backend has no guest; the `guest_open` / `guest_start` / `guest_read` loop has not been driven by a newcomer.
9. **Same-name VMs invite mistakes. Done.** Each `list_vms` row has an additive boolean `name_is_unique`, false when another VM has the same name, so an agent sees that it must use the id before it tries the name.
