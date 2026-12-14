# RDP client evaluation: wrap or build `rdpkit`

Date: 2026-12-02. Status: research, no code. Feeds workstream C in `docs/plan.md`.

Every claim is tagged **[V]** verified (I fetched the page named in the Source column or inline URL, in this session) or **[U]** unverified (secondary source, search snippet, inference, or not found). Where a fetch tool summarised a page, the claim is only as good as that summary; the spike exit criteria exist to turn [U] into [V]. No Microsoft spec section numbers or wire details are quoted here: I fetched only the landing pages of the specs, which give revision tables and abstracts.

## What hyperward needs

1. Connect to a guest over the Hyper-V socket (Enhanced Session) transport, not TCP 3389.
2. Headless screenshots and keyboard/mouse input for a GUI-driving agent.
3. Dynamic virtual channels: WebAuthn (MS-RDPEWA), USB (MS-RDPEUSB), clipboard (MS-RDPECLIP).
4. Hosting: a NativeAOT C# core, with a Python binding. No window.

## Protocol facts that constrain the choice

| Claim | Tag | Source |
|---|---|---|
| MS-RDPEWA lets a server send WebAuthn requests to the client, which talks to platform and cross-platform authenticators and replies. Current revision 3.0 (2026-03-30, major); earlier 2.0 (2024-04-23), 1.0 (2022). | V | https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpewa/ |
| MS-RDPEUSB current revision 19.0 (2024-04-23). Purpose: redirect USB devices from the client to the server. | V | https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpeusb/ |
| MS-RDPEDYC current revision 21.0 (2024-04-23). Covers dynamic virtual channels and DVC listeners. | V | https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpedyc/ |
| The RDPEWA channel is named `WebAuthN_Channel` and "MUST be implemented using a reliable protocol, such as TCP" (`openspecs:MS-RDPEWA§2.1`); it operates only after the DVC transport is established (`§1.5`). Requests are CBOR maps whose `command` is one of WEB_AUTHN 5, IUVPAA 6, CANCEL_CUR_OP 7, API_VERSION 8, GET_CREDENTIAL(S) 9, GET_AUTHENTICATOR_LIST 12 (`§2.2.1`); commands 9 and 12 are supported on Windows 11 24H2+ / Server 2025+ with KB5065789 (`§6` notes <2>, <3>). The name `Microsoft::Windows::RDP.Webauthn` that Unit 42 gave does not appear in the spec pages read and is superseded. A DVC is opened by the server sending DYNVC_CREATE_REQ carrying a `ChannelName` that names the client listener, answered by DYNVC_CREATE_RSP (`openspecs:MS-RDPEDYC§2.2.2.1`, `§1.3.3.1`); the DVC PDUs ride the `DRDYNVC` static channel or a multitransport tunnel (`§2.1`). Revision 3.0 as the source of the new commands is not confirmed (change-tracking page not read). | V (spec text) / U (revision 3.0 date) | `openspecs:MS-RDPEWA§2.1, §1.5, §2.2.1, §6`; `openspecs:MS-RDPEDYC§2.2.2.1, §1.3.3.1, §2.1`; earlier source: Palo Alto Unit 42, https://unit42.paloaltonetworks.com/webauthn-added-to-browser-based-rdp/ (vendor blog; its channel name is wrong) |
| FreeRDP's public header `rdpewa.h` names the DVC `"WebAuthN_Channel"`, which matches the spec (`openspecs:MS-RDPEWA§2.1`); it was the Unit 42 name that was wrong or a different layer. The explanation for the Unit 42 name was not found. FreeRDP's source was not read. | V (header and spec agree) / U (why Unit 42 differs) | https://pub.freerdp.com/api/rdpewa_8h_source.html; `openspecs:MS-RDPEWA§2.1` |
| The three specs carry Microsoft's patent notice: the Open Specifications Promise or Community Promise may cover a given document, otherwise licences are by request. A from-scratch implementer should check the Patent Map for these three documents. | V (notice text) / U (coverage per spec) | notice on each fetched spec page above |
| Hyper-V Enhanced Session over a socket is switched on per VM with `Set-VM -EnhancedSessionTransportType HvSocket`. Hyper-V sockets address `AF_HYPERV` by VM id plus service GUID; a vsock-style port maps to a GUID (port 3389 shown as `00000d3d-facb-11e6-bd58-64006a7986d3`). | U | https://gpotter2.github.io/blog/hyperv-video (read; a personal blog). Service model: https://learn.microsoft.com/en-us/virtualization/hyper-v-on-windows/user-guide/make-integration-service (seen in search results only, not fetched). |
| The same blog shows mstsc, vmconnect and msrdc all reach the guest through `vmms.exe` on TCP port 2179 with a pre-connection blob of the form `<VM ID>;EnhancedMode=1`, and a working .rdp file used `negotiate security layer:i:0`. It does not say how a custom client would do this, nor whether a client may open `AF_HYPERV` straight to the guest's RDP service. | V (what the post says) / U (that it holds on current Windows) | https://gpotter2.github.io/blog/hyperv-video |

Consequence: the transport is the main unknown, and it is independent of which library we pick. Whatever we choose must let us hand it an already-connected byte stream (and send a pre-connection blob first if we use the 2179 route). Neither route has been exercised from a custom client by anyone I could find.

## Candidates

### FreeRDP

| Criterion | Finding | Tag | Source |
|---|---|---|---|
| Licence | Apache-2.0 ("released under the Apache license") | V | https://github.com/FreeRDP/FreeRDP (README) |
| Language | C (from repo topics; language breakdown not shown) | U | repo page |
| Library use | Described as "a free remote desktop protocol library and clients"; has `libfreerdp`; public API docs at pub.freerdp.com/api | V | repo page, README |
| Maintenance | Releases 3.32.1 (28 Sep) through 3.34.1 (01 Dec), so about monthly; page shows no year, but 3.25.0 was April 2026 so these are 2026 | V (cadence) / U (year) | https://github.com/FreeRDP/FreeRDP/releases |
| WebAuthn | `rdpewa.h` exists in the public API. Third parties report MS-RDPEWA added in 3.25.0 (April 2026) and that it uses libfido2 to open raw HID devices. The release notes I could read (3.32.1 to 3.34.1) do not mention it. Whether FreeRDP implements GetCredentials / GetAuthenticatorList is unknown. | V (header) / U (3.25.0, libfido2) | pub.freerdp.com header above; Unit 42 article above; https://www.webpronews.com/freerdp-3-25-brings-av1-video-to-rdp-sessions-fido2-redirection-and-proxy-overhauls/ (search result only) |
| USB (RDPEUSB) | Mature `urbdrc` channel; release notes for 3.32.1, 3.32.2 and 3.33.0 list USB redirection fixes including hotplug of devices plugged in mid-session | V | releases page |
| Clipboard, graphics, CredSSP | Not checked individually. FreeRDP is widely used as a full client, so likely complete | U | n/a |
| Headless | Not stated in README. A headless embedding via `libfreerdp` (connect, receive GDI framebuffer, send input) is plausible; not shown | U | n/a |
| Custom transport | Not found in docs. Whether `libfreerdp` can accept a caller-supplied socket or BIO is unknown; the proxy and "ignore proxy" release notes suggest the transport layer is configurable but not that it is pluggable | U | n/a |
| Language fit | C ABI fits NativeAOT P/Invoke and ctypes/cffi. Build is CMake with many optional dependencies (libfido2 for WebAuthn, per Unit 42), more packaging work on Windows | U | n/a |

### IronRDP (Devolutions)

| Criterion | Finding | Tag | Source |
|---|---|---|---|
| Licence | MIT OR Apache-2.0 | V | https://github.com/Devolutions/IronRDP |
| Language | Rust; the README lists WebAssembly bindings and C#/.NET bindings generated with Diplomat | V | repo page |
| Architecture | Core crates (`ironrdp-core`, `-pdu`, `-graphics`, channel crates) do no I/O and are `no_std`-compatible, fuzzed. I/O lives in separate crates: `ironrdp-blocking`, `-async`, `-tokio`, `-futures`. `ironrdp-tokio` is "`Framed*` traits implementation above Tokio's traits" at 0.12.0 | V | https://github.com/Devolutions/IronRDP/blob/master/ARCHITECTURE.md ; https://docs.rs/ironrdp-tokio/latest/ironrdp_tokio/ |
| Custom transport | The design implies any stream can be wrapped, since the protocol state machines are separate from I/O. Neither page states the trait bounds or shows a non-TCP example (only a WebSocket transport and RDCleanPath / TS Gateway are named). | U | same |
| CredSSP / NLA | README lists CredSSP with NTLM and Kerberos, TLS 1.2/1.3 | V | repo page |
| DVC | `ironrdp-dvc` implements DRDYNVC with traits for building dynamic channels; README lists a Windows DVC COM plugin loader and a DVC named-pipe proxy | V | ARCHITECTURE.md; repo page |
| Clipboard | `ironrdp-cliprdr` implements the CLIPRDR static channel per MS-RDPECLIP, with native backends in `ironrdp-cliprdr-native` | V | ARCHITECTURE.md |
| Headless | `ironrdp-client` is a reusable engine and a headless agent is given as an example consumer; `ironrdp-daemon` keeps a persistent session with a retained framebuffer, input and screenshot handling; `ironrdp-agent` is a CLI to it, with releases 0.1.0 | V | ARCHITECTURE.md; https://github.com/Devolutions/IronRDP/releases |
| WebAuthn | No mention on the repo page or in the search results. The Windows DVC plugin loader is described (search snippet) as able to load native client plugin DLLs such as `webauthn.dll`; that would reuse Microsoft's own redirection code instead of reimplementing RDPEWA. Not tested, and the loader is Windows-only. | U | repo page (loader, V); `webauthn.dll` claim from search snippet (U) |
| USB (RDPEUSB) | No crate found in the pages I read | U | n/a |
| Maintenance | 2,377 commits, 78 open issues and 72 open PRs, CI plus fuzzing, 3.4k stars. The GitHub Releases tab lists only `ironrdp-viewer` 0.1.0 and `ironrdp-agent` 0.1.0 (10 Jul); crates are released per-package, so cadence needs crates.io, which I did not read | V (counts) / U (cadence) | repo page; releases page |
| Language fit | Rust cdylib via C ABI fits NativeAOT P/Invoke and a Python binding. Diplomat C# bindings already exist, but I did not check whether they cover session, DVC or transport | V (bindings exist) / U (coverage) | repo page |

### Build from scratch (in C#, matching the core)

| Criterion | Finding | Tag |
|---|---|---|
| Specs | MS-RDPBCGR, MS-RDPEDYC, MS-RDPEWA, MS-RDPEUSB, MS-RDPECLIP are published openly with copyright permission to implement. Only RDPEWA, RDPEUSB and RDPEDYC landing pages were fetched for this report | V (copyright notice on fetched pages) |
| Patents | Notice says Microsoft patents might cover implementations and a given spec may be under the Open Specifications Promise. Coverage per spec unchecked. FreeRDP and IronRDP carry the same exposure; building does not add or remove it | V (notice) / U (coverage) |
| Scope | Connection sequence, security negotiation, CredSSP (NTLM and Kerberos), TLS, fast-path input and output, at least one bitmap codec (the host will negotiate whichever the server prefers, so a minimal set must be forced and tested), DRDYNVC, then the three channels. A full USB channel is a large separate piece | U (estimate, no measurement) |
| Fit | One language, NativeAOT, no native dependency or FFI layer; a Python binding would be over the same C ABI the C# core already exports | U |
| Risk | Interoperability bugs with real Windows and Hyper-V servers are the cost; the reference implementations already carry those fixes | U |

## Comparison

| | FreeRDP | IronRDP | Scratch (C#) |
|---|---|---|---|
| Licence | Apache-2.0 [V] | MIT/Apache-2.0 [V] | ours |
| Maintenance signal | Monthly releases [V] | Active repo, per-crate releases [V/U] | none yet |
| Pluggable transport | unknown [U] | likely by design, unproven [U] | trivially yes |
| Headless | plausible [U] | explicit daemon/agent [V] | by construction |
| CredSSP/NLA | assumed [U] | NTLM + Kerberos [V] | must write |
| DVC extensibility | channel plugins in C [U] | Rust traits, plus COM plugin loader [V] | by construction |
| WebAuthn | claimed since 3.25.0, libfido2 [U] | none native; possible via `webauthn.dll` loader [U] | must write from spec |
| USB | mature `urbdrc` [V] | not found [U] | must write, largest item |
| Clipboard | assumed [U] | `ironrdp-cliprdr` [V] | must write |
| Language fit | C ABI, heavy build [U] | Rust cdylib, Diplomat C# [V/U] | native [U] |

## Recommendation

**Wrap, not build. Start with IronRDP as the primary and treat FreeRDP as the named fallback and the USB route.** Rationale, in order:

1. Transport and headless operation are what hyperward needs first, and IronRDP's separation of protocol state from I/O plus its daemon/agent crates are the closest documented match [V for the structure, U for custom streams]. A hypervisor-socket stream is a small amount of code if that holds.
2. Licence and language fit are clean, and the existing C# bindings give a path to the NativeAOT core.
3. WebAuthn is the risk. IronRDP has no RDPEWA of its own that I could find; FreeRDP reportedly does but opens raw HID through libfido2, which does not cover platform authenticators the way `webauthn.dll` does. The cheapest plan to test is the `webauthn.dll` plugin loader on the Windows host, because hyperward's host is Windows [U].
4. Building from scratch is not justified until a spike shows both libraries cannot take a custom stream. Even then, build only the connection and graphics path and keep the DVC layer.
5. USB redirection is the one channel where FreeRDP is clearly ahead [V]. Plan.md already treats USB as a lower priority than WebAuthn; do not let it drive the first decision.

Not covered and worth a follow-up before committing: CredSSP behaviour against an Enhanced Session server (the blog's working `.rdp` disabled the security-layer negotiation, which suggests vmms handles it, but that is U), and credentials handling policy, which plan.md already flags.

## First three spikes, ranked

1. **Transport spike.** Open a byte stream to a Windows guest's Enhanced Session endpoint from a non-elevated Hyper-V Administrators member. Try both routes: TCP to `vmms` on 2179 with a pre-connection blob `<VM ID>;EnhancedMode=1`, and `AF_HYPERV` to the guest's RDP service GUID. Feed the stream to IronRDP's connector through its blocking `Framed` layer.
   - Exit, yes/no: the connector completes the connection sequence and reaches the active session state against a real Server 2025 guest, with the transport and library versions recorded. If yes on neither route, check FreeRDP's transport hooks with the same test before any scratch decision.
2. **Headless screenshot and input spike.** On the session from spike 1, with no window: write the framebuffer to PNG, send a key and a click, and call it from C# P/Invoke and from Python.
   - Exit, yes/no: a PNG of the guest desktop is saved, and an injected input (for example starting Notepad via Win+R typed text) is confirmed by a second screenshot, from both languages, with no GUI window on the host.
3. **WebAuthn spike.** In the same session, load `webauthn.dll` through IronRDP's DVC plugin loader (Windows host), and in parallel try FreeRDP 3.25+ against the same guest.
   - Exit, yes/no: a guest browser WebAuthn `get` or `create` ceremony against a test relying party succeeds using an authenticator on the host. Record which library did it and whether it needed the 3.0 revision's commands. Also record whether a software or virtual authenticator suffices for repeatable tests, since a physical key needs a person.

Spikes 1 and 2 gate everything else; if spike 1 fails on both libraries, the build-vs-wrap question reopens and the cheapest next step is the one-day experiment of a hand-written minimal client that only completes the connection sequence, to separate "library cannot" from "transport cannot".

## Sources

- https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpewa/ (fetched)
- https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpeusb/ (fetched)
- https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpedyc/ (fetched)
- https://github.com/Devolutions/IronRDP, `.../releases`, `.../blob/master/ARCHITECTURE.md`; https://docs.rs/ironrdp-tokio/latest/ironrdp_tokio/ (fetched)
- https://github.com/FreeRDP/FreeRDP, `.../releases`, `.../blob/master/README.md`; https://pub.freerdp.com/api/rdpewa_8h_source.html (fetched)
- https://unit42.paloaltonetworks.com/webauthn-added-to-browser-based-rdp/ (fetched; vendor blog)
- https://gpotter2.github.io/blog/hyperv-video (fetched; personal blog)
- Follow-up on the transport, with the pre-connection PDU read from the spec, the Hyper-V socket documentation, a lab plan and the open questions: `rdp-over-hvsocket.md` (this directory), 2026-12-04.
- Seen in search results only, not fetched: the webpronews FreeRDP 3.25 article and the Microsoft integration-service page above.
- Not read: MS-RDPBCGR and MS-RDPECLIP landing pages; any spec body text; crates.io; FreeRDP source for the webauthn channel.
