using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using HyperWard.Core;

namespace HyperWard.Broker;

/// <summary>Where an approval stands.</summary>
public enum ApprovalState
{
    /// <summary>Waiting for an operator.</summary>
    Pending,

    /// <summary>An operator approved it; the same caller's identical retry runs it once.</summary>
    Approved,

    /// <summary>An operator denied it; the identical request is refused until the entry expires.</summary>
    Denied,
}

/// <summary>What happened to an approval, for the journal (the audit file).</summary>
public enum ApprovalEventKind
{
    /// <summary>A request that needs approval was held.</summary>
    Requested,

    /// <summary>An operator approved it.</summary>
    Approved,

    /// <summary>An operator denied it.</summary>
    Denied,

    /// <summary>It expired unused.</summary>
    Expired,

    /// <summary>The caller's retry used it up and the request runs.</summary>
    Consumed,
}

/// <summary>One held request.</summary>
public sealed class ApprovalEntry
{
    internal ApprovalEntry(string id, string callerSid, string callerName, string op, string requestHash, string summary, IReadOnlyDictionary<string, string> ids, DateTimeOffset createdAt, DateTimeOffset expiresAt)
    {
        Id = id;
        CallerSid = callerSid;
        CallerName = callerName;
        Op = op;
        RequestHash = requestHash;
        Summary = summary;
        Ids = ids;
        CreatedAt = createdAt;
        ExpiresAt = expiresAt;
    }

    /// <summary>The short id the operator types. Made by the broker, never by the caller.</summary>
    public string Id { get; }

    /// <summary>The SID of the caller the approval is bound to.</summary>
    public string CallerSid { get; }

    /// <summary>The caller's account name.</summary>
    public string CallerName { get; }

    /// <summary>The broker operation.</summary>
    public string Op { get; }

    /// <summary>SHA-256 (hex) of the canonical request, so only the identical request uses the approval.</summary>
    public string RequestHash { get; }

    /// <summary>What would run, written by the broker (see <see cref="ApprovalSummary"/>).</summary>
    public string Summary { get; }

    /// <summary>The ids the request named (vm, checkpoint, switch...), for the audit record.</summary>
    public IReadOnlyDictionary<string, string> Ids { get; }

    /// <summary>When the request was first held.</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>When the entry lapses. Moves to approval time plus the lifetime when an operator approves.</summary>
    public DateTimeOffset ExpiresAt { get; internal set; }

    /// <summary>Where it stands.</summary>
    public ApprovalState State { get; internal set; }

    /// <summary>The operator who approved or denied it.</summary>
    public string? DeciderName { get; internal set; }

    /// <summary>The SID of the operator who approved or denied it.</summary>
    public string? DeciderSid { get; internal set; }

    internal ApprovalEntry Copy() => (ApprovalEntry)MemberwiseClone();
}

/// <summary>One journal line the store wants made durable before it changes state.</summary>
public sealed record ApprovalEvent(ApprovalEventKind Kind, ApprovalEntry Entry, string? ApproverName, string? ApproverSid);

/// <summary>What <see cref="ApprovalStore.Gate"/> decided.</summary>
public enum GateKind
{
    /// <summary>An operator approved this exact request for this caller; it has been used up. Run it.</summary>
    Proceed,

    /// <summary>Held, waiting for an operator. Tell the caller the id.</summary>
    Pending,

    /// <summary>An operator denied it.</summary>
    Denied,

    /// <summary>The caller already has the most pending approvals allowed.</summary>
    TooMany,
}

/// <summary>The result of <see cref="ApprovalStore.Gate"/>.</summary>
public readonly record struct GateResult(GateKind Kind, ApprovalEntry? Entry);

/// <summary>What an operator's decision did.</summary>
public enum DecisionKind
{
    /// <summary>Recorded.</summary>
    Done,

    /// <summary>No such id (never issued, expired, or already used).</summary>
    NotFound,

    /// <summary>The entry has already been decided the other way, or approved when it should be pending.</summary>
    WrongState,
}

/// <summary>
/// The broker's pending approvals, in memory. An entry is bound to the caller (by SID) and to a hash of the canonical request, is
/// used at most once, lapses after a lifetime and is capped per caller. Every state change is written to the journal first
/// (in the broker, the audit file) and does not happen if the write fails, so no approval exists that the audit file does not
/// show. The store takes the clock and the journal as parameters so it can be tested without time or files.
/// </summary>
public sealed class ApprovalStore
{
    /// <summary>The default lifetime of an entry: five minutes.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(5);

    /// <summary>The default most live entries (pending, approved or denied) one caller may have.</summary>
    public const int DefaultMaxPerCaller = 5;

    private const string IdAlphabet = "ABCDEFGHJKMNPQRSTVWXYZ23456789";

    private readonly object _gate = new();
    private readonly List<ApprovalEntry> _entries = [];
    private readonly TimeSpan _lifetime;
    private readonly int _maxPerCaller;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<ApprovalEvent, bool> _journal;

    /// <summary>Creates a store.</summary>
    /// <param name="lifetime">How long an entry lives, counted from the request and again from an approval.</param>
    /// <param name="maxPerCaller">The most live entries per caller SID.</param>
    /// <param name="journal">Makes an event durable; false means it could not be, and the change is not made.</param>
    /// <param name="clock">The time source, for tests.</param>
    public ApprovalStore(TimeSpan lifetime, int maxPerCaller, Func<ApprovalEvent, bool> journal, Func<DateTimeOffset>? clock = null)
    {
        _lifetime = lifetime > TimeSpan.Zero ? lifetime : throw new ArgumentOutOfRangeException(nameof(lifetime));
        _maxPerCaller = maxPerCaller > 0 ? maxPerCaller : throw new ArgumentOutOfRangeException(nameof(maxPerCaller));
        _journal = journal;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>The store's current time.</summary>
    public DateTimeOffset Now => _clock();

    /// <summary>The lifetime of an entry.</summary>
    public TimeSpan Lifetime => _lifetime;

    /// <summary>
    /// SHA-256 (hex) of the request with its object keys sorted at every level, so the same request in another key order
    /// hashes the same and any change to any value does not.
    /// </summary>
    public static string HashRequest(JsonObject request) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(request)!.ToJsonString()))).ToLowerInvariant();

    private static JsonNode? Canonical(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Canonical(p.Value)))),
        JsonArray a => new JsonArray(a.Select(Canonical).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };

    /// <summary>
    /// Decides what to do with a request that needs approval. Used up: an approved entry for this caller and this exact request
    /// (<see cref="GateKind.Proceed"/>). Otherwise the identical request already held is returned as it is (pending or denied), and
    /// a new one is held unless the caller is at its cap. Nothing changes if the journal cannot be written.
    /// </summary>
    /// <exception cref="ApprovalJournalException">The journal could not be written.</exception>
    public GateResult Gate(string callerSid, string callerName, string op, string requestHash, Func<string> summary, IReadOnlyDictionary<string, string> ids)
    {
        lock (_gate)
        {
            SweepLocked();
            var existing = _entries.FirstOrDefault(e => string.Equals(e.CallerSid, callerSid, StringComparison.OrdinalIgnoreCase) && e.RequestHash == requestHash);
            if (existing is not null)
            {
                switch (existing.State)
                {
                    case ApprovalState.Approved:
                        Write(new ApprovalEvent(ApprovalEventKind.Consumed, existing, null, null));
                        _entries.Remove(existing);
                        return new GateResult(GateKind.Proceed, existing);
                    case ApprovalState.Denied:
                        return new GateResult(GateKind.Denied, existing);
                    default:
                        return new GateResult(GateKind.Pending, existing);
                }
            }

            if (_entries.Count(e => string.Equals(e.CallerSid, callerSid, StringComparison.OrdinalIgnoreCase)) >= _maxPerCaller)
            {
                return new GateResult(GateKind.TooMany, null);
            }

            var now = _clock();
            var entry = new ApprovalEntry(NewId(), callerSid, callerName, op, requestHash, summary(), ids, now, now + _lifetime);
            Write(new ApprovalEvent(ApprovalEventKind.Requested, entry, null, null));
            _entries.Add(entry);
            return new GateResult(GateKind.Pending, entry);
        }
    }

    /// <summary>Approves a pending entry. The entry then lives a full lifetime from now.</summary>
    /// <exception cref="ApprovalJournalException">The journal could not be written; the entry is unchanged.</exception>
    public DecisionKind Approve(string id, string approverName, string approverSid, out ApprovalEntry? entry)
    {
        lock (_gate)
        {
            SweepLocked();
            entry = Find(id);
            if (entry is null)
            {
                return DecisionKind.NotFound;
            }

            if (entry.State != ApprovalState.Pending)
            {
                return DecisionKind.WrongState;
            }

            Write(new ApprovalEvent(ApprovalEventKind.Approved, entry, approverName, approverSid));
            entry.State = ApprovalState.Approved;
            entry.DeciderName = approverName;
            entry.DeciderSid = approverSid;
            entry.ExpiresAt = _clock() + _lifetime;
            entry = entry.Copy();
            return DecisionKind.Done;
        }
    }

    /// <summary>Denies a pending or approved-but-unused entry. The identical request is then refused until the entry lapses.</summary>
    /// <exception cref="ApprovalJournalException">The journal could not be written; the entry is unchanged.</exception>
    public DecisionKind Deny(string id, string approverName, string approverSid, out ApprovalEntry? entry)
    {
        lock (_gate)
        {
            SweepLocked();
            entry = Find(id);
            if (entry is null)
            {
                return DecisionKind.NotFound;
            }

            if (entry.State == ApprovalState.Denied)
            {
                return DecisionKind.WrongState;
            }

            Write(new ApprovalEvent(ApprovalEventKind.Denied, entry, approverName, approverSid));
            entry.State = ApprovalState.Denied;
            entry.DeciderName = approverName;
            entry.DeciderSid = approverSid;
            entry = entry.Copy();
            return DecisionKind.Done;
        }
    }

    /// <summary>A snapshot of the live entries, oldest first.</summary>
    public IReadOnlyList<ApprovalEntry> Pending()
    {
        lock (_gate)
        {
            SweepLocked();
            return [.. _entries.Select(e => e.Copy())];
        }
    }

    /// <summary>Drops entries that have lapsed, journalling each as expired. Returns how many. A failed write does not keep an entry alive.</summary>
    public int Sweep()
    {
        lock (_gate)
        {
            return SweepLocked();
        }
    }

    private int SweepLocked()
    {
        var now = _clock();
        var lapsed = _entries.Where(e => e.ExpiresAt <= now).ToList();
        foreach (var entry in lapsed)
        {
            // Expiry only ever narrows what can happen, so a journal that is down does not stop it.
            try
            {
                Write(new ApprovalEvent(ApprovalEventKind.Expired, entry, null, null));
            }
            catch (ApprovalJournalException)
            {
            }

            _entries.Remove(entry);
        }

        return lapsed.Count;
    }

    private ApprovalEntry? Find(string id)
    {
        var key = NormalizeId(id);
        return _entries.FirstOrDefault(e => NormalizeId(e.Id) == key);
    }

    /// <summary>Upper-cases an id and drops hyphens and spaces, so "k7qm-2xpd" finds "K7QM-2XPD".</summary>
    public static string NormalizeId(string id) => id.Replace("-", string.Empty).Replace(" ", string.Empty).ToUpperInvariant();

    private void Write(ApprovalEvent e)
    {
        if (!_journal(e))
        {
            throw new ApprovalJournalException();
        }
    }

    private string NewId()
    {
        while (true)
        {
            var chars = new char[9];
            for (var i = 0; i < 9; i++)
            {
                chars[i] = i == 4 ? '-' : IdAlphabet[RandomNumberGenerator.GetInt32(IdAlphabet.Length)];
            }

            var id = new string(chars);
            if (!_entries.Any(e => e.Id == id))
            {
                return id;
            }
        }
    }
}

/// <summary>The approval journal (the audit file) could not be written, so the change was not made.</summary>
public sealed class ApprovalJournalException() : Exception("The audit log cannot be written.");
