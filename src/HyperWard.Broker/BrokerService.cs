using System.ServiceProcess;

namespace HyperWard.Broker;

/// <summary>
/// The start/stop discipline of the Windows service, apart from the Service Control Manager so a test can drive it.
/// Stop cancels the token and waits (bounded) for the run to finish. A run that ends on its own, or throws, is reported
/// through <c>onEnded</c> so the service stops itself instead of staying "Running" while serving nothing (a pipe name that is
/// already taken makes <c>RunAsync</c> throw on its first instance).
/// </summary>
internal sealed class ServiceLifetime(Func<CancellationToken, Task> run, Action<Exception?> onEnded, TimeSpan stopWait)
{
    private readonly CancellationTokenSource _stop = new();
    private Task _run = Task.CompletedTask;
    private bool _ended;

    /// <summary>Starts the run on a pool thread and returns at once.</summary>
    public void Start() =>
        _run = Task.Run(async () =>
        {
            Exception? failure = null;
            try
            {
                await run(_stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            // A stop that we asked for is not news; the run ending by itself, or failing, is.
            if (failure is not null || !_stop.IsCancellationRequested)
            {
                // onEnded stops the service from this very task, so Stop must not wait for the task it is running on.
                _ended = true;
                onEnded(failure);
            }
        });

    /// <summary>Cancels the run and waits up to the stop wait. True if it finished in time.</summary>
    public bool Stop()
    {
        _stop.Cancel();
        return Volatile.Read(ref _ended) || _run.Wait(stopWait);
    }
}

/// <summary>Hosts <see cref="BrokerServer"/> as a Windows service (<c>--service</c>).</summary>
internal sealed class BrokerService : ServiceBase
{
    /// <summary>The service name the install script registers.</summary>
    public const string Name = "hyperward-broker";

    private readonly ServiceLifetime _lifetime;

    public BrokerService(BrokerServer server)
    {
        ServiceName = Name;
        CanStop = true;
        CanShutdown = true;
        _lifetime = new ServiceLifetime(server.RunAsync, Ended, TimeSpan.FromSeconds(20));
    }

    protected override void OnStart(string[] args) => _lifetime.Start();

    protected override void OnStop()
    {
        RequestAdditionalTime(25_000);
        _lifetime.Stop();
    }

    protected override void OnShutdown() => OnStop();

    private void Ended(Exception? failure)
    {
        // A non-zero exit code lets the recovery actions (restart) apply. Stop runs on a pool thread, never inside OnStart.
        ExitCode = failure is null ? 0 : 1;
        Stop();
    }
}
