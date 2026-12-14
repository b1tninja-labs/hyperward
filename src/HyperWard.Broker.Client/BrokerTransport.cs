using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperWard.Core;

namespace HyperWard.Broker.Client;

/// <summary>
/// The frame protocol, the same as <c>python/hyperward/broker.py</c>: one JSON object per line each way (UTF-8, LF), one reply per
/// request. A connection serves one request at a time; this class pools up to <see cref="MaxIdle"/> idle connections so that a
/// call that waits (a guest read) does not hold up the others. A pooled connection older than the broker's idle timeout is not
/// used. There is no retry: a request sent on a connection that fails is reported as <see cref="ErrorCode.Disconnected"/>.
/// </summary>
internal sealed class BrokerTransport : IDisposable
{
    internal const int MaxIdle = 4;
    internal const int MaxReplyBytes = 64 * 1024 * 1024;

    // The broker closes a connection idle for five minutes, so a pooled one older than this is dropped, not used.
    internal static readonly TimeSpan MaxIdleAge = TimeSpan.FromSeconds(240);

    private readonly string _pipeName;
    private readonly TimeSpan _connectTimeout;
    private readonly Func<long> _clock;
    private readonly object _gate = new();
    private readonly Stack<(Connection Connection, long Since)> _idle = new();
    private bool _disposed;
    private Connection? _pinned;

    internal BrokerTransport(string pipeName, TimeSpan connectTimeout, Func<long>? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        _pipeName = pipeName;
        _connectTimeout = connectTimeout;
        _clock = clock ?? (() => Environment.TickCount64);
    }

    /// <summary>Called with the op name of every request sent. Tests use it to see which operations the typed methods reach.</summary>
    internal Action<string>? Observer { get; set; }

    internal int IdleCount
    {
        get
        {
            lock (_gate)
            {
                return _idle.Count;
            }
        }
    }

    /// <summary>Connects now and keeps the connection for the first call, so a missing pipe or a refused account shows up here.</summary>
    internal async Task WarmUpAsync(CancellationToken cancel)
    {
        var connection = await ConnectAsync(cancel).ConfigureAwait(false);
        Release(connection);
    }

    /// <summary>Sends a request and returns the reply's <c>result</c>, or throws <see cref="BrokerException"/>.</summary>
    internal async Task<JsonNode?> SendAsync(JsonObject request, CancellationToken cancel)
    {
        if (request["op"] is JsonValue opValue && opValue.TryGetValue<string>(out var op))
        {
            Observer?.Invoke(op);
        }

        var connection = TakeIdle() ?? await ConnectAsync(cancel).ConfigureAwait(false);
        JsonObject reply;
        try
        {
            reply = await connection.CallAsync(request, cancel).ConfigureAwait(false);
        }
        catch
        {
            connection.Dispose();
            throw;
        }

        var succeededReply = reply["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var succeeded) && succeeded;
        if (succeededReply && request["op"] is JsonValue subscribeOp && subscribeOp.TryGetValue<string>(out var subscribed) && subscribed == "subscribe")
        {
            // The broker now pushes event lines on this connection, so it is kept apart from the pool.
            Connection? previous;
            lock (_gate)
            {
                if (_disposed)
                {
                    // Dispose already ran and will never see this connection, so it is closed here, not pinned.
                    previous = connection;
                    connection = null!;
                }
                else
                {
                    previous = _pinned;
                    _pinned = connection;
                }
            }

            previous?.Dispose();
            ObjectDisposedException.ThrowIf(connection is null, this);
            return reply["result"];
        }

        Release(connection);
        if (succeededReply)
        {
            return reply["result"];
        }

        var code = reply["code"] is JsonValue c && c.TryGetValue<int>(out var number) ? (ErrorCode)number : ErrorCode.Internal;
        var message = StringOf(reply["error"]) ?? "Broker error.";
        if (code == ErrorCode.ApprovalRequired)
        {
            throw new BrokerException(code, message, StringOf(reply["approval_id"]), StringOf(reply["summary"]));
        }

        throw new BrokerException(code, message);
    }

    /// <summary>Writes one line on the connection a <c>subscribe</c> pinned, without waiting for a reply.</summary>
    internal async Task SendRawAsync(string line, CancellationToken cancel)
    {
        Connection pinned;
        lock (_gate)
        {
            pinned = _pinned ?? throw new BrokerException(ErrorCode.InvalidState, "No subscription is open on this client.");
        }

        await pinned.WriteLineAsync(line, cancel).ConfigureAwait(false);
    }

    /// <summary>Reads the next line pushed on the pinned connection, or null when the broker has closed it.</summary>
    internal async Task<JsonObject?> ReadEventAsync(CancellationToken cancel)
    {
        Connection pinned;
        lock (_gate)
        {
            pinned = _pinned ?? throw new BrokerException(ErrorCode.InvalidState, "No subscription is open on this client.");
        }

        try
        {
            return await pinned.ReadObjectAsync(cancel).ConfigureAwait(false);
        }
        catch (BrokerException ex) when (ex.Code == ErrorCode.Disconnected)
        {
            return null;
        }
    }

    private static string? StringOf(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private Connection? TakeIdle()
    {
        List<Connection>? stale = null;
        Connection? taken = null;
        lock (_gate)
        {
            var now = _clock();
            while (_idle.Count > 0)
            {
                var (candidate, since) = _idle.Pop();
                if (now - since > MaxIdleAge.TotalMilliseconds)
                {
                    (stale ??= []).Add(candidate);
                    continue;
                }

                taken = candidate;
                break;
            }
        }

        stale?.ForEach(c => c.Dispose());
        return taken;
    }

    private void Release(Connection connection)
    {
        lock (_gate)
        {
            if (!_disposed && _idle.Count < MaxIdle)
            {
                _idle.Push((connection, _clock()));
                return;
            }
        }

        connection.Dispose();
    }

    private async Task<Connection> ConnectAsync(CancellationToken cancel)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Identification: the broker can learn who this is, and cannot act as this user, even if something else made the pipe first.
        var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync((int)_connectTimeout.TotalMilliseconds, cancel).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException ex)
        {
            pipe.Dispose();
            throw new BrokerException(ErrorCode.AccessDenied, $"The broker's pipe {_pipeName} does not allow this account.", cause: ex);
        }
        catch (TimeoutException ex)
        {
            pipe.Dispose();
            throw new BrokerException(ErrorCode.Disconnected, $"No broker is listening on {_pipeName}.", cause: ex);
        }
        catch (IOException ex)
        {
            pipe.Dispose();
            throw new BrokerException(ErrorCode.Disconnected, $"Cannot open {_pipeName}: {ex.Message}", cause: ex);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }

        return new Connection(pipe);
    }

    public void Dispose()
    {
        List<Connection> idle;
        lock (_gate)
        {
            _disposed = true;
            idle = [.. _idle.Select(i => i.Connection)];
            _idle.Clear();
        }

        idle.ForEach(c => c.Dispose());
        Connection? pinned;
        lock (_gate)
        {
            pinned = _pinned;
            _pinned = null;
        }

        pinned?.Dispose();
    }

    /// <summary>One pipe: write a request line, read a reply line.</summary>
    private sealed class Connection(NamedPipeClientStream pipe) : IDisposable
    {
        private byte[] _buffer = new byte[4096];
        private int _start;
        private int _end;

        public async Task<JsonObject> CallAsync(JsonObject request, CancellationToken cancel)
        {
            try
            {
                var data = Encoding.UTF8.GetBytes(request.ToJsonString() + "\n");
                await pipe.WriteAsync(data, cancel).ConfigureAwait(false);
                await pipe.FlushAsync(cancel).ConfigureAwait(false);
                var line = await ReadLineAsync(cancel).ConfigureAwait(false);
                return ParseObject(line);
            }
            catch (IOException ex)
            {
                throw new BrokerException(ErrorCode.Disconnected, $"The broker connection failed: {ex.Message}", cause: ex);
            }
            catch (ObjectDisposedException ex)
            {
                throw new BrokerException(ErrorCode.Disconnected, "The broker connection is closed.", cause: ex);
            }
            catch (JsonException ex)
            {
                throw new BrokerException(ErrorCode.Internal, "The broker sent a reply that is not JSON.", cause: ex);
            }
        }

        /// <summary>
        /// One line as an object. A member repeated at any depth is refused here: <see cref="JsonNode"/> reads lazily, so the repeat would
        /// otherwise throw <see cref="ArgumentException"/> from whichever code first looked at the reply, with its connection still held.
        /// </summary>
        private static JsonObject ParseObject(string line)
        {
            var parsed = JsonNode.Parse(line) as JsonObject
                ?? throw new BrokerException(ErrorCode.Internal, "The broker sent something other than an object.");
            try
            {
                RequireDistinctMembers(parsed);
            }
            catch (ArgumentException ex)
            {
                throw new BrokerException(ErrorCode.Internal, "The broker sent a reply that repeats a member.", cause: ex);
            }

            return parsed;
        }

        private static void RequireDistinctMembers(JsonNode? node)
        {
            switch (node)
            {
                case JsonObject o:
                    foreach (var member in o)
                    {
                        RequireDistinctMembers(member.Value);
                    }

                    break;
                case JsonArray a:
                    foreach (var item in a)
                    {
                        RequireDistinctMembers(item);
                    }

                    break;
            }
        }

        public async Task WriteLineAsync(string line, CancellationToken cancel)
        {
            try
            {
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), cancel).ConfigureAwait(false);
                await pipe.FlushAsync(cancel).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                throw new BrokerException(ErrorCode.Disconnected, $"The broker connection failed: {ex.Message}", cause: ex);
            }
        }

        public async Task<JsonObject> ReadObjectAsync(CancellationToken cancel)
        {
            try
            {
                var line = await ReadLineAsync(cancel).ConfigureAwait(false);
                return ParseObject(line);
            }
            catch (IOException ex)
            {
                throw new BrokerException(ErrorCode.Disconnected, $"The broker connection failed: {ex.Message}", cause: ex);
            }
            catch (JsonException ex)
            {
                throw new BrokerException(ErrorCode.Internal, "The broker sent a line that is not JSON.", cause: ex);
            }
        }

        private async Task<string> ReadLineAsync(CancellationToken cancel)
        {
            var scanned = _start;
            while (true)
            {
                var newline = Array.IndexOf(_buffer, (byte)'\n', scanned, _end - scanned);
                if (newline >= 0)
                {
                    var line = Encoding.UTF8.GetString(_buffer, _start, newline - _start);
                    _start = newline + 1;
                    if (_start == _end)
                    {
                        _start = _end = 0;
                    }

                    return line;
                }

                scanned = _end;
                if (_end - _start > MaxReplyBytes)
                {
                    throw new BrokerException(ErrorCode.Disconnected, "The broker's reply is too long.");
                }

                if (_end == _buffer.Length)
                {
                    if (_start > 0)
                    {
                        Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                        scanned -= _start;
                        _end -= _start;
                        _start = 0;
                    }
                    else
                    {
                        Array.Resize(ref _buffer, _buffer.Length * 2);
                    }
                }

                var read = await pipe.ReadAsync(_buffer.AsMemory(_end), cancel).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new BrokerException(ErrorCode.Disconnected, "The broker closed the connection.");
                }

                _end += read;
            }
        }

        public void Dispose() => pipe.Dispose();
    }
}
