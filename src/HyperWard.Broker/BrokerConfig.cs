using System.Text.Json;
using System.Text.Json.Serialization;
using HyperWard.Core;
using HyperWard.Guest;

namespace HyperWard.Broker;

/// <summary>
/// Who may talk to the broker and what each caller may do. Callers are identified by Windows SID
/// (a user or a group); a caller that matches no entry is refused before any request is read.
/// A caller that matches several entries (its user and a group, say) gets the most restrictive combination of all of
/// them (see <see cref="PolicyMerge"/>), so adding a group to a caller's token or reordering the file can never widen what it may do.
/// </summary>
public sealed class BrokerConfig
{
    private readonly List<(string Sid, Policy Policy)> _callers;

    /// <summary>Creates a configuration from ordered (SID, policy) entries.</summary>
    public BrokerConfig(IEnumerable<(string Sid, Policy Policy)> callers, string? vhdkitCli = null, int? vhdkitCliTimeoutMs = null)
    {
        _callers = [.. callers];
        VhdkitCli = vhdkitCli;
        VhdkitCliTimeoutMs = vhdkitCliTimeoutMs;
    }

    /// <summary>The absolute path of the vhdkit-cli executable that reads existing disks' parent chains, or null for none (then <see cref="NoVhdInspector"/> applies).</summary>
    public string? VhdkitCli { get; }

    /// <summary>The wall-clock limit for one inspection, in milliseconds, or null for the default (10 s).</summary>
    public int? VhdkitCliTimeoutMs { get; }

    /// <summary>
    /// The disk inspector this configuration asks for: the config's <c>vhdkit_cli</c>, else HYPERWARD_VHDKIT_CLI, else
    /// <see cref="NoVhdInspector"/>. A setting that is present but unusable gives an inspector that refuses every disk.
    /// </summary>
    public IVhdInspector CreateVhdInspector() =>
        string.IsNullOrWhiteSpace(VhdkitCli)
            ? CliVhdInspector.FromEnvironment()
            : CliVhdInspector.FromSettings(VhdkitCli, VhdkitCliTimeoutMs?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                ?? Environment.GetEnvironmentVariable(CliVhdInspectorOptions.TimeoutVariable));

    /// <summary>The absolute path of the isokit executable that checks an ISO before it is inserted, or null for none (then nothing but the path rules applies).</summary>
    public string? IsokitCli { get; init; }

    /// <summary>The config's <c>isokit_cli_timeout_ms</c>, or null.</summary>
    public int? IsokitCliTimeoutMs { get; init; }

    /// <summary>
    /// The ISO inspector this configuration asks for: the config's <c>isokit_cli</c>, else HYPERWARD_ISOKIT_CLI, else
    /// <see cref="NoIsoInspector"/>. A setting that is present but unusable gives an inspector that refuses every image.
    /// </summary>
    public IIsoInspector CreateIsoInspector() =>
        string.IsNullOrWhiteSpace(IsokitCli)
            ? CliIsoInspector.FromEnvironment()
            : CliIsoInspector.FromSettings(IsokitCli, IsokitCliTimeoutMs?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                ?? Environment.GetEnvironmentVariable(CliIsoInspectorOptions.TimeoutVariable));

    /// <summary>The SIDs that may connect, used to build the pipe's access control list.</summary>
    public IEnumerable<string> Sids => _callers.Select(c => c.Sid);

    /// <summary>The file named by the config's optional <c>audit_file</c>, or null.</summary>
    public string? AuditFile { get; init; }

    /// <summary>The file named by the config's optional <c>ownership_file</c> (which VM or caller each disk file belongs to), or null.</summary>
    public string? OwnershipFile { get; init; }

    /// <summary>The config's <c>audit_min_free_mb</c>: the free space the audit volume must keep, in MiB, or null for the default (16).</summary>
    public int? AuditMinFreeMb { get; init; }

    /// <summary>The config's <c>bad_requests_per_minute</c>: how many unknown-op or malformed requests per caller get a record each minute, or null for the default (<see cref="BadRequestLimiter.DefaultPerMinute"/>).</summary>
    public int? BadRequestsPerMinute { get; init; }

    /// <summary>The most <c>subscribe</c> connections one caller may hold open at once, from <c>max_subscriptions_per_caller</c> (1 to 16, default 2).</summary>
    public int MaxSubscriptionsPerCaller { get; init; } = DefaultMaxSubscriptions;

    /// <summary>The events a subscriber may have queued before it is closed for falling behind (default 256). Not in the config file.</summary>
    public int SubscriberQueueEvents { get; init; } = 256;

    /// <summary>How often the broker polls the backend while anyone is subscribed (default 2 seconds); zero or less means never, for a test that polls by hand. Not in the config file.</summary>
    public TimeSpan EventPollInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The default for <see cref="MaxSubscriptionsPerCaller"/>.</summary>
    public const int DefaultMaxSubscriptions = 2;

    /// <summary>
    /// How long a guest session may go untouched before the broker closes it, which kills its processes; from
    /// <c>guest_idle_timeout_seconds</c> (60 to 3600, default 900). One value for every caller, fixed when the broker starts.
    /// </summary>
    public TimeSpan GuestIdleTimeout { get; init; } = GuestSessionTable.DefaultIdleTimeout;

    /// <summary>The operations each config entry puts behind an operator's approval (see <see cref="ApprovalOps"/>). Empty by default: no approval.</summary>
    public IReadOnlyList<(string Sid, IReadOnlySet<string> Ops)> ApprovalEntries { get; init; } = [];

    /// <summary>How long a held request lives, from the config's <c>approval_ttl_seconds</c> (default 5 minutes).</summary>
    public TimeSpan ApprovalLifetime { get; init; } = ApprovalStore.DefaultLifetime;

    /// <summary>The most live approvals per caller, from <c>approval_max_pending</c>.</summary>
    public int ApprovalMaxPending { get; init; } = ApprovalStore.DefaultMaxPerCaller;

    /// <summary>True if any entry puts anything behind approval, so the broker needs its admin pipe and an audit file.</summary>
    public bool UsesApproval => ApprovalEntries.Any(e => e.Ops.Count > 0);

    /// <summary>
    /// Whether <paramref name="op"/> needs an operator's approval for a caller with these SIDs: yes if any entry the caller
    /// matches lists it. Like every other merge here this only narrows, so a group entry can add approval and never remove it.
    /// </summary>
    public bool NeedsApproval(IReadOnlyCollection<string> callerSids, string op) =>
        ApprovalEntries.Any(e => e.Ops.Contains(op) && callerSids.Contains(e.Sid, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The policy for a caller, given every SID the caller's token carries (user, then groups), or null to refuse. With
    /// several matching entries the result is their intersection, never the first or a union.
    /// </summary>
    public Policy? PolicyFor(IReadOnlyCollection<string> callerSids) => PolicyFor(callerSids, out _);

    /// <summary>Like <see cref="PolicyFor(IReadOnlyCollection{string})"/>, also saying how many entries matched.</summary>
    public Policy? PolicyFor(IReadOnlyCollection<string> callerSids, out int matched)
    {
        Policy? merged = null;
        matched = 0;
        foreach (var (sid, policy) in _callers)
        {
            if (callerSids.Contains(sid, StringComparer.OrdinalIgnoreCase))
            {
                matched++;
                merged = merged is null ? policy : PolicyMerge.Intersect(merged, policy);
            }
        }

        return merged;
    }

    /// <summary>
    /// Parses <c>{"audit_file":"path","audit_min_free_mb":16,"bad_requests_per_minute":60,"callers":[{"sid":"S-1-5-…","tiers":["read"],"vms":["guid"]}]}</c>. An omitted
    /// <c>tiers</c> means read-only; an omitted <c>vms</c> means any VM; an optional <c>limits</c> is the
    /// HYPERWARD_POLICY_LIMITS text ("memory_mb=16384,processors=8,vms=20"); an optional <c>paths</c> is the HYPERWARD_POLICY_PATHS text
    /// (directories separated by ';'), and with none every disk operation is refused; an optional <c>export_paths</c> is the
    /// HYPERWARD_POLICY_EXPORT_PATHS text, and with none export is refused (a root that overlaps <c>paths</c> refuses the file); an optional <c>switches</c> is the
    /// HYPERWARD_POLICY_SWITCHES text (switch ids and the words private, internal, external), and with none only private switches are allowed. an optional <c>trust_existing_disks</c> (true) is HYPERWARD_POLICY_TRUST_EXISTING_DISKS, and without it an existing disk is attached only if this broker made it or a VHD inspector read its parent chain. An optional top-level <c>vhdkit_cli</c> (an absolute path) and <c>vhdkit_cli_timeout_ms</c> configure the disk inspector. An optional per-caller <c>approval</c> lists tiers (operate, provision, destructive) or operations (see <see cref="ApprovalOps"/>) that need an operator's approval; the optional top-level <c>approval_ttl_seconds</c> (10 to 3600, default 300) and <c>approval_max_pending</c> (1 to 100, default 5 per caller) tune it. The optional top-level <c>guest_idle_timeout_seconds</c> (60 to 3600, default 900) is <see cref="GuestIdleTimeout"/>. Anything malformed throws,
    /// so a broken file stops the broker instead of widening or narrowing access by accident.
    /// </summary>
    /// <exception cref="HyperWardException">With <see cref="ErrorCode.InvalidArgument"/>.</exception>
    public static BrokerConfig Parse(string json)
    {
        FileModel? model;
        try
        {
            // A member written twice is last-wins in the serializer, so a later "tiers" or "vms" would silently replace the one a reader sees first.
            using (JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false }))
            {
            }

            model = JsonSerializer.Deserialize(json, BrokerJsonContext.Default.FileModel);
        }
        catch (JsonException ex)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"Broker config is not valid JSON, or names a member twice: {ex.Message}");
        }

        if (model?.Callers is null)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "Broker config needs a \"callers\" array.");
        }

        var callers = new List<(string, Policy)>();
        var approvals = new List<(string, IReadOnlySet<string>)>();
        foreach (var c in model.Callers)
        {
            if (string.IsNullOrWhiteSpace(c.Sid) || !c.Sid.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, $"Broker config: '{c.Sid}' is not a SID.");
            }

            if (c.Vms is { Length: 0 })
            {
                throw new HyperWardException(
                    ErrorCode.InvalidArgument, $"Broker config: '{c.Sid}' has an empty \"vms\" list, which would grant every VM. Name the VMs, or leave the field out.");
            }

            if (c.Vms is not null && c.Vms.Any(v => string.IsNullOrWhiteSpace(v)))
            {
                // A list of one blank entry joins to whitespace, which Policy.Parse reads as "no scope" (any VM): the same widening as an empty list.
                throw new HyperWardException(ErrorCode.InvalidArgument, $"Broker config: '{c.Sid}' has a blank entry in \"vms\", which would grant every VM. Name the VMs, or leave the field out.");
            }

            var policy = Policy.Parse(c.Tiers is null ? null : string.Join(',', c.Tiers), c.Vms is null ? null : string.Join(',', c.Vms), c.Limits, c.Paths, c.Switches, c.TrustExistingDisks is true ? "1" : null, c.ExportPaths, c.CopyPaths);
            callers.Add((c.Sid, policy));
            if (c.Approval is { Length: > 0 })
            {
                approvals.Add((c.Sid, c.Approval.SelectMany(ApprovalOps.Expand).ToHashSet(StringComparer.Ordinal)));
            }
        }

        var ttl = model.ApprovalTtlSeconds ?? (int)ApprovalStore.DefaultLifetime.TotalSeconds;
        if (ttl is < 10 or > 3600)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "Broker config: approval_ttl_seconds must be between 10 and 3600.");
        }

        var maxPending = model.ApprovalMaxPending ?? ApprovalStore.DefaultMaxPerCaller;
        if (maxPending is < 1 or > 100)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "Broker config: approval_max_pending must be between 1 and 100.");
        }

        var maxSubscriptions = model.MaxSubscriptionsPerCaller ?? DefaultMaxSubscriptions;
        if (maxSubscriptions is < 1 or > 16)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "Broker config: max_subscriptions_per_caller must be between 1 and 16.");
        }

        var guestIdle = model.GuestIdleTimeoutSeconds ?? (int)GuestSessionTable.DefaultIdleTimeout.TotalSeconds;
        if (guestIdle is < 60 or > 3600)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "Broker config: guest_idle_timeout_seconds must be between 60 and 3600.");
        }

        return new BrokerConfig(callers, model.VhdkitCli, model.VhdkitCliTimeoutMs) 
        {
            MaxSubscriptionsPerCaller = maxSubscriptions,
            IsokitCli = model.IsokitCli,
            IsokitCliTimeoutMs = model.IsokitCliTimeoutMs,
            AuditFile = string.IsNullOrWhiteSpace(model.AuditFile) ? null : model.AuditFile,
            OwnershipFile = string.IsNullOrWhiteSpace(model.OwnershipFile) ? null : model.OwnershipFile,
            AuditMinFreeMb = model.AuditMinFreeMb is < 0 ? throw new HyperWardException(ErrorCode.InvalidArgument, "Broker config: \"audit_min_free_mb\" cannot be negative.") : model.AuditMinFreeMb,
            BadRequestsPerMinute = model.BadRequestsPerMinute is < 1 ? throw new HyperWardException(ErrorCode.InvalidArgument, "Broker config: \"bad_requests_per_minute\" must be at least 1.") : model.BadRequestsPerMinute,
            ApprovalEntries = approvals,
            ApprovalLifetime = TimeSpan.FromSeconds(ttl),
            ApprovalMaxPending = maxPending,
            GuestIdleTimeout = TimeSpan.FromSeconds(guestIdle),
        };
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record CallerModel(
        [property: JsonPropertyName("sid")] string? Sid,
        [property: JsonPropertyName("tiers")] string[]? Tiers,
        [property: JsonPropertyName("vms")] string[]? Vms,
        [property: JsonPropertyName("limits")] string? Limits = null,
        [property: JsonPropertyName("paths")] string? Paths = null,
        [property: JsonPropertyName("switches")] string? Switches = null,
        [property: JsonPropertyName("trust_existing_disks")] bool? TrustExistingDisks = null,
        [property: JsonPropertyName("export_paths")] string? ExportPaths = null,
        [property: JsonPropertyName("copy_paths")] string? CopyPaths = null,
        [property: JsonPropertyName("approval")] string[]? Approval = null);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record FileModel(
        [property: JsonPropertyName("callers")] CallerModel[]? Callers,
        [property: JsonPropertyName("vhdkit_cli")] string? VhdkitCli = null,
        [property: JsonPropertyName("vhdkit_cli_timeout_ms")] int? VhdkitCliTimeoutMs = null,
        [property: JsonPropertyName("isokit_cli")] string? IsokitCli = null,
        [property: JsonPropertyName("isokit_cli_timeout_ms")] int? IsokitCliTimeoutMs = null,
        [property: JsonPropertyName("audit_file")] string? AuditFile = null,
        [property: JsonPropertyName("ownership_file")] string? OwnershipFile = null,
        [property: JsonPropertyName("audit_min_free_mb")] int? AuditMinFreeMb = null,
        [property: JsonPropertyName("bad_requests_per_minute")] int? BadRequestsPerMinute = null,
        [property: JsonPropertyName("approval_ttl_seconds")] int? ApprovalTtlSeconds = null,
        [property: JsonPropertyName("approval_max_pending")] int? ApprovalMaxPending = null,
        [property: JsonPropertyName("max_subscriptions_per_caller")] int? MaxSubscriptionsPerCaller = null,
        [property: JsonPropertyName("guest_idle_timeout_seconds")] int? GuestIdleTimeoutSeconds = null);
}

[JsonSerializable(typeof(BrokerConfig.FileModel))]
internal sealed partial class BrokerJsonContext : JsonSerializerContext;
