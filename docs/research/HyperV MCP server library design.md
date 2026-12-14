# Build the typed Hyper-V core agents lack

The world does not need a sixteenth Hyper-V MCP server. It needs a **typed, reusable Hyper-V control library with a policy engine built in**, with MCP as one thin adapter on top of it. As of November 2026 there are 15+ Hyper-V MCP servers on GitHub. All of them are small, most were created in 2026, and none is listed in the official MCP registry. Meanwhile the older infrastructure-as-code integrations are retired (OpenStack os-win) or thin, and **no maintained, general-purpose typed Hyper-V client library exists in Python, Go or .NET**. The right foundation is the WMI v2 provider (`root\virtualization\v2`), which every higher-level tool ultimately calls. PowerShell should be a fallback reached only through typed parameter binding, never through script strings. Guest control should use PowerShell Direct for Windows guests and a Hyper-V-socket agent or serial console for Linux guests. **C# is the best core language today**: the official C# MCP SDK is Tier 1 and stable (2.4.0), ships a Tasks extension for long-running operations that the Python SDK does not yet implement, and runs in the same process as both CIM and the PowerShell 7 hosting SDK. Python still matters, because the computer-use agent ecosystem is Python-first. Serve it with a thin Python client that talks to a local C# broker over an ACL'd named pipe, not with pythonnet. The security model has to start from Microsoft's own position that the Hyper-V Administrators group is **not a security boundary** from full Administrators. The library's policy layer, not Windows ACLs, is therefore the real limit on what an agent can do. The strongest early market is computer-use and agent-sandbox builders who need disposable, local Windows desktops. They are followed by security researchers, CI labs and developers who lost Microsoft's prebuilt dev VMs.

## WMI v2 is the floor every Hyper-V tool stands on

Hyper-V offers five programmatic surfaces. They differ sharply in completeness, cost and fitness for agents, and the choice among them determines most of the library's later behavior.

| Surface | What it is | Strengths | Weaknesses | Role in the library |
|---|---|---|---|---|
| WMI/CIM `root\virtualization\v2` | `Msvm_*` classes served by vmms.exe | Canonical, complete, in-process, job progress, KVP, thumbnails | Verbose embedded-instance XML, manual job polling | **Primary backend** |
| Hyper-V PowerShell module | Binary cmdlets over WMI v2 | Best documented, feature parity, PS7-native | Process and import latency, live object graphs | Fallback and parity backend via hosted runspace |
| Host Compute Service (HCS) | `computecore.dll` C API, JSON schema | Fast, ephemeral VMs | No persistent VMs, invisible to Get-VM, caller provisions everything | Later "ephemeral sandbox" backend |
| Windows Sandbox `wsb` CLI | `.wsb` XML plus 24H2 CLI | Disposable Windows desktop, zero setup | No stdout capture, host-build guest only | Optional lightweight backend |
| Guest channels | PowerShell Direct, Copy-VMFile, HvSocket, KVP, COM pipes | Work without guest networking | Credentials required, Windows-centric | Guest-execution layer |

The WMI v2 namespace is the canonical low-level API. `Msvm_VirtualSystemManagementService` "is used to control the definition, modification, and deletion of virtual machines" and also covers cloning, snapshotting, import and export. It is implemented in `Vmms.exe` and supported since Windows 8 and Windows Server 2012 ([Microsoft Learn](https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/msvm-virtualsystemmanagementservice)). Its method list maps cleanly onto what an agent library needs: DefineSystem and DestroySystem for lifecycle, ModifyResourceSettings for configuration, AddKvpItems for host-to-guest metadata, GetVirtualSystemThumbnailImage for screenshots, ExportSystemDefinition and ImportSystemDefinition for templates, and Add/ModifyFeatureSettings for network port ACLs and bandwidth ([Microsoft Learn](https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/msvm-virtualsystemmanagementservice)). The drawback is ergonomic. Long-running methods return a job reference that callers must poll to completion, and parameters are passed as serialized embedded instances. That boilerplate is the strongest argument for a library: wrap it once, test it well, and hide it from every consumer. One Microsoft engineer's scripting guidance adds a performance rule worth building in from the start. Choose the query path that returns the fewest WMI objects, because walking associations per VM can double the objects handled and slow scripts sharply ([Virtual PC Guy](https://learn.microsoft.com/nb-no/archive/blogs/virtual_pc_guy/scripting-hyper-v-using-associations-part-2)). Microsoft's Msvm reference pages also warn that access "might be restricted by UAC Filtering" ([Microsoft Learn](https://learn.microsoft.com/en-us/windows/win32/hyperv_v2/msvm-virtualsystemmanagementservice)), so the library must detect and report permission failures clearly rather than surface opaque errors.

The PowerShell module remains the fastest route to feature parity, and one old objection to it is gone. Microsoft lists the Hyper-V module as **"Natively Compatible" with PowerShell 7** on Windows 10 and Server 1809+ ([Microsoft Learn](https://learn.microsoft.com/en-us/powershell/windows/module-compatibility)). Its cmdlets accept `-CimSession`, `-ComputerName` and `-AsJob` and return rich .NET objects ([Copy-VMFile docs](https://learn.microsoft.com/en-us/powershell/module/hyper-v/copy-vmfile)). That makes it a good fallback for the long tail of operations not yet wrapped natively. It also makes it the main injection hazard, which the security section covers.

HCS is a real API but the wrong default. The Host Compute System API "provides the functionality to start and control VMs and containers" ([HCS overview](https://learn.microsoft.com/en-us/virtualization/api/hcs/overview)). Its compute systems are ephemeral, though: once stopped, a system "is cleaned up and no further operations can be executed". HCS also "will not provide functionality to setup resources", so the caller must provision VHDs, HCN networking and Hyper-V sockets itself ([HCS overview](https://learn.microsoft.com/en-us/virtualization/api/hcs/overview)). Microsoft's Go wrapper, hcsshim, is scoped to containerd and Moby rather than general VM management ([microsoft/hcsshim](https://github.com/microsoft/hcsshim)). HCS therefore suits a later "throwaway sandbox" backend, not inventory-style management. Windows Sandbox is similar. Its 24H2 CLI offers `wsb start/list/exec/stop/share/ip` with JSON output, but "there is no way to retrieve the output of a command run in Sandbox" ([Windows Sandbox CLI](https://learn.microsoft.com/en-us/windows/security/application-security/application-isolation/windows-sandbox/windows-sandbox-cli)). A library would have to return results through mapped folders or a network listener.

Guest interaction is where Hyper-V clearly beats the cloud sandbox field. PowerShell Direct runs commands in a Windows guest "regardless of network configuration or remote management settings". The guest must be local and running. The host caller must be a Hyper-V administrator **and** supply valid guest credentials, and persistent sessions support two-way `Copy-Item` ([PowerShell Direct](https://learn.microsoft.com/en-us/virtualization/hyper-v-on-windows/user-guide/powershell-direct)). Copy-VMFile is host-to-guest only ([Copy-VMFile docs](https://learn.microsoft.com/en-us/powershell/module/hyper-v/copy-vmfile)). Hyper-V sockets give a general-purpose stream channel to Windows guests and to Linux guests built with `CONFIG_HYPERV_VSOCKETS`. Each service needs a GUID registered under an admin-only registry key ([Make your own integration services](https://learn.microsoft.com/en-us/virtualization/hyper-v-on-windows/user-guide/make-integration-service)). Linux guests have no PowerShell Direct equivalent, so the library must ship a small vsock agent, fall back to SSH, or use the serial console. Microsoft documents mapping a COM port to a named pipe with `Set-VMComPort` for Linux consoles ([Linux best practices](https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/best-practices-for-running-linux-on-hyper-v)). The same guidance also gives defaults the library should encode for Linux: Gen2 VMs, synthetic NICs, and dynamic VHDX with 1 MB block size ([Linux best practices](https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/best-practices-for-running-linux-on-hyper-v)).

Capability detection must be a first-class feature, because Hyper-V's surface differs by SKU and hardware. Nested virtualization is supported one level deep for Hyper-V, isolated containers and WSL2, but third-party hypervisors inside Hyper-V VMs are "not supported" ([Nested virtualization](https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/nested-virtualization)). GPU partitioning is officially supported only on Windows Server 2025+ hosts with SR-IOV data-center GPUs. Windows 11 hosts fall outside Microsoft's support model ([StarWind](https://www.starwindsoftware.com/blog/gpu-partitioning-windows-server-2025/); [MS TechCommunity](https://techcommunity.microsoft.com/blog/itopstalkblog/-/4429593)). A library that silently assumes these features will fail unpredictably for agents. One that reports `host.capabilities` up front lets agents plan around the limits.

## Fifteen servers and no foundation: what prior art proves

The prior art falls into two layers, and both point to the same gap. The first layer is infrastructure-as-code, and it is mostly dead or dormant. OpenStack's os-win and compute-hyperv are archived as "RETIRED" with last pushes in September 2023 ([openstack-archive/os-win](https://github.com/openstack-archive/os-win)). Nova removed its Hyper-V driver in 2024, citing no upstream testing, no maintainers and the retirement of the Winstackers project ([opendev nova commit](https://opendev.org/openstack/nova/commit/b068b0437263d6c158d7f2031389a32e41f8c0e9); [Launchpad blueprint](https://blueprints.launchpad.net/nova/+spec/remove-hyperv-driver)). That is a cautionary tale: a single-vendor integration died when its vendor changed focus. The Terraform provider (262 stars) runs Hyper-V commands remotely over WinRM, which requires `Enable-PSRemoting` and Negotiate auth on the host ([taliesins/terraform-provider-hyperv](https://github.com/taliesins/terraform-provider-hyperv); [fork README](https://github.com/bonardi/terraform-provider-hyperv)). The Packer plugin has 29 stars ([packer-plugin-hyperv](https://github.com/hashicorp/packer-plugin-hyperv)). Vagrant's Hyper-V provider "does not yet know how to create and configure new networks" and ignores Vagrantfile networking ([Vagrant docs](https://developer.hashicorp.com/vagrant/docs/providers/hyperv/limitations)). libvirt's Hyper-V driver supports only Basic auth over WS-Man, which Hyper-V disables by default ([libvirt.org](https://libvirt.org/drvhyperv.html)). The Ansible collection has 10 stars ([microsoft.hyperv](https://github.com/ansible-collections/microsoft.hyperv)). In package registries there is no `hyperv` package on PyPI at all. The NuGet results are small, old wrappers, and the most downloaded one is labeled "INTERNAL USE ONLY" ([PyPI](https://pypi.org/project/wmi/); [NuGet search](https://azuresearch-usnc.nuget.org/query?q=hyperv&take=10)).

The second layer is the 2026 wave of Hyper-V MCP servers. It is crowded, immature and fork-heavy, but it already contains most of the good ideas, spread across different projects.

| Project | Lang | Stars | Best idea worth adopting |
|---|---|---|---|
| [immutex/hvlab-mcp](https://github.com/immutex/hvlab-mcp) | Rust | 1 | Polls `Msvm_ConcreteJob` then re-reads "observed state"; digest-bound single-use plan tokens for destructive ops; 18-of-42 tool default profile (~1.7k tokens); typed error codes |
| [maiconzeraxd/hyperv-console-mcp](https://github.com/maiconzeraxd/hyperv-console-mcp) | Python | 0 | 12 toolsets and profiles; KVP-based guest identification; `Msvm_Keyboard`/`Msvm_SyntheticMouse` input; persistent PowerShell worker; 1,202 tests on a replaceable backend |
| [n2ns/hyper-hand](https://github.com/n2ns/hyper-hand) | Go | 5 | Computer-use in guests, including sign-in/UAC screens; Hyper-V socket guest agent; Credential Manager secrets never returned to the AI |
| [heavycaffeiner/hypervm-mcp](https://github.com/heavycaffeiner/hypervm-mcp) | Go | 0 | LocalSystem broker plus unprivileged bridge over an ACL'd named pipe ("one UAC prompt at install") |
| [zaxbysauce/zaxby-hyperv-mcp](https://github.com/zaxbysauce/zaxby-hyperv-mcp) | Python | 0 | Deny-by-default VM allowlists, destructive gates, integrity-checked transfer, structured audit |
| [originsec/hyperv-mcp](https://github.com/originsec/hyperv-mcp) | Python | 17 | KDNET/KDCOM kernel-debug setup; unprivileged "victim" exec for EoP testing |
| [shanselman/sandbox-mcp](https://github.com/shanselman/sandbox-mcp) | JS | 211 | CLI first, MCP as adapter; network-off by default; honest "PROVISIONED (not a clean-machine pass)" labeling |

The table's star counts are the real finding. The most adopted entry, at 211 stars, is not a Hyper-V VM manager at all. It drives Windows Sandbox. Everything else sits between 0 and 19 stars. The official MCP registry returns no Hyper-V server for either "hyperv" or "hyper-v" ([MCP registry](https://registry.modelcontextprotocol.io/v0/servers?search=hyperv)). The anti-patterns are just as instructive. hyper-hand admits that its unauthenticated `127.0.0.1:8770/mcp` endpoint can be reached by "any program on your computer" ([hyper-hand](https://github.com/n2ns/hyper-hand)). originsec passes guest passwords through environment variables in MCP config ([originsec](https://github.com/originsec/hyperv-mcp)). RestrictedWTF wraps "all Hyper-V cmdlets", which floods the model's context ([hyper-v-mcp-rs](https://github.com/RestrictedWTF/hyper-v-mcp-rs)).

Neighboring ecosystems show what maturity looks like. ProxmoxMCP-Plus has 644 stars and exposes MCP and OpenAPI over the same workflows. It adds persistent SQLite job tracking for async tasks, approval gates, MCP HTTP OAuth and least-privilege API tokens ([ProxmoxMCP-Plus](https://github.com/RekklesNA/ProxmoxMCP-Plus)). The VMware skills family splits read-only monitoring from mutation into separate servers ([GitHub search](https://api.github.com/search/repositories?q=vsphere+mcp&sort=stars)). Cloud agent sandboxes such as E2B (14,761 stars), Cloudflare's sandbox-sdk and kubernetes-sigs/agent-sandbox have standardized an agent vocabulary: create from template, exec, files, snapshot, and TTL. They run almost entirely on Linux microVMs ([E2B](https://github.com/e2b-dev/E2B); [cloudflare/sandbox-sdk](https://github.com/cloudflare/sandbox-sdk); [agent-sandbox](https://github.com/kubernetes-sigs/agent-sandbox)).

Microsoft's own agent investments do not fill the local gap. Windows 365 for Agents provides cloud PCs that agents check out, governed through Agent 365 ([Windows Experience blog](https://blogs.windows.com/windowsexperience/2026/01/22/windows-365-for-agents-the-cloud-pcs-next-chapter/)). Azure Container Apps dynamic sessions isolate each session in a Hyper-V sandbox in the cloud ([Microsoft Learn](https://learn.microsoft.com/en-us/azure/container-apps/sessions)). No Hyper-V server was identified in the microsoft/mcp catalog, though that search was not exhaustive ([microsoft/mcp](https://github.com/microsoft/mcp)).

Taken together, the gaps nobody fills are concrete:

- a typed library usable outside MCP;
- golden-image provisioning with differencing disks plus unattend or cloud-init;
- Linux-guest execution without networking;
- multi-host remoting with sane auth;
- a configurable policy and audit layer shared across all tools;
- registry publication.

The niche to own is **"a local E2B for Hyper-V, including Windows guests,"** which cloud microVM sandboxes mostly cannot offer.

## C# wins the core; Python gets a client, not a binding

### The 2026-07-28 MCP spec changes what a server must do

The current MCP revision, **2026-07-28**, breaks sharply from 2025-11-25:

- **No sessions or handshake.** Protocol-level sessions and the `initialize` handshake are removed. Cross-call state uses "explicit, server-minted handles passed as ordinary tool arguments", and every request carries its version and capabilities in `_meta`.
- **Tasks become an extension.** Tasks move out of core into the optional `io.modelcontextprotocol/tasks` extension.
- **Multi Round-Trip Requests (MRTR).** Server-initiated elicitation and sampling are replaced: the server returns `InputRequiredResult` and the client retries with `inputResponses`.
- **Richer schemas.** `inputSchema` and `outputSchema` accept full JSON Schema 2020-12.

Source for all four: the [MCP changelog](https://modelcontextprotocol.io/specification/2026-07-28/changelog).

For Hyper-V this is mostly good news. A VM create or export is a natural Task or job handle, `Msvm_ConcreteJob.PercentComplete` maps onto progress notifications, and a destructive-action confirmation maps onto MRTR. The design must not rely on session state anywhere.

### How the two SDKs compare

Both C# and Python are **Tier 1** official SDKs. Tier 1 requires 100% conformance and a stable release, but "experimental features and protocol extensions (such as Tasks and MCP Apps) are not required for any tier" ([SDK tiers](https://modelcontextprotocol.io/community/sdk-tiers); [SDKs](https://modelcontextprotocol.io/docs/sdk)). That caveat is where they diverge.

The C# SDK is at **2.4.0 stable**, released 2026-11-07. It targets net8.0 through net10.0, version 2.2.0 alone has about 6.6M downloads, and it is "maintained in collaboration with Microsoft". Its packages include `Extensions.Tasks`, for "long-running tool calls asynchronously, with status polling and input requests" ([NuGet](https://www.nuget.org/packages/ModelContextProtocol); [csharp-sdk](https://github.com/modelcontextprotocol/csharp-sdk)). Whether that package tracks the final Tasks proposal (SEP-2663) exactly was not verified.

The Python SDK v2 (2.3.0) renamed FastMCP to `MCPServer` and serves both protocol revisions at once. It removed the experimental Tasks API, and the Tasks extension is "not implemented yet". `ctx.elicit()` fails on 2026 connections, and the SDK no longer validates tool arguments against the schema ([What's new in v2](https://py.sdk.modelcontextprotocol.io/whats-new/); [PyPI](https://pypi.org/pypi/mcp/json)). That last change matters for security: a Python server must do its own input validation, which the spec requires anyway.

### Why C# is the best core language

C# is the right core language. The reason is not loyalty to Microsoft. It is co-location. A .NET process can hold a reusable CIM session to `root\virtualization\v2` through `Microsoft.Management.Infrastructure` (3.0.0, Microsoft-owned) ([NuGet](https://www.nuget.org/packages/Microsoft.Management.Infrastructure)). The same process can host PowerShell through `Microsoft.PowerShell.SDK` 7.6.9 and run Hyper-V cmdlets through typed `AddCommand`/`AddParameter` calls ([NuGet](https://www.nuget.org/packages/Microsoft.PowerShell.SDK)). It can also run the MCP server, all with one runtime, one type system and no per-call process spawn.

There are two constraints. First, PowerShell.SDK 7.6.x targets net10.0, so the core must target net10.0 if it hosts PowerShell. Second, Microsoft.Management.Infrastructure has not been updated since 2023. That is a maintenance risk to watch, but it is not disqualifying, because System.Management (DCOM WMI) is an alternative path.

Distribution also favors C#. A self-contained `.exe` fits an MCPB "binary" bundle with no runtime prerequisite, and the same code can ship as a NuGet tool run via `dnx` ([mcpb](https://github.com/modelcontextprotocol/mcpb); [package types](https://modelcontextprotocol.io/registry/package-types)). Python bundles carry a known packaging caveat: MCPB notes that "compiled dependencies can't be bundled portably", which is why a `uv` server type exists ([mcpb](https://github.com/modelcontextprotocol/mcpb)).

### The case for alternatives

The alternatives deserve a fair hearing.

Python's case is strong on audience, not on mechanics. Windows Agent Arena, OSWorld and Cua are Python harnesses. A Python core using a long-lived `pwsh` worker that speaks JSON is simple and proven: hyperv-console-mcp ships exactly that, with over a thousand tests ([hyperv-console-mcp](https://github.com/maiconzeraxd/hyperv-console-mcp)). But WMI method calls with embedded instances are awkward from pywin32. And a PowerShell-subprocess core puts the 2026 MCP vulnerability class, unsanitized input reaching a shell, at the center of the design.

Rust is credible. hvlab shows a typed WMI control plane is feasible there ([hvlab-mcp](https://github.com/immutex/hvlab-mcp)), and Rust is Tier 1. But Rust cannot host PowerShell for the parity fallback, and the Windows admin community reads C# far more readily.

Go has Microsoft's `wmi` helpers and hcsshim, but hcsshim does not cover classic VMs.

### Can Python and .NET call each other?

Yes, in both directions. That does not make it advisable.

pythonnet 3.2.1 hosts .NET from Python 3.11 to 3.15 ([PyPI pythonnet](https://pypi.org/pypi/pythonnet/json)), so a Python process could load the C# core in-process. The cost is real: a .NET 10 runtime must be present or bundled, there is a Python version window, and you manage two version axes on every release. The reverse direction, embedding CPython inside the .NET server, is also possible with the same toolkit. It buys nothing here, though, because the MCP SDK already exists natively in C#.

### Should there be a core library with a Python binding?

Yes, but a protocol binding, not an FFI binding. Run the C# core as a local **broker service** that exposes a versioned JSON-RPC contract over an ACL'd named pipe. Then ship three thin front ends on that contract: the C# MCP server, a `hvctl --json` CLI, and a pure-Python `hyperv-agent` client package on PyPI.

This one seam solves three problems at once:

- **Privilege separation.** This is the hypervm-mcp broker pattern ([hypervm-mcp](https://github.com/heavycaffeiner/hypervm-mcp)).
- **Language reach.** Python users get a native-feeling API with zero .NET dependency.
- **Testability.** Golden JSON fixtures exercise the same contract every front end uses.

It also follows Hanselman's "CLI first, MCP as adapter" lesson ([sandbox-mcp](https://github.com/shanselman/sandbox-mcp)), and ProxmoxMCP-Plus's dual MCP and OpenAPI surface ([ProxmoxMCP-Plus](https://github.com/RekklesNA/ProxmoxMCP-Plus)). The contract, not any one language, becomes the product's stable interface.

## Admin-equivalent power demands a policy engine, not trust

The security model starts from an uncomfortable fact. Microsoft services the VM boundary between guests as a security boundary. It also states that "Administrator-to-kernel is not a security boundary" and that the **Hyper-V Administrators group is not a boundary from full Administrators** ([MSRC servicing criteria](https://www.microsoft.com/en-us/msrc/windows-security-servicing-criteria)). Offensive references describe concrete abuse paths for that group: mounting another VM's disks, cloning a virtualized domain controller to extract hashes, and a documented escalation to SYSTEM ([HackTricks](https://book.hacktricks.xyz/windows-hardening/active-directory-methodology/privileged-groups-and-token-privileges)). An MCP server running as Hyper-V Admin is therefore effectively host admin. Whatever the agent is allowed to do is decided by the library's policy code.

The VM boundary itself is strong and well rewarded. Microsoft pays up to $250,000 for an L1 guest-escape RCE ([Hyper-V bounty](https://www.microsoft.com/en-us/msrc/bounty-hyper-v)). Critical guest-to-host RCEs still appear, such as CVE-2025-27491 in April 2025 ([Wiz](https://www.wiz.io/vulnerability-database/cve/cve-2025-27491)). So attack-surface hygiene still matters.

The realistic threat is not an agent escaping a VM. It is an authorized tool used for the wrong purpose. OWASP's 2026 Agentic Top 10 ranks Agent Goal Hijack, redirection "through content the agent reads", as ASI01 ([Cycode summary](https://cycode.com/blog/owasp-top-10-agentic-applications/)). This summary is secondary; the official OWASP document was not checked. Invariant Labs' GitHub MCP "toxic agent flow" showed the template. A malicious public issue, an over-scoped token and an exfiltration sink were enough to leak private data, with no code bug at all ([Invariant Labs](https://invariantlabs.ai/blog/mcp-github-vulnerability)).

Hyper-V has every ingredient of that flow:

- **Untrusted content.** Guest stdout, VM Notes and file contents all reach the model.
- **Privileged actions.** The agent can remove a VM, revert a checkpoint or overwrite a VHDX.
- **Exfiltration and code-execution channels.** PowerShell Direct is, by design, arbitrary code execution and two-way file transfer that ignores guest networking ([PowerShell Direct](https://learn.microsoft.com/en-us/virtualization/hyper-v-on-windows/user-guide/powershell-direct)).

The derived threat model covers destructive injection, guest data exfiltration, host compromise via malicious VHDs or path traversal, attack-surface widening (nested virtualization, device assignment), resource exhaustion, persistence through hidden autostart VMs, lateral movement through switch and VLAN changes, credential leakage, cross-client confused-deputy attacks, and supply-chain or command-injection bugs in the server itself.

The spec gives firm anchors for the response. Servers **MUST** validate inputs, implement access controls, rate-limit and sanitize outputs. Clients **MUST** treat annotations such as `destructiveHint` as untrusted ([MCP Tools](https://modelcontextprotocol.io/specification/2025-11-25/server/tools)). Local servers **SHOULD** use stdio or an authenticated IPC channel rather than open localhost HTTP. Servers **MUST NOT** treat possession of a state handle as authentication, and should bind handles to the user ([MCP security best practices](https://modelcontextprotocol.io/specification/draft/basic/security_best_practices)). Passwords **MUST NOT** be collected through form-mode elicitation ([Elicitation](https://modelcontextprotocol.io/specification/2025-11-25/client/elicitation)). The incident record shows where servers actually fail: blogs tracking 2026 disclosures report that nearly half of MCP vulnerabilities came from unsanitized input reaching a shell ([heyuan110](https://www.heyuan110.com/posts/ai/2026-03-10-mcp-security-2026/)). That figure comes from secondary blogs and is unverified against NVD, but the direction matches the CVE-2025-54994 pattern ([DEV Community](https://dev.to/jayavelubalaji/the-hidden-dangers-of-ai-agents-11-critical-security-risks-in-model-context-protocol-mcp-2hi5)). For a PowerShell-adjacent library the rule is absolute: **never build script text from tool arguments.**

The control set below combines these anchors with the best patterns from GitHub's MCP server (`--read-only` overrides everything, including explicit tool requests) ([github-mcp-server](https://github.com/github/github-mcp-server/pull/1495/files)), the Kubernetes MCP server's read-only mode and denied resources ([pkg.go.dev](https://pkg.go.dev/github.com/containers/kubernetes-mcp-server)), Docker's MCP gateway with secret blocking and interceptors ([Docker docs](https://docs.docker.com/reference/cli/docker/mcp/gateway/run/)), and hvlab's plan tokens ([hvlab](https://github.com/immutex/hvlab-mcp)).

| Control | Design |
|---|---|
| Capability tiers | `read`, `operate`, `provision`, `destructive`, `guest-exec`, `network`. A tool is absent from `tools/list` unless its tier is enabled. Read-only wins; deny beats allow. |
| Policy file | Admin-owned and ACL-protected; never writable by the service or by any tool. Covers VM selectors (`mcp-managed` tag), protected-VM denylist, switch allowlist, VHD/ISO path roots, image allowlist, per-VM and total quotas. |
| Plan then apply | Destructive calls default to dry run and return a short-lived, single-use plan token bound to the caller and an argument digest. "A boolean confirm never authorizes a delete." |
| Human confirmation | MRTR `InputRequiredResult` showing the exact VM and action. **Fails closed** when the client cannot answer; optional out-of-band approver for `destructive` and `guest-exec`. |
| Secrets | Guest credentials referenced by name from Credential Manager or DPAPI, provisioned out of band; never in args, results or logs; secret-pattern scrubbing of outputs. |
| Output hygiene | Guest output capped, truncated and returned in a labeled `untrusted_guest_output` field, separate from server status. |
| Network defaults | New VMs on Private or Internal switches. External attachment requires the `network` tier. MAC spoofing off, DHCP and router guard on, extended port ACLs. |
| Quotas and rate limits | Token buckets per tier, concurrency caps, checkpoint-depth limit, free-disk floor. |
| Audit | Hash-chained JSON lines plus the Windows Event Log: identity, request ID, normalized args, policy decision, result. |
| Least privilege | Unprivileged MCP front end, privileged broker over an ACL'd pipe; optional JEA endpoint as an OS-enforced backstop; VMs referenced by VMId GUID and re-checked on every call. |
| Safe deletes | Delete becomes stop, export or rename, then quarantine, with hard delete after retention. Refuse untagged VMs and paths outside managed roots. |

Two design choices deserve emphasis because current prior art gets them wrong. First, confirmation must **fail closed**. Not every client supports interactive input, and a server that proceeds silently when it cannot ask is not gated at all. Second, the broker split lines up with where Windows itself is heading. Microsoft's MCP-on-Windows design routes traffic through a trusted proxy, requires code-signed registry entries, and runs contained connectors under a separate agent account ([Windows Experience blog](https://blogs.windows.com/windowsexperience/2025/05/19/securing-the-model-context-protocol-building-a-safer-agentic-future-on-windows/); [Microsoft Learn](https://learn.microsoft.com/windows/ai/mcp/servers/mcp-server-overview)). An unprivileged, contained front end that cannot touch Hyper-V except through a narrow, audited broker is exactly the shape that architecture rewards. Microsoft Learn also notes that MCP bundles currently cannot run contained ([Microsoft Learn](https://learn.microsoft.com/windows/ai/mcp/servers/mcp-server-overview)), which argues for registering through the Windows on-device registry as well as shipping an MCPB.

## Agent builders who need disposable Windows desktops lead demand

Six user segments emerge. They share a common core: checkpoint revert, guest exec and file transfer without networking, golden images, and network isolation. Beyond that core their needs diverge sharply.

| Segment | Demand signal | Must-haves beyond the core | Priority |
|---|---|---|---|
| Computer-use / agent sandboxes | Strongest | Screenshots, keyboard and mouse injection, parallel differencing clones, golden image from ISO plus unattend | 1 |
| Security research / malware analysis | Strong in MCP prior art | Private switches, VMBus-only exec, artifact retrieval, low-privilege "victim" exec, kernel debug | 1 |
| CI / test labs | Real but generic | Ephemeral clone, register just-in-time runner, destroy; concurrency and host-capacity checks | 2 |
| Developer environments | Gap left by Microsoft | Declarative VM from ISO, NAT plus static IP, shared folders | 2 |
| IT admins / homelab | Moderate | Inventory, bulk ops by tag, remote hosts, read-only agent mode | 3 |
| Education / training labs | Niche, vendor-served | Multi-VM topology templates, per-student reset | 3 |

The computer-use segment has the clearest signal, because the people building agents keep hitting this wall. Windows Agent Arena runs Windows 11 under QEMU/KVM inside Docker. It builds a ~30 GB golden image through a ~20-minute automated prep that users must not touch ([WAA](https://github.com/microsoft/WindowsAgentArena)). Microsoft's own UFO guide adds manual first-boot fixes and advises backing up the golden image ([UFO WAA guide](https://microsoft.github.io/UFO/benchmark/windows_agent_arena)). OSWorld supports VMware, VirtualBox, Docker/KVM and AWS, has no Hyper-V provider, and calls VirtualBox parallelism "not well-supported" ([OSWorld](https://github.com/xlang-ai/OSWorld)). Cua's documentation says its SDK picks Hyper-V automatically for local Windows sandboxes, with QEMU as fallback ([Cua](https://cua.ai/docs/cua/guide/get-started/what-is-desktop-sandbox)). A native Hyper-V provider for OSWorld- and WAA-style harnesses is therefore an unserved slot with a ready audience. Windows 365 for Agents covers the managed cloud tier with Entra and Intune governance ([Microsoft Learn](https://learn.microsoft.com/windows-365/agents/whats-new)). The local library should not compete there. It should compete on cost, offline use, latency, inner-loop development and low-level control.

Security researchers are already the most active builders. originsec ships KDNET setup that hands a `kernel_attach_string` to a kd-mcp companion, plus unprivileged exec for elevation-of-privilege testing ([originsec](https://github.com/originsec/hyperv-mcp)). Malware labs usually rely on internal-only networks with a fake-internet gateway and revert after every session ([Ofendor lab notes](https://ofendor.github.io/Cybersecurity.Portfolio/malware-analysis/lab-01-setup/lab-01-setup-notes.html)). Yet the CAPEv2 machinery docs show only KVM ([CAPE docs](https://capev2.readthedocs.io/en/latest/customization/machinery.html)). VMBus-only guest control, with no guest network at all, is Hyper-V's sharpest advantage for this segment.

The developer segment exists largely because Microsoft retreated from it. Microsoft pulled its Windows 11 development VMs in October 2024 ([Neowin](https://www.neowin.net/news/microsofts-official-windows-11-virtual-machines-are-no-longer-available/)), a 2025 Q&A says developer VHD images are no longer published ([MS Q&A](https://learn.microsoft.com/en-nz/answers/questions/3870428/windows-developer-vm-or-images)), and Dev Home was retired in May 2025 ([Thurrott](https://thurrott.com/windows/316403/microsoft-is-discontinuing-its-dev-home-app-for-windows-11-and-windows-10)). Whether the dev VMs have returned by November 2026 was not verified. For CI, GitHub recommends ephemeral, just-in-time runners ([GitHub changelog](https://github.blog/changelog/2021-09-20-github-actions-ephemeral-self-hosted-runners-new-webhooks-for-auto-scaling/)), but no Hyper-V-specific ephemeral-runner tooling turned up.

Hyper-V's structural advantages are that it is already present on Windows Pro, Enterprise and Education, that it coexists with WSL2 and VBS, and that it offers VMBus automation. Its known weaknesses are no dynamic USB redirection, a weaker Linux desktop story and no Windows Home support ([r/homelab mirror](https://reddit.birdcat.cafe/r/homelab/comments/1csky11/vmware_is_now_free_legit_licensing/l45whqq)). VMware Workstation's move to free-for-all-uses weakens a pure licensing argument ([The Register](https://www.theregister.com/2024/11/14/vmware_workstation_free/)). The pitch must therefore rest on automation, not price.

No quantitative demand data exists for any segment. The ranking above rests on qualitative signals and on what builders are already shipping.

## Recommended architecture, language and roadmap

### Architecture

The recommended system has four layers joined by one stable contract.

**1. `HyperV.Core` (C#, net10.0, NuGet).** A typed domain model: VM, Disk, Switch, Checkpoint, Image, GuestSession and Host. It sits behind an `IHyperVBackend` interface with two implementations: `CimBackend` (MMI over `root\virtualization\v2`, the primary) and `PowerShellBackend` (a hosted runspace with typed `AddCommand` only, for parity). Every mutation returns a job that polls to a terminal state and then re-reads observed state. Errors are typed, with stable codes and a `retryable` flag.

**2. `HyperV.Policy` (inside the core).** Tiers, selectors, quotas, plan tokens, audit and secret references. It is enforced in the core, so every front end inherits it, including the Python client and the CLI.

**3. `hvbroker` (Windows service).** Runs as a virtual account or gMSA in Hyper-V Administrators, exposing versioned JSON-RPC over a named pipe ACL'd to approved users. An optional JEA endpoint sits beneath it as an OS-enforced backstop. Running in-process without the broker remains possible for single-user developers.

**4. Front ends:**

- `hyperv-mcp`: C# MCP server over stdio, with toolset profiles, a read-only default, Tasks for long operations and MRTR confirmation.
- `hvctl`: a CLI with `--json` output.
- `hyperv-agent`: a pure-Python client on PyPI, with an E2B-style sandbox API (`Sandbox.create(template)`, `.exec`, `.files`, `.snapshot`, `.screenshot`, `.kill`) and adapters for OSWorld, WAA and Cua.

Guest agents are a tiny signed vsock or HvSocket daemon for Linux guests and an optional Windows agent for UI Automation, with PowerShell Direct as the zero-install Windows path.

### Language choice

C# for the core, the broker and the MCP server. Python as a first-class client over the pipe contract, not via pythonnet. Rust stays a credible alternative only if PowerShell parity is dropped entirely.

### Roadmap

| Phase | Window | Milestones (exit criteria) |
|---|---|---|
| 0. Foundations | Months 0–2 | `IHyperVBackend` with CIM backend for list, get, start, stop, save and checkpoint create/list/apply; job abstraction with progress; recorded golden-fixture tests on hosted runners; self-hosted Hyper-V runner nightly integration suite; capability detection (`host.capabilities`) |
| 1. Safe MCP MVP | Months 2–4 | stdio MCP server on C# SDK 2.4+, passing the official conformance suite; `read` and `operate` tiers only, read-only by default; policy file with `mcp-managed` selectors; hash-chained audit log; ≤20 tools in the default profile; signed MCPB binary bundle plus NuGet `dnx` tool; MCP registry listing |
| 2. Provision and guest | Months 4–7 | Image catalog: golden VHDX, differencing clones, unattend and cloud-init NoCloud ISO generation; `provision` tier with quotas; PowerShell Direct exec and file transfer with argv-only commands and Credential Manager secret references; plan-token destructive tier with fail-closed MRTR confirmation and quarantine delete; Private/Internal switch and NAT management |
| 3. Agent sandbox | Months 7–10 | Broker service and pipe contract v1 frozen; `hyperv-agent` Python package with sandbox API; screenshots via thumbnail and video head; keyboard and mouse injection; N parallel clones from one template; Linux vsock agent; OSWorld and Cua provider adapters; Tasks-extension long operations |
| 4. Fleet and ecosystem | Months 10–14 | Remote hosts over CIM and WinRM with Kerberos; JEA role-capability generator; HCS ephemeral backend experiment; CAPE machinery module; GitHub JIT-runner autoscaler; kernel-debug toolset; Windows on-device registry and containment packaging; external security review |

The roadmap sequences risk deliberately. Safety and observability ship before power. The first public release cannot delete anything or execute in guests. The pipe contract is frozen only after the MCP surface has met real users, which avoids premature versioning across two languages. Benchmarks are still missing. No published numbers compare CIM, hosted runspace and PowerShell Direct latency, or Hyper-V checkpoint-revert time against KVM. Phase 0 should produce those numbers and publish them, because computer-use builders will choose a backend on reset latency.

## Conclusion

The research turns a crowded-looking field into an empty one. Fifteen MCP servers exist because each author had to rebuild the same unglamorous layer: job polling, embedded-instance marshalling, credential handling, policy. None of them can be reused by the next author, which is exactly the trap that killed os-win. The durable contribution is to invert the stack: a Hyper-V core library and policy engine as the product, with MCP, CLI and Python as replaceable faces. The 2026-07-28 spec's stateless, handle-based design makes a broker architecture easier, not harder, because server-minted job and plan handles are now the protocol's native idiom.

The less obvious implication concerns trust. Microsoft says Hyper-V Administrators is admin-equivalent, and agent attacks arrive as content rather than as exploits. So the library's real competitor is not another MCP server but the user's decision to run agents against their host at all. Features alone will not win that decision. Defaults that fail safely will: read-only first, network-off guests, quarantined deletes, and confirmations that refuse when they cannot ask. Hyper-V's unique asset, VMBus-only guest control for Windows desktops, matters to agent builders only if the library is the first one they trust to leave running unattended.
