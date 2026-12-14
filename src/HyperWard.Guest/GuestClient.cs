using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json;

namespace HyperWard.Guest;

/// <summary>What happened on a guest process channel.</summary>
public enum GuestEventKind
{
    /// <summary>Output bytes (all output, in pty mode).</summary>
    Stdout,
    /// <summary>Error-stream bytes (pipe mode only).</summary>
    Stderr,
    /// <summary>The process exited and all output has been delivered. Last event.</summary>
    Exit,
    /// <summary>The channel failed (or the connection closed). Last event.</summary>
    Error,
}

/// <summary>One event from a guest process. Data is untrusted guest output.</summary>
public sealed record GuestEvent(GuestEventKind Kind, byte[] Data, int? ExitCode = null, string? Message = null);

/// <summary>The connection to the guest agent failed or is closed.</summary>
public class GuestException(string message) : Exception(message);

/// <summary>The agent refused or failed a request (for example, the program doesn't exist). The connection is fine.</summary>
public sealed class GuestAgentException(string message) : GuestException(message);

/// <summary>
/// A connection to hyperward-agent in one guest. Thread-safe: any thread may start, write to or
/// read from channels. No guest credentials are involved; reaching the socket needs Hyper-V rights.
/// </summary>
public sealed class GuestClient : IDisposable
{
    /// <summary>The agent's service id (also in the agent and prepare-guest.ps1).</summary>
    public static readonly Guid DefaultServiceId = new("91546693-5ed0-457d-a6fb-eb9646751e08");

    /// <summary>How long a write may wait, for the lock or on the socket, before the connection is given up.</summary>
    public static readonly TimeSpan DefaultWriteTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The most unread output all the channels of one connection keep between them (each event also counts
    /// <see cref="GuestChannel.EventOverheadBytes"/>). Output past it is discarded, so one session's memory is bounded.
    /// </summary>
    public const long MaxSessionBufferedBytes = 16 * 1024 * 1024;

    /// <summary>The oldest agent protocol version the host speaks: the shell-quoted <c>args</c> string (the Windows agent).</summary>
    public const int MinProtocolVersion = 1;

    /// <summary>The newest agent protocol version the host speaks: the <c>argv</c> list (the Linux agent).</summary>
    public const int MaxProtocolVersion = 2;

    private readonly TimeSpan _writeTimeout;
    private long _sessionBuffered;

    private readonly Socket? _socket;
    private readonly Stream _stream;
    private readonly Lock _writeLock = new();
    private readonly ConcurrentDictionary<uint, GuestChannel> _channels = new();
    private readonly TaskCompletionSource<HelloMessage> _hello = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _reader;
    private int _nextChannel;
    private volatile string? _closedReason;

    private GuestClient(Socket? socket, Stream stream, TimeSpan helloTimeout, TimeSpan writeTimeout)
    {
        _socket = socket;
        _stream = stream;
        _writeTimeout = writeTimeout;
        if (socket is not null)
        {
            socket.SendTimeout = (int)writeTimeout.TotalMilliseconds;
        }

        _reader = Task.Run(ReadLoopAsync);
        try
        {
            if (!_hello.Task.Wait(helloTimeout))
            {
                Dispose();
                throw new TimeoutException("The guest agent did not say hello in time.");
            }
        }
        catch (AggregateException ex) when (ex.InnerException is GuestException inner)
        {
            // The connection failed before a hello: say so as a GuestException, and do not leave the stream open.
            Dispose();
            throw new GuestException(inner.Message);
        }

        Hello = _hello.Task.Result;
        if (Hello.Version is not (MinProtocolVersion or MaxProtocolVersion))
        {
            Dispose();
            throw new GuestException($"Agent protocol version {Hello.Version} is not supported.");
        }
    }

    /// <summary>The agent's hello: name, protocol version and guest OS.</summary>
    public HelloMessage Hello { get; }

    /// <summary>Connects to the agent in a VM over a Hyper-V socket.</summary>
    public static GuestClient ConnectHyperV(Guid vmId, TimeSpan timeout, Guid? serviceId = null)
    {
        var socket = new Socket(HvSocketEndPoint.HyperV, SocketType.Stream, HvSocketEndPoint.RawProtocol);
        try
        {
            // HVSOCKET_CONNECT_TIMEOUT (hvsocket.h): ULONG milliseconds, at most 300000.
            var ms = (int)Math.Clamp(timeout.TotalMilliseconds, 1, 300_000);
            socket.SetSocketOption((SocketOptionLevel)(int)HvSocketEndPoint.RawProtocol, (SocketOptionName)1, ms);
            socket.Connect(new HvSocketEndPoint(vmId, serviceId ?? DefaultServiceId));
            return new GuestClient(socket, new NetworkStream(socket, ownsSocket: false), timeout, DefaultWriteTimeout);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Uses an already-connected stream (tests run the agent's session in-process).</summary>
    public static GuestClient FromStream(Stream stream, TimeSpan helloTimeout, TimeSpan? writeTimeout = null) =>
        new(null, stream, helloTimeout, writeTimeout ?? DefaultWriteTimeout);

    /// <summary>True once the connection is closed (by either side, or because a write failed). Nothing more can be sent.</summary>
    public bool IsClosed => _closedReason is not null;

    /// <summary>Why the connection is closed, or null while it is open.</summary>
    public string? ClosedReason => _closedReason;

    internal bool TryReserveBuffer(long bytes)
    {
        while (true)
        {
            var current = Interlocked.Read(ref _sessionBuffered);
            if (current + bytes > MaxSessionBufferedBytes)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _sessionBuffered, current + bytes, current) == current)
            {
                return true;
            }
        }
    }

    internal void ReleaseBuffer(long bytes) => Interlocked.Add(ref _sessionBuffered, -bytes);

    /// <summary>Starts a process in the guest and waits for the agent to confirm it.</summary>
    /// <param name="argv">Program and arguments. A version 1 agent gets them quoted with <see cref="CommandLine.Join"/>;
    /// a version 2 agent gets the list itself, so nothing is quoted or split on the way.</param>
    /// <param name="cwd">Working directory in the guest, or null.</param>
    /// <param name="pty">Run under a pseudo console of this size, or null for separate pipes.</param>
    /// <param name="timeout">How long to wait for the agent to confirm the start.</param>
    public GuestChannel Start(IReadOnlyList<string> argv, string? cwd = null, PtySize? pty = null, TimeSpan? timeout = null)
    {
        if (argv.Count == 0)
        {
            throw new ArgumentException("argv must name a program.", nameof(argv));
        }

        if (Hello.Version >= 2 && argv.Any(a => a.Contains('\0')))
        {
            throw new ArgumentException("An argument must not contain NUL.", nameof(argv));
        }

        ThrowIfClosed();
        var id = (uint)Interlocked.Increment(ref _nextChannel);
        var channel = new GuestChannel(this, id);
        _channels[id] = channel;
        // The shape follows the agent's own Hello: a version 1 agent would silently drop "argv" and run the program with none.
        var start = Hello.Version >= 2
            ? new StartMessage(argv[0], null, cwd, pty, [.. argv])
            : new StartMessage(argv[0], CommandLine.Join(argv.Skip(1)), cwd, pty);
        Send(Frame.EncodeJson(FrameType.Start, id, start, AgentJson.Default.StartMessage));
        try
        {
            channel.WaitStarted(timeout ?? TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException)
        {
            // The agent may still start it. Ask it to stop, so a process the caller cannot see is not left running.
            try
            {
                Send(Frame.Encode(FrameType.Kill, id, []));
            }
            catch (GuestException)
            {
            }

            Forget(id);
            throw;
        }

        return channel;
    }

    internal void Send(byte[] frame)
    {
        ThrowIfClosed();

        // A write that cannot finish (the agent is not reading) must not hold every other call, a kill included, for ever.
        if (!_writeLock.TryEnter(_writeTimeout))
        {
            Dispose();
            throw new GuestException("The guest agent stopped accepting data, so the connection was closed.");
        }

        try
        {
            // Another writer may have closed the connection while this one waited for the lock.
            ThrowIfClosed();
            _stream.Write(frame);
            _stream.Flush();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // A partly written frame leaves the stream unusable, so the connection ends here.
            Dispose();
            throw new GuestException($"Connection to the guest agent failed: {ex.Message}");
        }
        finally
        {
            _writeLock.Exit();
        }
    }

    /// <summary>Test seam: runs inside a channel's finish, between claiming the finish and queuing the final event.</summary>
    internal Action? FinishHook { get; set; }

    /// <summary>Test seam: runs inside a channel's finish, after the final event is queued and before the finish is published.</summary>
    internal Action? FinalQueuedHook { get; set; }

    internal void Forget(uint id) => _channels.TryRemove(id, out _);

    private void ThrowIfClosed()
    {
        if (_closedReason is { } reason)
        {
            throw new GuestException($"The guest connection is closed: {reason}");
        }
    }

    private async Task ReadLoopAsync()
    {
        var reason = "connection closed by the agent";
        try
        {
            while (await Frame.ReadAsync(_stream, _cts.Token) is { } frame)
            {
                if (frame.Type == FrameType.Hello)
                {
                    var hello = JsonSerializer.Deserialize(frame.Payload, AgentJson.Default.HelloMessage);
                    if (hello is not null)
                    {
                        _hello.TrySetResult(hello);
                    }
                }
                else if (_channels.TryGetValue(frame.Channel, out var channel))
                {
                    channel.Deliver(frame);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException or OperationCanceledException)
        {
            reason = ex.Message;
        }
        finally
        {
            _closedReason ??= reason;
            reason = _closedReason;
            _hello.TrySetException(new GuestException(reason));
            foreach (var channel in _channels.Values)
            {
                channel.Fail(reason);
            }
        }
    }

    /// <summary>Closes the connection. The agent kills every process this connection started.</summary>
    public void Dispose()
    {
        _closedReason ??= "closed by the host";
        _cts.Cancel();
        try
        {
            _socket?.Shutdown(SocketShutdown.Both);
        }
        catch (SocketException)
        {
        }

        _stream.Dispose();
        _socket?.Dispose();
        try
        {
            _reader.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }
    }
}

/// <summary>One guest process. Events end with exactly one Exit or Error.</summary>
public sealed class GuestChannel
{
    private readonly GuestClient _client;
    /// <summary>The most unread output a channel keeps. More is discarded, and the exit event says how much.</summary>
    public const int MaxBufferedBytes = 4 * 1024 * 1024;

    /// <summary>The most unread output events a channel keeps.</summary>
    public const int MaxBufferedEvents = 16 * 1024;

    /// <summary>What an unread event is counted as on top of its data, so empty events cannot be kept without limit.</summary>
    public const int EventOverheadBytes = 64;

    private readonly BlockingCollection<GuestEvent> _events = new();
    private readonly TaskCompletionSource<int> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _finishing;
    private int _finished;
    private long _bufferedBytes;
    private long _discardedBytes;

    internal GuestChannel(GuestClient client, uint id)
    {
        _client = client;
        Id = id;
    }

    /// <summary>Channel number on this connection.</summary>
    public uint Id { get; }

    /// <summary>The guest process id.</summary>
    public int Pid { get; private set; }

    /// <summary>True once Exit or Error has been delivered.</summary>
    public bool IsFinished => Volatile.Read(ref _finished) != 0;

    /// <summary>Waits up to <paramref name="timeout"/> for the next event; null on timeout or after the last event.</summary>
    public GuestEvent? Read(TimeSpan timeout)
    {
        try
        {
            if (_events.TryTake(out var ev, timeout))
            {
                if (ev.Kind is GuestEventKind.Stdout or GuestEventKind.Stderr)
                {
                    var charge = ev.Data.Length + EventOverheadBytes;
                    Interlocked.Add(ref _bufferedBytes, -charge);
                    _client.ReleaseBuffer(charge);
                }
                else
                {
                    // The last event. The finishing thread queues it and only then publishes IsFinished, so a reader can get here
                    // first; having delivered it, this channel is finished.
                    Volatile.Write(ref _finished, 1);
                }

                return ev;
            }

            return null;
        }
        catch (InvalidOperationException)
        {
            return null; // Completed and drained.
        }
    }

    /// <summary>Sends stdin bytes. Empty is ignored; use <see cref="CloseStdin"/>.</summary>
    public void Write(ReadOnlySpan<byte> data)
    {
        for (var offset = 0; offset < data.Length; offset += Frame.MaxPayload)
        {
            var chunk = data.Slice(offset, Math.Min(Frame.MaxPayload, data.Length - offset));
            _client.Send(Frame.Encode(FrameType.Stdin, Id, chunk));
        }
    }

    /// <summary>Ends stdin (pipe mode). In pty mode the agent ignores it.</summary>
    public void CloseStdin() => _client.Send(Frame.Encode(FrameType.Stdin, Id, []));

    /// <summary>Resizes the pseudo console (pty mode).</summary>
    public void Resize(short cols, short rows) =>
        _client.Send(Frame.EncodeJson(FrameType.Resize, Id, new PtySize(cols, rows), AgentJson.Default.PtySize));

    /// <summary>Terminates the process. Its Exit event still follows.</summary>
    public void Kill() => _client.Send(Frame.Encode(FrameType.Kill, Id, []));

    internal void WaitStarted(TimeSpan timeout)
    {
        try
        {
            if (!_started.Task.Wait(timeout))
            {
                throw new TimeoutException("The guest agent did not confirm the start in time.");
            }

            Pid = _started.Task.Result;
        }
        catch (AggregateException ex) when (ex.InnerException is GuestException inner)
        {
            throw inner;
        }
    }

    internal void Deliver(Frame frame)
    {
        switch (frame.Type)
        {
            case FrameType.Started:
                _started.TrySetResult(JsonSerializer.Deserialize(frame.Payload, AgentJson.Default.StartedMessage)?.Pid ?? 0);
                break;
            case FrameType.Stdout:
                Buffer(new GuestEvent(GuestEventKind.Stdout, frame.Payload));
                break;
            case FrameType.Stderr:
                Buffer(new GuestEvent(GuestEventKind.Stderr, frame.Payload));
                break;
            case FrameType.Exit:
                var exit = JsonSerializer.Deserialize(frame.Payload, AgentJson.Default.ExitMessage);
                var discarded = Interlocked.Read(ref _discardedBytes);
                Finish(new GuestEvent(
                    GuestEventKind.Exit,
                    [],
                    ExitCode: exit?.ExitCode ?? -1,
                    Message: discarded > 0 ? $"{discarded} bytes of output were discarded because it was not read quickly enough." : null));
                break;
            case FrameType.Error:
                Fail(JsonSerializer.Deserialize(frame.Payload, AgentJson.Default.ErrorMessage)?.Message ?? "agent error", fromAgent: true);
                break;
        }
    }

    /// <summary>Keeps an output event unless the channel already holds too much unread output; the broker must not run out of memory for a guest that never stops printing.</summary>
    private void Buffer(GuestEvent ev)
    {
        var charge = ev.Data.Length + EventOverheadBytes;
        if (Interlocked.Read(ref _bufferedBytes) + charge > MaxBufferedBytes
            || _events.Count >= MaxBufferedEvents
            || !_client.TryReserveBuffer(charge))
        {
            Interlocked.Add(ref _discardedBytes, ev.Data.Length);
            return;
        }

        Interlocked.Add(ref _bufferedBytes, charge);
        _events.Add(ev);
    }

    internal void Fail(string message, bool fromAgent = false)
    {
        _started.TrySetException(fromAgent ? new GuestAgentException(message) : new GuestException(message));
        Finish(new GuestEvent(GuestEventKind.Error, [], Message: message));
    }

    private void Finish(GuestEvent last)
    {
        // Claim the finish first so it happens once, but publish IsFinished only after the final event is queued: a reader that
        // times out in between must see "not finished" and try again, not "finished" with the exit still unread.
        if (Interlocked.Exchange(ref _finishing, 1) != 0)
        {
            return;
        }

        _client.FinishHook?.Invoke();
        _events.Add(last);
        _client.FinalQueuedHook?.Invoke();
        Volatile.Write(ref _finished, 1);
        _events.CompleteAdding();
        _client.Forget(Id);
    }
}
