using System.Text.Json.Nodes;
using System.Threading.Channels;
using HyperWard.Core;

namespace HyperWard.Broker;

/// <summary>
/// The source of the <c>subscribe</c> operation's events. It polls <see cref="IHyperVBackend.ListVms"/> (one poll per interval, however many
/// subscribers there are, and none while there are none), compares each poll with the last, and offers every change to each subscriber
/// whose policy covers that VM. A subscriber's queue is bounded; one that falls behind is closed, never allowed to grow the broker.
/// </summary>
/// <remarks>
/// What an event carries is a subset of what <c>list_vms</c> returns (id, name, state), so a subscriber learns nothing a
/// <c>read</c> caller could not already ask for. A VM scope narrows it further: a scoped caller sees only the VMs it names.
/// </remarks>
internal sealed class VmEventHub : IDisposable
{
    /// <summary>The longest a write to a subscriber may stall before it is closed, in milliseconds.</summary>
    public const int WriteStallMs = 10_000;

    private readonly IHyperVBackend _backend;
    private readonly TimeSpan _interval;
    private readonly int _maxPerOwner;
    private readonly int _queueCapacity;
    private readonly Action<string> _log;
    private readonly IVmEventSource? _source;
    private readonly TimeSpan _resync;
    private readonly object _gate = new();
    private readonly List<VmSubscription> _subs = [];
    private readonly Dictionary<string, int> _perOwner = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _stop = new();
    private Dictionary<Guid, VmInfo> _last = [];
    private bool _looping;
    private int _failures;
    private bool _disposed;
    private bool _sourceStarted;
    private bool _sourceFailed;
    private long _lastPollTick = Environment.TickCount64;

    /// <summary>
    /// Creates a hub. An interval of zero or less starts no timer: a test calls <see cref="PollNow"/>. With a <paramref name="source"/>, changes it
    /// reports are applied as they arrive and the backend is polled only every <paramref name="resync"/> (events can be lost); without one, or once
    /// the source has failed, the backend is polled every <paramref name="interval"/>.
    /// </summary>
    public VmEventHub(IHyperVBackend backend, TimeSpan interval, int maxPerOwner, int queueCapacity, Action<string> log, IVmEventSource? source = null, TimeSpan? resync = null)
    {
        _source = source;
        _resync = resync is { } r && r > TimeSpan.Zero ? r : TimeSpan.FromSeconds(30);
        _backend = backend;
        _interval = interval;
        _maxPerOwner = maxPerOwner;
        _queueCapacity = queueCapacity;
        _log = log;
    }

    /// <summary>How many subscriptions are open, over every owner.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _subs.Count;
            }
        }
    }

    /// <summary>How many subscriptions <paramref name="owner"/> has open.</summary>
    public int CountFor(string owner)
    {
        lock (_gate)
        {
            return _perOwner.GetValueOrDefault(owner);
        }
    }

    /// <summary>
    /// Opens a subscription for <paramref name="owner"/>. The snapshot and the baseline for later changes are the same poll, taken under
    /// the hub's lock, so no change falls between them and none is reported twice.
    /// </summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.PolicyDenied"/> at the owner's cap; whatever the backend throws if the poll fails.</exception>
    public VmSubscription Subscribe(string owner, Policy policy)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_perOwner.GetValueOrDefault(owner) >= _maxPerOwner)
            {
                throw new HyperWardException(ErrorCode.PolicyDenied, $"This account already has {_maxPerOwner} subscription(s) open, which is the most it may hold. Close one first.");
            }

            StartSourceLocked();
            PollLocked();
            var sub = new VmSubscription(this, owner, policy, _queueCapacity);
            sub.Snapshot = [.. _last.Values.Where(sub.Covers).OrderBy(v => v.Name, StringComparer.Ordinal).ThenBy(v => v.Id)];
            _subs.Add(sub);
            _perOwner[owner] = _perOwner.GetValueOrDefault(owner) + 1;
            if (_interval > TimeSpan.Zero && !_looping)
            {
                _looping = true;
                _ = Task.Run(LoopAsync, CancellationToken.None);
            }

            return sub;
        }
    }

    /// <summary>Polls the backend once and offers what changed. Public for a test that drives the clock; the timer calls the same thing.</summary>
    public void PollNow()
    {
        lock (_gate)
        {
            PollLocked();
        }
    }

    /// <summary>
    /// Applies one change the event source reported. A change that leaves state and name as they are (a duplicate, or an event for a change a poll
    /// already saw) offers nothing. Public for a test; the source's callback calls the same thing.
    /// </summary>
    public void ApplyEvent(VmChange change)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (change.Vm is not { } now)
            {
                if (_last.Remove(change.Id, out var gone))
                {
                    Offer("removed", gone, null);
                }

                return;
            }

            if (!_last.TryGetValue(now.Id, out var before))
            {
                Offer("added", now, null);
            }
            else if (before.State != now.State)
            {
                Offer("state", now, before.State);
            }
            else if (before.Name != now.Name)
            {
                Offer("renamed", now, null);
            }

            _last[now.Id] = now;
        }
    }

    private void StartSourceLocked()
    {
        if (_source is null || _sourceStarted || _sourceFailed)
        {
            return;
        }

        try
        {
            _source.Start(ApplyEvent, FailSource);
            _sourceStarted = true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Whatever a source throws when it cannot start (access denied, a timeout, an I/O error) is a reason to poll, never a reason
            // to refuse every subscription.
            MarkFailedLocked(ex.GetType().Name + ": " + BrokerServer.Clip(ex.Message));
        }
    }

    private void FailSource(Exception ex)
    {
        lock (_gate)
        {
            MarkFailedLocked(ex.GetType().Name + ": " + BrokerServer.Clip(ex.Message));
        }
    }

    private void MarkFailedLocked(string why)
    {
        if (!_sourceFailed)
        {
            _sourceFailed = true;
            _log($"event source failed, polling every {_interval.TotalMilliseconds:0} ms instead: {why}");
        }
    }

    private bool SourceHealthyLocked => _source is not null && _sourceStarted && !_sourceFailed;

    private void PollLocked()
    {
        _lastPollTick = Environment.TickCount64;
        var current = _backend.ListVms().ToDictionary(v => v.Id);
        foreach (var (id, now) in current)
        {
            if (!_last.TryGetValue(id, out var before))
            {
                Offer("added", now, null);
            }
            else if (before.State != now.State)
            {
                Offer("state", now, before.State);
            }
            else if (before.Name != now.Name)
            {
                // A rename is not a state change, but a list kept from events would otherwise show the old name for good.
                Offer("renamed", now, null);
            }
        }

        foreach (var (id, before) in _last)
        {
            if (!current.ContainsKey(id))
            {
                Offer("removed", before, null);
            }
        }

        _last = current;
    }

    private void Offer(string change, VmInfo vm, VmState? previous)
    {
        foreach (var sub in _subs)
        {
            sub.Offer(change, vm, previous);
        }
    }

    private async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(_interval);
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    if (_subs.Count == 0)
                    {
                        _looping = false;
                        if (_sourceStarted)
                        {
                            // Nobody is listening: release the subscription at the source. The next Subscribe starts it again.
                            _sourceStarted = false;
                            StopSource();
                        }

                        return;
                    }

                    if (SourceHealthyLocked && Environment.TickCount64 - _lastPollTick < _resync.TotalMilliseconds)
                    {
                        continue;
                    }

                    try
                    {
                        PollLocked();
                        _failures = 0;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // A failed poll is skipped, not a reason to drop everyone: the next one may work. Said once per run of failures.
                        // Any exception counts: one that escaped would end this loop while _looping stays true, so no later poll would ever
                        // run and every subscriber would be left with a stale picture and no closing line.
                        if (_failures++ == 0)
                        {
                            _log($"event poll failed: {ex.GetType().Name}: {BrokerServer.Clip(ex.Message)}");
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void StopSource()
    {
        try
        {
            _source?.Stop();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log($"event source stop failed: {ex.GetType().Name}: {BrokerServer.Clip(ex.Message)}");
        }
    }

    internal void Remove(VmSubscription sub)
    {
        lock (_gate)
        {
            if (_subs.Remove(sub))
            {
                var left = _perOwner.GetValueOrDefault(sub.Owner) - 1;
                if (left <= 0)
                {
                    _perOwner.Remove(sub.Owner);
                }
                else
                {
                    _perOwner[sub.Owner] = left;
                }
            }
        }
    }

    /// <summary>Closes every subscription and stops polling.</summary>
    public void Dispose()
    {
        VmSubscription[] open;
        lock (_gate)
        {
            _disposed = true;
            open = [.. _subs];
        }

        _stop.Cancel();
        if (_sourceStarted)
        {
            StopSource();
        }

        _source?.Dispose();
        foreach (var sub in open)
        {
            sub.Close("shutdown");
        }
    }
}

/// <summary>One VM change reported by an <see cref="IVmEventSource"/>: the VM as it now is, or null when it was deleted.</summary>
internal readonly record struct VmChange(Guid Id, VmInfo? Vm);

/// <summary>
/// Pushes VM changes to <see cref="VmEventHub"/> so it need not poll. An implementation may lose events (that is why the hub resyncs by polling)
/// and may fail at any time (the hub then polls on its interval for good). Callbacks may arrive on any thread.
/// </summary>
internal interface IVmEventSource : IDisposable
{
    /// <summary>Begins delivering changes to <paramref name="onChange"/>; reports a later, fatal failure to <paramref name="onFailure"/>. May throw if it cannot start.</summary>
    void Start(Action<VmChange> onChange, Action<Exception> onFailure);

    /// <summary>Stops delivering. <see cref="Start"/> may be called again afterwards.</summary>
    void Stop();
}

/// <summary>One open subscription: the snapshot it began with and a bounded queue of events after it. Dispose it to release the caller's slot.</summary>
internal sealed class VmSubscription : IDisposable
{
    private readonly VmEventHub _hub;
    private readonly Policy _policy;
    private readonly Channel<JsonObject> _queue;
    private long _seq;
    private long _sent;
    private int _closed;
    private volatile string? _reason;

    internal VmSubscription(VmEventHub hub, string owner, Policy policy, int capacity)
    {
        _hub = hub;
        Owner = owner;
        _policy = policy;
        _queue = Channel.CreateBounded<JsonObject>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    /// <summary>The user SID this subscription counts against.</summary>
    public string Owner { get; }

    /// <summary>The VMs the caller may see, as of the poll the subscription began with.</summary>
    public IReadOnlyList<VmInfo> Snapshot { get; internal set; } = [];

    /// <summary>Why it ended (<c>client</c>, <c>overflow</c>, <c>stalled</c>, <c>shutdown</c>, <c>request</c>), or null while it is open.</summary>
    public string? Reason => _reason;

    /// <summary>How many events were written to the connection.</summary>
    public long Sent => Interlocked.Read(ref _sent);

    internal void CountSent() => Interlocked.Increment(ref _sent);

    /// <summary>The queued events, in order, ending when the subscription is closed (what was queued first is still delivered).</summary>
    public ChannelReader<JsonObject> Events => _queue.Reader;

    /// <summary>Whether a VM is one this caller may be told about: always for an unscoped caller, else only the VMs the scope names.</summary>
    public bool Covers(VmInfo vm) => _policy.VmScope is not { } scope || scope.Contains(vm.Id);

    internal void Offer(string change, VmInfo vm, VmState? previous)
    {
        if (Volatile.Read(ref _closed) != 0 || !Covers(vm))
        {
            return;
        }

        var ev = new JsonObject
        {
            ["event"] = "vm",
            ["seq"] = Interlocked.Increment(ref _seq),
            ["change"] = change,
            ["vm"] = vm.Id.ToString(),
            ["name"] = vm.Name,
            ["state"] = vm.State.ToString(),
        };
        if (previous is { } p)
        {
            ev["previous"] = p.ToString();
        }

        if (!_queue.Writer.TryWrite(ev))
        {
            // The reader is not keeping up. A client that missed events cannot be repaired by sending some of them, so it is closed and
            // told to start again from a snapshot: bounded memory, and no silent gap.
            Close("overflow");
        }
    }

    /// <summary>Stops queueing; the reader drains what is queued and then ends. The first reason wins.</summary>
    public void Close(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _reason = reason;
            _queue.Writer.TryComplete();
        }
    }

    /// <summary>Releases the owner's slot. Safe to call more than once.</summary>
    public void Dispose()
    {
        Close("client");
        _hub.Remove(this);
    }
}
