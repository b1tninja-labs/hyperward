# hyperward (Python)

Python binding for hyperward. It loads `hyperward_native.dll`, the NativeAOT build of the C# core, through `ctypes`, so no .NET runtime is needed.

```python
import hyperward

for vm in hyperward.list_vms():
    print(vm.name, vm.state)
```

Power operations need the `operate` tier (`HYPERWARD_POLICY="read,operate"`). They wait for Hyper-V to finish, except `shutdown`, which returns once the guest has accepted the request, so the VM can still be Running for a few seconds:

```python
from hyperward import PowerAction, power

power("my-vm", PowerAction.START)      # start, shutdown, turn_off, save, pause, resume, reset
```

An action that doesn't fit the VM's state (starting a running VM) raises `INVALID_STATE`; the VM is left alone.

`hyperward.policy.get()` returns a `PolicyInfo`: `tiers` and `vms`, and also what the caller may do within them, so a limit need not be learned from a refusal: `limits` (`memory_mb`, `processors`, `vms`, `disk_gb`, `fixed_disks`), `paths`, `export_paths`, `switches` (`types`, `ids`) and `trust_existing_disks`. Through the broker it also has `approval_ops`, the operations held for an operator's approval (`None` with the DLL, which has no approval), and what the broker says about itself and this caller: `caller`, `server`, `matched`, `vhd_inspector`, `broker_version` and `protocol_version`. A held call raises `HyperWardError` with code `APPROVAL_REQUIRED` (11) and an `approval_id`. `hyperward.policy.capabilities()` and `hyperward.policy.audit_tail()` give the broker's operation table and this caller's own audit records (the DLL has the table, and no audit file). Each is `None` when the source did not report it. The same fields come back from `hyperward_policy` in `hyperward-mcp`.

Checkpoints: listing needs `read`, taking and reverting need `operate`, deleting needs `destructive`. A checkpoint is named by its id, not its name:

```python
from hyperward import apply_checkpoint, create_checkpoint, delete_checkpoint, list_checkpoints

before = create_checkpoint("my-vm", "before the change")    # returns a Checkpoint
apply_checkpoint("my-vm", before)                            # a running VM is turned off first
delete_checkpoint("my-vm", before)                           # merged into the next checkpoint
```

Creating a VM needs `provision` on no VM in particular, so a policy with a VM scope refuses it. The VM is made powered off, with no disks and no adapter, and `HYPERWARD_POLICY_LIMITS` caps what it may ask for. Settings are read back with `read`:

```python
from hyperward import create_vm, get_vm_settings

vm = create_vm("scratch", generation=2, memory_mb=2048, processors=2)   # returns a VmInfo
get_vm_settings(vm.id)                                                  # a VmSettings, as the host reports it
```

A new VM has fixed memory: exactly `memory_mb`, with dynamic memory off, so it cannot grow past what the policy allowed.

Changing an existing VM takes `provision` on that VM. Only five settings can change, and the call returns what the host reports afterwards (a change the host did not apply is an error). Memory, processors and secure boot need the VM off. The host's enhanced session mode is host-wide, so it needs `provision` with no VM scope. This sets the transport an Enhanced Session uses; it does not make a security key usable in a guest:

```python
from hyperward import get_host_settings, modify_vm, set_enhanced_session_mode

modify_vm("scratch", memory_mb=4096, processors=2)
modify_vm("scratch", enhanced_session_transport="hvsocket")
set_enhanced_session_mode(True)
get_host_settings()                                                     # enhanced_session_mode, default_vhd_path
```

Exporting and importing need `provision`. An export goes to a new directory inside `HYPERWARD_POLICY_EXPORT_PATHS`, which must be separate from (not inside, containing or equal to) `HYPERWARD_POLICY_PATHS`; with it unset, export is refused. An import reads its definition from an export path or an attach path, and the disks it names must be inside `HYPERWARD_POLICY_PATHS`. An export copies disk contents into a new directory, so keep those paths out of the caller's reach. An import always gets a new id and is refused, leaving nothing behind, if its definition would attach a file outside the paths. An import accepts only a definition ending in `.xml` or `.exp` (anything else, a `.vmcx` included, is refused with `INVALID_ARGUMENT`), and on the real backend import is `NOT_IMPLEMENTED`. So only the in-memory backend can run the round trip below; exporting from, and importing into, a real host is not yet possible, and what a real export puts on disk (and whether it has an `.xml` or `.exp` definition) has not been seen: `export_vm` returns `ExportInfo`, whose `definition_path` is the definition file to give `import_vm`; it is `None` when that file could not be identified for certain.

```python
from hyperward import export_vm, import_vm

export_vm("scratch", r"D:\exports\scratch")              # the VM must be Off or Saved
import_vm(r"D:\exports\scratch.xml")                   # a .vmcx, .xml or .exp file in an allowed directory; in-memory backend only
```

Deleting a VM takes the destructive tier and the VM's exact current name. It must be Off or Saved (turn a running one off first), and its disk files stay:

```python
from hyperward import delete_vm

delete_vm("scratch", confirm_name="scratch")
```

Disks need `provision` and an allowed directory: with `HYPERWARD_POLICY_PATHS` unset every call is refused. A VM must be off to attach or detach, and detaching never deletes the file:

```python
from hyperward import attach_disk, create_vhd, detach_disk, list_disks

attach_disk("scratch", r"D:\vms\scratch.vhdx", create_size_gb=20)   # makes the file, then attaches it
disk = list_disks("scratch")[0]
detach_disk("scratch", disk)                                         # the file stays
```

Switches and adapters need `provision` (deleting a switch needs `destructive`). An adapter may be connected only to a switch `HYPERWARD_POLICY_SWITCHES` allows (ids or the words `private`, `internal`, `external`; unset means private only, because the host's Default Switch NATs to the outside). A VM must be off to change its adapters:

```python
from hyperward import add_nic, connect_nic, create_switch, delete_switch, disconnect_nic, remove_nic

lab = create_switch("lab")                       # private: guests only, no host adapter
nic = add_nic("scratch", name="net0")
connect_nic("scratch", nic, lab)                 # a switch id, or a name that matches exactly one
disconnect_nic("scratch", nic)
remove_nic("scratch", nic)
delete_switch(lab)                               # refused while adapters are connected
```

Run processes inside a guest that runs `hyperward-agent` (see `scripts/new-guest-vm.ps1`). This needs Hyper-V rights on the host and no guest credentials:

```python
from hyperward import guest

with guest.connect("hw-guest") as g:
    r = g.run(["cmd.exe", "/c", "ver"])            # stdout, stderr, exit_code
    shell = g.start(["powershell.exe"], pty=(120, 30))
    shell.read_until(b"PS ")
    shell.write(b"Get-Date\r")
```

Closing the connection kills every process it started. Everything a guest prints is untrusted data.

Guest access needs the `guest-exec` tier, and the default policy is read-only. Grant it with `HYPERWARD_POLICY="read,guest-exec"` (optionally `HYPERWARD_POLICY_VMS` with VM ids) before the library loads. A caller that was never granted it gets `POLICY_DENIED`. After that the policy can only be narrowed:

```python
from hyperward import policy

policy.restrict(tiers=["read"])   # guest start and write are denied from here on
```

See `docs/policy.md`. It is a guard inside one process, not a security boundary. `docs/quickstart.md` is a guided path through all of this, and its examples run in the test suite.

An MCP server exposes all of this to an agent, offering only the tools the policy grants: `python -m hyperward.mcp_server` (`pip install "hyperward[mcp]"`; see `docs/mcp.md`).

Set `HYPERWARD_NATIVE_DLL` to the DLL's path during development (building it: see the repository README). The wheel (`hyperward-<version>-py3-none-win_amd64.whl`, 64-bit Windows only) ships it in `hyperward/_bin/`, so an installed package needs no variable; the binding checks the DLL's ABI version (13) for equality. Without Hyper-V rights, `list_vms()` raises `HyperWardError` with code `ACCESS_DENIED`; `HYPERWARD_BACKEND=fake` selects the in-memory backend (one VM, `fake-vm`, to start with) for tests, and only together with `HYPERWARD_TEST_HOOKS=1`: without it the call fails with `POLICY_DENIED` naming that variable (the same holds for `HYPERWARD_GUEST_LOOPBACK_TCP`; the broker's `--fake` needs `--test-hooks`). A `HYPERWARD_NATIVE_DLL` path must be absolute and an existing file, and on Windows its file and folder must not be owned or writable by a non-administrator; `HYPERWARD_ALLOW_UNSAFE_DLL=1` skips that check and lets the variable override a packaged DLL (tests only). There is no signature check.

The same functions can go through the broker instead of the DLL, so the calling process holds no Hyper-V rights: `hyperward.broker.connect("hyperward-broker")` returns a library to pass as `lib=` to any function, and the MCP server does this when `HYPERWARD_BROKER_PIPE` is set. The broker's config, not `HYPERWARD_POLICY*`, then decides what the caller may do, and `policy.restrict` is refused. The provision tier has not run against a real Hyper-V, through either door.

Two things exist only through the broker. First, every function that changes one VM (`power`, `create_checkpoint`, `apply_checkpoint`, `delete_checkpoint`, `modify_vm`, `export_vm`, `delete_vm`, `attach_disk`, `detach_disk`, `add_nic`, `connect_nic`, `disconnect_nic`, `remove_nic`) takes an optional `expect_state`, the state the VM must be in when the call runs. It is one of `Running`, `Off`, `Saved`, `Paused` or `Transitioning` (or the matching `VmState`), checked here before anything is sent; the broker then refuses with `INVALID_STATE`, changing nothing, if the VM has moved on. The DLL has no such check, so with it the argument is refused with `NOT_IMPLEMENTED` rather than ignored:

```python
lib = hyperward.broker.connect("hyperward-broker")
power("my-vm", "turn_off", expect_state="Running", lib=lib)   # INVALID_STATE if it is no longer Running
```

Second, `lib.subscribe()` opens the broker's `subscribe` operation on a connection of its own (never a pooled one; read tier, and the broker caps a caller's subscriptions): a snapshot, then one event per VM added, removed, renamed or changed in state. Iterating ends quietly when the broker says it is closing or the connection drops (`end_reason` says which); `read_timeout` bounds each wait (iteration then raises `TIMEOUT`, while `get(timeout)` returns `None`), and `close()`, from any thread, stops a waiting reader. VM names in events are the host's text and are not cleaned here (the MCP tools clean them). There is no resume: subscribe again for a fresh snapshot.

```python
with lib.subscribe(read_timeout=30) as sub:
    print([v.name for v in sub.snapshot])
    for event in sub:                      # VmEvent: seq, change, vm_id, name, state, previous
        if event.change == "state" and event.state == hyperward.VmState.OFF:
            break
```

`hyperward-mcp` offers both: an optional `expect_state` on each of those tools, and `wait_for_vm_state` (read tier, at most 55 seconds per call), a bounded wait built on `subscribe`. See `docs/mcp.md`.
