# Optional front ends: CLI, MCP server, GUI

Status: research and decision note, 2026-12-06 (all web sources accessed 2026-12-06). Nothing here was built or run.
Labels: **M** measured (the crates.io JSON API was fetched on that date), **P** primary document (vendor or project docs, fetched), **S** secondary (search snippet or third party), **U** unverified (general knowledge, not read at a source). Local claims cite the repo file read for this note.

## 1. Requirements and what exists

- Owner: each front end is optional and installable alone; all talk to the broker, hold no Hyper-V rights, and cannot drift from `OpCatalog`. The owner dislikes C# and prefers Rust for new work; Python stays a thin binding (memory notes, `docs/architecture.md`).
- The seam is the broker protocol: JSON lines over a named pipe, `OpCatalog.ProtocolVersion` 1, `capabilities` returns the table (`docs/architecture.md`, seam 2). `OpInfo` carries `Op`, `Tier`, `NamesVm`, `Status`, `ExpectState`, `Streams` and **no argument schema** (`src/HyperWard.Core/OpCatalog.cs`). Consequence: a table export can generate command names, tiers and status badges, but not flags or types.
- Today: Python binding plus `hyperward-mcp` (1,675 lines in `python/hyperward/mcp_server.py`, with the untrusted-text cleaning and fuzz tests, `docs/mcp.md`); `mcp>=2,<3` is already an extra and `hyperward-mcp` a console script (`python/pyproject.toml`); .NET `HyperWard.Broker.Client` exists; no CLI; the GUI is only designed (`docs/gui-design.md`, WPF; `docs/research/management-gui.md`, WinUI 3).
- `docs/research/rust-core-options.md` was not read for this note.

## 2. Findings

### 2.1 Rust GUI toolkits (Q1)

Versions and dates are **M** (crates.io, 2026-12-06). Other cells carry their own label.

| | egui/eframe | Slint | Tauri 2 | iced | Dioxus desktop | WPF/WinUI via windows-rs |
|---|---|---|---|---|---|---|
| Release | eframe 0.38.0, 2026-12-01, monthly cadence (M) | 1.19.1, 2026-11-24 (M) | 2.13.0, 2026-11-28; a 3.0 alpha exists (M) | 0.14.0, **2025-12-07**, nothing since (M) | 0.7.10 stable 2026-07-30; 0.8 alphas to 2026-11-27 (M) | windows 0.101.0, 2026-11-30 (M); XAML UI not a Rust-first story (U) |
| Maturity | pre-1.0, active (M) | 1.x, stable line (M) | 2.x, stable (M) | README: "currently experimental software" (P) | pre-1.0, alpha in flight (M) | stable platforms, awkward from Rust (U) |
| Accessibility (UI Automation) | AccessKit on by default in eframe "where an adapter is available"; built-in widgets get roles and names, custom-drawn ones need `WidgetInfo` (P, egui `docs/accessibility.md`). AccessKit's Windows adapter implements UI Automation, with "rough feature parity" and not all element types (P, AccessKit README). A report of high CPU with the feature on is from an older release (S) | AccessKit since 1.1 (S); not confirmed at the docs (docs URL 404) | WebView2 renders HTML; the web accessibility tree reaches UIA (U) | Not mentioned in the README (P); treat as absent (U) | WebView based, as Tauri (U) | Native UIA, best (U) |
| Embed a custom frame | Upload a `ColorImage` to a texture, paint it in a widget; trivial (U, general egui practice) | `Image` from a pixel buffer (U) | Pixels cross IPC into a canvas; extra copy and latency (U) | Custom widget or shader; possible (U) | As Tauri (U) | `Image` or Direct2D; fine (U) |
| Windows packaging | One exe, no runtime (U) | One exe (U) | NSIS `-setup.exe` or WiX v3 MSI (MSI built on Windows only); WebView2 comes with Windows 10 1803+ and 11, installer downloads a bootstrapper if missing; signing needs an external tool when cross-compiling (P, Tauri docs) | One exe (U) | As Tauri | MSIX or unpackaged runtime story (P, `management-gui.md`) |
| Size, deps | Large dependency tree, binary in the low tens of MB (U) | Smaller runtime than egui (U) | Small exe plus WebView2; adds a JS front end (U) | Large (U) | Large (U) | Small, plus .NET (U) |
| License | MIT OR Apache-2.0 (M) | GPL-3.0-only OR Royalty-free-2.0 OR Software-3.0; royalty-free needs disclosure ("AboutSlint") and excludes embedded (S) | Apache-2.0 OR MIT (M) | MIT (M) | MIT OR Apache-2.0 (M) | MIT OR Apache-2.0 (M) |

Reading: iced is out (stalled release, "experimental", no accessibility claim). Dioxus and Tauri put a JS/WebView layer between a Rust core and the pixels, which is the wrong shape for an RDP surface and adds a language. Slint is credible but its tri-license and disclosure condition add a decision for no gain. **egui/eframe** has a permissive license, a live release train, one exe, the simplest frame surface, and a documented accessibility path. Its weakness is exactly the thing an admin tool needs most: dense tables and forms exposed to Narrator/NVDA through a custom-drawn immediate-mode UI. That is unmeasured, so it is a gate (milestone M3), not an assumption.

### 2.2 Pipe client and a shared Rust crate (Q2)

- `tokio::net::windows::named_pipe::ClientOptions::open` uses `CreateFile`/`OPEN_EXISTING`; `NotFound` means no server; `ERROR_PIPE_BUSY` means retry (the docs sleep 50 ms); the default QoS is `SECURITY_IDENTIFICATION`, which limits what a malicious server can do with the client's token (P, tokio docs). tokio 1.54.1, MIT (M).
- `interprocess` 2.4.11, 2026-11-30, active (M). Its docs page could not be fetched (404), so its async and message-mode claims are **U**. It buys cross-platform pipes and sockets, which this Windows-only project does not need.
- Decision: **tokio named pipes** (the GUI needs a background `subscribe` connection anyway; the CLI uses a current-thread runtime). A `hyperward-client` crate is sound for CLI and GUI because both want the same things: connect with busy retry, one request one reply, `subscribe` as a separate push connection, reconnect then `whoami` and re-list (`management-gui.md`), the `ErrorCode` numbers, and a protocol-version check against `capabilities` on connect. Two clients already exist (Python, .NET); a third is a drift source, so the conformance test in 2.3 is mandatory, not optional.
- Pipe-squatting is not addressed by any client today: a client should check that the server end belongs to the expected account (U, general practice; the broker's threat model was not re-read).

### 2.3 CLI and the single operation table (Q3)

Options compared:

| Approach | Drift resistance | Cost | Verdict |
|---|---|---|---|
| Subcommands generated at build time from a JSON export of `capabilities` (build.rs) | High for names, tiers, status; none for flags (no schema in `OpInfo`) | Needs a checked-in snapshot and a schema field | Do it **after** adding argument schemas to `OpCatalog` |
| Runtime-discovered subcommands (query `capabilities`, build a `clap::Command` with the builder API) | Cannot drift on the op list; `--help` needs a live broker; typing is generic | Low | Use only for the generic escape hatch |
| Hand-written clap derive plus a conformance test against a golden `capabilities.json` | Fails the build on drift; typing and help are good | Medium, ongoing | **Start here** |

clap 4.6.10, MIT OR Apache-2.0, 2026-11-24 (M). Recommended shape: hand-written `clap` derive commands for the common operations, plus `hyperward call <op> --json '{...}'` that works for every op in the live table (it cannot drift). A golden file `capabilities.json` is **exported by a C# test** (the one table) and checked into the Rust repo; Rust tests assert that every catalog op is either a derived command or in an explicit allow-list of "call only", and the Python MCP test already compares its tools with `OpCatalog` (`docs/mcp.md`). Later, when `OpInfo` gains argument schemas, switch to build.rs generation and delete the hand-written commands one by one. A native binary beats a Python entry point for a CLI: no interpreter, fast start, and it holds no DLL (Python's wheel ships the DLL, `python/pyproject.toml`; the DLL mode is the wrong door for a front end).

### 2.4 MCP in Rust or Python (Q4)

`rmcp` is the official Rust SDK (repo `modelcontextprotocol/rust-sdk`, P), 3.12.1 released 2026-12-02, weekly to biweekly releases, Apache-2.0, about 60 M downloads (M); it supports stdio, `#[tool]` macros, and the 2026-07-28 spec with older versions compatible (P). It is ready. The Python server is also current (`mcp>=2,<3` pinned in `pyproject.toml`; the python-sdk release data could not be fetched, **U**). The cost of a port is not the SDK, it is re-implementing `_clean` (control, bidi and format-character escaping, 300-character cut), `untrusted_text` markers, per-tier tool registration, and the fuzz and parity tests that exist only in Python. **Keep Python for MCP now.** Revisit when `hyperward-client` is stable and a Rust MCP would let a Windows user run it with no Python; at that point the sanitiser must be ported with its tests first. Both would be clients of the same broker, so they can coexist.

### 2.5 Packaging conventions (Q5)

- Python: optional features are `optional-dependencies` extras, and `[project.scripts]` creates console scripts (P, PyPA pyproject spec). The repo already does this for `mcp`. The wheel ships the DLL regardless, which defeats "no Hyper-V code in the front end"; the MCP dist should not need it in broker mode (owner decision 4).
- Cargo: features are additive and unified across a workspace, and mutually exclusive features are discouraged; alternatives include separate packages (P, Cargo reference). So front ends are **separate workspace members with their own binaries**, not features of one crate. Features are for optional deps inside one crate only (for example `tokio` in `hyperward-client`).
- Releases: one GitHub release with one zip per component (`hyperward-cli`, `hyperward-gui`, `hyperward-mcp` wheel). Scoop manifests support `url`, `hash`, `bin`, `shortcuts`, `depends` and `suggest` (P), which maps to "core with optional suggested components". winget supports multi-file manifests with several installers per package and requires silent install (P); both need public release URLs, and the repo is private with `Private :: Do Not Upload`, so manifests are drafts until the owner publishes.
- Prior art: Tailscale documents a Windows client UI and a separate CLI and MSI installs (S, kb page; the daemon relationship was not stated there). Podman on Windows requires a VM managed by `podman machine` (P) but the page does not describe its client/server split, so no claim is made. Docker and ripgrep were not checked and are not cited.

### 2.6 Embedded RDP view via rdpkit (Q6)

Read from `D:\code\rdpkit\README.md`, `Cargo.toml` and `src/screen.rs`. rdpkit is a sans-I/O library crate: it "owns no socket, timer or thread", `no_std` with `alloc`, no dependencies, `unsafe` forbidden, edition 2024, rust-version 1.85, Apache-2.0, **`publish = false`, repository private, name not cleared (D1)**. Relevant API: a client `Session` that runs to Active and emits typed events; `screen::Screen::on_event(&Event)` assembles a 32 bpp B,G,R,A top-down canvas; `size()`, `bgra()`, `rgba8888()`, `take_dirty() -> Option<Rect>`, `pointer_shape()`/`pointer_position()`, `set_desktop_size()`, and `snapshot(Provenance)` which marks captured pixels untrusted; `input` builds input PDUs. Counts of undrawn orders are reported (`unsupported()`), so a GUI can show "not rendered" honestly. Not built: the Hyper-V socket transport (D4), a capture from a real server, and any credential tier (D3); every vector is spec-derived. Integration shape: a `hyperward-rdp` crate in the Rust workspace that owns the byte stream (supplied by a future broker op, subject to the tier and credential decisions in `docs/research/rdp-over-hvsocket.md`), runs a `Session` on a worker thread, feeds a `Screen`, and hands the GUI `take_dirty()` rectangles plus the BGRA slice for a partial texture upload (egui texture update). The GUI never touches the transport rights. This works equally with Slint or egui; Tauri would add an IPC copy.

## 3. Recommendation

| Front end | Decision |
|---|---|
| **CLI** | New **Rust** binary `hyperward` (clap derive, tokio pipe client via `hyperward-client`). Read-only commands first, then the rest; `hyperward call <op>` for any op. Drift controlled by a C#-exported golden `capabilities.json` and conformance tests, then build.rs generation once `OpInfo` has argument schemas. No Python entry point for the CLI. |
| **MCP** | **Keep the Python server** for now, as the extra `hyperward[mcp]` or a split dist `hyperward-mcp`. Treat a Rust `rmcp` port as a later, test-first decision, not a plan. |
| **GUI** | **Rust, egui/eframe**, on `hyperward-client`, with all logic in UI-free view-model code (the rules in `docs/gui-design.md` carry over unchanged). A hard gate before building screens: a Narrator and NVDA pass on a spike (table, form, modal confirm). If it fails, fall back to **Tauri 2** (web accessibility, one more language) or **WPF** as `gui-design.md` already specifies. This supersedes that document's WPF pick only if the owner accepts the gate. |

Layout (owner to ratify the name; not checked against the namespace snapshot, and `publish = false` throughout, like `rdpkit`, `vhdkit`, `piv-card`):

```
hyperward/                    existing repo: C# broker, core, DLL, python/ (binding + hyperward-mcp), docs
wardkit/                      NEW Rust workspace (own repo, shell via `projecthub shells rust new`)
  crates/hyperward-client     pipe client, protocol types, capabilities check; only dependency of both front ends
  crates/hyperward-cli        bin `hyperward`
  crates/hyperward-gui        bin `hyperward-gui` (egui)
  crates/hyperward-rdp        later; path-depends on rdpkit
  conformance/capabilities.json   golden export from the C# OpCatalog
```

Each member is released as its own artifact (`hyperward-cli-<ver>-windows-x64.zip`, `hyperward-gui-...zip`, the `hyperward-mcp` wheel); none requires another, all require only a running broker. The `*kit` convention names codecs (`berkit`, `cardkit`, `vhdkit`, `rdpkit`); front ends in the portfolio use descriptive names (`piv-card`), so the workspace could equally be `hyperward-rs`. `PORTFOLIO.md` has no row for it yet.

## 4. Milestones

1. **M0, catalog export (C# side):** a test that writes `capabilities.json`; add argument schemas to `OpInfo` (design only first). Without this the conformance gate has nothing to compare.
2. **M1, `hyperward-client` + read-only CLI:** whoami, capabilities, list-vms, `call`. Conformance test green. Run against `--fake --test-hooks`.
3. **M2, full CLI, packaging:** all ops, JSON output, exit codes from `ErrorCode`, release zip, Scoop manifest draft, MCP extra or split decided.
4. **M3, GUI spike and accessibility gate:** connection banner, VM list with `subscribe`, one destructive confirm. Test with Narrator and NVDA. Decide egui versus fallback.
5. **M4, GUI screens** per `docs/gui-design.md` (VM detail, checkpoints, activity and audit).
6. **M5, RDP view:** after the owner settles rdpkit D3/D4, a broker op that hands over the stream, and a lab capture; then `hyperward-rdp` and a console tab.
7. **M6, optional:** Rust MCP port, only with the sanitiser and fuzz parity ported first.

## 5. Risks

- Three clients, two languages, one protocol: drift. Mitigation: golden file, conformance tests, protocol-version refusal; the real fix is argument schemas in `OpCatalog`.
- egui accessibility for grids and forms is unproven (P says it works for built-in widgets; tables are not mentioned). Gate M3.
- rdpkit is private, name-uncleared, unproven against a real server; a GUI that depends on it cannot be published until D1 is resolved (path dependency now).
- Two-language build and release (C# broker, Rust front ends) in one owner's maintenance budget.
- Pipe squatting and stale policy views; the client must re-run `whoami` on reconnect.
- Version volatility: egui releases roughly monthly with breaking changes (pre-1.0, M); pin and upgrade deliberately.
- Python wheel includes the DLL, so an "MCP only" install still carries Hyper-V code it does not use.

## 6. Open owner decisions

1. Accept Rust workspace and the name (`wardkit`, `hyperward-rs` or other); run the namespace check before any publish.
2. Accept egui plus the accessibility gate, or keep the WPF design.
3. Add argument schemas to `OpCatalog` (C# change) so the CLI can be generated, versus hand-written commands with a golden file.
4. Split `hyperward-mcp` into its own dist without the DLL, or keep it as an extra.
5. Whether a Rust MCP server is ever wanted.
6. Whether `console` stays under `read` or becomes its own tier before an RDP view (R24, D3, D4 in rdpkit).
7. Publication: Scoop and winget only after the repositories are public.

## Sources (accessed 2026-12-06)

- crates.io API (M): rmcp, eframe, slint, iced, tauri, dioxus, interprocess, clap, windows, tokio under `https://crates.io/api/v1/crates/<name>`.
- https://github.com/modelcontextprotocol/rust-sdk (official Rust MCP SDK README)
- https://raw.githubusercontent.com/emilk/egui/main/docs/accessibility.md
- https://github.com/AccessKit/accesskit
- https://github.com/iced-rs/iced
- https://v2.tauri.app/distribute/windows-installer/
- https://docs.rs/tokio/latest/tokio/net/windows/named_pipe/struct.ClientOptions.html
- https://doc.rust-lang.org/cargo/reference/features.html
- https://packaging.python.org/en/latest/specifications/pyproject-toml/
- https://learn.microsoft.com/en-us/windows/package-manager/package/manifest
- https://github.com/ScoopInstaller/Scoop/wiki/App-Manifests
- https://tailscale.com/kb/1347/installation and https://docs.podman.io/en/latest/markdown/podman-machine.1.html
- Search snippets (S): Slint licensing and AccessKit integration (components.espressif.com license pages, slint.dev), egui accessibility threads.
- Not fetched or failed: interprocess docs (404), Slint accessibility guide (404), python-sdk release data.
