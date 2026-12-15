# Documentation index

One line per document. Status words: **reference** (describes what exists and is kept current), **record** (a dated account of work done or measured; not updated afterwards), **design** (what to build or how it was decided; check the document for what has since been built), **owner decision pending** (waits on a choice by the owner; see "Decisions needed from the owner" in `plan.md`).

## Start here

- [quickstart.md](quickstart.md): a guided path for a new user (library, MCP server, broker); reference, its examples are run by a test.
- [architecture.md](architecture.md): the layers, which process holds which rights, and the stable interfaces; reference.
- [plan.md](plan.md): what is built, what is next, where we are, and the decisions needed from the owner; reference, and the home of the owner decisions pending.
- [../ROADMAP.md](../ROADMAP.md), [../PLAN.md](../PLAN.md), [../AGENTS.md](../AGENTS.md): the obligation matrix (`Status | Obligation | Anchor | Test`, the grammar `projecthub` reads), the scope and language decision, and the commands and invariants for coding agents; reference, written 2026-12-06.
- [sources.md](sources.md): the specification and documentation sources and how each was read (served by `primarysource`, web-read and summarised, or local); reference, written 2026-12-06.
- [portfolio-row.md](portfolio-row.md): the `PORTFOLIO.md` row and log text for this project, not yet applied; record, written 2026-12-06.

## Using it

- [mcp.md](mcp.md): the `hyperward-mcp` server, its tools and configuration; reference.
- [policy.md](policy.md): the policy tiers and what each allows; reference.
- [deployment.md](deployment.md): installing the broker as a Windows service; reference, written and parse-checked but never run.
- [ci.md](ci.md): the GitHub Actions workflow and a static review of it; reference, never run.

## Security

- [threat-model.md](threat-model.md): numbered risks (R1 to R25) and their mitigations; record, written 2026-12-02.
- [threat-traceability.md](threat-traceability.md): for each risk, the code that mitigates it and the test that fails without it; record, 2026-12-03.
- [mutation-sweep.md](mutation-sweep.md): manual mutation sweeps of the security-critical logic and the tests they added; record, seven sweeps (the sixth covers the guest table, agent processes and broker client, the seventh the whole-broker review fixes; 2026-12-04).
- [mutation-sweep-agent-linux.md](mutation-sweep-agent-linux.md): the first mutation sweep of the Linux guest agent (`agent-linux/hyperward-agent.c`), the tests it added and the one bug it found (472 mutations run, 279 survived, 167 then killed, 112 equivalent); record, 2026-12-04.
- [stress.md](stress.md): the stress and soak test of the broker over a real named pipe; reference.
- [performance.md](performance.md): measured latency and throughput of the ctypes boundary, the broker pipe, `subscribe` and the guest protocol, in-memory backend and loopback only (no Hyper-V numbers); record, 2026-12-03, harness `scripts/bench.py`.
- [guest-flow-control-design.md](guest-flow-control-design.md): design options for guest protocol flow control (owner decision 17): credit windows, in-order loss markers, pausing reads; wire sketches, tests, recommendation; not implemented.
- [platforms.md](platforms.md): which component is supported, builds, untested or unsupported on win-x64, win-arm64 and Linux x86_64/aarch64, with the exact missing component for the win-arm64 NativeAOT link; record, 2026-12-03.

## Verification on a real host

- [phase0.md](phase0.md): the Phase 0 spikes, their exit criteria and results; record.
- [real-host-verification.md](real-host-verification.md): the harnesses that will run the provision tier on Hyper-V; reference, nobody with Hyper-V rights has run them.
- [wmi-desk-verification.md](wmi-desk-verification.md): the WMI backend checked against Microsoft's pages, by reading only; record, 2026-12-03.

## Design

- [provision-design.md](provision-design.md): creating VMs and changing what they are made of; design, all six steps built against the in-memory backend.
- [event-source.md](event-source.md): the VM event source behind `subscribe`; design, with what was built: the opt-in WMI source (`HYPERWARD_VM_EVENTS=wmi`) is written and unverified on a host, and its `WITHIN 2` is provider polling, not push.
- [gui-design.md](gui-design.md): the management GUI spec; design, with the first milestone built in WPF (section 9: shell, VM list, Connect).
- [usability-pass.md](usability-pass.md): the MCP server driven as a newcomer agent, with recommendations; record.
- [usability-design.md](usability-design.md): the items `usability-pass.md` marked as needing design; design, owner decision pending.

## Research

- [research/rdp-over-hvsocket.md](research/rdp-over-hvsocket.md): RDP to a Hyper-V guest over a Hyper-V socket: what is documented, what is not, the guest and host requirements, policy consequences and a lab plan for the first real-server vectors; research note, 2026-12-04, nothing run on a host; the channel name `WebAuthN_Channel` is confirmed there from MS-RDPEWA 2.1.
- [pxe-lab.md](pxe-lab.md): the PXE boot lab runner `scripts/lab/pxe_lab.py` (hyperward's side of pxekit's Hyper-V network-boot lab; a dry run by default, not run on a host).
- [../scripts/lab/rdp_probe.py](../scripts/lab/rdp_probe.py): lab tool (standard library, not in the wheel) for the first real-guest RDP handshake capture: one X.224 Connection Request over TCP, route A (`--pcb`) or AF_HYPERV (route B, untested on a host), reply decoded and raw hex written outside the repo; see section 9 of the RDP research note. Its tests are `../tests/lab/test_lab_rdp_probe.py` (16, outside the sdist); run `scripts/test-lab.ps1` or `python -m pytest tests/lab` from the repository root.
- [research/vhdx-guid-and-parent-locator.md](research/vhdx-guid-and-parent-locator.md): what MS-VHDX and MS-DTYP fix for GUID byte order and the parent locator keys, an audit of how the inspector and chain walk use them, one defect fixed (loop identity, the identity is now `disk:dataWrite:fileWrite`) and the open items (`volume_path` and stale absolute parent paths, owner decisions 18 and 19); research note and audit, 2026-12-04, nothing run on a host.
- [scripts/test-python.ps1](../scripts/test-python.ps1) and [scripts/test-lab.ps1](../scripts/test-lab.ps1): the full Python run (DLL, agent and broker built first; 672 passed and 12 skipped on 2026-12-13, one test left out) and the lab-tool tests (16 passed, 2026-12-13); scripts, listed so the commands are findable. The key protector route `HYPERWARD_TPM_KEY_PROTECTOR=wmi` is in [provision-design.md](provision-design.md); the `nativecim` changes it needs (`InvokeStatic`, `AddInstance`, `AddInstanceArray`; `Subscribe` for the event source) are in the `ext/CimSharp` submodule. The same document records the 2026-12-05 reading of MS-KPS, MS-HGSA, MS-WMI and MS-WMIO (none defines a Hyper-V key protector interface), the boot settings (`modify_vm` `network_boot_protocol`, generation 1 `boot_order`; generation 2 `boot_order` is `NOT_IMPLEMENTED`; no ABI change) and the legacy network adapter (`adapter_kind`; `ResourceSubType` unconfirmed), all written and unverified on a host.
- `D:\code\pxekit\docs\research\hyperv-network-boot.md` (outside this repository; `pxekit` is a local-only network-boot lab project with no remote, not registered in `PORTFOLIO.md`): the Hyper-V research behind `network_boot_protocol` and `boot_order`, including what hyperward lacks (the generation 2 `BootSourceOrder` write method is unconfirmed, nothing has run on a host). Listed here so it is findable; it is not part of this repository.
- `tests/HyperWard.Core.Tests/TestTemp.cs`: the one source of test scratch directories, a per-run root `hw-run-<pid>-<id>` under the temp directory, removed at exit and a failed removal fails the run (2026-12-05).
- [research/](research/): background notes (design of the library and MCP server, Python interop, devices, Linux guests and agent protocol, RDP client options, Rust core options, USB, WMI disks and adapters, passkey spec map); notes, not kept current.
