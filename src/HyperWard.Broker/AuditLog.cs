using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HyperWard.Broker;

/// <summary>
/// A durable, append-only JSON-lines audit file. One object per line, flushed to disk before <see cref="TryAppend"/>
/// returns, so a record written before an operation is still there if the process dies during it. The file is held open
/// with read-only sharing, so another process can read it but not write to it, rename it or delete it while the broker runs.
/// <para>
/// Rotation is simple: when a record would take the file past <c>maxBytes</c>, <c>file</c> becomes <c>file.1</c>,
/// <c>file.1</c> becomes <c>file.2</c> and so on, and the oldest of <c>keep</c> rotated files is dropped. The
/// writer never throws; it reports failure so the caller can fail closed.
/// </para>
/// <para>
/// Writes, the sequence number, rotation and the file handle are serialized by one lock and the flush to disk happens inside it.
/// That is deliberate: records must reach the file in <c>seq</c> order, a flush from another thread while a rotation closes the
/// handle would be a race, and "durable before the operation runs" means the caller waits for its own flush anyway. The cost is
/// one fsync at a time; what keeps a flood from monopolising it is the record size cap and the broker's limit on bad requests.
/// </para>
/// </summary>
public class AuditLog : IDisposable
{
    /// <summary>The default size at which the file is rotated: 10 MiB.</summary>
    public const long DefaultMaxBytes = 10L * 1024 * 1024;

    /// <summary>The default number of rotated files kept.</summary>
    public const int DefaultKeep = 5;

    /// <summary>The default free space the audit volume must keep before a gated operation is allowed: 16 MiB.</summary>
    public const long DefaultMinFreeBytes = 16L * 1024 * 1024;

    /// <summary>The most bytes one record may take, newline included. A larger record is shrunk, never split.</summary>
    public const int MaxRecordBytes = 4096;

    /// <summary>The most characters one string field of a record keeps; a longer one is cut and ends with "~".</summary>
    public const int MaxFieldChars = 160;

    /// <summary>How often the health probe really touches the disk.</summary>
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(5);

    /// <summary>How often a failed rotation is retried and warned about.</summary>
    private static readonly TimeSpan WarnInterval = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private readonly long _maxBytes;
    private readonly int _keep;
    private readonly long _minFreeBytes;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string, long?> _freeSpace;
    private readonly Action<string> _warn;
    private FileStream? _stream;
    private long _rotations;
    private long _seq;
    private bool _seeded;
    private bool _healthy = true;
    private string? _unhealthyReason;
    private DateTimeOffset _lastProbe = DateTimeOffset.MinValue;
    private DateTimeOffset _nextRotateAttempt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRotateWarning = DateTimeOffset.MinValue;

    /// <summary>Creates a log at <paramref name="path"/>. Nothing is opened until the first record.</summary>
    /// <param name="path">The file.</param>
    /// <param name="maxBytes">The size that triggers rotation (at least 256).</param>
    /// <param name="keep">How many rotated files to keep (at least 1).</param>
    /// <param name="clock">The time source, for tests; defaults to UTC now.</param>
    /// <param name="minFreeBytes">The free space the volume must keep for a gated operation to be allowed (0 turns the check off).</param>
    /// <param name="warn">Receives a loud warning (the broker's stderr), for example when rotation keeps failing.</param>
    /// <param name="freeSpace">The free bytes on the volume of a directory, or null if unknown; for tests. Defaults to the drive's available space.</param>
    public AuditLog(
        string path, long maxBytes = DefaultMaxBytes, int keep = DefaultKeep, Func<DateTimeOffset>? clock = null,
        long minFreeBytes = DefaultMinFreeBytes, Action<string>? warn = null, Func<string, long?>? freeSpace = null)
    {
        Path = System.IO.Path.GetFullPath(path);
        _maxBytes = Math.Max(256, maxBytes);
        _keep = Math.Max(1, keep);
        _minFreeBytes = Math.Max(0, minFreeBytes);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _warn = warn ?? (_ => { });
        _freeSpace = freeSpace ?? DriveFreeSpace;
    }

    /// <summary>The full path of the current file.</summary>
    public string Path { get; }

    /// <summary>
    /// Stamps <paramref name="record"/> with <c>ts</c> (UTC, ISO 8601) and <c>seq</c>, appends it as one line and flushes it
    /// to disk. Returns false, with the reason, if it could not be made durable. A string field longer than
    /// <see cref="MaxFieldChars"/> is cut, and a record that is still over <see cref="MaxRecordBytes"/> is reduced to its
    /// identifying fields: a caller cannot make one record large enough to push the history out of the kept files.
    /// </summary>
    public virtual bool TryAppend(JsonObject record, out string? error)
    {
        lock (_gate)
        {
            try
            {
                Seed();
                var now = _clock();
                record["ts"] = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
                record["seq"] = ++_seq;
                var bytes = Encoding.UTF8.GetBytes(Bounded(record) + "\n");
                Open();
                if (_stream!.Length > 0 && _stream.Length + bytes.Length > _maxBytes && now >= _nextRotateAttempt)
                {
                    TryRotate(now);
                    Open();
                }

                _stream!.Write(bytes);
                _stream.Flush(true);
                MarkHealthy(now);
                error = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
            {
                // Drop the handle so the next record starts from a clean open (the disk may come back). That open puts a newline
                // in front of anything a failed write left half-written.
                Close();
                error = $"{ex.GetType().Name}: {ex.Message}";
                MarkUnhealthy(error);
                return false;
            }
        }
    }

    /// <summary>
    /// Whether a gated operation may run: the file can be opened and flushed, and the volume has the configured headroom. Cheap
    /// enough to call per request: the disk is touched at most every few seconds, and a failed append marks the log unhealthy at once.
    /// </summary>
    /// <param name="reason">Why not, when false.</param>
    /// <param name="force">Probe the disk now, whatever the last probe said (a gated operation does).</param>
    public virtual bool IsHealthy(out string? reason, bool force = false)
    {
        lock (_gate)
        {
            var now = _clock();
            if (!force && _healthy && now - _lastProbe < ProbeInterval)
            {
                reason = null;
                return true;
            }

            try
            {
                Open();
                _stream!.Flush(true);
                if (_minFreeBytes > 0 && _freeSpace(System.IO.Path.GetDirectoryName(Path)!) is { } free && free < _minFreeBytes)
                {
                    MarkUnhealthy($"only {free / 1024 / 1024} MiB is free on the audit volume (at least {_minFreeBytes / 1024 / 1024} MiB is kept in reserve)");
                    reason = _unhealthyReason;
                    return false;
                }

                MarkHealthy(now);
                reason = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
            {
                Close();
                MarkUnhealthy($"{ex.GetType().Name}: {ex.Message}");
                reason = _unhealthyReason;
                return false;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            Close();
        }

        GC.SuppressFinalize(this);
    }

    private void MarkHealthy(DateTimeOffset now)
    {
        _healthy = true;
        _unhealthyReason = null;
        _lastProbe = now;
    }

    private void MarkUnhealthy(string reason)
    {
        _healthy = false;
        _unhealthyReason = reason;
        _lastProbe = DateTimeOffset.MinValue;
    }

    private static long? DriveFreeSpace(string directory)
    {
        try
        {
            return new DriveInfo(System.IO.Path.GetPathRoot(directory)!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // A network path or an unusual volume: the headroom cannot be measured, so it is not enforced.
            return null;
        }
    }

    /// <summary>
    /// Serializes <paramref name="record"/> within <see cref="MaxRecordBytes"/>. First every string is cut to
    /// <see cref="MaxFieldChars"/>; if the line is still too long (many fields, or non-ASCII text that escapes to six bytes a
    /// character), only the fixed identifying fields are kept and <c>truncated</c> is set. The structure stays a JSON object on one line.
    /// </summary>
    private static string Bounded(JsonObject record)
    {
        CutStrings(record);
        var text = record.ToJsonString();
        if (Encoding.UTF8.GetByteCount(text) + 1 <= MaxRecordBytes)
        {
            return text;
        }

        var small = new JsonObject();
        foreach (var key in new[] { "ts", "seq", "phase", "rid", "op", "code", "outcome", "sid", "event", "approval_id", "approver", "approver_sid" })
        {
            if (record[key] is JsonValue v)
            {
                small[key] = v.DeepClone();
            }
        }

        small["truncated"] = true;
        text = small.ToJsonString();
        return Encoding.UTF8.GetByteCount(text) + 1 <= MaxRecordBytes ? text : new JsonObject { ["truncated"] = true, ["seq"] = record["seq"]?.DeepClone() }.ToJsonString();
    }

    private static void CutStrings(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(p => p.Key).ToList())
                {
                    if (o[key] is JsonValue v && v.TryGetValue<string>(out var s))
                    {
                        o[key] = Cut(s);
                    }
                    else
                    {
                        CutStrings(o[key]);
                    }
                }

                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                {
                    if (a[i] is JsonValue v && v.TryGetValue<string>(out var s))
                    {
                        a[i] = Cut(s);
                    }
                    else
                    {
                        CutStrings(a[i]);
                    }
                }

                break;
        }
    }

    private static string Cut(string s)
    {
        if (s.Length <= MaxFieldChars)
        {
            return s;
        }

        var keep = MaxFieldChars - 1;
        if (char.IsHighSurrogate(s[keep - 1]))
        {
            keep--;
        }

        return s[..keep] + "~";
    }

    /// <summary>
    /// Continues the sequence from the newest record already on disk, so <c>seq</c> keeps rising across broker restarts and can serve
    /// as a paging cursor. Runs once, before the first append. (A torn last line is repaired by <see cref="Open"/>, exactly once.)
    /// </summary>
    private void Seed()
    {
        if (_seeded)
        {
            return;
        }

        _seeded = true;
        try
        {
            foreach (var file in RotationSet())
            {
                var text = ReadText(file);
                if (text is null || text.Length == 0)
                {
                    continue;
                }

                foreach (var line in Lines(text).AsEnumerable().Reverse())
                {
                    if (TryParse(line.Text, out var record) && record["seq"] is JsonValue v && v.TryGetValue<long>(out var seq))
                    {
                        _seq = Math.Max(_seq, seq);
                        return;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable history: start from zero. The writer reports its own failure if the file cannot be appended to.
        }
    }

    /// <summary>The files of the rotation set that exist, newest first: the live file, then <c>.1</c>, <c>.2</c> and so on.</summary>
    private IEnumerable<string> RotationSet()
    {
        yield return Path;
        for (var i = 1; i <= _keep; i++)
        {
            yield return Path + "." + i.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Reads a file for reading while the writer holds it open (share write, and delete so a rotation cannot be blocked). Null if it
    /// does not exist.
    /// </summary>
    private static string? ReadText(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, new UTF8Encoding(false, false));
            return reader.ReadToEnd();
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static List<(string Text, bool Terminated)> Lines(string text)
    {
        var lines = new List<(string, bool)>();
        var start = 0;
        while (start < text.Length)
        {
            var end = text.IndexOf('\n', start);
            var terminated = end >= 0;
            var stop = terminated ? end : text.Length;
            var line = text[start..stop].TrimEnd('\r');
            if (line.Length > 0)
            {
                lines.Add((line, terminated));
            }

            start = stop + 1;
        }

        return lines;
    }

    private static bool TryParse(string line, out JsonObject record)
    {
        try
        {
            if (JsonNode.Parse(line) is JsonObject o)
            {
                record = o;
                return true;
            }
        }
        catch (JsonException)
        {
        }

        record = null!;
        return false;
    }

    /// <summary>One page of <see cref="ReadOwn"/>.</summary>
    /// <param name="Records">The records, newest first, each holding only the whitelisted fields.</param>
    /// <param name="NextBefore">The <c>seq</c> to pass as <c>before</c> for the next (older) page, or null if there is none.</param>
    /// <param name="CorruptLines">Lines that were not a JSON object, in the files that were read. A torn last line is not counted.</param>
    public sealed record Page(IReadOnlyList<JsonObject> Records, long? NextBefore, int CorruptLines);

    // The only fields of a record that leave this class, and the JSON kind each must have. caller and sid are left out: the reader is
    // the caller. Anything else that ever lands in a record is not returned until it is added here.
    private static readonly (string Name, JsonValueKind Kind)[] Exposed =
    [
        ("ts", JsonValueKind.String), ("seq", JsonValueKind.Number), ("phase", JsonValueKind.String), ("rid", JsonValueKind.String),
        ("op", JsonValueKind.String), ("code", JsonValueKind.Number), ("outcome", JsonValueKind.String), ("result_id", JsonValueKind.String),
    ];

    /// <summary>
    /// Reads the records whose <c>sid</c> is <paramref name="sid"/>, newest first, across the rotation set, without disturbing the
    /// writer: files are opened for reading with write sharing, and the read does not hold the append lock (a rotation that overlaps it makes it read once more). Corrupt lines are skipped and counted; an unterminated final line (an append in progress, or a crash) is skipped.
    /// </summary>
    /// <param name="sid">The caller's user SID. Records of anyone else are never returned.</param>
    /// <param name="limit">The most records to return (the caller has already bounded it).</param>
    /// <param name="before">Only records with a <c>seq</c> below this, or null for the newest.</param>
    public Page ReadOwn(string sid, int limit, long? before)
    {
        // The append lock is not held: reading the whole rotation set (tens of megabytes) under it would let a read-tier caller
        // stall every gated operation that must write its "started" record. A rotation moves files while we read, so it is counted
        // (odd while one runs); a read that overlapped one is repeated once, and the second result is returned whatever happened,
        // with records deduplicated by seq so a file seen under two names is not counted twice.
        Page? page = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var before1 = Interlocked.Read(ref _rotations);
            page = ReadOwnOnce(sid, limit, before);
            var after = Interlocked.Read(ref _rotations);
            if (before1 == after && (before1 & 1) == 0)
            {
                break;
            }
        }

        return page!;
    }

    private Page ReadOwnOnce(string sid, int limit, long? before)
    {
        var found = new List<JsonObject>();
        var seen = new HashSet<long>();
        var corrupt = 0;
        var more = false;
        foreach (var file in RotationSet())
        {
            ReadFileHook?.Invoke(file);
            var text = ReadText(file);
            if (text is null)
            {
                continue;
            }

            foreach (var (line, terminated) in Lines(text).AsEnumerable().Reverse())
            {
                if (!TryParse(line, out var record))
                {
                    if (terminated)
                    {
                        corrupt++;
                    }

                    continue;
                }

                if (record["sid"] is not JsonValue s || !s.TryGetValue<string>(out var owner) || !string.Equals(owner, sid, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (record["seq"] is not JsonValue q || !q.TryGetValue<long>(out var seq) || (before is { } b && seq >= b) || !seen.Add(seq))
                {
                    continue;
                }

                if (found.Count == limit)
                {
                    more = true;
                    break;
                }

                found.Add(Expose(record));
            }

            if (more)
            {
                break;
            }
        }

        // A rotation that overlapped the read can interleave files: keep the newest first whatever order they were met in.
        found.Sort((x, y) => ((long)y["seq"]!).CompareTo((long)x["seq"]!));
        return new Page(found, more && found.Count > 0 ? (long)found[^1]["seq"]! : null, corrupt);
    }

    /// <summary>Test seam: called with each file's path just before <see cref="ReadOwn"/> reads it.</summary>
    internal Action<string>? ReadFileHook { get; set; }

    private static JsonObject Expose(JsonObject record)
    {
        var copy = new JsonObject();
        foreach (var (name, kind) in Exposed)
        {
            if (record[name] is JsonValue v && v.GetValueKind() == kind)
            {
                copy[name] = v.DeepClone();
            }
        }

        if (record["ids"] is JsonObject ids)
        {
            var kept = new JsonObject();
            foreach (var (key, value) in ids)
            {
                if (value is JsonValue iv && iv.GetValueKind() == JsonValueKind.String)
                {
                    kept[key] = iv.DeepClone();
                }
            }

            copy["ids"] = kept;
        }

        return copy;
    }

    /// <summary>
    /// Opens the file for appending. A file that does not end in a newline (a torn write, a crash mid-line) gets one first, so the
    /// next record can never be glued to the end of a half-written one.
    /// </summary>
    private void Open()
    {
        if (_stream is not null)
        {
            return;
        }

        var stream = new FileStream(Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.WriteThrough);
        try
        {
            if (stream.Length > 0)
            {
                stream.Seek(-1, SeekOrigin.End);
                var last = stream.ReadByte();
                stream.Seek(0, SeekOrigin.End);
                if (last != '\n')
                {
                    stream.WriteByte((byte)'\n');
                    stream.Flush(true);
                }
            }
        }
        catch
        {
            stream.Dispose();
            throw;
        }

        _stream = stream;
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

    /// <summary>
    /// Rotates, and if that cannot be done leaves every file as it was, appends to the current one anyway (the size cap is
    /// exceeded; no record is lost and no gated operation is refused for it), tries again no sooner than a minute later and says
    /// so on the warning channel once a minute.
    /// </summary>
    private void TryRotate(DateTimeOffset now)
    {
        try
        {
            Rotate();
            _nextRotateAttempt = DateTimeOffset.MinValue;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _nextRotateAttempt = now + WarnInterval;
            if (now - _lastRotateWarning >= WarnInterval)
            {
                _lastRotateWarning = now;
                _warn($"WARNING audit file {Path} cannot be rotated ({ex.GetType().Name}: {ex.Message}); it keeps growing past its size limit until rotation works. Nothing was deleted.");
            }
        }
    }

    /// <summary>
    /// Shifts <c>file.(keep-1)</c> to <c>file.keep</c> and so on, then <c>file</c> to <c>file.1</c>. The oldest rotated file is first
    /// renamed aside (not deleted) and is deleted only after the new <c>file.1</c> is in place; any failed step moves everything back.
    /// </summary>
    private void Rotate()
    {
        Interlocked.Increment(ref _rotations);
        try
        {
            RotateCore();
        }
        finally
        {
            Interlocked.Increment(ref _rotations);
        }
    }

    private void RotateCore()
    {
        Close();
        var oldest = Numbered(_keep);
        var aside = oldest + ".drop";
        if (File.Exists(aside))
        {
            // Left by an earlier rotation that finished but could not delete it, or that could not put it back.
            if (File.Exists(oldest))
            {
                File.Delete(aside);
            }
            else
            {
                File.Move(aside, oldest);
            }
        }

        var done = new List<(string From, string To)>();
        var asideDone = false;
        try
        {
            if (File.Exists(oldest))
            {
                File.Move(oldest, aside);
                asideDone = true;
            }

            for (var i = _keep - 1; i >= 1; i--)
            {
                if (File.Exists(Numbered(i)))
                {
                    File.Move(Numbered(i), Numbered(i + 1));
                    done.Add((Numbered(i), Numbered(i + 1)));
                }
            }

            File.Move(Path, Numbered(1));
        }
        catch
        {
            // Undo in reverse so that nothing is lost and nothing stays half-shifted. A failure here leaves the data where it is.
            foreach (var (from, to) in Enumerable.Reverse(done))
            {
                TryMove(to, from);
            }

            if (asideDone)
            {
                TryMove(aside, oldest);
            }

            throw;
        }

        try
        {
            File.Delete(aside);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The history it held is beyond the keep count anyway; the next rotation removes it.
        }
    }

    private string Numbered(int i) => Path + "." + i.ToString(CultureInfo.InvariantCulture);

    private static void TryMove(string from, string to)
    {
        try
        {
            File.Move(from, to);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
