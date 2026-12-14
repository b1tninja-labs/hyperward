using NativeCim;

namespace HyperWard.Wmi;

/// <summary>
/// Opens the WMI subscriptions that report Hyper-V VM changes. Written, unverified on a Hyper-V host (see docs/event-source.md).
/// </summary>
public static class WmiVmEvents
{
    /// <summary>
    /// The polling interval, in seconds, of the <c>WITHIN</c> clause. This is the provider (or WMI) re-querying the class on that interval,
    /// not a push: a change is reported up to this long after it happens unless the provider implements the class as a true event source.
    /// </summary>
    public const int WithinSeconds = 2;

    /// <summary>The queries, one per event kind.</summary>
    public static IReadOnlyList<string> Queries { get; } =
    [
        .. new[] { VmIndicationMapper.Modification, VmIndicationMapper.Creation, VmIndicationMapper.Deletion }.Select(kind =>
            $"SELECT * FROM {kind} WITHIN {WithinSeconds} WHERE TargetInstance ISA 'Msvm_ComputerSystem'"),
    ];

    /// <summary>
    /// Opens a session and one subscription per query. Disposing the result cancels them all (each waits for its final callback). Throws if
    /// anything cannot be opened; what was opened is closed first.
    /// </summary>
    public static IDisposable Open(Action<CimInstance> onIndication, Action<Exception> onError)
    {
        MiApplication? app = null;
        MiSession? session = null;
        try
        {
            app = MiApplication.Initialize("hyperward/0.0.1");
            session = app.NewLocalSession();
            foreach (var query in Queries)
            {
                // The session owns its subscriptions and cancels them when it is disposed.
                session.Subscribe("root/virtualization/v2", "WQL", query, onIndication, onError);
            }

            return new Handle(app, session);
        }
        catch
        {
            session?.Dispose();
            app?.Dispose();
            throw;
        }
    }

    private sealed class Handle(MiApplication app, MiSession session) : IDisposable
    {
        public void Dispose()
        {
            session.Dispose();
            app.Dispose();
        }
    }
}
