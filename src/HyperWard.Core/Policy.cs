namespace HyperWard.Core;

/// <summary>The stable text names of tiers, used in configuration, JSON and messages.</summary>
public static class TierNames
{
    /// <summary>The names, for error messages.</summary>
    public const string Known = "read, operate, provision, guest-exec, destructive";

    /// <summary>The stable name: read, operate, provision, guest-exec or destructive.</summary>
    public static string ToName(Tier tier) => tier switch
    {
        Tier.Read => "read",
        Tier.Operate => "operate",
        Tier.Provision => "provision",
        Tier.GuestExec => "guest-exec",
        Tier.Destructive => "destructive",
        _ => throw new ArgumentOutOfRangeException(nameof(tier)),
    };

    /// <summary>Parses a name, ignoring case, hyphens, underscores and spaces ("guest-exec", "GuestExec").</summary>
    public static bool TryParse(string text, out Tier tier)
    {
        var key = text.Replace("-", string.Empty).Replace("_", string.Empty).Replace(" ", string.Empty).ToLowerInvariant();
        switch (key)
        {
            case "read":
                tier = Tier.Read;
                return true;
            case "operate":
                tier = Tier.Operate;
                return true;
            case "provision":
                tier = Tier.Provision;
                return true;
            case "guestexec":
                tier = Tier.GuestExec;
                return true;
            case "destructive":
                tier = Tier.Destructive;
                return true;
            default:
                tier = default;
                return false;
        }
    }
}

/// <summary>
/// What a caller may do: a set of granted tiers and, optionally, the VMs the tiers above
/// <see cref="Tier.Read"/> apply to. Tiers are independent grants, not a ladder: guest-exec
/// does not imply operate. VMs are identified by id, never by name.
/// <para>
/// This is a guard inside one process. It stops an agent that was never granted a tier from
/// using it, by mistake or by prompt injection, but code running in the same process can
/// still read its configuration, so it is not a security boundary. The boundary is the
/// broker (see the README), which holds the Hyper-V rights and checks policy on every call.
/// </para>
/// </summary>
public sealed class Policy
{
    private readonly HashSet<Tier> _tiers;
    private readonly HashSet<Guid>? _vms;

    /// <summary>Creates a policy.</summary>
    /// <param name="granted">The tiers granted.</param>
    /// <param name="vmScope">The VMs that tiers above Read apply to, or null for any VM.</param>
    /// <param name="limits">Caps on provision requests, or null for the built-in defaults.</param>
    /// <param name="paths">Where files may be made or attached, or null for nowhere.</param>
    /// <param name="switches">Which switches adapters may connect to, or null for private ones only.</param>
    /// <param name="trustExistingDisks">Whether an existing disk file in the roots may be attached without its parent chain being read (see <see cref="TrustExistingDisks"/>).</param>
    /// <param name="exportPaths">Where VM exports may be written (and import definitions read besides <paramref name="paths"/>), or null for nowhere: export is refused. These roots may not be inside, contain or equal any of <paramref name="paths"/>.</param>
    /// <param name="copyPaths">Where host files may be copied into a guest from, or null for nowhere: the copy is refused.</param>
    /// <exception cref="HyperWardException">With <see cref="ErrorCode.InvalidArgument"/> if an export root overlaps an attach root or a copy root.</exception>
    public Policy(IEnumerable<Tier> granted, IEnumerable<Guid>? vmScope = null, PolicyLimits? limits = null, PathPolicy? paths = null, SwitchPolicy? switches = null, bool trustExistingDisks = false, PathPolicy? exportPaths = null, PathPolicy? copyPaths = null)
    {
        CopyPaths = copyPaths ?? PathPolicy.NoCopy;
        ExportPaths = exportPaths ?? PathPolicy.NoExport;
        TrustExistingDisks = trustExistingDisks;
        Switches = switches ?? SwitchPolicy.Default;
        Paths = paths ?? PathPolicy.None;
        _tiers = [.. granted];
        _vms = vmScope is null ? null : [.. vmScope];
        Limits = limits ?? PolicyLimits.Default;
        if (ExportPaths.FindOverlap(Paths) is { } overlap)
        {
            throw new HyperWardException(
                ErrorCode.InvalidArgument,
                $"Policy configuration refused: {overlap}. A file exported under an export root could then be attached back, so the two must be disjoint directories.");
        }

        if (ExportPaths.FindOverlap(CopyPaths) is { } copyOverlap)
        {
            throw new HyperWardException(
                ErrorCode.InvalidArgument,
                $"Policy configuration refused: {copyOverlap}. An exported VM could then be copied into a guest, so the two must be disjoint directories.");
        }
    }

    /// <summary>Caps on provision requests. <see cref="Narrow"/> keeps them as they are.</summary>
    public PolicyLimits Limits { get; }

    /// <summary>Which switches adapters may connect to. <see cref="Narrow"/> keeps it as it is.</summary>
    public SwitchPolicy Switches { get; }

    /// <summary>
    /// Whether an existing disk file inside the roots may be attached when no <see cref="IVhdInspector"/> can read it. Off by
    /// default: then only a file this process made itself is attached. On, the operator vouches that every file in the roots is
    /// a standalone disk or has a parent inside them, which nothing here checks. <see cref="Narrow"/> keeps it as it is.
    /// </summary>
    public bool TrustExistingDisks { get; }

    /// <summary>The directories files may be made or attached in. <see cref="Narrow"/> keeps them as they are.</summary>
    public PathPolicy Paths { get; }

    /// <summary>
    /// The directories VM exports may be written in (HYPERWARD_POLICY_EXPORT_PATHS). Never overlaps <see cref="Paths"/>, so an
    /// exported file is outside every directory a disk may be attached from. Import definitions are read from these or from
    /// <see cref="Paths"/>. Unset means export is refused. <see cref="Narrow"/> keeps them as they are.
    /// </summary>
    public PathPolicy ExportPaths { get; }

    /// <summary>
    /// The directories host files may be copied into a guest from (HYPERWARD_POLICY_COPY_PATHS). A list of its own, because
    /// whoever may copy can read every file in them from inside the guest; never overlaps <see cref="ExportPaths"/>, whose
    /// files are whole VMs. Unset means copying is refused. <see cref="Narrow"/> keeps them as they are.
    /// </summary>
    public PathPolicy CopyPaths { get; }

    /// <summary>The default: inventory and status only.</summary>
    public static Policy ReadOnly { get; } = new([Tier.Read]);

    /// <summary>The tiers granted.</summary>
    public IReadOnlySet<Tier> Granted => _tiers;

    /// <summary>The VMs that tiers above Read apply to, or null for any VM.</summary>
    public IReadOnlySet<Guid>? VmScope => _vms;

    /// <summary>
    /// Builds a policy from configuration text. Null or empty tiers mean read-only. Otherwise
    /// the list is exact: "guest-exec" alone does not grant read. Names are separated by commas,
    /// semicolons or spaces. Null or empty vms mean any VM.
    /// </summary>
    /// <exception cref="HyperWardException">With <see cref="ErrorCode.InvalidArgument"/> for an unknown tier or a bad VM id.</exception>
    public static Policy Parse(string? tiers, string? vms, string? limits = null, string? paths = null, string? switches = null, string? trustExistingDisks = null, string? exportPaths = null, string? copyPaths = null)
    {
        var granted = new List<Tier>();
        if (string.IsNullOrWhiteSpace(tiers))
        {
            granted.Add(Tier.Read);
        }
        else
        {
            foreach (var token in Split(tiers))
            {
                if (!TierNames.TryParse(token, out var tier))
                {
                    throw new HyperWardException(
                        ErrorCode.InvalidArgument, $"HYPERWARD_POLICY: unknown tier '{token}'. Known tiers: {TierNames.Known}.");
                }

                granted.Add(tier);
            }
        }

        List<Guid>? scope = null;
        if (!string.IsNullOrWhiteSpace(vms))
        {
            scope = [];
            foreach (var token in Split(vms))
            {
                if (!Guid.TryParse(token, out var id))
                {
                    throw new HyperWardException(ErrorCode.InvalidArgument, $"HYPERWARD_POLICY_VMS: '{token}' is not a VM id.");
                }

                scope.Add(id);
            }
        }

        return new Policy(granted, scope, PolicyLimits.Parse(limits), PathPolicy.Parse(paths), SwitchPolicy.Parse(switches), ParseFlag(trustExistingDisks), PathPolicy.Parse(exportPaths, PathPolicy.ExportSetting), PathPolicy.Parse(copyPaths, PathPolicy.CopySetting));
    }

    private static bool ParseFlag(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return text.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" => true,
            "0" or "false" or "no" => false,
            _ => throw new HyperWardException(ErrorCode.InvalidArgument, $"HYPERWARD_POLICY_TRUST_EXISTING_DISKS: '{text}' is not 1 or 0."),
        };
    }

    /// <summary>Reads HYPERWARD_POLICY (tiers), HYPERWARD_POLICY_VMS (VM ids), HYPERWARD_POLICY_LIMITS, HYPERWARD_POLICY_PATHS, HYPERWARD_POLICY_EXPORT_PATHS, HYPERWARD_POLICY_COPY_PATHS, HYPERWARD_POLICY_SWITCHES and HYPERWARD_POLICY_TRUST_EXISTING_DISKS from the environment.</summary>
    public static Policy FromEnvironment() =>
        Parse(
            Environment.GetEnvironmentVariable("HYPERWARD_POLICY"),
            Environment.GetEnvironmentVariable("HYPERWARD_POLICY_VMS"),
            Environment.GetEnvironmentVariable("HYPERWARD_POLICY_LIMITS"),
            Environment.GetEnvironmentVariable("HYPERWARD_POLICY_PATHS"),
            Environment.GetEnvironmentVariable("HYPERWARD_POLICY_SWITCHES"),
            Environment.GetEnvironmentVariable("HYPERWARD_POLICY_TRUST_EXISTING_DISKS"),
            Environment.GetEnvironmentVariable("HYPERWARD_POLICY_EXPORT_PATHS"),
            Environment.GetEnvironmentVariable("HYPERWARD_POLICY_COPY_PATHS"));

    /// <summary>
    /// Whether <paramref name="tier"/> is allowed. Read is never limited by VM scope. For other tiers
    /// with a VM scope, the operation must name a VM inside it; an operation that names no VM
    /// (such as creating one) is refused, because it cannot be shown to be inside the scope.
    /// </summary>
    public bool Allows(Tier tier, Guid? vmId) => Check(tier, vmId) is null;

    /// <summary>Throws <see cref="ErrorCode.PolicyDenied"/> unless <see cref="Allows"/>.</summary>
    /// <param name="tier">The tier the operation needs.</param>
    /// <param name="vmId">The VM it acts on, or null if it acts on none.</param>
    /// <param name="operation">The operation's name, for the message.</param>
    public void Require(Tier tier, Guid? vmId, string operation)
    {
        if (Check(tier, vmId) is { } reason)
        {
            throw new HyperWardException(ErrorCode.PolicyDenied, $"Policy denies {operation}: {reason} Only the operator can change this (HYPERWARD_POLICY*, or the caller's entry in the broker config).");
        }
    }

    /// <summary>
    /// Returns a policy that keeps only what both this policy and the request allow. It can never
    /// widen: asking for a tier that is not granted drops it. A null argument leaves that part
    /// unchanged. Restricting VMs on a policy with no VM scope sets the scope.
    /// </summary>
    public Policy Narrow(IEnumerable<Tier>? keepTiers, IEnumerable<Guid>? keepVms)
    {
        var tiers = keepTiers is null ? _tiers : _tiers.Intersect(keepTiers);
        IEnumerable<Guid>? vms = _vms;
        if (keepVms is not null)
        {
            var keep = keepVms.ToHashSet();
            vms = _vms is null ? keep : _vms.Intersect(keep);
        }

        return new Policy(tiers, vms, Limits, Paths, Switches, TrustExistingDisks, ExportPaths, CopyPaths);
    }

    private string? Check(Tier tier, Guid? vmId)
    {
        if (!_tiers.Contains(tier))
        {
            return $"the {TierNames.ToName(tier)} tier is not granted.";
        }

        if (tier == Tier.Read || _vms is null)
        {
            return null;
        }

        return vmId is { } id && _vms.Contains(id)
            ? null
            : vmId is null
                ? $"the {TierNames.ToName(tier)} tier is limited to specific VMs and this operation names none."
                : $"VM {vmId} is outside the VMs this policy covers.";
    }

    private static string[] Split(string text) =>
        text.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
