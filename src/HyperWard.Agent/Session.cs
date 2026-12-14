using HyperWard.Guest;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace HyperWard.Agent;

/// <summary>
/// One host connection. Reads frames, runs one process per channel, and writes output frames
/// back. When the connection ends, every process it started is killed, so nothing is orphaned.
/// </summary>
public sealed class Session(Stream stream, Action<string> log)
{
    /// <summary>Bump when a frame type or payload changes.</summary>
    public const int ProtocolVersion = 1;

    /// <summary>
    /// The most stdin one channel may have waiting for a process that is not reading it. Past this the process is killed:
    /// dropping a frame would hand it a stream with a hole in it, and the protocol has no flow control to slow the host.
    /// </summary>
    private const int MaxPendingStdinBytes = 4 * 1024 * 1024;

    /// <summary>Test hook: makes the child in place of <see cref="PipeProcess"/> or <see cref="PtyProcess"/>.</summary>
    internal Func<StartMessage, IChildProcess>? ChildFactory { get; init; }

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<uint, IChildProcess> _children = new();
    private readonly ConcurrentDictionary<uint, StdinState> _stdin = new();
    private readonly CancellationTokenSource _cts = new();

    /// <summary>
    /// What one process's stdin has queued. A fresh one is made for every process, so a channel number that is used again
    /// after its process ended starts clean: no leftover overflow flag, no byte count owed by writers of the old process.
    /// </summary>
    private sealed class StdinState
    {
        public Task Chain = Task.CompletedTask; // Only the read loop touches this.
        public int Pending; // Under the lock.
        public bool Overflowed; // Under the lock.
    }

    /// <summary>Serves the connection until the host disconnects.</summary>
    public async Task RunAsync()
    {
        var running = new List<Task>();
        try
        {
            await SendJsonAsync(FrameType.Hello, 0,
                new HelloMessage("hyperward-agent", ProtocolVersion, RuntimeInformation.OSDescription), AgentJson.Default.HelloMessage);

            while (await Frame.ReadAsync(stream, _cts.Token) is { } frame)
            {
                switch (frame.Type)
                {
                    case FrameType.Start:
                        running.Add(StartAsync(frame.Channel, frame.Payload));
                        break;
                    case FrameType.Stdin when _children.TryGetValue(frame.Channel, out var child):
                        // Written in order on a task of its own: a process that is not reading its stdin must not stop this loop
                        // from reading the frames that follow, a kill among them.
                        running.Add(QueueStdin(frame.Channel, child, frame.Payload));
                        break;
                    case FrameType.Resize when _children.TryGetValue(frame.Channel, out var child):
                        try
                        {
                            if (JsonSerializer.Deserialize(frame.Payload, AgentJson.Default.PtySize) is { } size)
                            {
                                child.Resize(size);
                            }
                        }
                        catch (JsonException ex)
                        {
                            // One bad resize must not end the connection, and with it every process on it.
                            log($"channel {frame.Channel}: bad resize ignored: {ex.Message}");
                        }

                        break;
                    case FrameType.Kill when _children.TryGetValue(frame.Channel, out var child):
                        child.Kill();
                        break;
                    case FrameType.Stdin or FrameType.Resize or FrameType.Kill:
                        // The channel already ended; late input is not an error.
                        break;
                    default:
                        await SendErrorAsync(frame.Channel, $"Unexpected frame type 0x{(byte)frame.Type:x2}.");
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException)
        {
            log($"connection ended: {ex.Message}");
        }
        finally
        {
            foreach (var child in _children.Values)
            {
                child.Kill();
            }

            _cts.Cancel();
            await Task.WhenAll(running.Select(t => t.ContinueWith(_ => { }, TaskScheduler.Default)));
        }
    }

    private Task QueueStdin(uint channel, IChildProcess child, byte[] payload)
    {
        if (!_stdin.TryGetValue(channel, out var state))
        {
            return Task.CompletedTask; // The channel ended between the lookup and here.
        }

        // The writer tasks give bytes back from other threads, so every touch of the counter takes the same lock.
        lock (state)
        {
            if (state.Overflowed)
            {
                return Task.CompletedTask; // Already killed for overflow; the host has been told.
            }

            if (state.Pending + payload.Length > MaxPendingStdinBytes)
            {
                state.Overflowed = true;
                return KillAfterErrorAsync(channel, child);
            }

            state.Pending += payload.Length;
        }

        var previous = state.Chain;
        var next = Task.Run(async () =>
        {
            await previous.ContinueWith(_ => { }, TaskScheduler.Default);
            try
            {
                if (!IsOverflowed(state))
                {
                    await child.WriteStdinAsync(payload, _cts.Token);
                }
            }
            catch (IOException ex)
            {
                if (!IsOverflowed(state))
                {
                    await SendErrorAsync(channel, $"stdin: {ex.Message}");
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                lock (state)
                {
                    state.Pending -= payload.Length;
                }
            }
        });
        state.Chain = next;
        return next;
    }

    /// <summary>
    /// Tells the host first, then kills: the process's own exit would otherwise reach the host ahead of the error, and the
    /// host would take a killed process for one that finished.
    /// </summary>
    private async Task KillAfterErrorAsync(uint channel, IChildProcess child)
    {
        try
        {
            await SendErrorAsync(channel, "stdin: the process is not reading, and too much input is waiting; the process was killed.");
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // The connection is going away; the process is killed below either way.
        }
        finally
        {
            child.Kill();
        }
    }

    private static bool IsOverflowed(StdinState state)
    {
        lock (state)
        {
            return state.Overflowed;
        }
    }

    private async Task StartAsync(uint channel, byte[] payload)
    {
        IChildProcess child;
        try
        {
            var start = JsonSerializer.Deserialize(payload, AgentJson.Default.StartMessage)
                ?? throw new InvalidDataException("Empty start message.");
            if (_children.ContainsKey(channel))
            {
                throw new InvalidOperationException($"Channel {channel} is in use.");
            }

            if (start.Argv is not null)
            {
                // This agent speaks protocol version 1 and has no argv start. Running the program with none of its
                // arguments (or guessing a command line from them) would be wrong, so say so.
                throw new InvalidOperationException("This agent speaks protocol version 1 and does not accept \"argv\"; send \"args\".");
            }

            child = ChildFactory is not null ? ChildFactory(start) : start.Pty is null ? new PipeProcess(start) : new PtyProcess(start);
            log($"channel {channel}: started pid {child.Pid}: {start.File} {start.Args}");
        }
        catch (Exception ex)
        {
            await SendErrorAsync(channel, ex.Message);
            return;
        }

        using (child)
        {
            _children[channel] = child;
            var stdinState = _stdin[channel] = new StdinState();
            try
            {
                await SendJsonAsync(FrameType.Started, channel, new StartedMessage(child.Pid), AgentJson.Default.StartedMessage);
                var exitCode = await child.RunAsync(
                    (stream, data) => SendAsync(Frame.Encode(stream == 1 ? FrameType.Stdout : FrameType.Stderr, channel, data.Span)),
                    _cts.Token);
                await SendJsonAsync(FrameType.Exit, channel, new ExitMessage(exitCode), AgentJson.Default.ExitMessage);
                log($"channel {channel}: exit {exitCode}");
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                // The connection went away; the finally in RunAsync kills what is left.
            }
            catch (Exception ex)
            {
                // Anything else would leave the child running and the host waiting for an exit that never comes.
                log($"channel {channel}: failed: {ex}");
                child.Kill();
                try
                {
                    await SendErrorAsync(channel, $"agent error: {ex.Message}");
                }
                catch (Exception sendEx) when (sendEx is IOException or OperationCanceledException or ObjectDisposedException)
                {
                    // The connection is gone too.
                }
            }
            finally
            {
                _children.TryRemove(channel, out _);
                _stdin.TryRemove(new KeyValuePair<uint, StdinState>(channel, stdinState));
            }
        }
    }

    private Task SendErrorAsync(uint channel, string message) =>
        SendJsonAsync(FrameType.Error, channel, new ErrorMessage(message), AgentJson.Default.ErrorMessage);

    private Task SendJsonAsync<T>(FrameType type, uint channel, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) =>
        SendAsync(Frame.EncodeJson(type, channel, value, info));

    private async Task SendAsync(byte[] frame)
    {
        await _writeLock.WaitAsync(_cts.Token);
        try
        {
            await stream.WriteAsync(frame, _cts.Token);
            await stream.FlushAsync(_cts.Token);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
