<p>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/hyperward-logo-dark.svg">
    <img src="assets/hyperward-logo.svg" alt="hyperward" width="300" height="64">
  </picture>
</p>

# hyperward

**Version 0.0.1, the first public release. Early and incomplete: read "Proven on a real host, and not" before relying on it.** MIT license (`LICENSE`).

A typed, policy-guarded control library for Hyper-V, with an MCP server on top (`hyperward-mcp`, see `docs/mcp.md`). The goal is an MCP equivalent of Hyper-V Manager, plus guest access built for agents: persistent guest sessions, stdin/stdout/stderr streams and terminals.

## Proven on a real host, and not

This section rests only on `docs/real-host-verification.md`, which covers one host (Windows 11 build 26300), through the DLL and not the broker.

**One guest has been booted through hyperward**, by hand on 2026-12-13 and not by a harness: a Windows Server 2025 VM on a differencing disk over an already-prepared image. Its agent answered, and it reached the network through the Default Switch. Installing an operating system from media has not been shown, and every VM in the recorded harness runs had no OS.

Proven (last runs, 2026-12-12: `verify-provision.ps1` 46 passed, 0 failed, 2 not implemented, 2 skipped; `verify-written-ops.ps1 -SkipExternal`, TPM off):

- creating, reading, changing and deleting a VM; virtual disks (dynamic and differencing), attached and detached; private and internal switches and network adapters; virtual DVD drives with ISO images; a thumbnail of the screen of a VM with no OS;
- export, and import of the export once the source VM is deleted (with the source present, import is refused).

Not proven:

- an external switch (not run);
- a virtual TPM: turning one on has not worked on a real host and can disrupt Hyper-V management. Do not use it on a host that matters;
- naming a secure boot template through hyperward (a hand-made probe changed the template; the harness step has not run);
- any of this through the broker, including `expect_state`, `subscribe` and operator approval;
- changing the host's settings.

The earlier runs of power operations, checkpoints and the guest agent are recorded in `docs/phase0.md`, not on that page, and are listed below. The guest agent ran in a Windows Server guest that `scripts\new-guest-vm.ps1` built with the Hyper-V cmdlets, not with hyperward.

## Status

**Phase 0 spikes passed. The read, power, checkpoint and guest-process paths have run on a real Hyper-V host. Most of the provision tier passed its checks on a real host on 2026-12-12 (through the DLL; `docs/real-host-verification.md`).** The test figures below come from runs on 2026-12-13 at `269c382`; `docs/plan.md` ("Where we are") is where they are kept current.

Works today, run on a real host (`docs/phase0.md`):

- `list_vms()` over WMI (read-only), power operations (start, shutdown, turn off, save, pause, resume, reset) and checkpoints (list, take, revert, delete), under the operate and destructive tiers.
- Guest processes through `hyperward-agent` over a Hyper-V socket, with no guest credentials: separate streams or a terminal, persistent sessions (`hyperward.guest`).
- The broker as a virtual service account against the real backend, **for reads only**.

Verified on a real host on 2026-12-12 (`docs/real-host-verification.md`): creating a VM and reading its settings, virtual disk files (made, listed, attached, detached, differencing), virtual DVD drives with ISO images, network adapters, export, import (once the source VM is deleted), delete and `get_thumbnail`. A new VM has fixed memory: exactly `memory_mb`, with dynamic memory off. Of the 53 operations in `OpCatalog` (`src/HyperWard.Core/OpCatalog.cs`), 35 are `verified` and 18 are `written` (2026-12-14), among the `written`: the switch operations (private and internal switches passed, an external one has not been made), `modify_vm` (memory, processors, secure boot and transport passed; TPM did not work on this host and the secure boot template was not run), reading and changing the host settings, the broker's `whoami`, `capabilities`, `audit_tail` and `subscribe`, and nothing has run through the broker with approval. On the real backend, read-only attach and naming a secure boot template refuse with `NOT_IMPLEMENTED` (the template until the operator pins template ids); an external switch needs the `external` type word and an `adapter:NAME` entry in `HYPERWARD_POLICY_SWITCHES`, refused by default.

Delivered to an agent by `hyperward-mcp` over stdio (`docs/mcp.md`), offering only the tools the policy grants, either through the DLL or, with `HYPERWARD_BROKER_PIPE`, through the broker. The broker serves every operation the C ABI does except narrowing a policy, and also `whoami`, `capabilities`, `audit_tail` and `subscribe`; it adds a durable audit file, a config guard, disk ownership, and operator approval on a separate admin pipe. It is tested against the in-memory backend over a real pipe. The Windows service install (`docs/deployment.md`) has not been run.

An optional WPF management GUI (`src/HyperWard.Gui`, a broker client) has every screen of its design but the console slot (3.10). It also has a console window that shows a VM's screen, takes mouse and keys, types the clipboard and plays sound through [rdpkit](https://github.com/b1tninja-labs/rdpkit)'s DLL, run once against a real VM (`docs/gui-design.md` section 10), and a Connect action that starts an external RDP viewer; it has run only against the in-memory backend (`docs/gui-design.md` section 9). Not built: the console slot and the thumbnail column, an RDP stack of hyperward's own, device assignment, and a production Linux guest agent (`agent-linux/` is a spike run only under WSL2).

**Tests**, on the last run (2026-12-13 at `269c382`), each suite with its one test of the real host's VM list left out: `dotnet test hyperward.slnx` ran `HyperWard.Core.Tests` 2165 tests (2159 passed, 6 skipped on purpose), `HyperWard.Gui.Tests` 93 passed and the `ext/CimSharp` tests 60 passed; the Python suite 672 passed and 12 skipped through a NativeAOT build of the DLL (`scripts\test-python.ps1`); the lab probe's tests are separate (`tests/lab`, 16 passed, `scripts\test-lab.ps1`); `ruff check` over `python/`, `tests/lab` and `scripts/lab` and `mypy hyperward` were clean. The skips need a real Hyper-V, a guest running the agent, or a Linux agent in WSL2. To run them: `git submodule update --init`, then `dotnet test hyperward.slnx` and `scripts\test-python.ps1`; the details are under Building. A green run proves the in-memory behaviour and the code's agreement with itself, not that Hyper-V accepts it.

**Since the previous edit of this page** (all of it checked against the in-memory backend, loopback or by reading; none of it on a real Hyper-V host):

- Mutation sweeps: a fifth sweep covered the guest-execution path (302 mutations; 120 survived the existing tests, 100 were then killed by new tests and 20 judged equivalent); it found one real bug in `GuestClient`, which was fixed (`docs/mutation-sweep.md`). The threat model's risks are traced to the code and the test that fails without it in `docs/threat-traceability.md`.
- The WMI backend was checked against Microsoft's pages by reading only: 74 match, 5 mismatches fixed, 41 unconfirmed. Nothing was run on a host and no operation changed status (`docs/wmi-desk-verification.md`).
- A stress and soak test drives a real broker over a real named pipe with 64 hostile and well-behaved clients (`docs/stress.md`). A performance baseline measured over the in-memory backend and loopback, with no Hyper-V numbers (`docs/performance.md`, `scripts/bench.py`), and a record of which components build and run on which platforms, including that the win-arm64 NativeAOT link is blocked (`docs/platforms.md`).
- The Linux agent spike gained non-blocking, bounded outbound writes, and AddressSanitizer and fuzz targets (`make asan`, `make fuzz`; `agent-linux/README.md`). It is still a spike, run only under WSL2.
- The Python broker client has an optional per-reply read timeout (`HYPERWARD_BROKER_TIMEOUT`, `docs/mcp.md`); the MCP tools and the broker client are fuzzed (`python/tests/test_fuzz_mcp.py`, `test_fuzz_broker.py`).
- `subscribe` takes its events through an event-source abstraction in the hub (`docs/event-source.md`). The broker polls by default; `HYPERWARD_VM_EVENTS=wmi` selects a WMI source (`WmiVmEvents` and `VmIndicationMapper`, over `nativecim` `MiSession.Subscribe`) that is written but unverified on a host; its `WITHIN 2` is provider polling, not push, so no latency gain over polling is claimed.
- A finding from the performance baseline: the guest protocol has no flow control, so output beyond the host's 4 MiB per-channel buffer is dropped for a slow reader (`docs/performance.md`); it is an owner question in `docs/plan.md`.
- Mutation sweeps, continued. A sixth sweep covered the agent's child processes and session, the guest table and client, thumbnails, the broker client's timeout and the MCP `vm_id` results (259 mutations; 91 survived, 63 were killed by new tests and 28 judged equivalent). A seventh covered the whole-broker review fixes (110 mutations; 42 survived, 31 killed by new tests, 11 equivalent). Neither found a bug or changed production code (`docs/mutation-sweep.md`). A first sweep of the Linux guest agent (472 mutations run, 279 survived, 167 then killed, 112 equivalent) found and fixed one bug, an Error frame losing its closing quote (`docs/mutation-sweep-agent-linux.md`).
- Third whole-broker review fixes (`docs/threat-model.md`): the tier is checked before the VM lock and before the request's shape; a blank `vms` entry no longer means any VM; `audit_tail` reads without the append lock; a config member written twice is refused; a pipe client that cannot be identified is dropped and audited; the event hub survives any poll or source failure; the differencing size cap no longer wraps; `vm_import` refuses a TPM definition without `allow_tpm`.
- Test deflake: the suite's timing failures came from thread-pool starvation; `TestAssemblyInit` raises the pool minimum, the VHD inspector's output readers run on dedicated threads, and tests that assert concurrency use dedicated threads.
- The VHD inspector's disk identity is now `disk:dataWrite:fileWrite`, so a Windows differencing chain is no longer read as a loop. `docs/research/vhdx-guid-and-parent-locator.md` records what MS-VHDX and MS-DTYP fix for GUID byte order and the parent locator, and two open policy questions (`volume_path` and stale absolute parent paths).
- Specification re-reads (`openspecs`, 2026-12-04): the WebAuthn channel name `WebAuthN_Channel` is confirmed from MS-RDPEWA 2.1, and the RDP negotiation, pre-connection and licensing findings are in `docs/research/rdp-over-hvsocket.md`. MS-VMMP is not published: the `primarysource` catalogue is complete and does not list it.
- Key protector: an opt-in route `HYPERWARD_TPM_KEY_PROTECTOR=wmi` (the HGS WMI namespace: `MSFT_HgsGuardian.NewByGenerateCertificates`, `MSFT_HgsKeyProtector.NewByGuardians`) is written and **unverified on a host**; unset keeps the PowerShell route. `nativecim` gained `InvokeStatic`, `AddInstance` and `AddInstanceArray` for it (`docs/provision-design.md`). `MiSession.Subscribe` was added there afterwards for the WMI event source. Those `nativecim` changes are part of CimSharp, the `ext/CimSharp` submodule (owner decision 23, resolved). The same route's reading results (MS-KPS, MS-HGSA, MS-WMI, MS-WMIO) are in `docs/provision-design.md`: they define no Hyper-V key protector interface and do not settle the text form of an embedded instance. The HGS client is `HgsWmiClient`; it is written and unverified on a host.
- The WMI backend reads back the switch a connected adapter lands on and refuses a mismatch (`NetworkLogic.RequireConnectedTo`; `docs/wmi-desk-verification.md`).
- `scripts/lab/rdp_probe.py`: a standard-library lab tool that sends one X.224 Connection Request over TCP (route A) or `AF_HYPERV` (route B, untested on a host) and writes the raw reply outside the repository (`docs/research/rdp-over-hvsocket.md`). `scripts/test-python.ps1` runs the whole Python suite with everything built. `docs/platforms.md` and `docs/performance.md` hold the platform record and the baseline. The guest flow-control options are written up for owner decision 17 (`docs/guest-flow-control-design.md`); nothing is implemented.

- Boot settings (2026-12-05): `modify_vm` takes `network_boot_protocol` (`ipv4` or `ipv6`, generation 2) and, for generation 1, `boot_order`; generation 2 `boot_order` answers `NOT_IMPLEMENTED` because nothing documents which `BootSourceOrder` entry is which device. The ABI did not change for these. Written, unverified on a host (`docs/provision-design.md`, "Network boot protocol and generation 1 boot order").
- Legacy network adapter: `add_vm_nic` takes `adapter_kind` `synthetic` (default) or `legacy` (generation 1, emulated), through core, the WMI backend, the broker, Python and MCP. The `ResourceSubType` string for the legacy port is unconfirmed (`docs/wmi-desk-verification.md`); written, unverified on a host.
- Test hygiene: tests create their directories only under one per-run root `hw-run-<pid>-<id>` in the temp directory (`TestTemp`), removed at exit with a loud failure if it cannot be; an agent test's log leak on a failed start was fixed.
- `pxekit`, a network-boot lab project (a Rust workspace at `D:\code\pxekit`, local only: no remote, not registered in `PORTFOLIO.md`, scaffold status). Its `docs/research/hyperv-network-boot.md` is the Hyper-V research behind the boot settings above. What hyperward still lacks for it: the generation 2 `BootSourceOrder` write method is unconfirmed, and nothing has run on a real host. Publishing hyperward and pxekit on GitHub is an owner question (`docs/plan.md`).

**Decisions waiting on the owner** are listed in `docs/plan.md`, section "Decisions needed from the owner" (25 items; where a default was built, it is named). How the pieces fit together, what runs with which rights and which interfaces are stable: `docs/architecture.md`. All documents, with their status, are indexed in `docs/README.md`.

## Layout

| Path | What it is |
|---|---|
| `src/HyperWard.Core` | C# core: models, backend interface, policy tiers. NativeAOT-compatible. |
| `src/HyperWard.Wmi` | The real backend, over `root/virtualization/v2` through `NativeCim`, the MI client from the `ext/CimSharp` submodule. |
| `src/HyperWard.Native` | NativeAOT shim that exports the C ABI (`hw_*` functions, ABI version 17) for Python. |
| `src/HyperWard.Guest` | Host side of guest access: the agent protocol, Hyper-V socket addressing, argument quoting, and `GuestClient`. Shared with the agent. |
| `src/HyperWard.Agent` | Guest agent: a self-contained exe that runs processes (pipes or ConPTY) for the host over a Hyper-V socket, with no guest credentials. |
| `src/HyperWard.Broker.Client` | The typed .NET client for the broker's JSON protocol (and the admin pipe). The GUI uses it. |
| `src/HyperWard.Gui`, `src/HyperWard.Gui.ViewModels` | The optional WPF management GUI and its UI-free view models (first milestone). `dotnet publish src/HyperWard.Gui -c Release`. |
| `src/HyperWard.Broker` | The privileged broker: a named-pipe service that holds the Hyper-V rights and checks each caller's policy on every request. Serves reads, power, checkpoints, the provision tier and guest sessions; see `docs/phase0.md` (spike 3) and `docs/plan.md` (workstream B). |
| `agent-linux/` | A Linux guest agent spike in C (AF_VSOCK, pipe and pty modes), with loopback tests in CI. Only run under WSL2. |
| `tests/HyperWard.Core.Tests` | xUnit tests (2165 on the last run, 2159 passed and 6 skipped, one left out): the core and policy, the WMI mapping and logic, `GuestClient` against the agent's session in-process, the broker against the in-memory backend (audit, approval, config guard, GUI operations), the VHD inspector and seeded fuzz tests. |
| `tests/lab` | pytest tests of `scripts/lab/rdp_probe.py` against a loopback fake server (16 tests) and of `scripts/rerun_flaky.py` against a fake `dotnet`, kept outside `python/` so they stay out of the sdist; run with `scripts\test-lab.ps1`. |
| `tests/HyperWard.VhdStub` | A stub `vhdkit-cli` the inspector tests run as a child process. |
| `spikes/` | Phase 0 experiments: `hvagent` (host client and agent tests), `psdirect` (PowerShell Direct harness). |
| `scripts/` | Build, guest-fixture and verification scripts: `publish-native`, `publish-agent`, `fetch-guest-fixture`, `prepare-guest`, `install-agent`, `new-guest-vm`, `verify-broker`, `verify-provision` (with `verify_provision.py`), `verify-written-ops` (with `verify_written_ops.py`), `test-linux-agent-wsl`, `verify-wheel` (with `verify_wheel.py`), `test-python` (the full Python run, see Building), `test-lab` (the lab-tool tests), `rerun_flaky.py` (`dotnet test`, then each failed class alone, to tell load flakes from real failures), and `lab/rdp_probe.py` (a lab tool for the first real RDP handshake capture, not in the wheel). |
| `python/` | The `hyperward` Python package: a `ctypes` binding over the native DLL, the broker client, the MCP server, and typed models. Its tests are in `python/tests` (672 passed and 12 skipped on the last run, one test left out). |
| `docs/architecture.md` | One page: the layers, which process holds which rights, what is language-specific, and the three stable interfaces (C ABI, broker JSON protocol, guest frame protocol). |
| `docs/phase0.md` | Phase 0 spike goals, results and the record of each provision step, in the order the work landed, with a contents list. |
| `docs/plan.md` | Where we are, the five workstreams (provision tier, broker, `rdpkit`, devices, GUI), and the decisions needed from the owner. |
| `docs/quickstart.md` | A guided path in three tracks (Python library, MCP server under a policy, broker under a config); every runnable block is executed by `python/tests/test_quickstart.py` against the fake backend. |
| `docs/usability-pass.md` | What a newcomer agent found driving the MCP server through twelve tasks, what was fixed in the wording, and the design recommendations still open. |
| `docs/mcp.md` | The MCP server: tools by tier, limits, and what it is not. |
| `docs/policy.md` | The policy tiers, what each call needs, the broker's config, audit file, operator approval and disk ownership, and what the policy is not. |
| `docs/threat-model.md` | The consolidated threat model, checked against the code and tests: boundaries, ranked residual risks, and what an operator must do to run this safely. |
| `docs/provision-design.md` | The provision tier's design (all six steps are written; the design is kept as the record). |
| `docs/deployment.md` | Installing the broker as a Windows service (`scripts\install-broker.ps1`, `uninstall-broker.ps1`): locations, ACLs, account choice, and what an administrator must verify. Not yet run. |
| `docs/mutation-sweep.md`, `docs/threat-traceability.md`, `docs/wmi-desk-verification.md` | Mutation sweeps (seven for the C# and Python code, and one of the Linux agent in `docs/mutation-sweep-agent-linux.md`), each risk traced to its code and test, and the WMI backend desk-checked against Microsoft's pages (reading only, nothing run on a host). |
| `docs/stress.md`, `docs/performance.md`, `docs/platforms.md`, `docs/event-source.md` | The stress test, the performance baseline (no Hyper-V numbers), the platform support record, and the event-source design for `subscribe`. |
| `docs/real-host-verification.md` | How to run the provision tier against a real Hyper-V in one pass, and what comes back. |
| `docs/guest-flow-control-design.md` | Options for guest protocol flow control (owner decision 17); a design, nothing implemented. |
| `docs/gui-design.md` | Management GUI spec; section 9 says what is built. |
| `docs/research/` | The research reports and notes this design comes from (library design, Python/.NET interop, WMI disks and adapters, devices matrix, Linux guests, RDP client evaluation, GUI, passkey spec map). Dated snapshots; the code and `docs/plan.md` are current. |

## Design in one paragraph

C# is the single source of truth. The core is compiled with NativeAOT into a self-contained DLL, so Python users don't need .NET installed. Python gets a thin `ctypes` layer and typed dataclasses. Complex values cross the C boundary as UTF-8 JSON, but that is an internal detail, not a public RPC contract. WMI access goes through an AOT-safe layer (CimSharp, the `ext/CimSharp` submodule, over Windows' `Mi.dll` C API) because `System.Management` doesn't work under NativeAOT.

## Safety stance

- Read-only by default. Operations are grouped into tiers: read, operate, provision, guest-exec, destructive. Every native call is checked against a policy (`HYPERWARD_POLICY`, optionally limited to listed VMs; plus `HYPERWARD_POLICY_LIMITS`, `_PATHS`, `_EXPORT_PATHS` and `_SWITCHES` for the provision tier), and it can be narrowed at run time but never widened. See `docs/policy.md`. **This is a guard inside one process, not a security boundary:** code in the same process can change the configuration before the library loads, so the real boundary is the broker below.
- Hyper-V Administrators is not a security boundary from full Administrators, so the agent-facing process should not hold Hyper-V rights directly. Privilege belongs in a separate broker service that checks policy on every call: `src/HyperWard.Broker`, which the MCP server uses when `HYPERWARD_BROKER_PIPE` is set (`docs/mcp.md`).
- Guest output is untrusted data.

## Building

The MI/CIM client over `Mi.dll` lives in the public `b1tninja-labs/CimSharp` repository, pinned here as the `ext/CimSharp` submodule, so clone with `--recurse-submodules` (or run `git submodule update --init`).

Prerequisites:

- .NET 10 SDK (`global.json` pins 10.0.100, rolling forward to later feature bands)
- Visual Studio with the C++ build tools (needed for NativeAOT on Windows)
- Python 3.12 or later, for the `python/` package

Build and test the C# projects (everything in `hyperward.slnx`: core, WMI backend, native shim, guest client, agent, broker and the tests):

```bash
dotnet build
dotnet test
```

Build the NativeAOT DLL (`hyperward_native.dll`):

```bash
dotnet publish src/HyperWard.Native -c Release -r win-x64
```

NativeAOT finds the C++ linker through `vswhere.exe`, which is not on the PATH by default. If the publish cannot find it, put `%ProgramFiles(x86)%\Microsoft Visual Studio\Installer` on the PATH first. `scripts\publish-native.ps1` does that, publishes, and copies the DLL to `python\hyperward\_bin`. The DLL lands in `src\HyperWard.Native\bin\Release\net10.0-windows\win-x64\publish`. Python finds it through `python\hyperward\_bin`, or through `HYPERWARD_NATIVE_DLL` when no packaged DLL exists: that path must be absolute, an existing file, and not owned or writable by a non-administrator (best effort), or `HYPERWARD_ALLOW_UNSAFE_DLL=1` is set (tests only; it also lets the variable override a packaged DLL).

Wheel. `scripts\publish-native.ps1` publishes the DLL into `python/hyperward/_bin/`, then `python -m build --wheel python` builds a `py3-none-win_amd64` wheel that contains it (the build refuses to run without the DLL; the sdist, from `--sdist`, leaves it out). `scripts\verify-wheel.ps1` does all of that in scratch venvs and checks the tag, contents, entry point, `import hyperward` and the `hyperward-mcp` tool list against `docs/mcp.md`; pass `-Dll <path>` to use an already built DLL.

Python tests (`pip install -e "python[dev,mcp]"` first, or at least `pytest`; `mcp` is needed for the MCP tests):

```bash
cd python
python -m pytest
```

**Full run.** A bare `python -m pytest` in a fresh checkout skips most of the suite: tests skip for want of the DLL, the agent and the broker (agent and broker "not built", the `.exe` files are not there until `dotnet build`). From the repository root, `scripts\test-python.ps1` does the whole thing: it publishes the DLL (`scripts\publish-native.ps1`), runs `dotnet build` for `src\HyperWard.Agent` and `src\HyperWard.Broker`, sets `HYPERWARD_NATIVE_DLL` to `python\hyperward\_bin\hyperward_native.dll` and runs `python -m pytest -rs` from `python/` (extra arguments go to pytest). It sets nothing else: `HYPERWARD_ALLOW_UNSAFE_DLL` and `HYPERWARD_TEST_HOOKS` stay the tests' own per-test business. With one test of the real host's VM list left out, the result was 672 passed and 12 skipped (2026-12-13); the lab-tool tests are not part of it, run them with `scripts\test-lab.ps1` (73 tests collected on 2026-12-16 at `4e18fda`: 32 PXE runner, 16 RDP probe, 18 rerun_flaky, 7 mutate; `python -m pytest tests/lab` from the repository root); the 12 need a real host (10 for `HYPERWARD_REAL_HYPERV=1`, 1 for `HYPERWARD_REAL_HYPERV_HOST=1`, 1 for `HYPERWARD_GUEST_VM`).

What runs depends on what is built. Without a DLL only the fake-library tests run and the rest skip. With `HYPERWARD_NATIVE_DLL` set to the DLL, the binding, policy, power, checkpoint, provision and MCP tests run through the real DLL with the in-memory backend (`HYPERWARD_BACKEND=fake`, set by the tests in child processes together with the `HYPERWARD_TEST_HOOKS=1` opt-in that every test hook requires; the tests also set `HYPERWARD_ALLOW_UNSAFE_DLL=1` because a build folder is user-writable. The broker needs `--fake --test-hooks`). The guest tests also need the agent and the broker tests need the broker, both of which `dotnet build` leaves in their `bin\Debug\net10.0-windows` directories (or point `HYPERWARD_AGENT_EXE` and `HYPERWARD_BROKER_EXE` at another build). With `HYPERWARD_GUEST_VM` naming a VM that runs the agent, the guest tests also run against a real guest. `HYPERWARD_REAL_HYPERV=1` turns on the tests that touch a real Hyper-V (power, checkpoints and the provision tier in `test_real_provision.py`) and needs Hyper-V rights.

Everything above runs against the in-memory backend, apart from the read-only tests that list the host's VMs. What has run against a real Hyper-V is stated near the top of this page; `docs/real-host-verification.md` is how someone with Hyper-V rights runs the provision tier in one pass (`scripts\verify-provision.ps1`) and sends the results back.
