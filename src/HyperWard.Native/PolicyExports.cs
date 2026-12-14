using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using HyperWard.Core;

namespace HyperWard.Native;

/// <summary>The effective policy, as hw_policy_get and hw_policy_restrict return it. Vms is null for "any VM".</summary>
public sealed record PolicyJson(
    List<string> Tiers,
    List<string>? Vms,
    PolicyLimitsJson Limits,
    List<string> Paths,
    List<string> ExportPaths,
    List<string> CopyPaths,
    PolicySwitchesJson Switches,
    bool TrustExistingDisks);

/// <summary>The caps on provision requests, as the broker's whoami reports them.</summary>
public sealed record PolicyLimitsJson(long MemoryMb, int Processors, int Vms, long DiskGb, bool FixedDisks);

/// <summary>The switch types and ids adapters may connect to.</summary>
public sealed record PolicySwitchesJson(List<string> Types, List<string> Ids);

/// <summary>Request for hw_policy_restrict. A null field leaves that part unchanged.</summary>
public sealed record PolicyRestrictRequest(List<string>? Tiers, List<string>? Vms);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(PolicyJson))]
[JsonSerializable(typeof(PolicyLimitsJson))]
[JsonSerializable(typeof(PolicySwitchesJson))]
[JsonSerializable(typeof(PolicyRestrictRequest))]
internal sealed partial class PolicyAbiJson : JsonSerializerContext;

/// <summary>
/// The policy every export checks. It starts from HYPERWARD_POLICY and HYPERWARD_POLICY_VMS when
/// the DLL is first used (default: read-only) and can only be narrowed afterwards, so a host
/// that starts with grants can drop them before it loads code it does not trust, and nothing
/// can climb back up through this API.
/// <para>
/// A malformed configuration fails closed: every call reports the error until it is fixed and
/// the process restarted. Checked on each call: list_vms (read); guest_open, guest_start and
/// guest_write (guest-exec, on the VM); vm_power, checkpoint_create and checkpoint_apply (operate, on the VM); checkpoint_delete (destructive, on the VM); checkpoint_list (read). Not checked: guest_read, guest_resize, guest_kill,
/// guest_close and guest_hello, which cannot start or feed a process, only observe or end one.
    /// vm_create needs provision on no VM, so a VM scope refuses it; vm_get is read.
    /// HYPERWARD_POLICY_LIMITS caps what vm_create may ask for; hw_policy_get reports the caps, the path roots and the switch policy.
/// </para>
/// </summary>
public static unsafe partial class Exports
{
    private static readonly Lock s_policyLock = new();
    private static Policy? s_policy;

    internal static Policy CurrentPolicy()
    {
        lock (s_policyLock)
        {
            // A configuration error throws and leaves s_policy null, so the next call fails the same way.
            return s_policy ??= Policy.FromEnvironment();
        }
    }

    /// <summary>The effective policy as JSON: {"tiers":["read",...],"vms":null|["guid",...],"limits":{"memory_mb","processors","vms","disk_gb","fixed_disks"},"paths":[...],"export_paths":[...],"switches":{"types":[...],"ids":[...]},"trust_existing_disks":bool}. Free with hw_free.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_policy_get", CallConvs = [typeof(CallConvCdecl)])]
    public static int PolicyGet(byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        *outJson = AllocUtf8(JsonSerializer.Serialize(ToJson(CurrentPolicy()), PolicyAbiJson.Default.PolicyJson));
    });

    /// <summary>
    /// Narrows the policy. requestJson: {"tiers":["read"],"vms":["guid"]}; a missing field changes
    /// nothing. Only what both the current policy and the request allow is kept, so it never widens.
    /// The resulting policy is returned in *outJson (free with hw_free).
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_policy_restrict", CallConvs = [typeof(CallConvCdecl)])]
    public static int PolicyRestrict(byte* requestJson, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var text = Marshal.PtrToStringUTF8((nint)requestJson) ?? throw new ArgumentException("requestJson must not be null.");
        var request = JsonSerializer.Deserialize(text, PolicyAbiJson.Default.PolicyRestrictRequest)
            ?? throw new ArgumentException("Empty request.");

        List<Tier>? tiers = null;
        if (request.Tiers is not null)
        {
            tiers = [];
            foreach (var name in request.Tiers)
            {
                tiers.Add(TierNames.TryParse(name, out var tier)
                    ? tier
                    : throw new ArgumentException($"Unknown tier '{name}'. Known tiers: {TierNames.Known}."));
            }
        }

        List<Guid>? vms = null;
        if (request.Vms is not null)
        {
            vms = [];
            foreach (var text2 in request.Vms)
            {
                vms.Add(Guid.TryParse(text2, out var id) ? id : throw new ArgumentException($"'{text2}' is not a VM id."));
            }
        }

        Policy result;
        lock (s_policyLock)
        {
            result = s_policy = (s_policy ??= Policy.FromEnvironment()).Narrow(tiers, vms);
        }

        *outJson = AllocUtf8(JsonSerializer.Serialize(ToJson(result), PolicyAbiJson.Default.PolicyJson));
    });

    /// <summary>
    /// The table of the broker's operations (<see cref="OpCatalog"/>) as JSON: {"protocol_version":N,"ops":[{"op","tier","names_vm","status","unimplemented"}]}.
    /// The same text the broker's <c>capabilities</c> op returns. No policy is checked: it describes what exists, not what the caller may do. Free with hw_free.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_capabilities", CallConvs = [typeof(CallConvCdecl)])]
    public static int Capabilities(byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        *outJson = AllocUtf8(OpCatalog.ToReply().ToJsonString());
    });

    private static PolicyJson ToJson(Policy policy)
    {
        var tiers = policy.Granted.Order().Select(TierNames.ToName).ToList();
        List<string>? vms = policy.VmScope?.Order().Select(id => id.ToString()).ToList();
        var limits = policy.Limits;
        return new PolicyJson(
            tiers,
            vms,
            new PolicyLimitsJson(limits.MemoryMb, limits.Processors, limits.Vms, limits.DiskGb, limits.AllowFixedDisks),
            [.. policy.Paths.Roots],
            [.. policy.ExportPaths.Roots],
            [.. policy.CopyPaths.Roots],
            new PolicySwitchesJson(
                [.. policy.Switches.AllowedTypes.Order(StringComparer.Ordinal)],
                [.. policy.Switches.AllowedIds.Order().Select(i => i.ToString())]),
            policy.TrustExistingDisks);
    }
}
