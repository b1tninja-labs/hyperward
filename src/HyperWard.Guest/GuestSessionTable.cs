using System.Collections.Concurrent;
using HyperWard.Core;

namespace HyperWard.Guest;

/// <summary>
/// Guest sessions held on behalf of callers, with the guest-exec checks in one place. A session is a
/// connection to the agent in one VM, named by an opaque handle; a channel is a process in it. A
/// session belongs to the owner that opened it (the broker passes the caller's user SID) and nobody
/// else can reach it: another owner's handle looks like a handle that does not exist.
/// <para>
/// A session that nobody touches for <see cref="IdleTimeout"/> is closed by <see cref="ExpireIdle"/>,
/// and closing kills every process in it. That is the answer to an agent that forgets to close one.
/// Any call that names the session counts as a touch, including a read that is still waiting.
/// </para>
/// </summary>
public sealed class GuestSessionTable : IDisposable
{
    /// <summary>How long a session may go untouched before <see cref="ExpireIdle"/> closes it.</summary>
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(15);

    /// <summary>The most sessions one owner may hold. A full owner is refused, not evicted.</summary>
    public const int MaxPerOwner = 8;

    /// <summary>The most processes one session may run at once. A process that has finished does not count.</summary>
    public const int MaxChannelsPerSession = 64;

    /// <summary>
    /// The most channels one session tracks, running or finished but not yet read to the end. A caller that starts
    /// processes and never reads them is refused here rather than growing the table.
    /// </summary>
    public const int MaxTrackedChannelsPerSession = 4 * MaxChannelsPerSession;

    /// <summary>
    /// The worst case of unread guest output one owner can make the broker hold: every session at its own cap
    /// (<see cref="GuestClient.MaxSessionBufferedBytes"/>), <see cref="MaxPerOwner"/> sessions. 128 MiB.
    /// </summary>
    public const long MaxBufferedBytesPerOwner = MaxPerOwner * GuestClient.MaxSessionBufferedBytes;

    /// <summary>The longest a caller may ask an open to wait for the agent's hello.</summary>
    public static readonly TimeSpan MaxOpenTimeout = TimeSpan.FromMinutes(5);

    private readonly Func<Guid, TimeSpan, GuestClient> _connect;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<long, Entry> _sessions = new();
    private readonly Dictionary<string, int> _opening = [];
    private readonly Lock _gate = new();
    private long _next;

    /// <summary>Creates a table. <paramref name="connect"/> opens the agent connection for a VM (tests pass loopback).</summary>
    public GuestSessionTable(Func<Guid, TimeSpan, GuestClient>? connect = null, TimeSpan? idleTimeout = null, TimeProvider? time = null)
    {
        _connect = connect ?? ((vm, timeout) => GuestClient.ConnectHyperV(vm, timeout));
        IdleTimeout = idleTimeout ?? DefaultIdleTimeout;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>How long a session may go untouched.</summary>
    public TimeSpan IdleTimeout { get; }

    /// <summary>How many sessions are open now.</summary>
    public int Count => _sessions.Count;

    private sealed class Entry(string owner, Guid vm, GuestClient client, long now)
    {
        public string Owner { get; } = owner;
        public Guid Vm { get; } = vm;
        public GuestClient Client { get; } = client;
        public ConcurrentDictionary<uint, GuestChannel> Channels { get; } = new();
        public Lock Gate { get; } = new();
        public int Starting;
        public long LastTouch = now;
        public int Waiting; // Reads in flight: such a session is not idle.
    }

    /// <summary>Connects to the agent in a VM. Needs guest-exec on that VM, checked before anything touches the network.</summary>
    public long Open(string owner, Policy policy, Guid vm, TimeSpan timeout)
    {
        policy.Require(Tier.GuestExec, vm, "guest_open");
        ExpireIdle();
        if (timeout <= TimeSpan.Zero || timeout > MaxOpenTimeout)
        {
            timeout = MaxOpenTimeout;
        }

        // The slot is reserved before connecting, which can take seconds, so parallel opens cannot all see room.
        lock (_gate)
        {
            _opening.TryGetValue(owner, out var pending);
            if (_sessions.Values.Count(e => e.Owner == owner && !e.Client.IsClosed) + pending >= MaxPerOwner)
            {
                throw new HyperWardException(ErrorCode.InvalidState, $"At most {MaxPerOwner} guest sessions are open at once; close one first.");
            }

            _opening[owner] = pending + 1;
        }

        try
        {
            var client = _connect(vm, timeout);
            var handle = Interlocked.Increment(ref _next);
            _sessions[handle] = new Entry(owner, vm, client, _time.GetTimestamp());
            return handle;
        }
        finally
        {
            lock (_gate)
            {
                _opening[owner]--;
            }
        }
    }

    /// <summary>The agent's hello.</summary>
    public HelloMessage Hello(string owner, long session) => FindLive(owner, session).Client.Hello;

    /// <summary>Starts a process. The policy is checked again here: it may have been narrowed since the session opened.</summary>
    public uint Start(string owner, Policy policy, long session, IReadOnlyList<string> argv, string? cwd, PtySize? pty)
    {
        var s = FindLive(owner, session);
        policy.Require(Tier.GuestExec, s.Vm, "guest_start");

        // Check and reserve under one lock, so parallel starts cannot all see room. The slot is held while the
        // agent confirms the start, which can take seconds, and given back whether or not it succeeds.
        lock (s.Gate)
        {
            if (s.Channels.Count >= MaxTrackedChannelsPerSession)
            {
                throw new HyperWardException(ErrorCode.InvalidState, $"This guest session holds {MaxTrackedChannelsPerSession} processes whose results were never read; read or close them first.");
            }

            if (s.Channels.Values.Count(c => !c.IsFinished) + s.Starting >= MaxChannelsPerSession)
            {
                throw new HyperWardException(ErrorCode.InvalidState, $"At most {MaxChannelsPerSession} processes run in one guest session at once.");
            }

            s.Starting++;
        }

        try
        {
            var channel = s.Client.Start(argv, cwd, pty);
            s.Channels[channel.Id] = channel;
            return channel.Id;
        }
        finally
        {
            lock (s.Gate)
            {
                s.Starting--;
            }
        }
    }

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for the channel's next event. Throws <see cref="ErrorCode.Timeout"/>
    /// when nothing arrived and <see cref="ErrorCode.NotFound"/> once the channel has ended. The final event
    /// (exit or error) removes the channel.
    /// </summary>
    public GuestEvent Read(string owner, long session, uint channel, TimeSpan timeout)
    {
        var s = Find(owner, session);
        var c = FindChannel(s, channel);
        // A read can wait longer than the idle timeout; while it does, the session is in use and ExpireIdle leaves it.
        Interlocked.Increment(ref s.Waiting);
        GuestEvent? ev;
        try
        {
            ev = c.Read(timeout);
        }
        finally
        {
            Touch(s);
            Interlocked.Decrement(ref s.Waiting);
        }

        if (ev is null)
        {
            ReadGapHook?.Invoke();
            if (c.IsFinished)
            {
                // The finish may have queued its final event after our read gave up and before IsFinished was published;
                // once IsFinished is true the queue is complete, so one more zero-wait read settles it.
                ev = c.Read(TimeSpan.Zero);
                if (ev is null)
                {
                    s.Channels.TryRemove(channel, out _);
                    throw new HyperWardException(ErrorCode.NotFound, $"Channel {channel} has finished.");
                }
            }
            else
            {
                throw new HyperWardException(ErrorCode.Timeout, string.Empty);
            }
        }

        if (ev.Kind is GuestEventKind.Exit or GuestEventKind.Error)
        {
            s.Channels.TryRemove(channel, out _);
            DropIfDeadAndDrained(session, s);
        }

        return ev;
    }

    /// <summary>Writes stdin bytes; an empty write closes stdin (pipe mode). Input drives a process, so it is guest-exec too.</summary>
    public void Write(string owner, Policy policy, long session, uint channel, ReadOnlySpan<byte> data)
    {
        var s = FindLive(owner, session);
        policy.Require(Tier.GuestExec, s.Vm, "guest_write");
        var c = FindChannel(s, channel);
        if (data.IsEmpty)
        {
            c.CloseStdin();
        }
        else
        {
            c.Write(data);
        }
    }

    /// <summary>Resizes the channel's pseudo console.</summary>
    public void Resize(string owner, long session, uint channel, short cols, short rows) =>
        FindChannel(FindLive(owner, session), channel).Resize(cols, rows);

    /// <summary>Terminates the channel's process; its exit event still follows.</summary>
    public void Kill(string owner, long session, uint channel) => FindChannel(FindLive(owner, session), channel).Kill();

    /// <summary>Closes a session. The agent kills every process it started. A handle that is not this owner's is ignored.</summary>
    public void Close(string owner, long session)
    {
        if (_sessions.TryGetValue(session, out var s) && s.Owner == owner && _sessions.TryRemove(session, out _))
        {
            s.Client.Dispose();
        }
    }

    /// <summary>Closes every session untouched for <see cref="IdleTimeout"/> and returns how many it closed.</summary>
    public int ExpireIdle()
    {
        var now = _time.GetTimestamp();
        var closed = 0;
        foreach (var (handle, s) in _sessions)
        {
            DropIfDeadAndDrained(handle, s);
            if (Volatile.Read(ref s.Waiting) == 0 && _time.GetElapsedTime(Interlocked.Read(ref s.LastTouch), now) >= IdleTimeout && _sessions.TryRemove(handle, out _))
            {
                s.Client.Dispose();
                closed++;
            }
        }

        return closed;
    }

    /// <summary>Closes everything.</summary>
    public void Dispose() => CloseAll();

    /// <summary>Closes every session, whoever owns it (the agent kills each process it started), and returns how many it closed.</summary>
    public int CloseAll()
    {
        var closed = 0;
        foreach (var handle in _sessions.Keys)
        {
            if (_sessions.TryRemove(handle, out var s))
            {
                s.Client.Dispose();
                closed++;
            }
        }

        return closed;
    }

    private Entry Find(string owner, long handle)
    {
        if (_sessions.TryGetValue(handle, out var s) && s.Owner == owner)
        {
            Touch(s);
            return s;
        }

        throw new HyperWardException(ErrorCode.NotFound, $"No guest session {handle}.");
    }

    /// <summary>
    /// Finds a session that can still carry traffic. A connection that failed (a write timed out, the agent went away)
    /// closes itself; asking it to do anything says so, and the entry is dropped once nothing unread is left in it.
    /// </summary>
    private Entry FindLive(string owner, long handle)
    {
        var s = Find(owner, handle);
        if (s.Client.IsClosed)
        {
            DropIfDeadAndDrained(handle, s);
            throw new HyperWardException(ErrorCode.Disconnected, $"Guest session {handle} is closed: {s.Client.ClosedReason}. Open a new one.");
        }

        return s;
    }

    /// <summary>
    /// Removes a session whose connection is closed once every channel in it has been read to its end. Until then it
    /// stays so the caller can still read the last events, but <see cref="Open"/> no longer counts it.
    /// </summary>
    private void DropIfDeadAndDrained(long handle, Entry s)
    {
        if (s.Client.IsClosed && s.Channels.IsEmpty && _sessions.TryRemove(handle, out _))
        {
            s.Client.Dispose();
        }
    }

    /// <summary>Test probe: how many reads are waiting on the session. Unlike every other call that names a session, it does not count as a touch.</summary>
    internal int ReadsWaiting(long session) => _sessions.TryGetValue(session, out var s) ? Volatile.Read(ref s.Waiting) : 0;

    /// <summary>Test seam: runs in <see cref="Read"/> between the channel read returning nothing and the finished check.</summary>
    internal Action? ReadGapHook { get; set; }

    /// <summary>Test probe: whether the channel has published its finish.</summary>
    internal bool IsChannelFinished(string owner, long session, uint channel) => FindChannel(Find(owner, session), channel).IsFinished;

    private void Touch(Entry s) => Interlocked.Exchange(ref s.LastTouch, _time.GetTimestamp());

    private static GuestChannel FindChannel(Entry s, uint channel) =>
        s.Channels.TryGetValue(channel, out var c) ? c : throw new HyperWardException(ErrorCode.NotFound, $"No channel {channel}.");
}
