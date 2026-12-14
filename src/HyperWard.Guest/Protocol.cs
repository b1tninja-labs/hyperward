using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HyperWard.Guest;

/// <summary>
/// Frames, little-endian: u32 length (of everything after it) | u8 type | u32 channel | payload.
/// A channel is one process, numbered by the host. Control payloads are UTF-8 JSON; data
/// payloads are raw bytes. Guest output is untrusted data; the host must treat it that way.
/// </summary>
public enum FrameType : byte
{
    /// <summary>Agent to host, channel 0, on connect: <see cref="HelloMessage"/>.</summary>
    Hello = 0x01,
    /// <summary>Host to agent: <see cref="StartMessage"/>.</summary>
    Start = 0x10,
    /// <summary>Agent to host: <see cref="StartedMessage"/>.</summary>
    Started = 0x11,
    /// <summary>Host to agent: bytes for stdin. An empty payload closes stdin.</summary>
    Stdin = 0x12,
    /// <summary>Agent to host: stdout bytes (all output, in pty mode).</summary>
    Stdout = 0x13,
    /// <summary>Agent to host: stderr bytes (pipe mode only).</summary>
    Stderr = 0x14,
    /// <summary>Agent to host: <see cref="ExitMessage"/>, after all output. The channel is then done.</summary>
    Exit = 0x15,
    /// <summary>Host to agent: <see cref="PtySize"/> (pty mode only).</summary>
    Resize = 0x16,
    /// <summary>Host to agent: terminate the process.</summary>
    Kill = 0x17,
    /// <summary>Agent to host: <see cref="ErrorMessage"/>. On a channel that never started, it ends the channel.</summary>
    Error = 0x1F,
}

/// <summary>Agent identity and protocol version.</summary>
public sealed record HelloMessage(string Agent, int Version, string Os);

/// <summary>Terminal size for pty mode.</summary>
public sealed record PtySize(short Cols, short Rows);

/// <summary>Starts a process.</summary>
/// <param name="File">Executable path or name.</param>
/// <param name="Args">The argument string, already quoted with the MS C runtime rules.</param>
/// <param name="Cwd">Working directory, or null for the agent's.</param>
/// <param name="Pty">Run under a pseudo console of this size, or null for separate pipes.</param>
/// <param name="Argv">Protocol version 2 only: the complete argument vector including argv[0], with <paramref name="Args"/> null.
/// Omitted from the JSON when null, so a version 1 start is byte-for-byte what it was.</param>
public sealed record StartMessage(
    string File,
    string? Args,
    string? Cwd,
    PtySize? Pty,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Argv = null);

/// <summary>The process started.</summary>
public sealed record StartedMessage(int Pid);

/// <summary>The process exited and all its output has been sent.</summary>
public sealed record ExitMessage(int ExitCode);

/// <summary>A failure, with a message for the host.</summary>
public sealed record ErrorMessage(string Message);

/// <summary>Source-generated JSON, for NativeAOT.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(HelloMessage))]
[JsonSerializable(typeof(StartMessage))]
[JsonSerializable(typeof(StartedMessage))]
[JsonSerializable(typeof(ExitMessage))]
[JsonSerializable(typeof(ErrorMessage))]
[JsonSerializable(typeof(PtySize))]
public sealed partial class AgentJson : JsonSerializerContext;

/// <summary>One decoded frame.</summary>
public readonly record struct Frame(FrameType Type, uint Channel, byte[] Payload)
{
    /// <summary>The largest payload either side accepts.</summary>
    public const int MaxPayload = 1 << 20;

    /// <summary>Reads one frame, or returns null at a clean end of stream.</summary>
    public static async Task<Frame?> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[9];
        if (!await ReadExactlyOrEndAsync(stream, header, ct))
        {
            return null;
        }

        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length < 5 || length - 5 > MaxPayload)
        {
            throw new InvalidDataException($"Bad frame length {length}.");
        }

        var payload = new byte[length - 5];
        if (payload.Length > 0 && !await ReadExactlyOrEndAsync(stream, payload, ct))
        {
            throw new EndOfStreamException("Stream ended inside a frame.");
        }

        return new Frame((FrameType)header[4], BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(5)), payload);
    }

    /// <summary>Encodes a frame.</summary>
    public static byte[] Encode(FrameType type, uint channel, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload)
        {
            throw new ArgumentException("Payload too large.", nameof(payload));
        }

        var buffer = new byte[9 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, (uint)(5 + payload.Length));
        buffer[4] = (byte)type;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(5), channel);
        payload.CopyTo(buffer.AsSpan(9));
        return buffer;
    }

    /// <summary>Encodes a frame with a JSON payload.</summary>
    public static byte[] EncodeJson<T>(FrameType type, uint channel, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) =>
        Encode(type, channel, JsonSerializer.SerializeToUtf8Bytes(value, info));

    private static async Task<bool> ReadExactlyOrEndAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0)
            {
                if (read == 0)
                {
                    return false;
                }

                throw new EndOfStreamException("Stream ended inside a frame.");
            }

            read += n;
        }

        return true;
    }
}
