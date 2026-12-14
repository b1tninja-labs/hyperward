# hyperward plan

Written 2026-12-06. hyperward is a typed, policy-guarded control library for Hyper-V with an MCP server on top: an MCP equivalent
of Hyper-V Manager, plus guest access built for agents (persistent guest sessions with separate streams or a terminal). It is the
project the rest of the portfolio's Hyper-V and RDP work grew out of, and it was registered in `PORTFOLIO.md` only on this date
(the text is in `docs/portfolio-row.md`). `ROADMAP.md` holds the obligation matrix and every open owner decision;
`docs/sources.md` holds every source with how it was read; `docs/plan.md` is the narrative status, the five workstreams and the
25 numbered owner decisions; `AGENTS.md` holds the commands and invariants. This file does not repeat the status: it fixes the
scope, the boundaries and the language decision.

## Scope

A Windows host library and service. It lists, powers, checkpoints, provisions (VMs, virtual disks, switches, adapters, settings,
export, import, delete) and runs processes inside guests over a Hyper-V socket with no guest credentials. Every call is checked
against a policy of five independent tiers (`read`, `operate`, `provision`, `guest-exec`, `destructive`), read-only by default
(`docs/policy.md`). The privileged side is a broker service that holds the Hyper-V rights, identifies the caller from the pipe,
audits, and holds requests for operator approval; the agent-facing side holds none (`docs/architecture.md`,
`docs/threat-model.md`).

Three interfaces are meant to outlive their implementations: the C ABI (`hw_*`, version 14), the broker's JSON line protocol
(`OpCatalog.ProtocolVersion`) and the guest frame protocol. Everything else is internal.

## State, in one paragraph

Measured 2026-12-13 at `269c382`: `dotnet test hyperward.slnx` with one test left out ran `HyperWard.Core.Tests` 2165 tests
(2159 passed, 6 skipped on purpose, none failed), `HyperWard.Gui.Tests` 93 (all passed) and the `ext/CimSharp` tests 60 (all
passed); the Python suite, with one test left out, 672 passed and 12 skipped through `scripts\test-python.ps1`'s DLL; `tests/lab` 16 passed. The two
left out list the real host's VMs, read-only. Of the 43 operations in `OpCatalog.cs`, 33 are `verified` on a real host and 10
are `written`. Nothing has run in GitHub Actions. The real-host harnesses have run on one host
(`docs/real-host-verification.md`), not through the broker.

## Boundaries

- **Windows only, Hyper-V only.** WMI over `root/virtualization/v2`, named pipes, ConPTY and `AF_HYPERV` are host features. The
  in-memory backend runs anywhere .NET does and is a test hook (`HYPERWARD_TEST_HOOKS=1`), not a product.
- **Guard in the process, boundary in the broker.** DLL mode's policy is a guard inside one process. The broker is the boundary;
  anyone in Hyper-V Administrators bypasses it (`docs/threat-model.md`, R8).
- **Describe nothing it cannot prove.** `verified` means it ran on a real host and the run is recorded; a desk check against
  Microsoft's pages (`docs/wmi-desk-verification.md`) or an in-memory test never changes a status.
- **Mechanism lives in CimSharp, Hyper-V lives in `src/HyperWard.Wmi`.** The mechanism-only MI/CIM client (assembly
  `NativeCim`) is the `ext/CimSharp` submodule of the public CimSharp repository (row `nativecim.replace`; owner decision
  D23). It was folded in under `nativecim/` on 2026-12-06 and replaced by the submodule the same day. Its admission rule is
  in `ext/CimSharp/README.md`; change the library there, not here.
- **RDP is not here.** The sans-I/O RDP codec is the sibling `rdpkit` (Rust). hyperward would be the host for its Hyper-V
  transport; the research is `docs/research/rdp-over-hvsocket.md`. RDP brings guest credentials back, which the guest channel
  deliberately avoids, so it needs its own tier first (R25, D16).
- **Network boot is `pxekit`'s.** hyperward supplies the Hyper-V side only: boot order, network boot protocol, the legacy
  adapter. `pxekit` is local only and unregistered (D24).
- **Disk files stay.** `delete_vm` never deletes a VHDX; export roots and attach roots never overlap; an existing disk is
  attached only through the parent-chain check and the ownership record (`docs/policy.md`).

## What is deliberately not built

- The GUI beyond its first milestone. `docs/gui-design.md` is a design for ten screens; the owner chose WPF (D1), and the shell,
  the VM list and a Connect action are built (section 9). The rest are placeholders.
- A `console` tier. `get_thumbnail` sits under `read`, a stand-in; thumbnails and RDP expose guest screen contents (R24, R32; D2).
- Any RDP connection, device assignment (DDA, GPU-P), USB over IP, physical disk passthrough (D6, D7, D8).
- A production Linux guest agent. `agent-linux/` is a spike in C, run only under WSL2; the recommendation (a NativeAOT vsock
  agent sharing the frame protocol) is not accepted (`docs/research/linux-guests.md`).
- Guest protocol flow control (D17): output past the 4 MiB per-channel buffer is dropped and the limit is documented.
- Admin operations on the caller pipe (D5), per-caller rate limits (D21), a configurable guest idle timeout.
- Read-only disk attach and naming a secure boot template until the operator pins template ids (`NOT_IMPLEMENTED` on the real
  backend, listed per operation by `capabilities`), and generation 2 `boot_order` (the write method is unconfirmed).
- Release signing of the DLL or the broker (D11), a published package, a public repository (D24).
- A second host OS, win-arm64 NativeAOT (blocked at the link, `docs/platforms.md`), and a non-C# core (below).

## Language

**Decision as it stands (2026-12-06): the core is C# on .NET 10, compiled with NativeAOT; Python is a thin `ctypes` binding and
the MCP server, with no operation logic of its own; the Linux guest agent is C.** The binding refuses a DLL whose
`hw_abi_version` differs from `ABI_VERSION`.

How it came about, in order, as the documents record it:

- **Phase 0 (2026-11).** The architecture was taken from `docs/research/HyperV library Python dotnet interop.md`, which
  recommended keeping C# as the single source of truth, NativeAOT, a C ABI and `ctypes`. It compared C# options and pythonnet.
  Rust was not evaluated in it. The spikes (`docs/phase0.md`) showed the WMI calls work under NativeAOT through a purpose-built
  MI client (`System.Management` does not), so the C# core was built on that.
- **2026-12-03.** The owner asked why the core is C# and not Rust, and why Python had been considered so early when it can be a
  binding layer. The answer on file is `docs/research/rust-core-options.md` (measured, with judgments marked as such): the
  expensive and risky parts of a Rust move are not the language but the WMI method calls with embedded-instance parameters and
  the broker's pipe ACL and impersonation, neither verified on a real host even in C#; the portable logic is large but guarded
  by C# tests that reach into `internal` types. It recommends **no rewrite now**: one time-boxed spike (a Rust call of one
  embedded-instance WMI method against a scratch VM, run by a person with Hyper-V rights), then a choice between a Rust broker
  (option C) and the status quo (option D). No spike has been run. The owner has not decided to move the core.
- **Since.** The C# and Python work continued. The portfolio's other projects around it are Rust (`rdpkit`, `vhdkit`, `pxekit`,
  `tlskit`); the owner's decision of 2026-12-02 that RDP is built from the specifications in Rust is recorded in `docs/plan.md`.

What follows from it:

- Do not start a rewrite unprompted, and do not defend the choice at length. Keep the C ABI stable so that the core can be
  swapped behind it: Python, the MCP server and the Python tests are the oracle for any replacement
  (`docs/research/rust-core-options.md`, section 5).
- Python carries no operation logic. A Python test compares the MCP tool table with `OpCatalog`; a .NET test compares
  `OpCatalog` with the broker's dispatch.
- `ROADMAP.md` row `lang.rust-spike` records the one open question as a decision, so that it is visible and not a standing
  promise.

## Ladder

M0 registration: sources and matrix written, the project row text prepared (this commit). M1 gates that keep the claims honest:
CI proven on GitHub, the mutation reproducer, the load-flake policy. M2 the first real-host run (owner decisions D12, D25): the
provision harnesses, the written-operation harnesses and the unconfirmed WMI rows. M3 status flips and fixes from that run: each
`written` operation that passed becomes `verified` in `OpCatalog.cs`. M4 network-boot lab integration with `pxekit`. M5 the Linux
guest agent and guest flow control. M6 console, RDP and GUI decisions. M7 packaging, signing, publication and the move of
the MI library to CimSharp (the submodule is in; CI has not run). M2 is blocked on someone with Hyper-V rights and a scratch host; nothing after it may claim a
status it produces.
