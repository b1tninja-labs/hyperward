namespace HyperWard.Core;

/// <summary>
/// Which virtual switches an adapter may be connected to, and which types a switch may be created as, from
/// HYPERWARD_POLICY_SWITCHES: switch ids and the type words private, internal and external, separated by commas,
/// semicolons or spaces. Unset means "private" only.
/// <para>
/// Unset is not "any switch", unlike the VM scope: the host's Default Switch is internal and NATs guests to the outside,
/// so an unset list that allowed everything would let a provision-tier caller put a guest on the network.
/// A switch whose type the host did not report matches no type word, so only its id can allow it.
/// </para>
/// <para>
/// An external switch bridges guests onto a physical network, so the type word is not enough: the physical adapter it
/// binds must also be listed, as <c>adapter:NAME</c> (the Msvm_ExternalEthernetPort Name; percent-encode a space, comma,
/// semicolon or percent sign inside NAME, as in <c>adapter:Ethernet%202</c>). With no adapter listed, no external switch
/// can be created even when the word <c>external</c> is. Adapters only ever restrict creating an external switch;
/// they never allow connecting to one.
/// </para>
/// </summary>
public sealed class SwitchPolicy
{
    /// <summary>The type words.</summary>
    public static readonly string[] Types = ["private", "internal", "external"];

    private readonly HashSet<string> _types;
    private readonly HashSet<Guid> _ids;
    private readonly HashSet<string> _adapters;

    /// <summary>Creates a policy from type words, switch ids and physical adapter names.</summary>
    public SwitchPolicy(IEnumerable<string> types, IEnumerable<Guid> ids, IEnumerable<string>? adapters = null)
    {
        _types = new(types, StringComparer.OrdinalIgnoreCase);
        _ids = [.. ids];
        _adapters = new(adapters ?? [], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The prefix of an adapter token.</summary>
    public const string AdapterPrefix = "adapter:";

    /// <summary>The default: private switches only.</summary>
    public static SwitchPolicy Default { get; } = new(["private"], []);

    /// <summary>The allowed type words.</summary>
    public IReadOnlySet<string> AllowedTypes => _types;

    /// <summary>The allowed switch ids.</summary>
    public IReadOnlySet<Guid> AllowedIds => _ids;

    /// <summary>The physical adapters an external switch may be bound to (compared case-insensitively).</summary>
    public IReadOnlySet<string> AllowedAdapters => _adapters;

    /// <summary>Parses the list. Null or empty means <see cref="Default"/>.</summary>
    /// <exception cref="HyperWardException">With <see cref="ErrorCode.InvalidArgument"/> for a token that is neither a type word nor an id.</exception>
    public static SwitchPolicy Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Default;
        }

        var types = new List<string>();
        var ids = new List<Guid>();
        var adapters = new List<string>();
        foreach (var token in text.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.StartsWith(AdapterPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string name;
                try
                {
                    name = Uri.UnescapeDataString(token[AdapterPrefix.Length..]);
                }
                catch (UriFormatException)
                {
                    name = string.Empty;
                }

                if (!IsValidAdapterName(name))
                {
                    throw new HyperWardException(
                        ErrorCode.InvalidArgument, $"HYPERWARD_POLICY_SWITCHES: '{token}' is not adapter:NAME with a printable NAME of at most 256 characters (percent-encode a space as %20).");
                }

                adapters.Add(name);
            }
            else if (Types.Contains(token, StringComparer.OrdinalIgnoreCase))
            {
                types.Add(token.ToLowerInvariant());
            }
            else if (Guid.TryParse(token, out var id))
            {
                ids.Add(id);
            }
            else
            {
                throw new HyperWardException(
                    ErrorCode.InvalidArgument, $"HYPERWARD_POLICY_SWITCHES: '{token}' is not a switch id, adapter:NAME or one of {string.Join(", ", Types)}.");
            }
        }

        return new SwitchPolicy(types, ids, adapters);
    }

    /// <summary>Whether a switch may be connected to: its id is listed, or its type is.</summary>
    public bool Allows(SwitchInfo sw) => _ids.Contains(sw.Id) || (sw.Type is { } t && _types.Contains(t));

    /// <summary>Throws <see cref="ErrorCode.PolicyDenied"/> unless <see cref="Allows"/>.</summary>
    public void Require(SwitchInfo sw, string operation)
    {
        if (!Allows(sw))
        {
            throw new HyperWardException(
                ErrorCode.PolicyDenied,
                $"Policy denies {operation}: switch {sw.Id} ({sw.Type ?? "unknown type"}) is not one the policy allows. Only the operator can allow it (HYPERWARD_POLICY_SWITCHES, or \"switches\" in the broker config); use a switch from list_vswitches that the policy allows, such as a private one.");
        }
    }

    /// <summary>Throws <see cref="ErrorCode.PolicyDenied"/> unless a switch may be created as this type.</summary>
    public void RequireType(string type, string operation)
    {
        if (!_types.Contains(type))
        {
            throw new HyperWardException(
                ErrorCode.PolicyDenied, $"Policy denies {operation}: {type} switches are not allowed. Only the operator can allow them (HYPERWARD_POLICY_SWITCHES, or \"switches\" in the broker config); private switches are allowed by default.");
        }
    }

    /// <summary>Whether a physical adapter name is usable: 1 to 256 characters, no control or invisible formatting characters, no edge space.</summary>
    public static bool IsValidAdapterName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 256 && name == name.Trim()
        && !name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);

    /// <summary>Throws <see cref="ErrorCode.PolicyDenied"/> unless the physical adapter is listed. Refuses by default: an empty list allows none.</summary>
    public void RequireAdapter(string adapter, string operation)
    {
        if (!_adapters.Contains(adapter))
        {
            throw new HyperWardException(
                ErrorCode.PolicyDenied,
                $"Policy denies {operation}: physical adapter '{adapter}' is not one the policy allows an external switch to bind. Only the operator can allow it (adapter:NAME in HYPERWARD_POLICY_SWITCHES, or \"switches\" in the broker config); none is allowed by default.");
        }
    }
}
