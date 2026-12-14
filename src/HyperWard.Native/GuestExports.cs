using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using HyperWard.Core;
using HyperWard.Guest;

namespace HyperWard.Native;

/// <summary>Request for hw_guest_start.</summary>
public sealed record GuestStartRequest(List<string> Argv, string? Cwd, PtySize? Pty);

/// <summary>One event from hw_guest_read. Data is base64 of untrusted guest output.</summary>
public sealed record GuestEventJson(string Kind, string? Data, int? ExitCode, string? Message);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(GuestStartRequest))]
[JsonSerializable(typeof(GuestEventJson))]
[JsonSerializable(typeof(HelloMessage))]
internal sealed partial class GuestAbiJson : JsonSerializerContext;

/// <summary>
/// Guest sessions over the C ABI. A session is a connection to hyperward-agent in one VM, named by
/// an opaque int64 handle; channels are processes in it, named by uint32. Reads block for at most
/// the given timeout and return <see cref="ErrorCode.Timeout"/> when nothing arrived; ctypes
/// releases the GIL during the call. Guest output is untrusted data.
/// <para>
/// The sessions live in the same <see cref="GuestSessionTable"/> the broker uses, so they have its
/// limits and its guest-exec checks: at most <see cref="GuestSessionTable.MaxPerOwner"/> open at once
/// (a ninth open fails with <see cref="ErrorCode.InvalidState"/>), and one untouched for the idle
/// timeout is closed, killing its processes, by a timer that the first open starts.
/// </para>
/// </summary>
public static unsafe partial class Exports
{
    /// <summary>
    /// The DLL has one caller, the process that loaded it, so every session belongs to this owner and the
    /// table's per-owner cap is the cap for the process.
    /// </summary>
    internal const string GuestOwner = "dll-process";

    /// <summary>
    /// Tests only: idle timeout in seconds for guest sessions, read once when the first session opens.
    /// Unset, non-positive or unparsable means <see cref="GuestSessionTable.DefaultIdleTimeout"/>.
    /// </summary>
    internal const string GuestIdleSecondsVariable = "HYPERWARD_GUEST_IDLE_SECONDS";

    private static readonly Lock s_guestLock = new();
    private static GuestSessionTable? s_guests;
    private static Timer? s_guestTimer;

    /// <summary>
    /// The table, created by the first open. The same call starts the expiry timer: a thread-pool timer is a
    /// background thread, so it never keeps the host process alive, and it is disposed with the table on exit.
    /// </summary>
    private static GuestSessionTable GuestsForOpen()
    {
        lock (s_guestLock)
        {
            if (s_guests is { } existing)
            {
                return existing;
            }

            TimeSpan? idle = null;
            if (double.TryParse(Environment.GetEnvironmentVariable(GuestIdleSecondsVariable), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                && seconds > 0 && seconds < 86_400)
            {
                idle = TimeSpan.FromSeconds(seconds);
            }

            var table = new GuestSessionTable(ConnectGuest, idle);
            var period = TimeSpan.FromSeconds(Math.Clamp(table.IdleTimeout.TotalSeconds / 4, 0.1, 30));
            s_guestTimer = new Timer(
                _ =>
                {
                    try
                    {
                        table.ExpireIdle();
                    }
                    catch (Exception)
                    {
                        // A timer callback must not throw; the next tick tries again.
                    }
                },
                null,
                period,
                period);
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                lock (s_guestLock)
                {
                    s_guestTimer?.Dispose();
                    s_guestTimer = null;
                }

                table.Dispose();
            };
            return s_guests = table;
        }
    }

    /// <summary>The table for every call but open: before the first open there is nothing to find.</summary>
    private static GuestSessionTable GuestsFor(long handle)
    {
        lock (s_guestLock)
        {
            return s_guests ?? throw new HyperWardException(ErrorCode.NotFound, $"No guest session {handle}.");
        }
    }

    private static GuestClient ConnectGuest(Guid id, TimeSpan timeout)
    {
        // Tests only: run against an agent in --tcp-loopback mode, the way HYPERWARD_BACKEND=fake
        // stands in for Hyper-V. Loopback only, so it can't reach another machine.
        if (Environment.GetEnvironmentVariable("HYPERWARD_GUEST_LOOPBACK_TCP") is { Length: > 0 } port)
        {
            TestHooks.Require("HYPERWARD_GUEST_LOOPBACK_TCP");
            var tcp = new TcpClient();
            tcp.Connect(new IPEndPoint(IPAddress.Loopback, int.Parse(port)));
            return GuestClient.FromStream(tcp.GetStream(), timeout);
        }

        return GuestClient.ConnectHyperV(id, timeout);
    }

    /// <summary>Connects to the agent in the VM whose id is the UTF-8 GUID string vmId.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_guest_open", CallConvs = [typeof(CallConvCdecl)])]
    public static int GuestOpen(byte* vmId, int timeoutMs, long* outSession) => Guard(() =>
    {
        if (outSession == null)
        {
            throw new ArgumentException("outSession must not be null.");
        }

        *outSession = 0;
        var text = Marshal.PtrToStringUTF8((nint)vmId) ?? throw new ArgumentException("vmId must not be null.");
        if (!Guid.TryParse(text, out var id))
        {
            throw new ArgumentException($"Not a VM id: {text}");
        }

        // The table checks guest-exec before anything touches the network: a denied caller learns nothing about the VM.
        var timeout = TimeSpan.FromMilliseconds(timeoutMs > 0 ? timeoutMs : 10_000);
        *outSession = GuestsForOpen().Open(GuestOwner, CurrentPolicy(), id, timeout);
    });

    /// <summary>The agent's hello as JSON (agent, version, os).</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_guest_hello", CallConvs = [typeof(CallConvCdecl)])]
    public static int GuestHello(long session, byte** outJson) => Guard(() =>
    {
        var hello = GuestsFor(session).Hello(GuestOwner, session);
        *outJson = AllocUtf8(JsonSerializer.Serialize(hello, GuestAbiJson.Default.HelloMessage));
    });

    /// <summary>Starts a process. requestJson: {"argv":[...],"cwd":null,"pty":{"cols":80,"rows":25}|null}.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_guest_start", CallConvs = [typeof(CallConvCdecl)])]
    public static int GuestStart(long session, byte* requestJson, uint* outChannel) => Guard(() =>
    {
        if (outChannel == null)
        {
            throw new ArgumentException("outChannel must not be null.");
        }

        var table = GuestsFor(session);
        var text = Marshal.PtrToStringUTF8((nint)requestJson) ?? throw new ArgumentException("requestJson must not be null.");
        var request = JsonSerializer.Deserialize(text, GuestAbiJson.Default.GuestStartRequest)
            ?? throw new ArgumentException("Empty request.");
        // Checked again here, not just at open: the policy may have been narrowed since.
        *outChannel = table.Start(GuestOwner, CurrentPolicy(), session, request.Argv, request.Cwd, request.Pty);
    });

    /// <summary>
    /// Waits up to timeoutMs for the channel's next event and returns it as JSON:
    /// {"kind":"stdout"|"stderr","data":base64} or {"kind":"exit","exit_code":n} or {"kind":"error","message":...}.
    /// Returns Timeout if nothing arrived. After exit or error the channel is gone (NotFound).
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_guest_read", CallConvs = [typeof(CallConvCdecl)])]
    public static int GuestRead(long session, uint channel, int timeoutMs, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var ev = GuestsFor(session).Read(GuestOwner, session, channel, TimeSpan.FromMilliseconds(Math.Max(0, timeoutMs)));
        var json = ev.Kind switch
        {
            GuestEventKind.Stdout => new GuestEventJson("stdout", Convert.ToBase64String(ev.Data), null, null),
            GuestEventKind.Stderr => new GuestEventJson("stderr", Convert.ToBase64String(ev.Data), null, null),
            GuestEventKind.Exit => new GuestEventJson("exit", null, ev.ExitCode, null),
            _ => new GuestEventJson("error", null, null, ev.Message),
        };
        *outJson = AllocUtf8(JsonSerializer.Serialize(json, GuestAbiJson.Default.GuestEventJson));
    });

    /// <summary>Writes stdin bytes. length 0 closes stdin (pipe mode).</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_guest_write", CallConvs = [typeof(CallConvCdecl)])]
    public static int GuestWrite(long session, uint channel, byte* data, int length) => Guard(() =>
    {
        if (length < 0 || (length > 0 && data == null))
        {
            throw new ArgumentException("Bad data or length.");
        }

        // Input is what drives a process, so the table treats it as guest-exec too.
        GuestsFor(session).Write(
            GuestOwner, CurrentPolicy(), session, channel, length == 0 ? ReadOnlySpan<byte>.Empty : new ReadOnlySpan<byte>(data, length));
    });

    /// <summary>Resizes the channel's pseudo console.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_guest_resize", CallConvs = [typeof(CallConvCdecl)])]
    public static int GuestResize(long session, uint channel, int cols, int rows) => Guard(() =>
    {
        if (cols is < 1 or > short.MaxValue || rows is < 1 or > short.MaxValue)
        {
            throw new ArgumentException("Bad terminal size.");
        }

        GuestsFor(session).Resize(GuestOwner, session, channel, (short)cols, (short)rows);
    });

    /// <summary>Terminates the channel's process; its exit event still follows.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_guest_kill", CallConvs = [typeof(CallConvCdecl)])]
    public static int GuestKill(long session, uint channel) => Guard(() => GuestsFor(session).Kill(GuestOwner, session, channel));

    /// <summary>Closes the session. The agent kills every process it started. A handle that is not open is not an error.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_guest_close", CallConvs = [typeof(CallConvCdecl)])]
    public static int GuestClose(long session) => Guard(() =>
    {
        GuestSessionTable? table;
        lock (s_guestLock)
        {
            table = s_guests;
        }

        table?.Close(GuestOwner, session);
    });

    /// <summary>Runs an export body, mapping every exception to a stable code. Nothing escapes.</summary>
    private static int Guard(Action body)
    {
        try
        {
            body();
            return (int)ErrorCode.Ok;
        }
        catch (HyperWardException ex)
        {
            return Fail(ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or FormatException)
        {
            return Fail(ErrorCode.InvalidArgument, ex.Message);
        }
        catch (TimeoutException ex)
        {
            return Fail(ErrorCode.Timeout, ex.Message);
        }
        catch (GuestAgentException ex)
        {
            return Fail(ErrorCode.BackendFailure, ex.Message);
        }
        catch (GuestException ex)
        {
            return Fail(ErrorCode.Disconnected, ex.Message);
        }
        catch (SocketException ex)
        {
            var code = ex.SocketErrorCode switch
            {
                SocketError.TimedOut => ErrorCode.Timeout,
                SocketError.AccessDenied => ErrorCode.AccessDenied,
                _ => ErrorCode.BackendFailure,
            };
            var hint = code == ErrorCode.BackendFailure
                ? " The guest could not be reached: the VM must be running and have hyperward-agent installed and listening (scripts/install-agent.ps1)."
                : string.Empty;
            return Fail(code, $"{ex.Message} ({ex.SocketErrorCode}){hint}");
        }
        catch (Exception ex)
        {
            return Fail(ErrorCode.Internal, ex.Message);
        }
    }
}
