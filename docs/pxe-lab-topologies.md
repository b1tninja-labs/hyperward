# PXE lab topologies beyond one internal switch

Written 2026-12-14, a design note. Nothing here was run, and no Hyper-V object or host network setting was created or changed to write it: the only host commands were read-only `Get-*` queries (section 10). It answers one question: pxekit's lab (`D:\code\pxekit`, local only) may need network setups more advanced than a dedicated internal switch with the server on the host, so what does each setup need from Hyper-V, what can go wrong on the real LAN, and what can hyperward do for it today. It takes no decision for the owner; the proposed `ROADMAP.md` rows are all `[open]`.

Marks used: **[read]** the statement is on a page or RFC text that was read for this note (section 14 lists each); **[pxekit]** the statement is in pxekit's own notes (`docs/hyperv-runbook.md`, `docs/running.md`, `docs/research/hyperv-network-boot.md`, `ROADMAP.md`, read 2026-12-14), where it carries its own mark; **[hyperward]** it is in this repository (source or docs); **[inference]** it follows from the cited statements and nothing states it; **[not established]** no source read says it, and the lab must measure it.

## 1. What this note covers

The baseline in pxekit's runbook is one dedicated Internal switch, `pxeserve` on the host binding the host's `vEthernet` address, full DHCP, guests with no disk (`docs/hyperv-runbook.md` sections 1 and 2) [pxekit]. That runbook has not been run on a host either: its own status line says so, and owner decision D7 records that the account it was written under lacked Hyper-V rights [pxekit]. Everything below that builds on the baseline inherits that status.

The seven setups, and the short answer for each:

| # | Setup | Needs from Hyper-V beyond the baseline | hyperward today |
|---|---|---|---|
| 1 | Baseline: dedicated Internal switch, server on the host | nothing | Switch and adapter operations exist; the host's IP address is not hyperward's. Private and internal switches were verified on a host 2026-12-12, external not |
| 2 | Server inside a guest on a Private switch | Per-adapter DHCP guard and router guard off on the server's adapter; MAC spoofing only if the guest bridges or NATs | Cannot read or set any of the three |
| 3 | DHCP relay: a router or relay guest between two switches | A guest with two adapters, one per switch | Can add a second adapter and connect it (untested for two on one VM); cannot set a static MAC |
| 4 | IPv6 boot | Router advertisements from somewhere; `network_boot_protocol` `ipv6` on the guest | Sets the boot protocol (written, not run); has no say in router advertisements |
| 5 | UEFI HTTP Boot | Nothing Hyper-V documents | Nothing to set; whether the guest firmware tries it is a measurement |
| 6 | VLAN modes and isolation between lab segments | VLAN mode on a VM adapter, or several private switches | Several private switches, yes; VLAN, no |
| 7 | External switch with ProxyDHCP on the real LAN | An external switch bound to a host NIC | `create_vswitch` `external` exists and is written, never run; policy refuses it by default |

## 2. Per-adapter settings that recur

Three classes carry the settings the topologies lean on. All were read raw from Microsoft Learn on 2026-12-14 (section 14), not through `primarysource`'s `msdocs`, which held none of them.

| Setting | PowerShell | WMI class and property | What the page says |
|---|---|---|---|
| DHCP guard | `Set-VMNetworkAdapter -DhcpGuard` | `Msvm_EthernetSwitchPortSecuritySettingData.EnableDhcpGuard`, default `FALSE` | PowerShell: `On` drops DHCP messages from a VM claiming to be a DHCP server, `Off` allows them. WMI: whether DHCP offers are blocked from the port [read] |
| Router guard | `-RouterGuard` | `EnableRouterGuard`, default `FALSE` | Drops Router Advertisement and Redirection messages from unauthorized VMs (PowerShell); "router advertisements and router redirects are blocked from the port" (WMI) [read] |
| MAC address spoofing | `-MacAddressSpoofing` | `AllowMacSpoofing`, default `FALSE` | `On` lets the VM use a source MAC address not assigned to it; `Off` limits it to its own. WMI: with `False` the port only allows MAC addresses configured within Hyper-V management [read] |
| Static MAC | `New/Add-VMNetworkAdapter -StaticMacAddress`, `Set-VMNetworkAdapter -StaticMacAddress` | `Msvm_SyntheticEthernetPortSettingData.StaticMacAddress` (boolean) and `Address`; the emulated class is `Msvm_EmulatedEthernetPortSettingData` | Assigns a specific MAC to the adapter [read]; the class pages list the properties [read; pxekit's note S19 and S29 cite the same pages] |
| VLAN | `Set-VMNetworkAdapterVlan` | `Msvm_EthernetSwitchPortVlanSettingData`: `OperationMode` 1 Access, 2 Trunk, 3 Private; `AccessVlanId`, `NativeVlanId`, `TrunkVlanIdArray`, `PvlanMode` 1 Isolated, 2 Community, 3 Promiscuous, `PrimaryVlanId`, `SecondaryVlanId` | Access mode is an untagged port on one VLAN id; Trunk passes the allowed tags and sends the native VLAN's traffic untagged; Isolated, Community and Promiscuous are the private VLAN modes and need a primary and a secondary id [read] |
| Port mirroring | `-PortMirroring None/Source/Destination` | `MonitorMode` 0, 1, 2 on the same security class | The source and destination adapters must be on the same virtual switch [read] |

Where the three security settings live in WMI: the same security class carries `AllowMacSpoofing`, `EnableDhcpGuard` and `EnableRouterGuard`, so one feature-setting write would change all three [read]. How such a feature setting is attached to an existing adapter's port (which service method, which association) was **not read** for this note; pxekit's and hyperward's pages for `Msvm_EthernetPortAllocationSettingData` show how the switch connection is made, and a feature setting hangs off the same port allocation, but that is [inference] until the method page is read.

A generation 1 guest PXE-boots only from the legacy (emulated) adapter, a generation 2 guest from the ordinary synthetic one [read: Microsoft's networking-planning page says the legacy adapter is generation 1 only, "emulates an Intel 21140-based PCI Fast Ethernet Adapter", and is for booting to a network; the synthetic one is "recommended unless you need network boot"]. The same page: the adapter type cannot be changed after creation; add another adapter instead [read].

## 3. Setup 1: the baseline, a dedicated internal switch with the server on the host

**Purpose.** The smallest lab in which nothing on a real LAN can hear the server or answer the guest [pxekit].

**Switch and adapter settings.** An Internal switch, which Microsoft describes as a network usable only by the VMs on the host and between the host and the VMs [read]. The host gets a `vEthernet (name)` adapter; that is where the server binds. The guest's adapter needs no non-default setting: DHCP guard and router guard guard against a *VM* offering DHCP or advertising routes, and here the offerer is the host [pxekit says so; [inference] from the DHCP guard text above].

**Host set-up.**

1. Create the switch (`create_vswitch` type `internal`, or `New-VMSwitch -SwitchType Internal`, parameter read). Switch types accepted by `New-VMSwitch -SwitchType` are `Internal` and `Private`; an external switch is created by naming a physical adapter [read].
2. Give `vEthernet (pxelab)` a static address, for example `192.168.77.1/24`. hyperward does not; the operator does [pxekit; hyperward]. That address is `pxeserve`'s `--bind`.
3. Start `pxeserve` in full DHCP mode with the acknowledgement flag, binding that one address, never the wildcard (`docs/running.md`) [pxekit].

**Firewall and network profile.** The host's firewall sees inbound UDP 67, 69 and the TFTP data ports, and TCP for HTTP Boot. `New-NetFirewallRule` takes `-Profile` (Any, Domain, Private, Public) and a rule applies only while its profile is active; `-InterfaceAlias` restricts a rule to an interface [read]. A connection's category (Public, Private, DomainAuthenticated) is set by `Set-NetConnectionProfile`; Public hides the PC from other devices [read]. pxekit's note says a new internal `vEthernet` often lands in the Public profile and proposes `-Profile Any` rules scoped to the interface alias, named `pxekit-*`, removed on teardown; it marks the Public landing and the exact rule syntax unconfirmed [pxekit]. **Which profile a new `vEthernet (pxelab)` lands in on this host was not measured.** Because a rule bound to Any would also apply on another network, scope it by interface alias and local lab subnet, as pxekit proposes.

**Risk to the real LAN.** None by design: an internal switch has no physical adapter [read]. The residual risk is on the host: the server bound to the wildcard address would answer on every adapter (see section 10, where UDP 67 is already held on the Default Switch address).

**hyperward.** `create_vswitch` (`provision`, type `internal` needs the word `internal` in `HYPERWARD_POLICY_SWITCHES`, default `private` only), `list_vswitches`, `add_vm_nic`, `connect_vm_nic`, `list_vm_nics`, `delete_vswitch` (`destructive`) [hyperward: `docs/policy.md`, `OpCatalog.cs`]. Real-host status: switch create and list for private and internal passed on 2026-12-12 (`ROADMAP.md` rows `op.list_vswitches`, `op.create_vswitch`); `add_vm_nic`, `connect_vm_nic`, `remove_vm_nic` and `list_vm_nics` are `verified`. Missing for the baseline: a static MAC on the adapter (gap `pxe.nic-mac`), which the runbook wants so a capture and the server log can be matched [pxekit].

## 4. Setup 2: the server in a guest VM on a private switch

**Purpose.** Run `pxeserve` (or any other boot server) in a VM so the host carries no lab listener, no firewall rule and no `vEthernet` address, and so the lab can be cloned or discarded as VMs. It also lets a Linux build of the server run.

**Switch and adapter settings.** A Private switch: no host adapter, no host-to-VM networking [read]. Two or more VMs on it: the server guest and the boot clients. On the **server guest's adapter**:

- **DHCP guard Off.** With it On, DHCP messages from a VM claiming to be a DHCP server are dropped [read]. Default is off for the WMI property [read], so a freshly made adapter works; the setting matters if something turned it on.
- **Router guard Off** if the guest sends router advertisements (setup 4); otherwise irrelevant [read].
- **MAC spoofing** stays Off for a server that sends only from its own adapter. It is needed only if the guest sends frames with source MACs it was not assigned, which a bridging or MAC-NAT guest does (for example one that bridges a tap device or hosts nested VMs) [inference from the parameter text]. pxekit's note concludes the lab server does not need it [pxekit].
- Give the server adapter a **static MAC**, so a DHCP reservation or a log line can name it [inference; the property is read].

On the **client** adapters: leave DHCP guard Off. A client adapter with DHCP guard On would drop DHCP messages only if the VM claimed to be a DHCP server, so it matters to the guard's purpose, not to PXE clients [inference]. The use of the guard in this lab is the other way round: **turn it On for client and unrelated adapters** so a misconfigured client cannot answer DHCP on the lab segment. That is a hardening step the lab might want; it is not required.

**Host set-up.** None besides the switch and VMs. The server guest needs its own static address; the guest's firewall is the guest's business. `pxeserve` on Windows binds a specific address (`--bind`) as in the baseline [pxekit].

**Firewall and network profile.** The host firewall is not on the path: a private switch has no host adapter [read]. The guest's firewall is. Host packet capture (`pktmon`) cannot see the segment, because there is no host adapter [pxekit]; capture needs the server guest, or port mirroring (source and destination adapters on the same switch [read]) into a capture guest.

**Risk to the real LAN.** None, provided no VM on the private switch also has an adapter on an external switch. A guest with one adapter on the private switch and one on an external switch is a bridge or router between the lab and the LAN the moment it forwards; the lab's DHCP could then reach real machines. **The loop hazard:** a guest with two adapters that bridges them, or any bridge between two adapters on one switch, builds a layer-2 loop. Whether Hyper-V's virtual switch runs a spanning tree protocol, and what it does with a loop, **was not read and is not established**; assume a loop will storm the segment and may starve the host if the segment is internal (the host adapter sees the traffic). Avoid it by not bridging: route instead, or have only one adapter per switch on any guest that forwards. [inference]

**hyperward.** `create_vswitch` private (verified on a host), `add_vm_nic`, `connect_vm_nic`, `list_vm_nics` (verified). Missing: reading and setting DHCP guard, router guard and MAC spoofing (`pxe.port-security`, `pxe.port-features-read`), static MAC (`pxe.nic-mac`), port mirroring (`pxe.port-mirror`). A guest agent could in principle start the server in the guest (`guest-exec` tier), but starting `pxeserve` through the guest agent was not designed or tried [not established].

## 5. Setup 3: DHCP relay between two switches

**Purpose.** Boot clients on a switch that has no DHCP or boot server of its own, through a relay that forwards their broadcasts to the server on another segment: it tests `giaddr` handling and `pxeserve --relay`, and it is the closest the lab gets to a real routed network.

**What the protocols say.** A DHCP message with non-zero `giaddr` was relayed; the server sends its reply to the relay address in `giaddr` (RFC 2131 section 4.1, paragraph 5, read through `rfc_grep` on 2026-12-14). `giaddr` exists to carry requests through relay agents to servers on other networks and "in no case does it represent a general IP router to be used by the client" (RFC 1542 section 3.4, read). The client's own router comes from elsewhere. For DHCPv6, relays use Relay-forward messages and a client sends to `ff02::1:2`, All_DHCP_Relay_Agents_and_Servers (RFC 9915 sections 5 and 7.1, found by `rfc_grep`; the section texts were not read in full).

**pxeserve support.** A request with non-zero `giaddr` is dropped unless its UDP source address is listed with `--relay IP` (file `relay = IP`; repeatable; empty by default; applies to ProxyDHCP too). List the address the relay *sends from*, which need not equal the one written in `giaddr`. The server identifier is still the bind address, and in full DHCP mode the pool is still the one beside the bind address "whatever subnet the relay is on" (`docs/running.md`, "Relays, and clients that have no address yet") [pxekit]. The last clause is a limit for this topology: the pool is derived from the bind address, so a relayed client on another subnet gets an address from the wrong subnet. [inference: a client on the relay's subnet is offered an address of the server's subnet; pxekit does not say it breaks, and says no real relay was tried.] **So the first real relay run is expected to need either ProxyDHCP (the relay's subnet already has an address source) or a pxeserve change to a pool per relay subnet**, and that change is pxekit's, not hyperward's.

DHCPv6 relays are answered from a listed source in matching Relay-reply messages; "tried on loopback only, not with a real relay agent" [pxekit].

**Layout.** Two switches: `labA` (clients) and `labB` (server side). A relay guest with an adapter on each. The server either on the host (`labB` is an Internal switch; the host's `vEthernet (labB)` is the bind address) or in a guest on `labB`. The relay guest is a Linux VM running a relay agent, or a Windows Server with the relay role; **neither product's configuration was read for this note and Windows' relay role has not been checked for its behaviour on an Internal switch** [not established]. The relay must be able to reach the server's bind address and route replies back.

**Switch and adapter settings.**

- Clients: ordinary adapters on `labA` (legacy adapter for generation 1, synthetic for generation 2 [read]).
- Relay guest: one adapter on each switch, each with a static MAC (so its `--relay` source address is stable and a capture is readable) [inference].
- MAC spoofing: **Off** is enough if the relay routes (IP forwarding replaces the source MAC with the guest's own on egress). It is needed only if the guest bridges, which is the loop-hazard case of section 4 and should be avoided [inference].
- DHCP guard: the relay *forwards* client DHCP requests as a client of the server and does not originate offers; the server's replies reach it from the server's adapter. If the server is in a guest, that adapter's DHCP guard must be Off (section 4). The relay guest's `labA` adapter relays replies to clients: those are DHCP offers leaving a VM's adapter onto `labA` in a *relayed* design (the relay unicasts or broadcasts the server's offer to the client). **With DHCP guard On on the relay's `labA` adapter, those offers may be dropped.** [inference: the page says messages from a VM claiming to be a DHCP server are dropped; the relay is not a server, but the frames look like offers; whether the guard distinguishes them is **not established**.] Leave it Off on both relay adapters, and measure.
- Router guard: relevant only if the relay guest also advertises routes (setup 4).

**Host set-up.** Create the two switches; if the server is on the host, give `vEthernet (labB)` an address and add a route or ensure the relay guest's `labB` address is on that subnet; firewall rules scoped to `vEthernet (labB)`.

**Firewall and network profile.** As setup 1 for the host side, once per Internal switch (each new `vEthernet` gets its own network profile). The relay guest's own firewall and forwarding settings are the guest's.

**Risk to the real LAN.** None while both switches are private or internal. Giving the relay guest a third adapter on an external switch to "reach the internet" turns it into a router between the lab and the LAN; do not.

**hyperward.** `create_vswitch` twice, `add_vm_nic` a second time on the relay VM (the operation takes no limit on the count; a test with two adapters on one VM, and a host run, were not found: `pxe.second-nic`), `connect_vm_nic`. Missing: static MAC (`pxe.nic-mac`), the three guard settings (`pxe.port-security`). hyperward cannot configure the guest's relay software or forwarding; that is guest configuration, outside the library (`guest-exec` could run commands in a guest through the agent but no PXE-specific use was designed). Policy: both switches must pass `HYPERWARD_POLICY_SWITCHES` (default `private` only) [hyperward].

## 6. Setup 4: IPv6 boot

**Purpose.** Boot a generation 2 guest over IPv6 (DHCPv6 boot-file URL, router advertisements).

**What the protocols say.** There is no DHCPv6 gateway option; nodes using DHCPv6 are expected to learn default-router and on-link-prefix information from Router Advertisements (RFC 8504 section 8.2, read). The Boot File URL option (option code 59) carries one URL (RFC 5970 section 3.1, seen in a search hit; the section was not read in full). `pxeserve` answers only the stateless DHCPv6 boot options (no addresses, no proxy DHCPv6) [pxekit]. A client sends to `ff02::1:2`, and the server must join the group on an interface index, supplied as `--interface N` from `Get-NetAdapter | Select Name,ifIndex` [pxekit].

**Router advertisements.** Something on the segment must send them, or the guest has no address to reach a unicast URL. Candidates: the Windows host on the Internal switch (the host sends RAs only if IPv6 forwarding and advertising are enabled on `vEthernet`, which was **not read**) or a router guest (setup 3's relay guest, advertising on `labA`). **Router guard** On the receiving adapters drops RAs from VMs [read]; so leave it Off on the router guest's adapter and consider turning it On for clients, as with DHCP guard. Rogue RAs are a documented operational problem: a bogus RA can cause "partial or complete failure of operation of hosts on an IPv6 link" (RFC 6104 section 1, read), which is the reason to keep an IPv6 lab segment off any real LAN.

**Switch and adapter settings.** Hyper-V's side is the generation 2 guest's `NetworkBootPreferredProtocol`, one preference per VM, IPv4 by default [pxekit; hyperward `modify_vm` `network_boot_protocol`, written and not run]. Switch type as in setups 1 or 2.

**Host set-up.** The IPv6 address on the host adapter and its `ifIndex` for the server; a ULA or global address rather than link-local, because a link-local `bind` makes the generated `tftp://[fe80::...]` URL unusable for a client (no zone) [pxekit].

**Firewall and network profile.** As setup 1, with IPv6 UDP 547 and the group join; whether a socket bound to a unicast address on Windows hears the multicast group after joining it: "tested on loopback only; reception on a real Hyper-V switch is unverified" [pxekit].

**Risk to the real LAN.** On an internal or private switch none. On an external switch, RAs from the lab would reach real hosts (section 9).

**Owner decision D3** (`D:\code\pxekit\ROADMAP.md`): row `dhcp6.proxy`, the IPv6 proxy case on UDP 4011, "is built only if Hyper-V Generation 2 uses IPv6 PXE in the lab" [pxekit]. Whether Generation 2 firmware PXE-boots over IPv6 at all on Hyper-V is a measurement; Microsoft's compatibility page says generation 2 can network boot over IPv4 or IPv6 [pxekit research note, S1; not re-read]. This note takes no position on D3; it records what would be needed for either answer.

**hyperward.** `modify_vm` with `network_boot_protocol` (generation 2, VM Off) [hyperward, written]. Nothing for RAs, guard settings or the host's IPv6 address: `pxe.port-security`, `pxe.nic-mac`.

## 7. Setup 5: UEFI HTTP Boot

**Purpose.** Exercise `pxeserve`'s HTTP Boot responder: a DHCP offer with a URL, then an HTTP GET.

**Hyper-V.** Nothing is documented. HTTP Boot is not a Hyper-V setting, and "no Microsoft page says" the generation 2 firmware attempts it [pxekit runbook section 6 and research note]. I did not find otherwise. Re-read 2026-12-16 with the `uefi` tools of `primarysource`: UEFI Specification 2.11, section 24.7.4.1.1 "Client broadcast" <https://uefi.org/specs/UEFI/2.11/24_Network_Protocols_SNP_PXE_BIS.html#client-broadcast> (`uefi:uefi-2.11§24.7.4.1.1`, span sha256:efda008e40786249). It says the HTTP Boot client's DHCP Discover carries option 93 (client system architecture) with 0x0F for x86 UEFI HTTP Boot and 0x10 for x64 UEFI HTTP Boot, and option 60 (vendor class identifier) set to "HTTPClient:Arch:XXXX:UNDI:YYYZZZ"; a service that recognizes the HTTP extensions must answer with option 60 set to "HTTPClient". The values 15 and 16 are therefore confirmed from this section; the IANA registry itself was not read.

**Measured (run 8, `docs/pxe-lab.md`, 2026-12-15).** Hyper-V Generation 2 sent only the PXE class `PXEClient:Arch:00007:UNDI:003000` (architecture 7), never `HTTPClient` or architecture 16, and booted through the TFTP fallback. With that firmware, VM configuration and boot order it did not attempt UEFI HTTP Boot.

**Switch and settings.** Same as the baseline (setup 1) or setup 2; guest on a synthetic adapter, Secure Boot off for the first pass [pxekit]. HTTP rides TCP, so the host or guest firewall needs the TCP port. pxeserve's HTTP Boot answer has been exercised only in ProxyDHCP mode against a simulated client; whether full DHCP mode answers an `HTTPClient` discover, and whether firmware accepts it, is untested [pxekit].

**Fallback.** If the firmware never asks over HTTP, pxekit's plan is iPXE's own HTTP after a TFTP chainload [pxekit].

**Risk to the real LAN, firewall.** As the chosen switch.

**hyperward.** Nothing to set. `modify_vm` can put the guest on the right protocol and secure boot state; generation 2 `boot_order` is `NOT_IMPLEMENTED` (row `pxe.boot-order-gen2`), so the operator sets the network entry first with PowerShell [pxekit runbook section 5; hyperward].

## 8. Setup 6: VLAN modes and isolation between lab segments

**Purpose.** Several lab segments (for example a client network and a server network, or two clients that must not see each other) without several switches, or testing that boot traffic survives a tagged path.

**Two ways to isolate.**

1. **Separate Private (or Internal) switches**, one per segment. Needs no VLAN setting; each switch is isolated from the others by construction; a guest with an adapter on two of them joins them (setups 3 and 4). hyperward can do this today.
2. **VLAN on a VM adapter**, on one switch. `Set-VMNetworkAdapterVlan` and `Msvm_EthernetSwitchPortVlanSettingData` give Access (untagged port on one VLAN id), Trunk (tagged, allowed list, native VLAN untagged) and the three private-VLAN modes [read]. The firmware's behaviour on a tagged or VLAN-aware path was **not read** for this note; the default PXE client does not tag, so an Access-mode port is the form that fits a PXE client [inference], and Trunk and PVLAN modes are for the router or relay guests.

**What isolation the VLAN gives.** An Access-mode adapter sends and receives only on its VLAN [read: "untagged virtual port with the VLANId"]; two clients with the same VLAN id see each other; an Isolated PVLAN secondary id limits them to the promiscuous port [read: the mode names]; what "see" covers for broadcast and DHCP in each mode is **not established**. Do not treat VLAN separation as a security boundary against a guest with Trunk mode or MAC spoofing (an adapter allowed to spoof can forge source MACs on its own VLAN) [inference].

**Host set-up.** Internal switch: the host's `vEthernet` can itself carry a VLAN id (a host-side setting, `Set-VMNetworkAdapterVlan -ManagementOS`; the `-ManagementOS` form was not read here) [not established]; on a private switch the host is not involved.

**Firewall, profile, risk to the real LAN.** On an internal or private switch, none of the VLAN tags leave the host. On an external switch a VLAN-tagged lab adapter's frames reach the physical port; that is outside this note's recommendations.

**hyperward.** Several switches, yes. VLAN: no property is exposed, and the real backend cannot read an adapter's VLAN (`pxe.vlan`). The switch policy has no VLAN concept, so a VLAN change would need a decision about its tier (it can bridge segments an operator meant to keep apart); that is an owner decision, listed as `pxe.port-security`'s companion, not taken here.

## 9. Setup 7: an external switch with ProxyDHCP on a real LAN

**Purpose.** Boot a lab guest from the real LAN's DHCP, with `pxeserve` in ProxyDHCP mode (it adds only the boot information while the LAN's DHCP server supplies the address); or boot real machines from the lab server.

**Switch settings.** External: bound to a physical adapter [read]; created in PowerShell by naming the adapter, and `-AllowManagementOS` decides whether the host keeps using that NIC [read: "whether the parent partition is to have access to the physical NIC"]. Hyper-V Manager warns that creating it "may disrupt your network connectivity" [read]. hyperward's `create_vswitch` `external` builds a **guest-only** bridge: it binds that one adapter and the host does not share it, so the host loses that NIC until the switch is deleted [hyperward `docs/policy.md`]; it reads back the port connections and removes the switch if they are wrong; written, not run (row `op.create_vswitch`, X02).

**Why it needs the owner at the console.** The host's connectivity may drop when the switch binds the NIC, and a failed change can leave the host with no network, so the person has to be at the machine to undo it [hyperward `AGENTS.md`: "The external-switch step takes a host NIC away; it needs the owner at the console"; `verify-written-ops.ps1` takes `-IncludeExternal` and `-ExternalAdapter`, and the policy needs both the word `external` and `adapter:NAME`]. Having Hyper-V rights is not permission.

**What it takes away from the host NIC.** With a guest-only bridge: the host's IP configuration on that adapter stops being reachable through it, because the physical NIC's traffic goes to the switch, not the host [hyperward docs; [inference] for the exact effect on the host's address, which no source read describes]. With `-AllowManagementOS` the host gets a `vEthernet` for the same switch [read], which hyperward does not request (`pxe.external-share-host`).

**Firewall and network profile.** The host's profile for the `vEthernet` or the physical adapter can change after the bind (the connection is recreated on the virtual adapter) [inference]; VPN software and its firewall rules may react [not established].

**Risk to the real LAN.** This is the one that is real. ProxyDHCP answers go to every machine on the segment that sends a PXE-class request: a machine booting from the network on that LAN would receive the lab's boot file. In full DHCP mode the lab would compete with the LAN's DHCP server. Hyper-V's DHCP guard drops DHCP messages from a VM claiming to be a DHCP server [read]; whether it drops ProxyDHCP offers (also DHCPOFFER messages) is **not established**. pxekit's own rule is to never default to External and to never use it on a shared LAN for the first run [pxekit], and its research note treats ProxyDHCP as the mode "for coexisting with a DHCP server (a real LAN, or the Default Switch)" [pxekit].

**Recommendation.** Avoid. Anything the lab needs from a real LAN (a real DHCP server's option set, a real relay, real firmware) can be reproduced with a router or relay guest on private switches (setup 3) and captured. If the owner decides the real-LAN case is needed, run it on a spare NIC on an isolated test LAN with its own DHCP server, with the owner present.

**On this host (section 10):** the host has one wired adapter that carries the real LAN, and the only other physical adapter (Wi-Fi) is disconnected. Binding an external switch to `Ethernet` would take away the host's only connection, with VPN adapters riding on it. That is the strongest reason on this machine.

**hyperward.** `create_vswitch` external (policy refuses by default; written, never run). Gaps: `pxe.external-share-host`, and the run of X02 itself.

## 10. This host

Read-only queries run 2026-12-14 (`Get-NetAdapter`, `Get-VMSwitch`, `Get-NetConnectionProfile`, `Get-NetUDPEndpoint -LocalPort 67,68`); nothing was created or changed. Facts and what each changes:

| Fact | Effect on a recommendation |
|---|---|
| Two virtual switches exist, `Default Switch` and `WSL (Hyper-V firewall)`, both type Internal; no external switch | Do not reuse either for the lab: the Default Switch is Hyper-V's NAT switch (hyperward `docs/provision-design.md`: "internal is not isolated" there); `WSL (Hyper-V firewall)` belongs to WSL. Make a dedicated `pxelab` switch. Under the default policy (`private` only) the internal word must be granted first |
| Physical: `Ethernet` (Realtek 2.5GbE) is Up and Private; the Wi-Fi adapters are Disconnected or Not Present | Real LAN is on `Ethernet`. No spare NIC for an external switch, and the host's only connectivity is that one adapter: setup 7 is not recommended |
| VPN software present: `NordLynx` (Disconnected) and `OpenVPN Data Channel Offload for NordVPN` (Up, Public) | An external switch bound to `Ethernet` would sit under the VPN's tunnel adapters; effect not established. Do not test setup 7 here. VPN software with its own filtering can also affect virtual switches [not established]; watch for it when a lab adapter appears |
| UDP 67 and 68 are held by one process, on `172.31.80.1` only (the Default Switch's address; the owner is an `svchost` process hosting the `SharedAccess` service, which `Get-Process` and `Win32_Service` showed on 2026-12-15) | Windows' internet sharing owns DHCP on the Default Switch address only. A lab server that binds a specific address on `pxelab` avoids the conflict; one that binds the wildcard `0.0.0.0:67` could collide [inference: `pxeserve`'s default is specific binds and refusing a wildcard unless allowed, per `docs/running.md`; whether Windows allows both binds was **not tested**]. Never let the wildcard (`allow_wildcard`) be used on this host |
| `vEthernet (Default Switch)` and `vEthernet (WSL (Hyper-V firewall))` are Up | Their profile and subnets are not the lab's; scope firewall rules by interface alias, not by "Any" |
| The label `WSL (Hyper-V firewall)` suggests a separate Hyper-V-level firewall for that switch | Whether such a firewall exists and applies to a new lab switch was **not read**; check before blaming Windows Defender Firewall for dropped lab traffic [not established] |

## 11. What hyperward can and cannot do, in one table

"Verified" is `OpCatalog.cs` status: a real-host run recorded in `docs/real-host-verification.md`.

| Capability | Operation | Status |
|---|---|---|
| Create, list, delete a private or internal switch | `create_vswitch`, `list_vswitches`, `delete_vswitch` | Written; private and internal passed on a host 2026-12-12 (`ROADMAP.md` `op.create_vswitch`); delete of a switch with a connected adapter is a `CAPTURED` behaviour not yet recorded (`op.delete_vswitch`) |
| External switch | `create_vswitch` type `external` | Written, never run; policy refuses it by default |
| Add, connect, move, remove an adapter; read adapters | `add_vm_nic`, `connect_vm_nic`, `remove_vm_nic`, `list_vm_nics` | Verified (synthetic); the legacy kind (generation 1) is written, not run (`pxe.legacy-adapter`) |
| Boot protocol (generation 2), boot order (generation 1) | `modify_vm` | Written, not run |
| Boot order (generation 2) | none | `NOT_IMPLEMENTED` (`pxe.boot-order-gen2`) |
| Static MAC | none (`AddNicRequest` carries `Name`, `SwitchId`, `AdapterKind`) | Not built |
| DHCP guard, router guard, MAC spoofing | none | Not built; not readable either |
| VLAN mode on an adapter | none | Not built |
| Port mirroring | none | Not built |
| A second adapter on one VM | `add_vm_nic` called twice | No count limit in the code; no two-adapter test and no host run found |
| Host's `vEthernet` IP, firewall, relay and RA software in a guest | none | Outside hyperward (pxekit's runbook gives these to the operator) |

## 12. Proposed ROADMAP rows

All `[open]`; added to `ROADMAP.md` in this change under milestone M4. None takes an owner decision: where a choice is the owner's it is stated as a question in the row.

| Row | Obligation, in one line |
|---|---|
| `pxe.nic-mac` | Set a static MAC on an adapter at add or modify time (`StaticMacAddress` and `Address`), for the synthetic and the legacy class; needed to match captures and server logs to a VM |
| `pxe.port-features-read` | Read an adapter's port security (`AllowMacSpoofing`, `EnableDhcpGuard`, `EnableRouterGuard`) and VLAN settings through `list_vm_nics`, so a lab can be checked without a write |
| `pxe.port-security` | Set DHCP guard, router guard and MAC spoofing on an adapter; which tier (the settings weaken isolation) and whether it joins `provision` or needs its own grant is an owner question |
| `pxe.vlan` | Set and read an adapter's VLAN mode (Access, Trunk, Private); same tier question |
| `pxe.second-nic` | A test and a host run for two or more adapters on one VM on two switches (a relay or router guest), with the switch policy applied to each |
| `pxe.port-mirror` | Port mirroring (source and destination on the same switch) for a capture guest |
| `pxe.external-share-host` | Whether `create_vswitch` external should offer `AllowManagementOS`; today it is a guest-only bridge. Owner question, tied to the external run X02 |
| `pxe.topology-owner` | Owner decision: which of the setups in `docs/pxe-lab-topologies.md` the lab needs, and the first host run order (no setup beyond the baseline is built or run) |

## 13. What was not established

- Whether Hyper-V's virtual switch does anything about layer-2 loops (section 4).
- Which network profile a new internal `vEthernet` gets on this host, and whether the "Hyper-V firewall" shown for the WSL switch applies to a new switch (sections 3 and 10).
- How a port feature setting (security, VLAN) is attached to an existing adapter through WMI: the method page was not read (section 2).
- Whether DHCP guard drops a relay's forwarded offers or a ProxyDHCP offer (sections 5 and 9).
- Whether a Windows relay role or a Linux relay agent works on an Internal switch, and the config of either (section 5).
- Windows' ability to send router advertisements on a `vEthernet` and the `-ManagementOS` VLAN form (sections 6 and 8).
- The IANA architecture registry values 15 and 16 were not read; the UEFI text (section 24.7.4.1.1) was re-read 2026-12-16 (section 7).
- RFC 5970 section 3.1, RFC 9915 sections 5 and 7.1 (only located by search or grep), RFC 3046 and RFC 4861 (not read).
- Whether a Windows socket bound to `0.0.0.0:67` collides with the internet-sharing socket on `172.31.80.1:67` (section 10).
- Anything about what a Hyper-V guest sends or does: no capture exists (pxekit D7).

## 14. Sources

Microsoft Learn, fetched 2026-12-14 as markdown from `learn.microsoft.com/en-us/` (`primarysource`'s `msdocs` had none of these pages; its search turned up only `hyperv-add-vmnetworkadapter` for `Add-VMNetworkAdapter` and the networking-objects sample): `powershell/module/hyper-v/set-vmnetworkadapter` (updated 2025-05-14 per the page), `.../set-vmnetworkadaptervlan`, `.../new-vmswitch`, `.../add-vmnetworkadapter`, `windows/win32/hyperv_v2/msvm-ethernetswitchportsecuritysettingdata` (page dated 2021-01-07), `.../msvm-ethernetswitchportvlansettingdata`, `.../msvm-syntheticethernetportsettingdata`, `windows-server/virtualization/hyper-v/plan/plan-hyper-v-networking-in-windows-server`, `.../get-started/create-a-virtual-switch-for-hyper-v-virtual-machines`, `powershell/module/netsecurity/new-netfirewallrule`, `powershell/module/netconnection/set-netconnectionprofile`. Page hashes were not recorded.

RFCs through `primarysource`: RFC 1542 section 3.4, RFC 8504 section 8.2 and RFC 6104 section 1 (read); RFC 2131 sections 3.2, 4.1 (located by `rfc_grep`; the sentence on `giaddr` replies is at line 1293 to 1295); RFC 9915 sections 5 and 7.1 (located by `rfc_grep`); RFC 5970 section 3.1 (search hit).

Siblings and this repository: `D:\code\pxekit` `docs/hyperv-runbook.md`, `docs/running.md`, `docs/research/hyperv-network-boot.md`, `ROADMAP.md` (D3, D7), `PLAN.md`; hyperward `docs/policy.md`, `docs/provision-design.md`, `docs/real-host-verification.md`, `src/HyperWard.Core/OpCatalog.cs`, `src/HyperWard.Core/Models.cs`, `ROADMAP.md`, `AGENTS.md`.
