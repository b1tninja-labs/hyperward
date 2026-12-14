using System.Collections.Concurrent;

namespace HyperWard.Gui.ViewModels;

internal enum ConsoleInputKind
{
    Key,
    Unicode,
    Move,
    Button,
    Wheel,
}

internal readonly record struct ConsoleInput(ConsoleInputKind Kind, KeyStroke Key = default, uint Button = 0, bool Down = false, int Delta = 0, ushort X = 0, ushort Y = 0, char Character = '\0');

/// <summary>How a session ended: <see cref="Error"/> is null when the person ended it or the server said goodbye.</summary>
internal sealed record ConsoleEnd(string? Error, bool ByServer = false);

/// <summary>
/// One connection, start to finish, on a thread of its own: connect, then send what is queued, poll, copy the changed pixels, until
/// stopped or ended; then disconnect and free the handle. Only an interrupt comes from another thread. The callbacks are called on the
/// session's thread. Nothing here logs a key, a pixel or a certificate.
/// </summary>
internal sealed class ConsoleSession(IRdpvmApi api, IConsolePins pins, Guid vmId, bool enhanced)
{
    private const int MaxQueuedMoves = 256;
    private const uint CertificateStage = 3;

    // More than the library queues (512 KiB), so one poll can take all that waits.
    private const int AudioBuffer = 64 * 1024;
    private const int MaxAudioCopies = 16;

    private readonly ConcurrentQueue<ConsoleInput> _input = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private RdpvmHandle? _handle;
    private volatile bool _stop;
    private volatile bool _active;
    private volatile bool _muted;
    private byte[]? _sound;
    private IAudioOutput? _output;

    /// <summary>How long a stop waits for a graceful disconnect before the socket is cut.</summary>
    public TimeSpan StopPatience { get; init; } = TimeSpan.FromSeconds(3);

    public FrameBuffer Frame { get; } = new();

    /// <summary>Makes the output of an enhanced session's sound; null asks the server for none.</summary>
    public Func<IAudioOutput>? Audio { get; init; }

    /// <summary>Set from any thread. Muted sound is still taken from the library, and thrown away.</summary>
    public bool Muted
    {
        get => _muted;
        set => _muted = value;
    }

    public Action<string>? Stage { get; init; }

    public Action? Connected { get; init; }

    public Action? FrameReady { get; init; }

    /// <summary>Called once, after the handle is freed.</summary>
    public Action<ConsoleEnd>? Ended { get; init; }

    /// <summary>Completes when the thread has freed the handle.</summary>
    public Task Completion => _completion.Task;

    public void Start() => new Thread(Run) { IsBackground = true, Name = "hyperward-console" }.Start();

    /// <summary>Asks the session to end. It never blocks: a connect is interrupted, an active session disconnects itself.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _stop = true;
            if (!_active)
            {
                Interrupt();
                return;
            }
        }

        // A disconnect or a send can be held up by a server that takes nothing.
        _ = Task.Delay(StopPatience).ContinueWith(
            _ =>
            {
                lock (_gate)
                {
                    Interrupt();
                }
            },
            TaskScheduler.Default);
    }

    /// <summary>Queues input for an active session. Mouse moves are dropped first when the server falls behind.</summary>
    public void Post(ConsoleInput input)
    {
        if (_active && !_stop && (input.Kind != ConsoleInputKind.Move || _input.Count < MaxQueuedMoves))
        {
            _input.Enqueue(input);
        }
    }

    // Called under _gate.
    private void Interrupt()
    {
        if (_handle is { IsClosed: false } handle && !_completion.Task.IsCompleted)
        {
            try
            {
                api.Interrupt(handle);
            }
            catch (ObjectDisposedException)
            {
                // Freed between the test and the call: there is nothing left to interrupt.
            }
        }
    }

    private void Run()
    {
        ConsoleEnd end;
        try
        {
            end = Session();
        }
        catch (Exception ex)
        {
            // A fault here must not take the application down with it. The type only: a message could quote anything.
            end = new ConsoleEnd($"The console stopped on an internal error ({ex.GetType().Name}).");
        }

        _active = false;
        _input.Clear();
        Silence();
        _handle?.Dispose();
        _completion.SetResult();
        Ended?.Invoke(end);
    }

    private ConsoleEnd Session()
    {
        var value = api.New();
        if (value == 0)
        {
            return Failure(RdpvmStatus.Failed);
        }

        RdpvmHandle handle;
        lock (_gate)
        {
            handle = _handle = new RdpvmHandle(api, value);
            if (_stop)
            {
                return new ConsoleEnd(null);
            }
        }

        var trusted = pins.Trusted();
        if (trusted.Count == 0)
        {
            return new ConsoleEnd("No certificate of this computer's Hyper-V service could be read, so nothing was sent. Start the program with --console-pin and a fingerprint you have checked.");
        }

        // The loopback address of this computer: the console signs in as the current user, so it is never sent anywhere else.
        // Only an enhanced session has a sound channel.
        var sound = enhanced && Audio is not null && api.SupportsAudio;
        var settings = new ConsoleSettings("127.0.0.1", pins.Port, vmId, enhanced, Audio: sound);
        _sound = sound ? new byte[AudioBuffer] : null;
        var presented = "";
        void Report(uint stage, string text)
        {
            // The certificate line holds its hash and nothing else of it.
            if (stage == CertificateStage)
            {
                presented = text;
            }

            Stage?.Invoke(text);
        }

        var pin = trusted[0];
        if (trusted.Count > 1)
        {
            // Several are recorded (a renewal, say): ask which one is presented. No credential is used for this.
            var probe = api.ProbeCertificate(handle, settings, Report, out var fingerprint);
            if (probe != RdpvmStatus.Ok)
            {
                return Failure(probe);
            }

            if (!trusted.Contains(fingerprint, StringComparer.OrdinalIgnoreCase))
            {
                return Refused($"server certificate SHA-256 {fingerprint}");
            }

            pin = fingerprint;
        }

        var status = api.Connect(handle, settings with { PinSha256 = pin }, Report);
        if (status == RdpvmStatus.Certificate)
        {
            return Refused(presented);
        }

        if (status != RdpvmStatus.Ok)
        {
            return Failure(status);
        }

        _active = true;
        Connected?.Invoke();
        while (!_stop)
        {
            Send(handle);
            status = api.Poll(handle, out var update);
            if (status != RdpvmStatus.Ok)
            {
                return Failure(status);
            }

            PlaySound(handle);

            if (Frame.Apply(api, handle, update, out var copied))
            {
                FrameReady?.Invoke();
            }

            if (copied != RdpvmStatus.Ok)
            {
                return Failure(copied);
            }

            if ((update.Flags & RdpvmUpdate.Ended) != 0)
            {
                return new ConsoleEnd(null, ByServer: true);
            }
        }

        // What was queued before the stop goes first: the releases of keys still held.
        Send(handle);
        api.Disconnect(handle);
        return new ConsoleEnd(null);
    }

    private void PlaySound(RdpvmHandle handle)
    {
        if (_muted)
        {
            Silence();
        }

        for (var copies = 0; _sound is not null && copies < MaxAudioCopies; copies++)
        {
            var status = api.CopyAudio(handle, _sound, out var audio);
            if (status != RdpvmStatus.Ok)
            {
                // No sound is no reason to lose the screen and the keyboard.
                _sound = null;
                return;
            }

            if (audio.Length == 0 || audio.Length > (uint)_sound.Length)
            {
                return;
            }

            if (!_muted && AudioFormat.TryRead(audio, out var format))
            {
                (_output ??= Audio!()).Play(format, _sound.AsSpan(0, (int)audio.Length));
            }
        }
    }

    private void Silence()
    {
        _output?.Dispose();
        _output = null;
    }

    private void Send(RdpvmHandle handle)
    {
        // Only what is queued now, so a busy mouse cannot keep the poll from running.
        for (var left = _input.Count; left > 0 && _input.TryDequeue(out var input); left--)
        {
            // A send has nothing to act on: a broken connection shows at the next poll, and a server that does not take an
            // extended button is no reason to end the session.
            switch (input.Kind)
            {
                case ConsoleInputKind.Key:
                    api.SendScancode(handle, input.Key.Scancode, input.Key.Flags);
                    break;
                case ConsoleInputKind.Unicode:
                    api.SendUnicode(handle, input.Character, 0);
                    api.SendUnicode(handle, input.Character, KeyStroke.Release);
                    break;
                case ConsoleInputKind.Move:
                    // Of moves waiting one after another only the last matters.
                    if (!(_input.TryPeek(out var next) && next.Kind == ConsoleInputKind.Move))
                    {
                        api.SendMouseMove(handle, input.X, input.Y);
                    }

                    break;
                case ConsoleInputKind.Button:
                    api.SendMouseButton(handle, input.Button, input.Down, input.X, input.Y);
                    break;
                case ConsoleInputKind.Wheel:
                    api.SendMouseWheel(handle, input.Delta, horizontal: false, input.X, input.Y);
                    break;
            }
        }
    }

    private ConsoleEnd Refused(string presented) => _stop
        ? new ConsoleEnd(null)
        : new ConsoleEnd($"The certificate on the console port is not one this computer's Hyper-V service records ({DisplayText.Clean(presented)}). No credential was sent to it.");

    private ConsoleEnd Failure(int status)
    {
        // Read on this thread, where the failing call was made.
        var text = api.LastError();
        return _stop || status == RdpvmStatus.Cancelled
            ? new ConsoleEnd(null)
            : new ConsoleEnd($"{(text.Length == 0 ? "The console failed" : DisplayText.Clean(text))} (status {status}).");
    }
}
