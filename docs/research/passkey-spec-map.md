# Passkey redirection: specification map and coverage

Date: 2026-12-02. Method: every collection exposed by the `primarysource` MCP server was probed with its own tools. Nothing in this file is quoted from memory; where a document is named without a tool citation it is marked **unverified** and carries no section number. Section numbers are deliberately absent for every document that could not be read.

Result in one line: **the corpus needed to map the passkey path is not reachable.** The FIDO, W3C and Microsoft Open Specifications collections are not exposed, the RFC library is empty, and the USB collection holds only CCID. This file records what was probed, what the tools returned, and what must be fetched.

## 1. What the tools expose

Collections listed in the server instructions: `itu`, `rfc`, `nist`, `usb`, `bluetooth`, `gm`, `iso`, `sae`. There are no `fido_*`, `w3c_*`, `openspecs_*` or `microsoft_*` tools; a tool search for fido, w3c, webauthn, openspecs, microsoft and ctap returned nothing.

| Collection | State observed | Useful for this task |
|---|---|---|
| rfc | `rfc_info` / `rfc_read` on RFC8949, RFC9052, RFC9053, RFC8812, RFC8610 all failed: "The RFC library at D:\code\rfclibrary\data is empty" (action: `rfclib init`). `rfc_search` fails the same way; `rfc_browse` says the subject tree is not in the library yet. | Not yet. Those RFC numbers were probed from memory only so the failure is recorded; their identity is **unverified** until `rfc_info` confirms title and status. |
| usb | One document: `usb-ccid-1-1`, "Universal Serial Bus Device Class: Smart Card CCID Specification for Integrated Circuit(s) Cards Interface Devices", Rev 1.1, 2005-04, final, 94 sections. Searches for "Human Interface Device HID" and "HID class definition report descriptor" returned only CCID passages. | No HID spec, no USB core spec. A FIDO key is not a CCID device. |
| itu | Registered: X.680-X.697, X.660, X.500-X.530 (`itu_info`). `itu_search` fails: "X.690#2021-02: the index was built by an older itulib or primarysource" (action: `primarysource itu index X.690#2021-02`). `itu_catalog` errors. | No. ASN.1 and X.509 only; CBOR and COSE are not ASN.1. T.125 and X.224 are not registered. |
| iso | `iso_docs` lists about 90 documents; none is FIDO, WebAuthn, CBOR, HID or RDP related. Closest: `iso:8073@1997` ISO/IEC 8073:1997 "Protocol for providing the connection-mode transport service" (same family as X.224; whether its text is the X.224 that RDP cites is **unverified**) and `iso:8072@1996`. No T.125/MCS document. | At most X.224 background. |
| nist | `nist_search` and `nist_info` error with no message (corpus or index apparently absent). | Unknown. Not readable. |
| bluetooth | Core Specification 6.3 (`core-specification-6-3`, 1834 sections, final, 2026-03) and profiles including mesh. A search for "FIDO CTAP" returned one irrelevant hit. | Only as the BLE layer under hybrid; see section 6. |
| sae, gm | `sae_docs`: J2534 (2002), J2735 (2016-03). gm: automotive OBD. | No. |

Cite lines obtained: `USB-IF CCID Rev 1.1 §5.2.3` (heading "Interrupt-IN Endpoint", https://www.usb.org/sites/default/files/DWG_Smart-Card_CCID_Rev110.pdf); `Bluetooth Core Specification 6.3` (https://www.bluetooth.com/specifications/specs/core-specification-6-3/).

## 2. WebAuthn operations a redirection channel must carry

Intended source: W3C Web Authentication (level and edition **unverified**). **Not readable: no w3c collection.** Per the task brief, the client-to-authenticator operations are authenticatorMakeCredential and authenticatorGetAssertion, which map onto the CTAP2 commands of the same names. Exact parameter lists, extension handling and timeout/cancel semantics need the document. The webauthn.dll boundary is what RDPEWA defines, so the W3C text constrains payloads but not wire framing.

Map to produce once readable: operation, W3C algorithm section, CTAP2 command, RDPEWA message. All four columns are empty today.

## 3. CTAP2 command set and CBOR encoding

Intended source: the FIDO Alliance Client to Authenticator Protocol (release **unverified**), covering canonical CBOR encoding rules, the command table, status codes, authenticatorGetInfo and the PIN/UV token commands. **Not readable: no fido collection.** CBOR and COSE themselves are IETF documents (section 5).

## 4. CTAP HID transport and what a USB security key looks like to a host

Intended sources: the CTAPHID part of the CTAP specification (channels, init, packet framing, keepalive, cancel) and the USB-IF HID class definition and HID Usage Tables (report descriptor, FIDO usage page). **Not readable:** CTAP is absent and the `usb` collection contains only CCID, so HID is not available. This is a coverage gap, not a statement that the spec lacks it.

The only readable neighbour is CCID, a different class (smart card readers) with its own descriptor and interrupt-IN endpoint (`USB-IF CCID Rev 1.1 §5.2.3`). It is relevant to smart-card (PIV) redirection, not to a FIDO key.

Whether a redirection channel needs CTAPHID at all is a design question: a WebAuthn-level channel carries operations, not HID reports, so framing may be unnecessary. MS-RDPEWA now read: its requests are CBOR maps with a `command` and a `request` byte string whose first byte is the WebAuthn command (0x01 MakeCredential, 0x02 GetAssertion) followed by a CBOR map (`openspecs:MS-RDPEWA§2.2.1`), so the channel carries operations, not HID reports. Whether CTAPHID framing appears anywhere on it was not found in the pages read.

## 5. RFCs (CBOR, COSE and related)

Needed, by role, with no numbers asserted: the CBOR encoding standard with its deterministic-encoding rules; the CBOR description language if the FIDO text uses it; COSE structures and algorithms; the COSE algorithm registrations used for credential public keys. The five probes in section 1 all failed because the library is empty, so even the candidate numbers are unconfirmed. Per `D:\code\AGENTS.md`, confirm each with `rfc_info` before use.

## 6. Hybrid / caBLE

Intended source: the hybrid transport part of the CTAP specification (not readable). The only readable layer is BLE: Bluetooth Core 6.3 is present, but a service-data advertising search returned only mesh profile hits (e.g. `mesh-profile-1-0§7.2.2.2.1`, "Advertising"); the Core Specification's own advertising-data-type section was not reached and nothing was read from it. Relevance to RDP redirection is indirect: hybrid is a phone-to-client path, and an RDP client answers from its local authenticator stack. Treat as out of scope for rdpkit until RDPEWA says otherwise.

## 7. Microsoft Open Specifications

MS-RDPEWA, MS-RDPEDYC and MS-RDPBCGR are now readable through `openspecs_*` (index rebuilt; read 2026-12-04): channel naming, transport requirements and the command set are cited in the table below. MS-RDPEUSB and MS-RDPECLIP were not read. Message layouts beyond `openspecs:MS-RDPEWA§2.2.1` (sections 2.2.1.1 to 2.2.2.3) and version negotiation (`§1.7`: a client that does not support the protocol does not allow the channel to be opened) were not read in full. T.125 (MCS) and X.224, which MS-RDPBCGR layers on, are also unavailable (see `itu` and `iso` rows).

## 8. plan.md claims: confirmed, contradicted, unreadable

No claim was confirmed or contradicted by a primary source. Section "What the passkey question turned up":

| Claim in plan.md | Status |
|---|---|
| Hyper-V has no general USB passthrough; a host key is not visible to a guest | Unreadable (no Microsoft source in any collection). |
| Redirection is MS-RDPEWA, channel `WebAuthN_Channel` (not `Microsoft::Windows::RDP.Webauthn`), reliable and in-order, opened as a DVC over MS-RDPEDYC; webauthn.dll answers locally | Spec text read 2026-12-04: `openspecs:MS-RDPEWA§2.1` (name, "MUST be implemented using a reliable protocol"), `§1.5` (only after the DVC transport is established; no fragmentation), `§2.2.1` (CBOR request, commands 5, 6, 7, 8, 9, 12), `openspecs:MS-RDPEDYC§2.2.2.1` and `§1.3.3.1` (DYNVC_CREATE_REQ names the client listener). Confirmed except `webauthn.dll`: MS-RDPEWA §1.3 says the client decodes the request and talks to authenticators over CTAP, not which component does it. |
| Enhanced Session is RDP over Hyper-V socket; `Set-VM -EnhancedSessionTransportType HvSocket` | Unreadable. Service id and handshake remain open. |
| March 2026 RDPEWA revision adds GetCredentials, GetAuthenticatorList | The commands (9, 12) and their 24H2 / Server 2025 + KB5065789 gating are confirmed (`openspecs:MS-RDPEWA§2.2.1`, `§6` notes <2>, <3>); the March 2026 date is still single-source. |
| FreeRDP 3.25.0 added RDPEWA; IronRDP loads native DVC DLLs | Outside primarysource; not checked. |
| USB redirection routes, GPU-P, Server 2025 changes | Unreadable. |
| `primarysource` has no Microsoft Open Specifications corpus; `openspecs_*` tools not exposed | **Confirmed.** |
| Coverage of T.125, X.224, W3C WebAuthn, FIDO CTAP "is being checked" | Checked: none available. T.125 absent; X.224 at most approximated by `iso:8073@1997` (unverified); W3C and FIDO absent. |

Contradicted: none. One addition for plan.md: the `rfc` collection is empty rather than partly synced, so the IETF half of the spec set is blocked until `rfclib init` is run.

## 9. Fetch list to unblock the RDPEWA work

1. Initialise the RFC library (`rfclib init --content current`; `D:\code\rfclibrary\data` is empty), then confirm each candidate RFC with `rfc_info`: CBOR, CDDL, COSE structures, COSE algorithms.
2. Add an `openspecs` collection with MS-RDPEWA, MS-RDPEDYC, MS-RDPBCGR (plus MS-RDPEUSB and MS-RDPECLIP), and expose `openspecs_*` tools to coding sessions. (Done for the first three, 2026-12-04; check MS-RDPEUSB and MS-RDPECLIP.)
3. Add a `fido` collection: the current FIDO CTAP release (with CTAPHID and hybrid).
4. Add a `w3c` collection: Web Authentication, current level.
5. Add USB-IF HID (Device Class Definition for HID and HID Usage Tables) to the `usb` collection, which holds only CCID.
6. Add ITU-T T.125 and X.224 (or confirmed ISO twins) for the RDP lower layers.
7. Repair the stale ITU index (`primarysource itu index X.690#2021-02`) and restore the `nist` corpus if SP 800-63B is wanted.
