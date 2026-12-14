using System.Text;
using System.Text.Json.Nodes;
using HyperWard.Core;

namespace HyperWard.Broker;

/// <summary>
/// Which broker operations can be put behind an operator's approval, and what tier each needs. The config's <c>approval</c> list
/// names tiers (<c>operate</c>, <c>provision</c>, <c>destructive</c>) or single operations from this table. Reads and the guest
/// operations cannot be listed: a read changes nothing, and a guest session is a stream of calls that a one-shot approval does
/// not fit.
/// </summary>
public static class ApprovalOps
{
    /// <summary>An operation's tier and whether its request names a VM.</summary>
    public sealed record Spec(Tier Tier, bool NamesVm);

    private static readonly Dictionary<string, Spec> Table = new(StringComparer.Ordinal)
    {
        ["vm_power"] = new(Tier.Operate, true),
        ["create_checkpoint"] = new(Tier.Operate, true),
        ["apply_checkpoint"] = new(Tier.Operate, true),
        ["delete_checkpoint"] = new(Tier.Destructive, true),
        ["delete_vm"] = new(Tier.Destructive, true),
        ["delete_vswitch"] = new(Tier.Destructive, false),
        ["create_vm"] = new(Tier.Provision, false),
        ["create_vhd"] = new(Tier.Provision, false),
        ["attach_vm_disk"] = new(Tier.Provision, true),
        ["detach_vm_disk"] = new(Tier.Provision, true),
        ["add_vm_dvd_drive"] = new(Tier.Provision, true),
        ["insert_vm_dvd"] = new(Tier.Provision, true),
        ["eject_vm_dvd"] = new(Tier.Provision, true),
        ["remove_vm_dvd_drive"] = new(Tier.Provision, true),
        ["modify_vm"] = new(Tier.Provision, true),
        ["set_host_settings"] = new(Tier.Provision, false),
        ["export_vm"] = new(Tier.Provision, true),
        ["import_vm"] = new(Tier.Provision, false),
        ["create_vswitch"] = new(Tier.Provision, false),
        ["add_vm_nic"] = new(Tier.Provision, true),
        ["connect_vm_nic"] = new(Tier.Provision, true),
        ["remove_vm_nic"] = new(Tier.Provision, true),
    };

    /// <summary>The operation's spec, or false if it cannot need approval.</summary>
    public static bool TryGet(string op, out Spec spec) => Table.TryGetValue(op, out spec!);

    /// <summary>Every operation that can need approval, sorted.</summary>
    public static IEnumerable<string> All => Table.Keys.Order(StringComparer.Ordinal);

    /// <summary>The words a config may use: tiers and operations.</summary>
    public const string Known = "operate, provision, destructive, or one operation such as delete_vm or create_vm";

    /// <summary>
    /// Expands one config token (a tier name or an operation) to operations.
    /// </summary>
    /// <exception cref="HyperWardException">With <see cref="ErrorCode.InvalidArgument"/> for anything else, naming the token.</exception>
    public static IEnumerable<string> Expand(string token)
    {
        var text = token.Trim();
        if (Table.ContainsKey(text))
        {
            return [text];
        }

        if (TierNames.TryParse(text, out var tier) && tier is Tier.Operate or Tier.Provision or Tier.Destructive)
        {
            return Table.Where(p => p.Value.Tier == tier).Select(p => p.Key).ToList();
        }

        throw new HyperWardException(ErrorCode.InvalidArgument, $"Broker config: approval '{token}' is not one of: {Known}.");
    }
}

/// <summary>
/// Writes the text an operator reads before approving. It is built by the broker from the request and from what the backend says
/// about the VM, never taken from the agent's own words, and it carries no secrets (none of these requests holds one; a key whose
/// name suggests one is dropped anyway). Names and paths are data: control and bidi characters are escaped and every string is cut.
/// </summary>
public static class ApprovalSummary
{
    // Long enough for a whole path (at most 240 characters) and a whole name; a summary that does not fit is refused, never cut,
    // because an operator who approves text that hides the part of the request that matters has approved nothing they read.
    private const int MaxValueChars = 260;
    private const int MaxChars = 2000;
    private static readonly string[] SecretWords = ["password", "secret", "token", "credential", "key", "data"];

    /// <summary>Builds "op on VM {id} named '{name}': {arguments}".</summary>
    /// <param name="op">The broker operation.</param>
    /// <param name="request">The request as received.</param>
    /// <param name="vmName">The VM's name as the backend reports it now, or null if there is none or it cannot be found.</param>
    public static string Build(string op, JsonObject request, string? vmName)
    {
        var sb = new StringBuilder(op);
        if (request["vm"] is JsonValue vm && vm.TryGetValue<string>(out var vmId))
        {
            sb.Append(" on VM ").Append(Clean(vmId, 40)).Append(" named ").Append(vmName is null ? "(not found)" : "'" + Clean(vmName, 100) + "'");
        }

        var args = new List<string>();
        foreach (var (key, value) in request)
        {
            if (key is "op" or "vm" || IsSecret(key))
            {
                continue;
            }

            args.Add($"{Shown(key, MaxKeyChars)}={Render(value)}");
        }

        if (args.Count > 0)
        {
            sb.Append(": ").Append(string.Join(", ", args));
        }

        var text = sb.ToString();
        return text.Length <= MaxChars ? text : throw TooLong();
    }

    private const int MaxKeyChars = 60;

    private static HyperWardException TooLong() => new(
        ErrorCode.InvalidArgument, "This request is too long for an operator to read in full, so it cannot be put up for approval. Send only the fields the operation takes.");

    /// <summary>Like <see cref="Clean(string, int)"/>, but a string that would have to be cut is refused: what the operator reads must be all of it.</summary>
    private static string Shown(string text, int limit)
    {
        var clean = Clean(text, limit, out var cut);
        return cut ? throw TooLong() : clean;
    }

    private static bool IsSecret(string key) => SecretWords.Any(w => key.Contains(w, StringComparison.OrdinalIgnoreCase));

    private static string Render(JsonNode? node) => node switch
    {
        null => "null",
        JsonValue v when v.TryGetValue<string>(out var s) => "'" + Shown(s, MaxValueChars) + "'",
        JsonObject o => "{" + string.Join(", ", o.Where(p => !IsSecret(p.Key)).Select(p => $"{Shown(p.Key, MaxKeyChars)}={Render(p.Value)}")) + "}",
        JsonArray a => "[" + string.Join(", ", a.Select(Render)) + "]",
        _ => node.ToJsonString(),
    };

    /// <summary>Escapes control, format and separator characters visibly and cuts the string.</summary>
    public static string Clean(string text, int limit) => Clean(text, limit, out _);

    private static string Clean(string text, int limit, out bool cut)
    {
        cut = false;
        var sb = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (sb.Length >= limit)
            {
                sb.Append("...");
                cut = true;
                break;
            }

            var category = Rune.GetUnicodeCategory(rune);
            if (rune.Value == '\'' || rune.Value == '\\' || category is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator
                or System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.OtherNotAssigned
                or System.Globalization.UnicodeCategory.Surrogate)
            {
                sb.Append(rune.Value <= 0xFFFF ? $"\\u{rune.Value:X4}" : $"\\U{rune.Value:X8}");
            }
            else
            {
                sb.Append(rune.ToString());
            }
        }

        return sb.ToString();
    }
}
