# Architecture

One page: the layers, which process holds which rights, what is tied to a language, and which three interfaces are meant to stay put. Status words (`verified`, `written`) are the ones in `src/HyperWard.Core/OpCatalog.cs`; what has run on a real host is in `docs/plan.md` and `docs/real-host-verification.md`.

## The layers

```mermaid
flowchart TB
    subgraph clients["Clients (hold no Hyper-V rights in broker mode)"]
        agent["MCP client / agent"]
        mcp["hyperward-mcp<br/>python/hyperward/mcp_server.py"]
        pylib["hyperward (Python)<br/>ctypes binding + broker client"]
        netcli["HyperWard.Broker.Client (.NET)<br/>typed client, used by the WPF GUI"]
        scripts["scripts/*.ps1, verify_*.py"]
    end

    subgraph dllmode["DLL mode: inside the caller's own process"]
        dll["hyperward_native.dll<br/>HyperWard.Native: C ABI, hw_* exports"]
    end

    subgraph brokerproc["Broker service (holds the Hyper-V rights)"]
        broker["hyperward-broker<br/>HyperWard.Broker<br/>caller pipe + admin pipe, audit, approval"]
    end

    subgraph shared["Shared C# code, linked into both the DLL and the broker"]
        core["HyperWard.Core<br/>operations, Policy, OpCatalog, IHyperVBackend"]
        wmi["HyperWard.Wmi<br/>real backend"]
        fake["in-memory backend (test hook)"]
        guestlib["HyperWard.Guest<br/>GuestClient, GuestSessionTable, frames"]
    end

    ncim["nativecim -> Mi.dll<br/>root/virtualization/v2"]
    hv["Hyper-V (WMI)"]

    subgraph guest["Inside a guest VM"]
        wagent["hyperward-agent (C#, NativeAOT)<br/>runs as SYSTEM"]
        lagent["agent-linux/hyperward-agent.c<br/>AF_VSOCK, spike"]
    end

    agent -- "MCP over stdio" --> mcp
    mcp --> pylib
    pylib -- "ctypes: C ABI (DLL mode)" --> dll
    pylib -- "JSON lines over a named pipe" --> broker
    netcli -- "JSON lines over a named pipe" --> broker
    scripts --> pylib
    scripts --> broker
    dll --> core
    broker --> core
    core --> wmi
    core --> fake
    core --> guestlib
    wmi --> ncim --> hv
    guestlib -- "frames over AF_HYPERV (Hyper-V socket)" --> wagent
    guestlib -- "frames over AF_HYPERV / vsock" --> lagent
```

The same stack as a list, top to bottom:

| Layer | Where | What it does |
|---|---|---|
| MCP server | `python/hyperward/mcp_server.py` | Offers only the tools the policy grants, cleans untrusted text, speaks MCP over stdio. Holds no policy of its own beyond what the layer below reports. |
| Python binding | `python/hyperward/` | Typed dataclasses and functions over either the DLL (`_native.py`, ctypes) or the broker (`broker.py`, `BrokerLibrary`); both present the same shape, so every function and the MCP server take either as `lib=`. |
| .NET broker client | `src/HyperWard.Broker.Client` | Typed async client for the broker's JSON protocol, plus an admin client. The optional GUI (`src/HyperWard.Gui`, view models in `src/HyperWard.Gui.ViewModels`) is built on it and on nothing else. |
| C ABI | `src/HyperWard.Native` | NativeAOT shim that exports `hw_*` functions (ABI version 17). Complex values cross as UTF-8 JSON. Used in DLL mode only. |
| Broker | `src/HyperWard.Broker` | A named-pipe service. Identifies the caller from the pipe connection, applies that caller's policy from its config on every request, writes the durable audit file, holds requests for operator approval, owns guest sessions, pushes `subscribe` events. |
| Core | `src/HyperWard.Core` | Every operation and the checks around it (`Policy`, path and switch policy, disk ownership, `OpCatalog`). Written against `IHyperVBackend`, so tests swap the backend. |
| WMI backend | `src/HyperWard.Wmi` over CimSharp (`ext/CimSharp` submodule) | The real `IHyperVBackend`. `nativecim` wraps `Mi.dll` because `System.Management` does not work under NativeAOT. |
| Guest access | `src/HyperWard.Guest` | `GuestClient` (host side of the frame protocol, Hyper-V socket addressing, argument quoting) and `GuestSessionTable` (owner, caps, idle expiry). |
| Guest agents | `src/HyperWard.Agent` (Windows), `agent-linux/` (Linux) | Run processes (pipes, or ConPTY on Windows) for the host and stream the frames back. No guest credentials: the host reaches them over a Hyper-V socket. |
| Scripts | `scripts/` | Build, guest-fixture, install and verification helpers (PowerShell, plus Python for the verify harnesses). |

## Who runs with which privilege

| Process | Account | Holds Hyper-V rights? |
|---|---|---|
| MCP client and `hyperward-mcp` in broker mode | The agent's own account | No. It can only open the broker's pipe, and only if the broker's access list names the account. |
| `hyperward-mcp` or any Python program in DLL mode | Whoever started it | Yes, whatever that account has: the DLL runs the WMI calls in-process. The policy there is a guard inside one process, not a boundary. |
| `hyperward-broker` | A service account, intended to be a virtual account (`NT SERVICE\hyperward-broker`) in Hyper-V Administrators | Yes. It is the only long-lived holder in the intended deployment. Protect its config file and the account's group membership. |
| Broker admin pipe (`<pipe>-admin`) | Opened only by an elevated administrator and the service account | Used for `--pending`, `--approve` and `--deny`; a caller cannot approve its own request. |
| `hyperward-agent` in a guest | `NT AUTHORITY\SYSTEM` in the guest (Windows) | Not a host right. It is full control of that one guest, which is why guest-exec is its own tier. |
| `HyperWard.Broker.Client` users, scripts | The caller's account | Same as any broker client: none of their own. `verify-*.ps1` run elevated on purpose, on a scratch host. |

The deployment steps are in `docs/deployment.md` (not yet run on a real host); the threat model is `docs/threat-model.md`.

## What is language-specific

- **C# is the single source of truth.** Core, the WMI backend, the guest client, the broker, the Windows agent and the .NET client are all C#. The two NativeAOT outputs (`hyperward_native.dll`, `hyperward-agent.exe`) need no installed .NET.
- **Python is a binding, not a second implementation.** It parses what C# returns and adds the MCP server. It carries no operation logic of its own; a Python test compares its tool table with `OpCatalog`.
- **The Linux agent is C**, written to the same frame protocol; it shares no code with the Windows agent.
- **CimSharp** (`ext/CimSharp`, a pinned git submodule of the public b1tninja-labs/CimSharp repo; C#, over the Windows `Mi.dll` C API; assembly `NativeCim`) is a build-time dependency of `HyperWard.Wmi`. It holds no Hyper-V code; see its README.
- **Windows only.** The WMI backend, named pipes, ConPTY and `AF_HYPERV` are Windows host features. The in-memory backend runs anywhere .NET does, but nothing else is built for other hosts. (`docs/research/rust-core-options.md` scopes a possible move of the core; it is a research note, not a plan.)

## The stable seams

Three interfaces are meant to outlive their implementations. Everything else is an internal detail.

1. **The C ABI** (`hw_*` exports; `ABI_VERSION` in `python/hyperward/_native.py` must equal `AbiVersion` in `src/HyperWard.Native/Exports.cs`, both 17 as of 2026-12-16). The binding refuses a DLL whose `hw_abi_version` differs. Each addition bumped the number, so it is a version gate rather than a promise of compatibility across numbers. The JSON inside the calls is not a public RPC contract; the ABI is the seam between the DLL and the Python binding.
2. **The broker JSON protocol**: one JSON object per line over a named pipe, with `OpCatalog.ProtocolVersion` (currently 1), independent of the ABI number. `OpCatalog.All` is the one table of operations, tiers, statuses and which operations accept `expect_state`; the `capabilities` operation and the DLL's `hw_capabilities` return it, and tests compare it with the broker's dispatch and with `docs/mcp.md`. This is the seam any non-Python client (the .NET client and the GUI on top of it) depends on.
3. **The guest frame protocol**: little-endian `u32 length | u8 type | u32 channel | payload` over a Hyper-V socket (or vsock), with a `Hello` that carries the agent's name, protocol version and OS. `HyperWard.Guest.Protocol` defines it; `docs/research/linux-agent-protocol.md` records it for a second implementation. Version 1 is what the Windows agent announces; version 2 adds an `argv` start, with no shell, and is what the Linux agent announces; `GuestClient` accepts both.

Not seams: the in-memory backend (a test hook, refused without `HYPERWARD_TEST_HOOKS=1`), `IHyperVBackend` (internal to the C# projects), and the MCP tool list (it follows the policy and `OpCatalog`, and changes with them).

## Where to look next

- `docs/policy.md`: tiers, per-call requirements, the broker config, audit, approval, disk ownership.
- `docs/mcp.md`: the tools by tier, limits and what the server is not.
- `docs/plan.md`: what is built, what has run on a real host, and the owner decisions.
