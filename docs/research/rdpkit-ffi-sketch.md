# GUI evidence and an `rdpkit-ffi` sketch

Status: **proposal for the rdpkit session to review**, and an owner decision on the GUI. 2026-12-06. Nothing was built or run. rdpkit read at `83f83f4`. All URLs accessed 2026-12-06.
Labels: **P** primary (vendor docs, project source, registry data), **S** secondary, **U** unverified.

## Corrections from the rdpkit review (2026-12-06)

The rdpkit session reviewed this proposal; where it differs from the text below, this section wins. These are its findings, not re-checked here.

- The gap list below was read at rdpkit `83f83f4`. The client **has** run against Windows Server 2025 (`docs/notes/live-*.md` in rdpkit), and rdpkit 0.1.0 is public on crates.io.
- `Session`, `Screen`, `CredSsp` and `session::Event` are `Send`; `ChannelHost` is not. Without channels the handle may be called from any thread, one call at a time. With channels it needs its own owner thread, or `Send` bounds in rdpkit.
- Capability sets are built in the crate; Connect Initial and `Config` assembly and `TSRequest` framing still live in `tools/rdpconnect`. A lab licensing client and a resize script exist there.
- Still true: no Hyper-V socket transport carries RDP, and TLS and certificate trust are the caller's.
- Alternative to an FFI: `tools/rdpwin` (unpushed, not yet run against Windows) shows a desktop in a native window, so a GUI could launch it.

## 1. GUI toolkit evidence

| Claim | Label | Source |
|---|---|---|
| WPF is not trim-compatible; the SDK disables trimming for it. Native AOT requires trimming and has no built-in COM, so WPF has no supported AOT path | P (the last step is inference from the two pages) | https://learn.microsoft.com/en-us/dotnet/core/deploying/trimming/incompatibilities , https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/ |
| WPF's built-in `DataGridAutomationPeer` implements the UIA Grid, Table and Selection providers | P | https://learn.microsoft.com/en-us/dotnet/api/system.windows.automation.peers.datagridautomationpeer |
| Windows App SDK **1.6** is the first release supporting `PublishAot` (CsWinRT 2.1.1+, `partial` classes, reflection `{Binding}` targets must be rooted). Latest stable on NuGet: 2.7.0 (2026-11-17) | P | https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/release-notes/windows-app-sdk-1-6 , NuGet `Microsoft.WindowsAppSDK` |
| WinUI 3 deploys packaged, packaged with external location, or unpackaged; framework-dependent or self-contained. Unpackaged self-contained is xcopy-deployable and may be single-file | P | https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/deploy-overview |
| WinUI 3 has **no first-party DataGrid in a stable release**; the toolkit DataGrid is UWP-only; a first-party `TableView` is experimental (2.5.4-experimental onward) | P | https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/migrate-to-windows-app-sdk/what-is-supported |
| Community `WinUI.TableView` (MIT, 1.5.2 on 2026-11-18): table peer implements Grid, Table, Selection, Scroll; cell peer GridItem, TableItem (read on `main`, not the release tag). Its README says it is not trim/AOT-safe by default; bound types need `GeneratedBindableCustomProperty` | P | https://github.com/w-ahmad/WinUI.TableView , `src/AutomationPeers/` |
| Avalonia supports Native AOT (compiled bindings, no dynamic XAML). 12.2.1 on 2026-12-01 | P | https://docs.avaloniaui.net/docs/deployment/native-aot |
| Avalonia's `DataGrid` is **deprecated, bug fixes only** | P | https://github.com/AvaloniaUI/Avalonia.Controls.DataGrid |
| On `main`, Avalonia's Windows UIA node returns **no Grid, GridItem, Table or TableItem pattern**, and `DataGridAutomationPeer` declares no provider interface. The interop interfaces exist but are not wired | P (source read, not run) | `src/Windows/Avalonia.Win32.Automation/AutomationNode.cs` in AvaloniaUI/Avalonia; the DataGrid repo's peer |

No row above was checked with Narrator or NVDA. WebView2/Tauri table accessibility was not researched (U).

### Verdict: the evidence favors **WPF**, which contradicts "WinUI 3"

hyperward's screens are tables, forms and confirm dialogs (`docs/gui-design.md`). Only WPF has a stable, first-party table with the UIA table pattern. It cannot be AOT-compiled, but nothing requires the GUI to be: `gui-design.md` already specifies a plain JIT app.

- **WinUI 3** is workable, and is the pick if the owner wants its look or an AOT GUI. The price is a third-party table (or an experimental one), plus AOT annotation work for it. Gate it with a Narrator pass.
- **Avalonia** has the same failure that ruled against egui (no table pattern). Do not choose it for this.
- **No C#:** Tauri linking `rdpkit` directly needs no FFI crate, but frames cross the WebView IPC, and its table accessibility is unmeasured.

The binding below does not depend on the toolkit, so it can proceed under WPF or WinUI 3.

## 2. Interop facts

- `[LibraryImport]` generates marshalling at compile time, works with AOT and trimming, and needs `AllowUnsafeBlocks` (P: https://learn.microsoft.com/en-us/dotnet/standard/native-interop/pinvoke-source-generation).
- `[UnmanagedCallersOnly]` does no marshalling and takes blittable types only; AOT exports only those in the published assembly (P). `delegate* unmanaged` callbacks under AOT: expected to work, U. **This design uses no callbacks**, because rdpkit is poll-based.
- AOT binds P/Invokes lazily by default. `<DirectPInvoke Include="rdpkit_ffi"/>` plus `<NativeLibrary Include="rdpkit_ffi.lib"/>` links a Rust `staticlib` into the exe; direct calls ignore `DefaultDllImportSearchPaths` (P: https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/interop). The final link must also name the staticlib's native libraries (`--print=native-static-libs`) (P: https://doc.rust-lang.org/reference/linkage.html).
- **Ship a `cdylib`** (`rdpkit_ffi.dll` under `runtimes/win-x64/native`): it works for JIT and AOT consumers. Offer `staticlib` later only if single-exe AOT matters.
- Generators (P, crates.io API): `csbindgen` 1.9.8, updated 2026-05-20, maintained, but emits `DllImport` (P: https://github.com/Cysharp/csbindgen); `interoptopus_csharp` 0.16.6, 2026-10-09, pre-1.0; `cbindgen` 0.29.4 (C headers only). For about 25 functions, **hand-write the `LibraryImport` declarations** and check the layouts in tests. csbindgen's handling of edition 2024 `#[unsafe(no_mangle)]` is U.

## 3. `rdpkit-ffi` C interface (proposal)

A separate crate (`publish = false`, own lint table, since rdpkit forbids `unsafe`; needs `std`). It stays sans-I/O: **sockets, TLS, randomness and the clock stay in the caller.** One handle owns a `session::Session`, a `screen::Screen`, an optional `credssp::CredSsp` and an event queue; later a `channel_host::ChannelHost`.

```c
#define RDP_ABI_MAJOR 0
#define RDP_ABI_MINOR 1
uint32_t rdp_abi_version(void);                 /* major << 16 | minor */

typedef struct rdp_client rdp_client;           /* opaque */
typedef int32_t rdp_status;                     /* 0 OK, 1 EMPTY */
/* <0: TRUNCATED, INVALID, UNSUPPORTED, TOO_LONG (rdpkit::Error), BUFFER, BUSY, NULL_ARG, PANIC, ABI */
typedef struct { const uint8_t *ptr; size_t len; } rdp_slice;   /* UTF-8 for text; borrowed for the call only */

typedef struct {
  uint32_t struct_size, abi_version;
  uint16_t width, height;
  uint32_t requested_protocols;                 /* x224::NegReq */
  rdp_slice client_name, domain, user, password;/* session::client_info, info::Password */
  rdp_slice vm_guid; uint32_t enhanced_mode;    /* PreconnectionPdu::hyperv; empty = none */
} rdp_config;

rdp_status rdp_client_new(const rdp_config *, rdp_client **out);  /* Session::new, set_security_policy,
                                                   set_client_info, set_preconnection */
void       rdp_client_free(rdp_client *);                          /* NULL ok */

/* bytes */
rdp_status rdp_feed(rdp_client *, const uint8_t *, size_t);        /* Session::feed */
rdp_status rdp_take_transmit(rdp_client *, uint8_t *dst, size_t cap, size_t *len);  /* poll_transmit */
rdp_status rdp_state(rdp_client *, int32_t *state);                /* Session::state */
rdp_status rdp_set_time_ms(rdp_client *, uint64_t);                /* set_time_ms */
rdp_status rdp_security_upgrade_done(rdp_client *);                /* security_upgrade_done */

/* CredSSP, whole TSRequest messages inside the caller's TLS stream */
typedef struct { uint32_t struct_size, version;
  uint8_t client_nonce[32], client_challenge[8], session_key[16]; uint64_t filetime;
  rdp_slice server_spki; } rdp_nla_config;      /* credssp::subject_public_key */
rdp_status rdp_nla_start(rdp_client *, const rdp_nla_config *);    /* CredSspConfig, CredSsp::new, start */
rdp_status rdp_nla_feed(rdp_client *, const uint8_t *, size_t);    /* CredSsp::receive */
rdp_status rdp_nla_take(rdp_client *, uint8_t *, size_t, size_t *);
rdp_status rdp_nla_result(rdp_client *, int32_t *complete, uint32_t *server_error); /* is_complete, server_error */

/* events: a flat subset of session::Event */
typedef struct { uint32_t struct_size; int32_t kind; uint32_t a, b, c; } rdp_event;
/* CONNECTION_CONFIRMED(selected_protocol), EARLY_AUTH, ACTIVE, DESKTOP_RESIZE(w,h,bpp),
   DISCONNECTED(reason), ERROR_INFO(code), LICENSE_UNHANDLED, REDIRECT, DEACTIVATE_ALL */
rdp_status rdp_next_event(rdp_client *, rdp_event *);              /* Session::poll_event */

/* screen */
typedef struct { uint32_t left, top, right, bottom; } rdp_rect;    /* screen::Rect, right/bottom exclusive */
rdp_status rdp_screen_size(rdp_client *, uint32_t *w, uint32_t *h);/* Screen::size */
rdp_status rdp_take_dirty(rdp_client *, rdp_rect *);               /* Screen::take_dirty; EMPTY if none */
rdp_status rdp_copy_rect(rdp_client *, rdp_rect, uint8_t *dst, size_t cap, size_t stride); /* Screen::bgra */
rdp_status rdp_pointer(rdp_client *, int32_t *kind, uint16_t xy[2]);  /* pointer, pointer_position */
rdp_status rdp_pointer_shape(rdp_client *, uint16_t whhh[4], uint8_t *rgba, size_t cap, size_t *len);
                                                                   /* pointer_shape: RGBA, not BGRA */
rdp_status rdp_unrendered(rdp_client *, uint64_t *total);          /* Screen::unsupported */

/* input */
rdp_status rdp_key(rdp_client *, uint8_t scancode, uint8_t flags); /* FastPathEvent::Scancode */
rdp_status rdp_unicode(rdp_client *, uint16_t unit, uint8_t flags);/* FastPathEvent::Unicode */
rdp_status rdp_mouse(rdp_client *, uint16_t flags, uint16_t x, uint16_t y, uint32_t extended);
                                                                   /* PointerEvent; Mouse or MouseX */
rdp_status rdp_sync(rdp_client *, uint8_t toggles);                /* FastPathEvent::Sync */
rdp_status rdp_shutdown(rdp_client *);                             /* request_shutdown */
rdp_status rdp_disconnect(rdp_client *);                           /* disconnect */
rdp_status rdp_last_error(rdp_client *, uint8_t *, size_t, size_t *); /* Error's Display: static names only */
```

Rules:

- **Pump.** `rdp_feed` calls `Session::feed`, then drains `poll_event` into `Screen::on_event` and the handle's queue, **even when feed failed** (rejection events are queued before the error). A `Screen` error is counted, not fatal. Input uses `send_fast_path_input` when the server advertised it, else `send_input` (`InputPduData`).
- **TLS step.** When state is `AwaitSecurityUpgrade`, stop calling `rdp_feed` (it fails the session), run TLS, run NLA if HYBRID or HYBRID_EX, call `rdp_security_upgrade_done`.
- **Secure defaults.** `require_encryption` and `require_requested_protocol` on, `allow_weak_keys` off; refuse `requested_protocols` without TLS. rdpkit's own `SecurityPolicy` default is lax.
- **Buffers.** Rust never returns memory the caller must free, and never keeps a caller pointer. If `cap` is too small, return `BUFFER` with the needed `len` and keep the item. `rdp_copy_rect` copies rows (alpha is always 0xFF).
- **Threads.** One call at a time per handle, from any thread; overlap returns `BUSY` (atomic flag). `ChannelHost` and `EgfxClient` are not `Send` (`Rc<RefCell<..>>`), so allowing thread migration needs a written safety argument: every `Rc` clone stays inside the handle. If the reviewer rejects that, make the handle thread-affine. `rdp_client_free` must not race a call.
- **Panics.** Every export runs in `catch_unwind` with `panic = "unwind"`; a caught panic poisons the handle (all later calls return `PANIC`; free still works). Without this, a panic at an `extern "C"` boundary aborts the process (P: https://doc.rust-lang.org/reference/items/functions.html). Stack overflow and allocation failure still abort. If guest-driven input must never take the GUI down, host the codec in a child process.
- **Versioning.** Check `rdp_abi_version` at load: same major, minor at least the one built against. Structs carry `struct_size` and only grow; unknown event kinds are ignored. Major 0 promises nothing.
- **Untrusted data.** Pixels and pointer shapes come from the guest (`provenance`). Passwords are copied into rdpkit types and never logged; whether every copy is wiped is U.

## 4. C# surface (`RdpKit.Sharp`)

```csharp
internal static partial class Native {   // [LibraryImport("rdpkit_ffi")], blittable only
    [LibraryImport("rdpkit_ffi")] internal static unsafe partial int rdp_feed(RdpHandle h, byte* p, nuint n);
}
internal sealed class RdpHandle : SafeHandle { /* ReleaseHandle -> rdp_client_free */ }

public sealed class RdpClient : IDisposable {          // 1:1 with the C ABI, no I/O
    public static RdpClient Create(RdpOptions options);
    public RdpState State { get; }
    public void Feed(ReadOnlySpan<byte> data);         // throws RdpException(RdpStatus, message)
    public bool TryTakeTransmit(IBufferWriter<byte> output);
    public bool TryNextEvent(out RdpEvent e);
    public void StartNla(ReadOnlySpan<byte> serverSpki);   // fills randoms and FILETIME itself
    public void FeedNla(ReadOnlySpan<byte> tsRequest);
    public bool TryTakeNla(IBufferWriter<byte> output);
    public void CompleteSecurityUpgrade();
    public bool TryTakeDirty(out RdpRect rect);
    public void CopyRect(RdpRect rect, Span<byte> bgra, int stride);
    public void Key(byte scancode, KeyFlags flags);  public void Mouse(MouseFlags f, ushort x, ushort y);
}

public sealed class RdpConnection : IAsyncDisposable {  // the I/O driver, written in C#
    public static Task<RdpConnection> ConnectAsync(Stream transport, RdpOptions o,
        Func<X509Certificate2, bool> trust, CancellationToken ct);   // SslStream; no default accept-any
    // one owner loop: all RdpClient calls; input arrives through a Channel<T>;
    // dirty pixels are copied into a front buffer and signalled to the UI thread
}
```

The UI copies the front buffer into a `WriteableBitmap` (WPF `WritePixels` with a rectangle; WinUI `PixelBuffer` then `Invalidate`, which redraws the whole bitmap, P). The BGRA layout match for both is U.

## 5. Gaps: what rdpkit does not provide

| Gap | Today | Proposed owner |
|---|---|---|
| Session driver with I/O | `Session` is a state machine only; the working pump is in `tools/rdpconnect/src/driver.rs`, a run-to-completion tool | `RdpConnection` (C#) |
| `Config` builder (GCC core data, capabilities) | `connect_initial` lives in `tools/rdpconnect/src/driver.rs` | move into rdpkit or `rdpkit-ffi` |
| Hyper-V transport | Only `PreconnectionPdu::hyperv`. Route (vmms TCP vs `AF_HYPERV`) undecided, never run (ROADMAP D4, `rdp-over-hvsocket.md`) | lab spike first |
| TLS and certificate trust | Not in the crate; tools use `tlskit` | caller (`SslStream`); trust policy is an owner decision |
| CredSSP wiring | `CredSsp::start`/`receive` exist; `TSRequest` stream framing is in `tools/rdpconnect/src/nla.rs` | framing into rdpkit or `rdpkit-ffi` |
| Credentials policy | No hyperward tier for RDP sign-in (D3) | owner |
| Client licensing, redirect reconnect | `Event::License` and `Event::Redirect` are left to the caller | surface as unsupported in v1 |
| Keyboard mapping | Scancode events only; no OS key translation seen | C# |
| Dynamic resize | `disp` is a codec with no client driver | rdpkit |
| Clipboard over FFI | `ClipSession` and `ClipChannel` exist | ABI 0.2 |
| Graphics fidelity | Orders counted, not drawn; AVC not decoded; one bounding dirty rectangle | show "picture may be incomplete" |
| Real-server proof | **No part of rdpkit has talked to a real Windows server** | do `rdpconnect` against a lab VM before writing the FFI |
| Publication | Name not cleared (D1), repository private | project reference or local package only |

Order: lab connection with `rdpconnect`, then the transport decision, then `rdpkit-ffi`, then the view.
