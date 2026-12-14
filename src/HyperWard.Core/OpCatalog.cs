using System.Text.Json.Nodes;

namespace HyperWard.Core;

/// <summary>How far an operation has been shown to work.</summary>
public enum OpStatus
{
    /// <summary>Checked on a real host (<c>docs/phase0.md</c>, <c>docs/real-host-verification.md</c>).</summary>
    Verified,

    /// <summary>Implemented, but not (or not in every part) checked on a real host.</summary>
    Written,

    /// <summary>The real backend refuses it with <see cref="ErrorCode.NotImplemented"/>.</summary>
    NotImplemented,
}

/// <summary>
/// One broker operation: the tier it needs (null for none), whether it names a VM (an operation that names none is refused
/// to a caller with a VM scope when its tier is above read), its status, and the parts of it that refuse on the real backend.
/// </summary>
/// <param name="Op">The <c>op</c> name in a request.</param>
/// <param name="Tier">The tier the broker requires, or null when it checks none (it may still need a session the caller owns).</param>
/// <param name="NamesVm">Whether the request carries a <c>vm</c> id.</param>
/// <param name="Status">How far it has been shown to work.</param>
/// <param name="Unimplemented">Features of a written operation that the real backend refuses (empty for most).</param>
public sealed record OpInfo(string Op, Tier? Tier, bool NamesVm, OpStatus Status, params string[] Unimplemented)
{
    /// <summary>
    /// Whether the request may carry <c>expect_state</c>: a VM state (<c>Running</c>, <c>Off</c>, <c>Saved</c>, <c>Paused</c>,
    /// <c>Transitioning</c>) the VM must be in when the broker runs it, or the request is refused with <see cref="ErrorCode.InvalidState"/>
    /// and nothing changes. An operation without it refuses the field.
    /// </summary>
    public bool ExpectState { get; init; }

    /// <summary>
    /// Whether the operation does not end after one reply: <c>subscribe</c> answers once and then pushes event lines on the same
    /// connection until either side closes it.
    /// </summary>
    public bool Streams { get; init; }
}

/// <summary>
/// The one table of the broker's operations. The broker answers only the operations listed here (so one that is missing from the
/// table cannot be reached), the <c>capabilities</c> reply and the C ABI's <c>hw_capabilities</c> are built from it, and the
/// tests compare it with the broker's dispatch and with <c>docs/mcp.md</c>. Change a status here, and nowhere else, when a
/// <c>HYPERWARD_REAL_HYPERV=1</c> run passes.
/// </summary>
public static class OpCatalog
{
    /// <summary>The protocol version of the broker's request and reply shapes. Independent of the C ABI version; bump it when a request or reply changes incompatibly.</summary>
    public const int ProtocolVersion = 1;

    /// <summary>Every operation, in the order <c>docs/gui-design.md</c> lists them.</summary>
    public static IReadOnlyList<OpInfo> All { get; } =
    [
        // The broker's own: they touch no VM, so there is nothing to check on a real host.
        new("whoami", null, false, OpStatus.Written),
        new("capabilities", null, false, OpStatus.Written),
        new("audit_tail", Tier.Read, false, OpStatus.Written),

        // Verified on a real host (docs/phase0.md): list, power, checkpoints.
        new("list_vms", Tier.Read, false, OpStatus.Verified),
        new("vm_power", Tier.Operate, true, OpStatus.Verified) { ExpectState = true },
        new("list_checkpoints", Tier.Read, true, OpStatus.Verified),
        new("create_checkpoint", Tier.Operate, true, OpStatus.Verified) { ExpectState = true },
        new("apply_checkpoint", Tier.Operate, true, OpStatus.Verified) { ExpectState = true },
        new("delete_checkpoint", Tier.Destructive, true, OpStatus.Verified) { ExpectState = true },

        // Pushes VM state changes on the connection after one reply. Broker only (the DLL has no connection to push on).
        new("subscribe", Tier.Read, false, OpStatus.Written) { Streams = true },

        // Provision. Still written: modify_vm (TPM and the secure boot template word were not checked), the host settings,
        // and the switch operations (no external switch has been made on a host).
        new("get_vm_settings", Tier.Read, true, OpStatus.Verified),
        new("get_thumbnail", Tier.Read, true, OpStatus.Verified),

        // Guest integration services, no agent needed. Verified with a Windows guest (docs/real-host-verification.md).
        new("get_guest_info", Tier.Read, true, OpStatus.Verified),
        new("copy_file_to_guest", Tier.GuestExec, true, OpStatus.Verified),

        // Console input over Msvm_Keyboard and Msvm_SyntheticMouse: written from Microsoft's pages, not run on a host. Input can run
        // anything in a logged-in guest, so it needs guest-exec; reading the screen size is inventory.
        new("get_screen_size", Tier.Read, true, OpStatus.Written),
        new("type_text", Tier.GuestExec, true, OpStatus.Written),
        new("press_keys", Tier.GuestExec, true, OpStatus.Written),
        new("press_ctrl_alt_del", Tier.GuestExec, true, OpStatus.Written),
        new("type_scancodes", Tier.GuestExec, true, OpStatus.Written),
        new("move_mouse", Tier.GuestExec, true, OpStatus.Written),
        new("click_mouse", Tier.GuestExec, true, OpStatus.Written),
        new("scroll_mouse", Tier.GuestExec, true, OpStatus.Written),
        new("create_vm", Tier.Provision, false, OpStatus.Verified, "secure_boot_template"),
        new("modify_vm", Tier.Provision, true, OpStatus.Written, "secure_boot_template", "boot_order_generation_2") { ExpectState = true },
        new("get_host_settings", Tier.Read, false, OpStatus.Written),
        new("set_host_settings", Tier.Provision, false, OpStatus.Written),
        new("create_vhd", Tier.Provision, false, OpStatus.Verified),
        new("list_vm_disks", Tier.Read, true, OpStatus.Verified),
        new("attach_vm_disk", Tier.Provision, true, OpStatus.Verified, "read_only") { ExpectState = true },
        new("detach_vm_disk", Tier.Provision, true, OpStatus.Verified) { ExpectState = true },
        new("list_vm_dvd_drives", Tier.Read, true, OpStatus.Verified),
        new("add_vm_dvd_drive", Tier.Provision, true, OpStatus.Verified) { ExpectState = true },
        new("insert_vm_dvd", Tier.Provision, true, OpStatus.Verified) { ExpectState = true },
        new("eject_vm_dvd", Tier.Provision, true, OpStatus.Verified) { ExpectState = true },
        new("remove_vm_dvd_drive", Tier.Provision, true, OpStatus.Verified) { ExpectState = true },
        new("list_vswitches", Tier.Read, false, OpStatus.Written),
        new("create_vswitch", Tier.Provision, false, OpStatus.Written),
        new("delete_vswitch", Tier.Destructive, false, OpStatus.Written),
        new("list_vm_nics", Tier.Read, true, OpStatus.Verified),
        new("add_vm_nic", Tier.Provision, true, OpStatus.Verified) { ExpectState = true },
        new("connect_vm_nic", Tier.Provision, true, OpStatus.Verified) { ExpectState = true },
        new("remove_vm_nic", Tier.Provision, true, OpStatus.Verified) { ExpectState = true },
        new("export_vm", Tier.Provision, true, OpStatus.Verified) { ExpectState = true },
        new("import_vm", Tier.Provision, false, OpStatus.Verified),
        new("delete_vm", Tier.Destructive, true, OpStatus.Verified) { ExpectState = true },

        // Guest operations: the agent was verified on real guests (docs/phase0.md, spike 2). hello, read, resize, kill and close
        // check no tier: they observe a process or end it, and need a session the caller owns.
        new("guest_open", Tier.GuestExec, true, OpStatus.Verified),
        new("guest_hello", null, false, OpStatus.Verified),
        new("guest_start", Tier.GuestExec, false, OpStatus.Verified),
        new("guest_read", null, false, OpStatus.Verified),
        new("guest_write", Tier.GuestExec, false, OpStatus.Verified),
        new("guest_resize", null, false, OpStatus.Verified),
        new("guest_kill", null, false, OpStatus.Verified),
        new("guest_close", null, false, OpStatus.Verified),
    ];

    /// <summary>The entry for an operation name (ordinal), or null if the broker has no such operation.</summary>
    public static OpInfo? Find(string op) => All.FirstOrDefault(o => string.Equals(o.Op, op, StringComparison.Ordinal));

    /// <summary>The stable text of a status: <c>verified</c>, <c>written</c> or <c>not_implemented</c>.</summary>
    public static string StatusName(OpStatus status) => status switch
    {
        OpStatus.Verified => "verified",
        OpStatus.Written => "written",
        OpStatus.NotImplemented => "not_implemented",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    /// <summary>The table as a JSON array of <c>{op, tier, names_vm, status, unimplemented, expect_state, streams}</c>, in table order.</summary>
    public static JsonArray ToJson()
    {
        var array = new JsonArray();
        foreach (var o in All)
        {
            array.Add((JsonNode)new JsonObject
            {
                ["op"] = o.Op,
                ["tier"] = o.Tier is { } t ? TierNames.ToName(t) : null,
                ["names_vm"] = o.NamesVm,
                ["status"] = StatusName(o.Status),
                ["unimplemented"] = new JsonArray(o.Unimplemented.Select(u => (JsonNode)u).ToArray()),
                ["expect_state"] = o.ExpectState,
                ["streams"] = o.Streams,
            });
        }

        return array;
    }

    /// <summary>The <c>capabilities</c> reply: <c>{"protocol_version":N,"ops":[...]}</c>.</summary>
    public static JsonObject ToReply() => new() { ["protocol_version"] = ProtocolVersion, ["ops"] = ToJson() };
}
