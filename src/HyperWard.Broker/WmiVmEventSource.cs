using HyperWard.Wmi;
using NativeCim;

namespace HyperWard.Broker;

/// <summary>
/// An <see cref="IVmEventSource"/> fed by WMI event subscriptions on Msvm_ComputerSystem. Opt-in (<c>HYPERWARD_VM_EVENTS=wmi</c>); without the switch
/// the hub polls as before. Every indication is decoded inside the callback into a <see cref="VmChange"/> (nothing native is kept), anything
/// doubtful is ignored (the hub's resync repairs it), and a subscription that ends with an error is reported to the hub, which then polls.
/// </summary>
internal sealed class WmiVmEventSource : IVmEventSource
{
    /// <summary>The environment variable that selects the source. Only the value <c>wmi</c> turns it on.</summary>
    public const string SwitchVariable = "HYPERWARD_VM_EVENTS";

    private readonly Func<Action<CimInstance>, Action<Exception>, IDisposable> _open;
    private readonly object _gate = new();
    private IDisposable? _handle;
    private int _generation;
    private bool _disposed;

    /// <summary>Creates a source over <paramref name="open"/>, the seam that opens the subscriptions (default: <see cref="WmiVmEvents.Open"/>).</summary>
    public WmiVmEventSource(Func<Action<CimInstance>, Action<Exception>, IDisposable>? open = null) => _open = open ?? WmiVmEvents.Open;

    /// <summary>
    /// The source the environment asks for: a <see cref="WmiVmEventSource"/> when <paramref name="getenv"/> says <c>wmi</c>, else null (polling).
    /// <paramref name="unknown"/> receives a nonempty value that is not recognised, so the caller can warn; it still selects nothing.
    /// </summary>
    public static IVmEventSource? FromEnvironment(Func<string, string?> getenv, Action<string>? unknown = null, Func<Action<CimInstance>, Action<Exception>, IDisposable>? open = null)
    {
        var value = getenv(SwitchVariable)?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (string.Equals(value, "wmi", StringComparison.OrdinalIgnoreCase))
        {
            return new WmiVmEventSource(open);
        }

        unknown?.Invoke(value);
        return null;
    }

    /// <inheritdoc />
    public void Start(Action<VmChange> onChange, Action<Exception> onFailure)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_handle is not null)
            {
                throw new InvalidOperationException("The WMI event source is already started.");
            }

            var generation = ++_generation;
            _handle = _open(
                indication =>
                {
                    if (Volatile.Read(ref _generation) != generation)
                    {
                        return;
                    }

                    VmIndication? mapped;
                    try
                    {
                        mapped = VmIndicationMapper.Map(indication);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        return;
                    }

                    if (mapped is { } m)
                    {
                        onChange(new VmChange(m.Id, m.Vm));
                    }
                },
                ex =>
                {
                    if (Volatile.Read(ref _generation) == generation)
                    {
                        onFailure(ex);
                    }
                });
        }
    }

    /// <inheritdoc />
    public void Stop()
    {
        IDisposable? handle;
        lock (_gate)
        {
            // A late callback from the stopped subscription sees a newer generation and does nothing.
            _generation++;
            handle = _handle;
            _handle = null;
        }

        if (handle is not null)
        {
            // The hub calls Stop while holding its lock, and disposing a subscription joins the thread that runs the handler, which may be
            // waiting for that same lock in ApplyEvent. Disposing on another thread breaks the cycle; the generation bump above already
            // makes the stopped subscription's remaining callbacks no-ops.
            _ = Task.Run(() => DisposeQuietly(handle), CancellationToken.None);
        }
    }

    private static void DisposeQuietly(IDisposable handle)
    {
        try
        {
            handle.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Nothing is left to report to: the source is already stopped.
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }

        Stop();
    }
}
