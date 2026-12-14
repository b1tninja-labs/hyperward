using System.Text.Json.Nodes;
using HyperWard.Core;

namespace HyperWard.Broker.Client;

/// <summary>The caps a caller's policy puts on provisioning.</summary>
/// <param name="MemoryMb">The most memory a VM may be given.</param>
/// <param name="Processors">The most virtual processors a VM may be given.</param>
/// <param name="Vms">The most VMs the host may hold.</param>
/// <param name="DiskGb">The largest virtual disk.</param>
/// <param name="FixedDisks">Whether fixed-size disks are allowed.</param>
public sealed record BrokerLimits(long MemoryMb, int Processors, int Vms, long DiskGb, bool FixedDisks);

/// <summary>The switches a caller's policy allows an adapter to connect to.</summary>
/// <param name="Types">Allowed switch type words.</param>
/// <param name="Ids">Allowed switch ids.</param>
public sealed record BrokerSwitchPolicy(IReadOnlyList<string> Types, IReadOnlyList<Guid> Ids);

/// <summary>The reply of <c>whoami</c>: the caller's whole policy as the broker holds it. It names nothing about other callers or the config file.</summary>
/// <param name="Caller">The caller's account name as the broker sees it.</param>
/// <param name="Server">The account the broker runs as.</param>
/// <param name="Tiers">The tiers granted, as the broker names them (<c>read</c>, <c>operate</c>, <c>provision</c>, <c>guest-exec</c>, <c>destructive</c>).</param>
/// <param name="Vms">The VM scope, or null for no scope (every VM).</param>
/// <param name="Matched">How many config entries merged into this caller's policy.</param>
/// <param name="Limits">Provisioning caps.</param>
/// <param name="Paths">Directories disks may live in.</param>
/// <param name="ExportPaths">Directories exports may be written to.</param>
/// <param name="CopyPaths">Directories host files may be copied into a guest from.</param>
/// <param name="ApprovalOps">Operations this caller's requests are held for an operator's approval.</param>
/// <param name="Switches">The switch policy.</param>
/// <param name="TrustExistingDisks">Whether an existing disk may be attached without a parent-chain check.</param>
/// <param name="VhdInspector">Whether the broker has a reader of existing disks' headers.</param>
/// <param name="BrokerVersion">The broker's version.</param>
/// <param name="ProtocolVersion">The broker's protocol version (<see cref="OpCatalog.ProtocolVersion"/>).</param>
public sealed record WhoAmI(
    string Caller,
    string Server,
    IReadOnlyList<string> Tiers,
    IReadOnlyList<Guid>? Vms,
    int Matched,
    BrokerLimits Limits,
    IReadOnlyList<string> Paths,
    IReadOnlyList<string> ExportPaths,
    IReadOnlyList<string> CopyPaths,
    IReadOnlyList<string> ApprovalOps,
    BrokerSwitchPolicy Switches,
    bool TrustExistingDisks,
    bool VhdInspector,
    string BrokerVersion,
    int ProtocolVersion)
{
    /// <summary>Whether the broker checks an ISO with isokit before inserting it. False from a broker that does not say.</summary>
    public bool IsoInspector { get; init; }

    /// <summary>True when the caller holds the tier.</summary>
    public bool Has(Tier tier) => Tiers.Contains(TierNames.ToName(tier), StringComparer.Ordinal);

    /// <summary>True when the caller's scope covers the VM (no scope covers every VM).</summary>
    public bool InScope(Guid vm) => Vms is null || Vms.Contains(vm);

    internal static WhoAmI Parse(JsonNode? node)
    {
        var o = Wire.Object(node, "whoami");
        var limits = Wire.Object(o["limits"], "limits");
        var switches = Wire.Object(o["switches"], "switches");
        return new WhoAmI(
            Wire.Str(o, "caller"),
            Wire.Str(o, "server"),
            Wire.Strings(o["tiers"]),
            o["vms"] is JsonArray scope ? [.. scope.Select(v => Wire.GuidOf(v, "vms"))] : null,
            Wire.Int(o, "matched"),
            new BrokerLimits(
                Wire.Long(limits, "memory_mb"), Wire.Int(limits, "processors"), Wire.Int(limits, "vms"), Wire.Long(limits, "disk_gb"), Wire.Bool(limits, "fixed_disks")),
            Wire.Strings(o["paths"]),
            Wire.Strings(o["export_paths"]),
            Wire.Strings(o["copy_paths"]),
            Wire.Strings(o["approval_ops"]),
            new BrokerSwitchPolicy(Wire.Strings(switches["types"]), [.. Wire.Strings(switches["ids"]).Select(s => Guid.Parse(s))]),
            Wire.Bool(o, "trust_existing_disks"),
            Wire.Bool(o, "vhd_inspector"),
            Wire.Str(o, "broker_version"),
            Wire.Int(o, "protocol_version"))
        {
            IsoInspector = o["iso_inspector"] is JsonValue iso && iso.TryGetValue<bool>(out var on) && on,
        };
    }
}

/// <summary>One row of the broker's operation table (<c>capabilities</c>).</summary>
/// <param name="Op">The <c>op</c> name.</param>
/// <param name="Tier">The tier it needs, or null for none.</param>
/// <param name="NamesVm">Whether the request carries a VM id.</param>
/// <param name="Status">How far it has been shown to work.</param>
/// <param name="Unimplemented">Features the real backend refuses (empty for most).</param>
public sealed record BrokerOp(string Op, Tier? Tier, bool NamesVm, OpStatus Status, IReadOnlyList<string> Unimplemented);

/// <summary>The reply of <c>capabilities</c>.</summary>
/// <param name="ProtocolVersion">The broker's protocol version.</param>
/// <param name="Ops">Every operation, in the broker's order.</param>
public sealed record BrokerCapabilities(int ProtocolVersion, IReadOnlyList<BrokerOp> Ops)
{
    /// <summary>The row for an operation, or null if the broker has none.</summary>
    public BrokerOp? Find(string op) => Ops.FirstOrDefault(o => string.Equals(o.Op, op, StringComparison.Ordinal));

    internal static BrokerCapabilities Parse(JsonNode? node)
    {
        var o = Wire.Object(node, "capabilities");
        var ops = Wire.Array(o["ops"], "ops").Select(item =>
        {
            var row = Wire.Object(item, "ops");
            Tier? tier = null;
            if (row["tier"] is JsonValue tv && tv.TryGetValue<string>(out var tierName))
            {
                tier = TierNames.TryParse(tierName, out var parsed) ? parsed : throw Wire.Bad($"unknown tier '{tierName}'");
            }

            var status = Wire.Str(row, "status") switch
            {
                "verified" => OpStatus.Verified,
                "written" => OpStatus.Written,
                "not_implemented" => OpStatus.NotImplemented,
                var other => throw Wire.Bad($"unknown status '{other}'"),
            };
            return new BrokerOp(Wire.Str(row, "op"), tier, Wire.Bool(row, "names_vm"), status, Wire.Strings(row["unimplemented"]));
        });
        return new BrokerCapabilities(Wire.Int(o, "protocol_version"), [.. ops]);
    }
}

/// <summary>One of the caller's own audit records. The broker returns no name, tier or message, only ids and the outcome code.</summary>
/// <param name="Ts">UTC time, <c>yyyy-MM-ddTHH:mm:ss.fffZ</c>.</param>
/// <param name="Seq">Position in the audit file; pass the smallest one as <c>before</c> to page back.</param>
/// <param name="Phase"><c>started</c>, <c>outcome</c> or <c>approval</c>.</param>
/// <param name="Rid">The request id that joins a <c>started</c> record to its <c>outcome</c>.</param>
/// <param name="Op">The operation.</param>
/// <param name="Code">The outcome's error code (0 for success), on an <c>outcome</c> record.</param>
/// <param name="Outcome">The code's name, on an <c>outcome</c> record.</param>
/// <param name="ResultId">The id of what the operation made, if any.</param>
/// <param name="Ids">The ids the request named (<c>vm</c>, <c>checkpoint</c>, <c>switch</c>, ...).</param>
public sealed record AuditRecord(
    string? Ts, long Seq, string? Phase, string? Rid, string? Op, int? Code, string? Outcome, string? ResultId, IReadOnlyDictionary<string, string> Ids)
{
    internal static AuditRecord Parse(JsonNode? node)
    {
        var o = Wire.Object(node, "audit record");
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        if (o["ids"] is JsonObject idObject)
        {
            foreach (var (key, value) in idObject)
            {
                if (value is JsonValue v && v.TryGetValue<string>(out var text))
                {
                    ids[key] = text;
                }
            }
        }

        return new AuditRecord(
            Wire.OptStr(o, "ts"),
            o["seq"] is JsonValue q && q.TryGetValue<long>(out var seq) ? seq : 0,
            Wire.OptStr(o, "phase"),
            Wire.OptStr(o, "rid"),
            Wire.OptStr(o, "op"),
            o["code"] is JsonValue c && c.TryGetValue<int>(out var code) ? code : null,
            Wire.OptStr(o, "outcome"),
            Wire.OptStr(o, "result_id"),
            ids);
    }
}

/// <summary>The reply of <c>audit_tail</c>: a page of the caller's own records, newest first.</summary>
/// <param name="Enabled">False when the broker keeps no audit file (the page is then empty).</param>
/// <param name="Records">The records, newest first.</param>
/// <param name="NextBefore">The <c>before</c> value for the next page, or null at the end.</param>
/// <param name="CorruptLines">How many unreadable lines were skipped.</param>
public sealed record AuditPage(bool Enabled, IReadOnlyList<AuditRecord> Records, long? NextBefore, int CorruptLines)
{
    internal static AuditPage Parse(JsonNode? node)
    {
        var o = Wire.Object(node, "audit_tail");
        return new AuditPage(
            Wire.Bool(o, "enabled"),
            [.. Wire.Array(o["records"], "records").Select(AuditRecord.Parse)],
            o["next_before"] is JsonValue n && n.TryGetValue<long>(out var next) ? next : null,
            o["corrupt_lines"] is JsonValue c && c.TryGetValue<int>(out var corrupt) ? corrupt : 0);
    }
}

/// <summary>The agent's greeting for a guest session.</summary>
/// <param name="Agent">The agent's name.</param>
/// <param name="Version">The agent's protocol version.</param>
/// <param name="Os">The guest's operating system.</param>
public sealed record GuestAgentInfo(string Agent, int Version, string Os);

/// <summary>A terminal size for a guest process.</summary>
/// <param name="Cols">Columns.</param>
/// <param name="Rows">Rows.</param>
public sealed record GuestPtySize(short Cols, short Rows);

/// <summary>What a guest process produced.</summary>
public enum BrokerGuestEventKind
{
    /// <summary>Bytes on standard output.</summary>
    Stdout,

    /// <summary>Bytes on standard error.</summary>
    Stderr,

    /// <summary>The process ended.</summary>
    Exit,

    /// <summary>The channel failed.</summary>
    Error,
}

/// <summary>One event from a guest process channel.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="Data">Output bytes for <see cref="BrokerGuestEventKind.Stdout"/> and <see cref="BrokerGuestEventKind.Stderr"/>; guest data, untrusted.</param>
/// <param name="ExitCode">The exit code for <see cref="BrokerGuestEventKind.Exit"/>.</param>
/// <param name="Message">The reason for <see cref="BrokerGuestEventKind.Error"/>.</param>
public sealed record BrokerGuestEvent(BrokerGuestEventKind Kind, byte[] Data, int? ExitCode, string? Message)
{
    internal static BrokerGuestEvent Parse(JsonNode? node)
    {
        var o = Wire.Object(node, "guest_read");
        return Wire.Str(o, "kind") switch
        {
            "stdout" => new BrokerGuestEvent(BrokerGuestEventKind.Stdout, Convert.FromBase64String(Wire.Str(o, "data")), null, null),
            "stderr" => new BrokerGuestEvent(BrokerGuestEventKind.Stderr, Convert.FromBase64String(Wire.Str(o, "data")), null, null),
            "exit" => new BrokerGuestEvent(BrokerGuestEventKind.Exit, [], Wire.Int(o, "exit_code"), null),
            "error" => new BrokerGuestEvent(BrokerGuestEventKind.Error, [], null, Wire.OptStr(o, "message")),
            var other => throw Wire.Bad($"unknown guest event '{other}'"),
        };
    }
}

/// <summary>A request held for an operator's approval, as the admin pipe lists it.</summary>
/// <param name="Id">The id to approve or deny with.</param>
/// <param name="Caller">Who asked.</param>
/// <param name="Sid">The asker's SID.</param>
/// <param name="Op">The operation held.</param>
/// <param name="State"><c>pending</c>, or another state the broker reports.</param>
/// <param name="Summary">One line describing the request.</param>
/// <param name="SecondsLeft">How long the hold lasts.</param>
public sealed record PendingApproval(string Id, string Caller, string Sid, string Op, string State, string Summary, int SecondsLeft)
{
    internal static PendingApproval Parse(JsonNode? node)
    {
        var o = Wire.Object(node, "pending");
        return new PendingApproval(
            Wire.Str(o, "id"), Wire.Str(o, "caller"), Wire.Str(o, "sid"), Wire.Str(o, "op"), Wire.Str(o, "state"), Wire.Str(o, "summary"), Wire.Int(o, "seconds_left"));
    }
}

/// <summary>The broker's answer to an approve or deny.</summary>
/// <param name="Id">The approval id.</param>
/// <param name="State"><c>approved</c> or <c>denied</c>.</param>
/// <param name="Caller">Who asked.</param>
/// <param name="Summary">One line describing the request.</param>
public sealed record ApprovalDecision(string Id, string State, string Caller, string Summary)
{
    internal static ApprovalDecision Parse(JsonNode? node)
    {
        var o = Wire.Object(node, "decision");
        return new ApprovalDecision(Wire.Str(o, "id"), Wire.Str(o, "state"), Wire.Str(o, "caller"), Wire.Str(o, "summary"));
    }
}

/// <summary>Reading fields of a reply. A reply that does not have the shape the broker documents is an internal error, never a crash.</summary>
internal static class Wire
{
    internal static BrokerException Bad(string what) => new(ErrorCode.Internal, $"The broker's reply is malformed: {what}.");

    internal static JsonObject Object(JsonNode? node, string what) => node as JsonObject ?? throw Bad($"{what} is not an object");

    internal static JsonArray Array(JsonNode? node, string what) => node as JsonArray ?? throw Bad($"{what} is not an array");

    internal static string Str(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw Bad($"\"{name}\" is not a string");

    internal static string? OptStr(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    internal static int Int(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<int>(out var i) ? i : throw Bad($"\"{name}\" is not a number");

    internal static long Long(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<long>(out var i) ? i : throw Bad($"\"{name}\" is not a number");

    internal static bool Bool(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : throw Bad($"\"{name}\" is not a boolean");

    internal static IReadOnlyList<string> Strings(JsonNode? node) =>
        node is JsonArray a ? [.. a.Select(i => i is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw Bad("a list holds a non-string"))] : [];

    internal static Guid GuidOf(JsonNode? node, string what) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) && Guid.TryParse(s, out var g) ? g : throw Bad($"{what} holds a bad id");
}
