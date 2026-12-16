namespace HyperWard.Core;

/// <summary>
/// The switch and adapter operations with their checks, in the order every caller (the C ABI and the broker) must run
/// them: the tier on the VM, then the request's shape, then the switch policy, then the backend.
/// </summary>
public static class NetworkOperations
{
    /// <summary>Lists the host's virtual switches. Read.</summary>
    public static IReadOnlyList<SwitchInfo> ListSwitches(Policy policy, IHyperVBackend backend)
    {
        policy.Require(Tier.Read, null, "vswitch_list");
        return backend.ListSwitches();
    }

    /// <summary>Makes a virtual switch. Provision, naming no VM, and the type must be one the switch policy allows.</summary>
    public static SwitchInfo CreateSwitch(Policy policy, IHyperVBackend backend, CreateSwitchRequest request)
    {
        policy.Require(Tier.Provision, null, "vswitch_create");
        ProvisionRules.ValidateName(request.Name, "switch");
        var type = request.Type?.ToLowerInvariant();
        if (type is null || !SwitchPolicy.Types.Contains(type))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"A switch type is one of {string.Join(", ", SwitchPolicy.Types)}.");
        }

        policy.Switches.RequireType(type, "vswitch_create");
        if (type == "external")
        {
            // Bridging guests onto a physical network: the operator must have named this adapter, on top of allowing the type.
            if (!SwitchPolicy.IsValidAdapterName(request.Adapter))
            {
                throw new HyperWardException(
                    ErrorCode.InvalidArgument, "An external switch needs \"adapter\": the name of a physical adapter, at most 256 printable characters.");
            }

            policy.Switches.RequireAdapter(request.Adapter!, "vswitch_create");
        }
        else if (request.Adapter is not null)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"A {type} switch binds no physical adapter: leave \"adapter\" out.");
        }

        // One creation at a time: the backend checks that the name is new and that an external adapter is free, then creates, and
        // two creations at once could both pass those checks (a second switch on one adapter), or one's cleanup of a failed
        // creation could remove the switch the other just made under the same name.
        lock (CreateSwitchGate)
        {
            return backend.CreateSwitch(request with { Type = type });
        }
    }

    private static readonly object CreateSwitchGate = new();

    /// <summary>Deletes a virtual switch. Destructive, naming no VM, because it disconnects VMs that may be outside any scope.</summary>
    public static void DeleteSwitch(Policy policy, IHyperVBackend backend, Guid switchId)
    {
        policy.Require(Tier.Destructive, null, "vswitch_delete");
        backend.DeleteSwitch(switchId);
    }

    /// <summary>Lists a VM's adapters, with the guest-reported addresses of each filtered here, whatever the backend returned. Read.</summary>
    public static IReadOnlyList<NicInfo> ListNics(Policy policy, IHyperVBackend backend, Guid vm)
    {
        policy.Require(Tier.Read, vm, "vm_nics");
        return [.. backend.ListNics(vm).Select(n => n with { IpAddresses = GuestAddresses.Filter(n.IpAddresses) })];
    }

    /// <summary>Adds an adapter to a powered-off VM, connected when a switch is named and the switch policy allows it. Provision, on the VM.</summary>
    public static NicInfo AddNic(Policy policy, IHyperVBackend backend, Guid vm, AddNicRequest request)
    {
        policy.Require(Tier.Provision, vm, "vm_nic_add");
        if (request.Name is not null)
        {
            ProvisionRules.ValidateName(request.Name, "adapter");
        }

        // The kind is checked here, so a bad word is refused before the switch policy or the backend is asked anything. Whether the VM's
        // generation allows it is the backend's check, because only the backend reads the VM.
        var kind = NicKinds.Normalize(request.AdapterKind);
        if (request.SwitchId is { } id)
        {
            // A legacy adapter follows the same switch policy as a synthetic one: the adapter kind widens nothing.
            RequireAllowedSwitch(policy, backend, id, "vm_nic_add");
        }

        // A static address is checked and handed on in one form (12 upper-case hex digits), so the backend never parses what a caller typed.
        var mac = request.MacAddress is null ? null : MacAddresses.Normalize(request.MacAddress);
        return backend.AddNic(vm, request with { AdapterKind = kind, MacAddress = mac });
    }

    /// <summary>Connects an adapter to a switch, or disconnects it when the switch is null. Provision, on the VM.</summary>
    public static void ConnectNic(Policy policy, IHyperVBackend backend, Guid vm, string? nicId, Guid? switchId)
    {
        policy.Require(Tier.Provision, vm, "vm_nic_connect");
        RequireNicId(nicId);
        if (switchId is { } id)
        {
            RequireAllowedSwitch(policy, backend, id, "vm_nic_connect");
        }

        backend.ConnectNic(vm, nicId!, switchId);
    }

    /// <summary>Removes an adapter from a powered-off VM. Provision, on the VM.</summary>
    public static void RemoveNic(Policy policy, IHyperVBackend backend, Guid vm, string? nicId)
    {
        policy.Require(Tier.Provision, vm, "vm_nic_remove");
        RequireNicId(nicId);
        backend.RemoveNic(vm, nicId!);
    }

    private static void RequireNicId(string? nicId)
    {
        if (string.IsNullOrWhiteSpace(nicId) || nicId.Length > 300 || nicId.Any(char.IsControl))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "An adapter id is the id from the VM's adapter list.");
        }
    }

    internal static void RequireAllowedSwitch(Policy policy, IHyperVBackend backend, Guid id, string operation)
    {
        var sw = backend.ListSwitches().FirstOrDefault(s => s.Id == id)
            ?? throw new HyperWardException(ErrorCode.NotFound, $"No switch {id}. list_vswitches shows the switches that exist.");
        policy.Switches.Require(sw, operation);
    }
}
