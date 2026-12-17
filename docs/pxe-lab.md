# The PXE boot lab runner

Status: written 2026-12-14. **Not run on a host.** `scripts/lab/pxe_lab.py` has run only against the in-memory backend and a stub of `pxeserve` (22 tests in `tests/lab/test_lab_pxe_lab.py`, passed on 2026-12-14 on the branch that added them). Everything it asks of Hyper-V is `written`, not `verified` (`ROADMAP.md` row `pxe.lab-runner`).

It is the hyperward side of the sibling project `pxekit`'s Hyper-V network-boot lab: pxekit's `docs/hyperv-runbook.md` says hyperward creates the switch and the VMs and runs `pxeserve`, and `docs/hyperward-contract.md` there says how `pxeserve` is started and stopped. This page says what the runner does, what it refuses, and what stays with the operator.

## Scenarios

| Key | Guest | Network adapter | `pxeserve` table (DHCP option 93) |
|---|---|---|---|
| `a` | Generation 1, no disk | legacy, boot order `pxe, cd, ide, floppy` | `--arch 0=<bios file>` |
| `b` | Generation 2, no disk, Secure Boot off | synthetic, `network_boot_protocol` ipv4 | `--arch 7=<uefi file>` |
| `c` | the same generation 2 VM as `b` | synthetic | `--http-boot-url 16=http://<host ip>:<port>/<uefi file>` and `--http-port` (a measurement: a negative result is a result) |

The boot files come from `--root`, a directory the operator fetched them into (pxekit `docs/assets.md`). The runner downloads and runs no boot loader, hashes each file it will serve (SHA-256, written to `hashes.json` and checked again after the scenario), and never writes into the served root. Level 1 is an offer, then the file served, no refusal for that MAC. Level 2 of the runbook ("the guest ran the program") is the marker text `PXEKIT-NBP-BIOS-OK` or `PXEKIT-NBP-UEFI-OK` on the console screenshot (`console.png`, taken again after the file was served). The Python standard library cannot read text out of a PNG and the runner adds no dependency, so level 2 is an opt-in hook: `--marker-ocr COMMAND` names an executable (a `.py` runs under this interpreter) that is run, without a shell, with the PNG path as its last argument and must print the text it read; the marker is matched case- and whitespace-insensitively. The report's `level2` is `PASS`, `NEGATIVE` (the tool ran, no marker), `ERROR` (no screenshot, or the tool failed) or, with no `--marker-ocr`, `SKIPPED`, which is not a pass. No OCR tool is shipped or tested here: the tests use a stub that prints canned text.

## Dry run (the default)

    python scripts\lab\pxe_lab.py --root D:\lab\assets --pxeserve D:\lab\pxeserve.exe --scenarios a,b

Prints the plan, the operator steps and these checks, and changes nothing (the report says `mutations: 0`): the run folder is outside every git repository and not inside or around the served root; the boot files exist and are hashed; the native library lists VMs and switches and none has a name starting with the prefix; `pxeserve --print-config` accepts each scenario's arguments (it opens no socket and creates no log) and echoes `mode` dhcp, the bind address, the switch and the one table entry. A check that cannot be made (no `--root`, no `--pxeserve`, no native library) is printed as `NOT CHECKED`.

## A real run

Needs all of: `--execute`, `HYPERWARD_LAB_I_HAVE_THE_OWNERS_WORD=1` in the environment, `--pxeserve`, and a policy that is not wider than the lab: the tiers `read`, `operate`, `provision` and `destructive`, no VM scope, `HYPERWARD_POLICY_SWITCHES` allowing `internal` and not `external`, no `allow_tpm` in `HYPERWARD_POLICY_LIMITS`, and `HYPERWARD_VERIFY_TPM` not `1`. It uses the broker when `HYPERWARD_BROKER_PIPE` is set and the DLL otherwise (in DLL mode the policy is a guard inside one process, not a boundary). The owner's word is the owner's to give; the variable is a gate, not permission. See `AGENTS.md`: never run a Hyper-V mutating script without the owner.

What it creates, all named from `--prefix` (default `pxelab`, 3 to 24 characters): one **internal** switch `pxelab`, VMs `pxelab-g1` and `pxelab-g2`, one adapter each. It never creates an external or private switch, never uses the Default Switch, never turns on a TPM and never changes a host setting. It refuses to start if **any** VM or switch name already starts with the prefix, which is what makes the cleanup by prefix safe.

Order: location and policy checks, then the switch and the VMs with each setting read back (generation, adapter kind and switch, boot order or protocol, Secure Boot); then per scenario: wait for the operator's go file `<run>/go-<key>` (or none with `--operator-steps-done`, by which the operator affirms the steps are done); check the VM is Off and that no VM the run did not create is attached to the switch (full DHCP is safe only on a dedicated switch); start `pxeserve`; require `ready` and compare `mode` and `binds`; power the VM on; watch the log until the file is served (plus `--settle-seconds`) or `--hold-seconds` pass; save a thumbnail of the guest screen (the guest's text is data); turn the VM off; stop `pxeserve`.

`pxeserve` is handled as the contract says: argument vector, no shell, standard input piped and held open, standard output read line by line until `ready` or `error` (kill after `--ready-timeout`, default 30 s), standard error to `pxeserve.err`, the decision log to `pxeserve.log` in the scenario folder, stop with `quit` on standard input (or the stop file with `--stop-method file`), wait for `stopped` and exit 0, kill after `--stop-timeout` (default 15 s) and record that it was killed. Every JSON line from standard output is kept in `events.jsonl`.

The cleanup runs in a `finally`, so a failure, Ctrl+C or a missed go file still ends in it. It touches only the ids it recorded in `created.json` (and only while the name still matches): turn off, disconnect adapters, `delete_vm` with the confirm name, delete the switch. It then lists by name prefix and reports leftovers; any leftover or error is exit code 4 and the report names the objects to remove by hand.

Exit codes: 0 finished (negative boot results included), 1 a setup or a scenario failed, 2 refused or a preflight check failed with nothing created, 3 fatal, 4 cleanup left something.

## What it prints for the operator and never runs

The host address on `vEthernet (<prefix>_Internal)` (the name hyperward gives the host adapter, seen on the real host 2026-12-15) (`New-NetIPAddress`), the firewall rule (`New-NetFirewallRule` by program, because the TFTP data ports are ephemeral), removing it afterwards, the generation 2 boot order (`Set-VMFirmware -FirstBootDevice`), and the pxekit `capture-hyperv.ps1` command per scenario with the VM's name. The commands are from pxekit's runbook and are unverified; start the capture before creating the go file, because the runner starts the VM itself.

## Gaps: what the lab needs and hyperward does not do

- **Generation 2 boot order.** `modify_vm boot_order` is `NOT_IMPLEMENTED` for generation 2 (`pxe.boot-order-gen2`), so scenarios `b` and `c` need the operator's `Set-VMFirmware` step, and the runner cannot read the order back.
- **Static MAC.** `--static-mac MAC` passes the address as `mac_address` to `add_vm_nic` (12 hex digits or `aa:bb:cc:dd:ee:ff`; a multicast or all-zero address, or a malformed one, is refused before anything runs, and so is a selection of scenarios that would give one address to two VMs: use `a`, or `b` and/or `c`). The report records `static_mac_requested`, `static_mac_read_back` (per scenario, from `list_nics`) and `static_mac_matches`, and level 1 looks up that MAC in the decision log instead of taking the one on the first served line. Without the option `add_vm_nic` gets no MAC, the capture's `-ClientMac` comes from `Get-VMNetworkAdapter`, and the runner prints the MAC if the host reports one and records it from the guest's log line. Setting a static MAC has not run on a host (`written`).
- **The host side.** hyperward cannot see the host's own `vEthernet` adapter, so "no other DHCP server on the switch" is checked only against VMs; it cannot assign the host address, a firewall rule or capture packets.
- **An OCR tool** for level 2: the runner only calls the one named by `--marker-ocr`; none is bundled and the hook has not run against a real screenshot.
- Every operation used is `written`: `create_vswitch`, `create_vm`, `add_vm_nic` (the legacy kind never ran on a host) and `modify_vm` `boot_order` and `network_boot_protocol`. A first real run is also their verification, and a failure there is a finding about hyperward, not about the lab.

## Tests

`tests/lab/test_lab_pxe_lab.py` runs the whole script in a child process with `HYPERWARD_BACKEND=fake` and `HYPERWARD_TEST_HOOKS=1` against `tests/lab/fake_pxeserve.py`, a stub that speaks only the contract (config line, ready line, decision log lines, `quit` and the stop file, plus failure modes). It covers the dry run changing nothing, each refusal (owner's word, TPM, external switch, missing tier, run folder in a repository or the root, missing boot file, existing switch or VM, foreign VM on the switch), a full three-scenario run with hashes, events, log and a clean prefix check, the stop file, a server that never says ready, a bind failure, a server that ignores `quit`, a silent guest and a refused line. Run them with `scripts\test-lab.ps1` (they use `HYPERWARD_NATIVE_DLL` or `python\hyperward\_bin` and skip without a DLL). They prove the runner's logic, not that Hyper-V behaves.

## First real-host results, 2026-12-15

Scenario A (generation 1, legacy adapter, BIOS PXE), dedicated internal switch, host 192.168.77.1/24, pxeserve full DHCP, boot file `pxekit-nbp-bios.bin` (121 bytes, first-party), guest ROM "Hyper-V PXE Network Boot 09.14.2011". Not elevated except for the operator steps.

- Run 5, plain pxeserve: DHCP OFFER and ACK were sent (broadcast, flags 0x8000), then the guest sent DHCPDECLINE after every ACK with doubling waits and never asked for the file. Level 1 NEGATIVE.
- Run 6, `--log-packets --pxe-vendor-option` (option 43 = `06 01 08 FF`, PXE discovery control: use the boot file): the guest took 192.168.77.100, read the file by TFTP (`served`, 121 bytes) and the console screenshot shows `PXEKIT-NBP-BIOS-OK`. Level 1 PASS, and the marker was seen on the screenshot by hand (the runner does not check it).
- Both flags were on together, so this run does not say whether option 43 alone is what the ROM needed; running without `--log-packets` would be the control.
- The runner's foreign-VM check failed on the Saved orphans `hw-guest` and `hw-tpmprobe` (`list_nics` returns MI_Result 1 for them); it now skips non-running VMs it cannot read. That `list_nics` failure on Saved VMs is a hyperward finding that is not yet fixed.
- The host adapter is named `vEthernet (<prefix>_Internal)`.
- Operations exercised for the first time on a host here: `create_vswitch` (internal), `create_vm` generation 1, legacy `add_vm_nic`, `modify_vm` `boot_order`, power on and off, `delete`. `OpCatalog` statuses were not changed by this run.

- Run 7, scenario B (generation 2, synthetic adapter, UEFI PXE, Secure Boot off, `--log-packets --pxe-vendor-option`): the firmware sent class `PXEClient:Arch:00007:UNDI:003000` (arch 7), took 192.168.77.100, read `pxekit-nbp-uefi.efi` (1536 bytes, sha256 `77a9f006...`) by TFTP after an aborted tsize probe, and the console screenshot shows `PXEKIT-NBP-UEFI-OK` (read by hand). Level 1 PASS. The operator step was `Set-VMFirmware -VMName pxelab-g2 -EnableSecureBoot Off -FirstBootDevice (Get-VMNetworkAdapter ...)` run by the agent without elevation on the run's own VM; only the host address needs elevation. This run did not test it without option 43, so option 43 is not shown necessary for generation 2.
- Not yet run on a host: IPv6.

- Run 8, scenario C (generation 2, UEFI HTTP Boot, 2026-12-15; `--http-boot-url 16=http://192.168.77.1:8080/pxekit-nbp-uefi.efi`, `--arch 7=pxekit-nbp-uefi.efi` as the PXE fallback, `--log-packets --pxe-vendor-option`, Secure Boot off, network first): level 1 NEGATIVE for HTTP. The firmware's DISCOVER and REQUEST carried only the PXE class `PXEClient:Arch:00007:UNDI:003000` (options 53,57,55,97,94,93,60); no `HTTPClient` class and no architecture 16 was ever sent, and pxeserve logged no `http` line. The firmware then booted through the TFTP fallback exactly as in run 7 (`PXEKIT-NBP-UEFI-OK` on the console). So with this firmware, VM configuration and boot order, Hyper-V Generation 2 did not attempt UEFI HTTP Boot; whether another setting (a different boot entry or firmware option) enables it is not known. Level 1 for scenario C stays open as a negative measurement.
