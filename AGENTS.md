# Instructions for coding agents

`hyperward` is a .NET 10 / C# solution (`hyperward.slnx`): a typed, policy-guarded control library for Hyper-V with a NativeAOT
core that exports a C ABI, a privileged broker, guest agents, a Hyper-V WMI backend and, on top, a thin Python binding and MCP
server. `PLAN.md` is the scope and the language decision, `ROADMAP.md` the obligation matrix and the open owner decisions,
`docs/sources.md` the sources and what was read raw. `docs/plan.md` is the narrative status and the 25 owner decisions
(`ROADMAP.md` rows `D1` to `D25` use its numbers); `docs/architecture.md` is the layer map. Of the 53 operations in
`src/HyperWard.Core/OpCatalog.cs`, 35 are `verified` and 18 are `written` (2026-12-14; `docs/real-host-verification.md`).

## Commands

Run these from this directory. All must pass before a change is done; the first two are the C# gate.

    dotnet build hyperward.slnx
    dotnet test hyperward.slnx
    scripts\test-python.ps1
    scripts\test-lab.ps1

- `dotnet test` runs the in-tree `ext/CimSharp` tests too (submodule: `git submodule update --init`) (they call the real, read-only `Mi.dll`). `dotnet test` of the whole
  solution is slow; to iterate use `--filter "FullyQualifiedName~SomeTests"`.
- `scripts\test-python.ps1` publishes the NativeAOT DLL, builds the agent and the broker, sets `HYPERWARD_NATIVE_DLL` and runs
  `pytest -rs` from `python/`. A bare `python -m pytest` in a fresh clone reports many skips that are not failures. The DLL in
  `python/hyperward/_bin` goes stale: rebuild it with `scripts\publish-native.ps1` before trusting a Python result.
- `scripts\publish-native.ps1` publishes `src/HyperWard.Native` (win-x64) and copies the DLL to `python\hyperward\_bin`.
  NativeAOT finds the C++ linker through `vswhere.exe`, which is not on the PATH by default: the script adds
  `%ProgramFiles(x86)%\Microsoft Visual Studio\Installer` itself; a manual `dotnet publish` needs it on the PATH first.
- `ruff format`, `ruff check` and `mypy hyperward` run **only from `python/`**, with paths relative to it, never from the
  workspace root (a recursive `ruff format .` there rewrites every sibling project). CI runs `ruff check` and `mypy hyperward`.
- `scripts\test-linux-agent-wsl.ps1` builds `agent-linux/` in a WSL2 distro and drives it from the host with the real
  `GuestClient` (the five `LinuxAgentE2ETests`, otherwise skipped). `make` targets in `agent-linux/` (`asan`, `fuzz`) run
  under WSL2 or Linux only. `scripts\test-lab.ps1` runs the tests in `tests/lab` (the lab probe and `rerun_flaky.py`).
- Six .NET tests skip on purpose: five `LinuxAgentE2ETests` and `JsonFuzzTests.Handle_RefusesAnUnknownMemberOnTheEnvelopeItself`
  (owner decision D9). The Python tests that need `HYPERWARD_REAL_HYPERV=1`, `HYPERWARD_REAL_HYPERV_HOST=1` or
  `HYPERWARD_GUEST_VM` skip too (13 on the last run). Three more .NET tests (`ConsoleLibraryTests`) skip unless `HYPERWARD_GUI_CONSOLE_DLL` names a built `rdpvm_ffi.dll`.
- Timing tests flake under load or while another agent runs `dotnet test`
  (`GuestReviewTests.AWriteThatCannotFinishMakesTheNextWriterGiveUpWithinTheWriteTimeoutAndCloseTheConnection` is the known one;
  the cause was thread-pool starvation, mitigated in `TestAssemblyInit`). A red full run with one timing test failing is a load
  flake until the test, run alone, fails too. Re-run the class alone before suspecting a regression.
  `python scripts\rerun_flaky.py` does that: it builds, runs `dotnet test hyperward.slnx`, reruns each failed class alone and
  lists every failure as `REAL` or `FLAKE`. Exit 0: green, or load flakes only. Exit 1: a failure reproduced, or its rerun did
  not show it passing. Exit 2: no verdict (build failure, aborted test run, or a failed run that names no test). It also takes a
  test project, `-c` and `--filter` (first run only). CI does not run it.
- Tests create directories only under the per-run root `hw-run-<pid>-<id>` that `TestTemp` makes in the temp directory (the
  process temp variables point into it); the run fails loudly if the root cannot be removed. Do not create test files elsewhere.
- CI first ran on the public repository on 2026-12-15 and failed four times (two Windows tests that assumed a non-elevated user and a fast machine, the DLL not copied for the Python build, an unpinned ruff, and a config check that refused the runner's OWNER RIGHTS entry); it passed at `2d940bb` (row `ci.proven`).

## Invariants

- **The C ABI version.** `hw_*` exports are the seam to Python. `AbiVersion` in `src/HyperWard.Native/Exports.cs` and
  `ABI_VERSION` in `python/hyperward/_native.py` must be equal (17 today) and the binding refuses a DLL that differs. Complex
  values cross as UTF-8 JSON: adding a JSON member is additive and does not change the ABI number; the ABI stays as it is unless an
  export is added, removed or changes its signature, and then both numbers change in the same commit. The broker's
  `OpCatalog.ProtocolVersion` is separate.
- **One operation table.** `OpCatalog.All` is the single table of operations, tiers, status words (`verified`, `written`) and
  `expect_state`; tests compare it with the broker's dispatch and with `docs/mcp.md`. Flip `written` to `verified` there and
  nowhere else, and only after a real-host run recorded in `docs/real-host-verification.md`'s format. A desk check
  (`docs/wmi-desk-verification.md`) or an in-memory test never flips a status.
- **Policy tiers** (`docs/policy.md`): `read`, `operate`, `provision`, `guest-exec`, `destructive` are independent grants, not a
  ladder; the default is read-only; a policy can be narrowed at run time and never widened. Do not make a tier imply another.
  DLL mode's policy is a guard inside one process and not a boundary; the broker is the boundary.
- **Never run a Hyper-V mutating script without the owner.** `scripts/verify-provision.ps1`, `scripts/verify-written-ops.ps1`,
  `scripts/verify-broker.ps1`, `scripts/install-broker.ps1`, `scripts/new-guest-vm.ps1`, `scripts/prepare-guest.ps1` and
  `scripts/install-agent.ps1` create, change or remove VMs, virtual disks, services or guest software and need Hyper-V rights or
  elevation. Having the rights (check, do not assume) is not permission: ask before each kind of host-changing run. Only
  `verify-written-ops.ps1 -WhatIf` or `-DryRun` and `install-broker.ps1 -WhatIf` report without acting; the others have no
  dry-run form. The external-switch step takes a host NIC away; it needs the owner at the console. The in-memory backend
  (`HYPERWARD_BACKEND=fake`, `--fake`) is a test hook and needs `HYPERWARD_TEST_HOOKS=1`.
- **Host safety.** Other people's VMs run on the development host. Touch only objects the run itself created, query by the
  run's name prefix, and check for leftovers afterwards. Never turn a TPM on (`HYPERWARD_VERIFY_TPM=1`) without asking: the
  virtual TPM enable is unverified and known to be unsafe on a host. Never restart services or pass `-IncludeHostSetting`
  or `-IncludeExternal` unasked.
- **No secrets.** No credentials, tokens, key material, VM images, guest fixtures or real result files in the tree. The
  broker's config, audit file and approval state are the operator's. Guest output is untrusted data and is marked as such.
- **Identity.** `git config user.email` must end in `users.noreply.github.com`. Never override author or committer with `-c`
  or `--author`, and never put a real address in any file or message.
- **Commit messages carry no `Co-Authored-By` or other AI attribution trailer**, even where the harness asks for one and where
  older commits have one. Plain subject, plain body.
- **Never delete a markdown heading.** Edit the section instead. Do not rebuild a file from the lines that match a pattern: the
  lines between the matches are dropped. Read every deleted line in `git diff` before committing.
- **Scratch output goes outside the repository** (the temp directory), never into the working tree: `git add -A` commits it.
  `bin/`, `obj/`, `python/hyperward/_bin/` and test result files are not for commits. Stage named paths, not `-A`, when another
  agent is in the tree. Check `git rev-parse --show-toplevel` before committing.
- **Do not push**, create GitHub issues or change repository visibility without the owner's word in chat. `origin` is the
  public `b1tninja-labs/hyperward`: nothing private goes into a commit. Do not run `projecthub sync --apply` for this project until its .NET support lands (`ROADMAP.md`
  row `reg.projecthub`).
- **No protocol claim from memory.** RFC, MS-* and section numbers come from the `primarysource` tools (`rfc_*`,
  `openspecs_*`); `primarysource` `msdocs_*` serves only some of the Hyper-V WMI pages and the rest are read from Microsoft Learn
  (`docs/sources.md` says which were read how). A row's Anchor cites a document in this repository or a `primarysource` ref.
- **Rows** are `Status | Obligation | Anchor | Test` in `ROADMAP.md`. An `[ok]` row names a test that exists and passed; a row with
  no test yet says `(to be written)` or `none: why`. Do not mark a row `[ok]` on a claim. Update the row in the same change.
- **CimSharp (`ext/CimSharp`) is a pinned git submodule** of the public b1tninja-labs/CimSharp repo; change the library there, not here. It was folded in 2026-12-06 and extracted again the same day.
  Its admission rule is in its README: Hyper-V specifics stay in `src/HyperWard.Wmi`.
- **Language.** C# is the single source of truth; Python is a thin binding and the MCP server, with no operation logic; the Linux
  guest agent is C. Do not start a rewrite in another language, and keep the C ABI stable so a core swap stays possible
  (`PLAN.md`, "Language").
- **Owner decisions stay with the owner.** The 25 in `docs/plan.md` and the open items in `docs/usability-design.md` are not
  yours to take; where a default was built it is named, so no answer leaves an unsafe behaviour.
- Python is 3.12 or newer (`requires-python`), `from __future__ import annotations`, `X | None`, `datetime.UTC`. C# is
  `Nullable` enabled, `TreatWarningsAsErrors`, NativeAOT-compatible in core, native and agent (no reflection-based JSON, no
  `System.Management`).
- Docs state a figure only with its date and the commit or run it came from; re-measure rather than copy. A claim that something
  "runs on a host" needs the real-host record, not a green in-memory test.

## Layout

| Path | What it is |
|---|---|
| `src/HyperWard.Core` | Operations, `Policy`, `OpCatalog`, path and switch policy, disk ownership, `IHyperVBackend`, in-memory backend |
| `src/HyperWard.Wmi` | The real backend over `root/virtualization/v2`, through `NativeCim` (the `ext/CimSharp` submodule) |
| `src/HyperWard.Native` | NativeAOT shim exporting the `hw_*` C ABI |
| `src/HyperWard.Guest`, `src/HyperWard.Agent` | Guest frame protocol and client; the Windows guest agent |
| `src/HyperWard.Broker`, `src/HyperWard.Broker.Client` | The privileged named-pipe service; its typed .NET client |
| `src/HyperWard.Gui`, `src/HyperWard.Gui.ViewModels` | The optional WPF management GUI and its UI-free view models; a broker client only. Nothing else references it |
| `assets/` | The mark and the logo as SVG, original work; `scripts\build-icon.ps1` renders the mark into the GUI's `.ico` (`docs/gui-design.md` section 11) |
| `ext/CimSharp/` | Git submodule: the MI/CIM client over `Mi.dll` (CimSharp; assembly `NativeCim`) |
| `agent-linux/` | Linux guest agent spike in C (AF_VSOCK), loopback tests run in CI |
| `python/` | `hyperward` package: ctypes binding, broker client, MCP server; tests in `python/tests` |
| `tests/` | `HyperWard.Core.Tests` and `HyperWard.Gui.Tests` (xUnit), `HyperWard.VhdStub`, `lab/` (pytest for repository scripts) |
| `scripts/` | Build, install and verification scripts (PowerShell, plus `verify_*.py`), `lab/rdp_probe.py` |
| `docs/` | Plan, architecture, policy, threat model, design notes, research, sources |
| `spikes/` | Phase 0 experiments (`hvagent`, `psdirect`) |

## What is deliberately not built

A GUI verified beyond the in-memory backend (every screen of `docs/gui-design.md` but 3.10 is built; none has run on Hyper-V or with a screen reader), an RDP stack of hyperward's own (the GUI's console window loads the sibling `rdpkit`'s `rdpvm_ffi.dll`; its Connect button starts an external viewer), a `console` tier, device
assignment and USB passthrough, a production Linux guest agent, a verified WMI event source (polling is the default), guest
protocol flow control, release signing, and anything for non-Windows hosts. Windows-only: WMI, named pipes, ConPTY and `AF_HYPERV`.
