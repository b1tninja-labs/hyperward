using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace HyperWard.Core;

/// <summary>
/// What hyperward knows about one disk file: which VM it is attached to now (null: unattached) and who brought it under
/// management (<paramref name="Owner"/>: the caller that created it, or the first caller that attached it; null: nobody known).
/// A record with neither a VM nor an owner says "forget this file", and is the same as never having seen it.
/// </summary>
/// <param name="Path">The canonical path.</param>
/// <param name="Vm">The VM the file is attached to, or null.</param>
/// <param name="Owner">An opaque caller id: the caller's user SID in the broker, "process" in the native library.</param>
/// <param name="AtUtc">When the record was made, UTC.</param>
public sealed record DiskOwnerRecord(string Path, Guid? Vm, string? Owner, DateTime AtUtc)
{
    /// <summary>Whether the record says anything (a VM or an owner).</summary>
    public bool IsKnown => Vm is not null || Owner is not null;
}

/// <summary>
/// The ownership store could not be read or written, so no ownership decision can be made. <see cref="DiskOperations"/> turns
/// it into a refusal: provisioning fails closed when the record of who owns what cannot be trusted.
/// </summary>
public sealed class DiskOwnershipUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Which VM and which caller each disk file belongs to, keyed by canonical path (case-insensitive). Implementations are
/// thread-safe. <see cref="Set"/> returns only when the record is durable (for stores that are durable), so an attach is
/// written down before it happens and a crash leaves a record that <see cref="DiskOperations"/> checks against the backend.
/// </summary>
public interface IDiskOwnership
{
    /// <summary>The record for a canonical path, or null if hyperward has never seen the file.</summary>
    /// <exception cref="DiskOwnershipUnavailableException">If the store is damaged or unreadable.</exception>
    DiskOwnerRecord? Get(string canonicalPath);

    /// <summary>Replaces the record for <c>record.Path</c>. Durable before it returns, for durable stores.</summary>
    /// <exception cref="DiskOwnershipUnavailableException">If the store is damaged or the record could not be made durable.</exception>
    void Set(DiskOwnerRecord record);
}

/// <summary>An in-memory store. It is lost when the process ends, which is what the native library has (see docs/phase0.md).</summary>
public sealed class InMemoryDiskOwnership : IDiskOwnership
{
    private readonly ConcurrentDictionary<string, DiskOwnerRecord> _records = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The store used when a caller of <see cref="DiskOperations"/> passes none: one per process.</summary>
    public static InMemoryDiskOwnership ProcessWide { get; } = new();

    /// <inheritdoc />
    public DiskOwnerRecord? Get(string canonicalPath) => _records.TryGetValue(canonicalPath, out var record) && record.IsKnown ? record : null;

    /// <inheritdoc />
    public void Set(DiskOwnerRecord record) => _records[record.Path] = record;
}

/// <summary>
/// A durable store: a JSON-lines file, one record per line, appended and flushed to disk before <see cref="Set"/> returns, and
/// read in full at start (a later line for a path replaces an earlier one). A line holds only the canonical path, the VM id,
/// the owner id and a UTC timestamp. The file is held open with read-only sharing, so another process cannot change it while
/// it is in use.
/// <para>
/// Fails closed: if any line cannot be understood, the store is <see cref="IsDamaged"/> and every <see cref="Get"/> and
/// <see cref="Set"/> throws <see cref="DiskOwnershipUnavailableException"/> naming the file and the line, so attach, create
/// and detach are refused until an operator repairs the file. Nothing is skipped silently, because a skipped line could be
/// the record that stops a disk being attached to a second VM.
/// </para>
/// </summary>
public sealed class JsonLinesDiskOwnership : IDiskOwnership, IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DiskOwnerRecord> _records = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _problems = [];
    private FileStream? _stream;

    /// <summary>Reads the file if it exists. A missing file is an empty store; an unreadable one is damaged.</summary>
    public JsonLinesDiskOwnership(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        Load();
    }

    /// <summary>The full path of the file.</summary>
    public string Path { get; }

    /// <summary>Whether the file could not be understood. See <see cref="Problems"/>.</summary>
    public bool IsDamaged => _problems.Count > 0;

    /// <summary>What is wrong with the file, one text per problem (at most 20).</summary>
    public IReadOnlyList<string> Problems => _problems;

    /// <inheritdoc />
    public DiskOwnerRecord? Get(string canonicalPath)
    {
        lock (_gate)
        {
            RequireUsable();
            return _records.TryGetValue(canonicalPath, out var record) && record.IsKnown ? record : null;
        }
    }

    /// <inheritdoc />
    public void Set(DiskOwnerRecord record)
    {
        lock (_gate)
        {
            RequireUsable();
            try
            {
                _stream ??= new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read, 1, FileOptions.WriteThrough);
                _stream.Write(Encoding.UTF8.GetBytes(Format(record) + "\n"));
                _stream.Flush(true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
            {
                Close();
                throw new DiskOwnershipUnavailableException($"The disk ownership file {Path} could not be written: {ex.Message}", ex);
            }

            _records[record.Path] = record;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            Close();
        }
    }

    private static string Format(DiskOwnerRecord record)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("path", record.Path);
            if (record.Vm is { } vm)
            {
                json.WriteString("vm", vm.ToString("D"));
            }
            else
            {
                json.WriteNull("vm");
            }

            if (record.Owner is { } owner)
            {
                json.WriteString("owner", owner);
            }
            else
            {
                json.WriteNull("owner");
            }

            json.WriteString("at", record.AtUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private void RequireUsable()
    {
        if (IsDamaged)
        {
            throw new DiskOwnershipUnavailableException(
                $"The disk ownership file {Path} is damaged ({_problems[0]}), so no disk is attached, created or detached until it is repaired or removed.");
        }
    }

    private void Close()
    {
        try
        {
            _stream?.Dispose();
        }
        catch (IOException)
        {
        }

        _stream = null;
    }

    private void Load()
    {
        string[] lines;
        try
        {
            if (!File.Exists(Path))
            {
                return;
            }

            lines = File.ReadAllLines(Path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _problems.Add($"cannot be read: {ex.Message}");
            return;
        }

        for (var i = 0; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
            {
                continue;
            }

            if (TryParse(lines[i], out var record, out var why))
            {
                _records[record!.Path] = record;
            }
            else if (_problems.Count < 20)
            {
                _problems.Add($"line {i + 1}: {why}");
            }
        }
    }

    private static bool TryParse(string line, out DiskOwnerRecord? record, out string why)
    {
        record = null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                why = "not a JSON object";
                return false;
            }

            string? path = null;
            Guid? vm = null;
            string? owner = null;
            DateTime? at = null;
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                var value = property.Value;
                switch (property.Name)
                {
                    case "path" when value.ValueKind == JsonValueKind.String:
                        path = value.GetString();
                        break;
                    case "vm" when value.ValueKind == JsonValueKind.Null:
                        break;
                    case "vm" when value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id):
                        vm = id;
                        break;
                    case "owner" when value.ValueKind is JsonValueKind.Null:
                        break;
                    case "owner" when value.ValueKind == JsonValueKind.String:
                        owner = value.GetString();
                        break;
                    case "at" when value.ValueKind == JsonValueKind.String
                        && DateTime.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var when):
                        at = when;
                        break;
                    default:
                        why = $"unexpected or malformed field \"{property.Name}\"";
                        return false;
                }
            }

            if (string.IsNullOrEmpty(path) || at is null)
            {
                why = "missing \"path\" or \"at\"";
                return false;
            }

            record = new DiskOwnerRecord(path, vm, owner, at.Value);
            why = string.Empty;
            return true;
        }
        catch (JsonException ex)
        {
            why = $"not valid JSON ({ex.Message})";
            return false;
        }
    }
}
