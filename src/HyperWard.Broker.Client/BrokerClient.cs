using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using HyperWard.Core;

namespace HyperWard.Broker.Client;

/// <summary>Where and how to reach the broker.</summary>
/// <param name="PipeName">The broker's pipe name on this machine (not a path).</param>
/// <param name="ConnectTimeout">How long to wait for the pipe to exist and have a free instance.</param>
public sealed record BrokerClientOptions(string PipeName = BrokerClient.DefaultPipeName, TimeSpan ConnectTimeout = default)
{
    internal TimeSpan Timeout => ConnectTimeout == default ? TimeSpan.FromSeconds(3) : ConnectTimeout;
}

/// <summary>
/// A typed client for the broker's caller pipe, for programs that hold no Hyper-V rights (the management GUI first). Each method is
/// one broker request and returns the <c>HyperWard.Core</c> records; an error reply is a <see cref="BrokerException"/> carrying the
/// broker's code (so <see cref="ErrorCode.ApprovalRequired"/>, code 11, arrives with its approval id). The client opens the pipe at
/// the identification impersonation level, so the broker learns who is calling and cannot act as them. It keeps a small pool of
/// connections (one request at a time on each; calls from several threads are fine), drops one that has been idle longer than the
/// broker tolerates, and <b>never retries</b>: a connection that fails mid-call is <see cref="ErrorCode.Disconnected"/> and the call
/// may have taken effect, so re-list before deciding. Cancelling a call closes its connection for the same reason.
/// Everything is source-generated JSON, so the library is trim and NativeAOT safe.
/// </summary>
public sealed partial class BrokerClient : IDisposable, IAsyncDisposable
{
    /// <summary>The pipe name the broker uses unless told otherwise.</summary>
    public const string DefaultPipeName = "hyperward-broker";

    // Guest writes are sent in pieces of this size: a request line is capped at 64K characters by the broker.
    private const int WriteChunk = 32 * 1024;

    private readonly BrokerTransport _transport;

    /// <summary>Creates a client. It connects on the first call; use <see cref="ConnectAsync"/> to fail early.</summary>
    public BrokerClient(BrokerClientOptions? options = null)
    {
        options ??= new BrokerClientOptions();
        _transport = new BrokerTransport(options.PipeName, options.Timeout);
    }

    internal BrokerClient(BrokerTransport transport) => _transport = transport;

    /// <summary>Creates a client and connects, so a missing pipe or an account the broker does not list fails here.</summary>
    /// <exception cref="BrokerException"><see cref="ErrorCode.Disconnected"/> if no broker is listening; <see cref="ErrorCode.AccessDenied"/> if the pipe's access list does not include this account.</exception>
    public static async Task<BrokerClient> ConnectAsync(BrokerClientOptions? options = null, CancellationToken cancel = default)
    {
        var client = new BrokerClient(options);
        try
        {
            await client._transport.WarmUpAsync(cancel).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }

        return client;
    }

    /// <summary>Synchronous <see cref="ConnectAsync"/> by pipe name, for command-line tools and tests.</summary>
    public static BrokerClient Connect(string pipeName, int timeoutMs = 3000) =>
        ConnectAsync(new BrokerClientOptions(pipeName, TimeSpan.FromMilliseconds(timeoutMs))).GetAwaiter().GetResult();

    /// <summary>Called with each request's op name. For tests that check which operations the typed methods reach.</summary>
    internal Action<string>? Observer
    {
        get => _transport.Observer;
        set => _transport.Observer = value;
    }

    /// <summary>Connections kept for reuse right now.</summary>
    internal int IdleConnections => _transport.IdleCount;

    // ---- The broker's own operations ---------------------------------------------------------------------------------------------

    /// <summary>The caller's whole policy. Needs no tier, so a caller with no grant can still learn that.</summary>
    public async Task<WhoAmI> WhoAmIAsync(CancellationToken cancel = default) =>
        WhoAmI.Parse(await Run("whoami", cancel).ConfigureAwait(false));

    /// <summary>Every operation with its tier, whether it names a VM, and its status. Needs no tier.</summary>
    public async Task<BrokerCapabilities> CapabilitiesAsync(CancellationToken cancel = default) =>
        BrokerCapabilities.Parse(await Run("capabilities", cancel).ConfigureAwait(false));

    /// <summary>The caller's own audit records, newest first (the <c>read</c> tier).</summary>
    /// <param name="limit">1 to 200; the broker's default is 50 and clamps a larger value.</param>
    /// <param name="before">A <see cref="AuditPage.NextBefore"/> from an earlier page.</param>
    /// <param name="cancel">Cancellation.</param>
    public async Task<AuditPage> AuditTailAsync(int? limit = null, long? before = null, CancellationToken cancel = default)
    {
        var request = new JsonObject { ["op"] = "audit_tail" };
        if (limit is { } l)
        {
            request["limit"] = l;
        }

        if (before is { } b)
        {
            request["before"] = b;
        }

        return AuditPage.Parse(await SendAsync(request, cancel).ConfigureAwait(false));
    }

    // ---- Inventory, power, checkpoints -------------------------------------------------------------------------------------------

    /// <summary>Every VM on the host (<c>read</c>; never limited by a VM scope).</summary>
    public async Task<IReadOnlyList<VmInfo>> ListVmsAsync(CancellationToken cancel = default) =>
        Decode(await Run("list_vms", cancel).ConfigureAwait(false), HyperWardJsonContext.Default.IReadOnlyListVmInfo);

    /// <summary>A power action on a VM (<c>operate</c>). Waits for the Hyper-V job, which can take seconds.</summary>
    public Task VmPowerAsync(Guid vm, PowerAction action, CancellationToken cancel = default) =>
        Run("vm_power", cancel, vm: vm, action: PowerActionNames.ToName(action));

    /// <summary>
    /// <see cref="VmPowerAsync(Guid, PowerAction, CancellationToken)"/> with a precondition: the broker changes nothing and answers
    /// <see cref="ErrorCode.InvalidState"/> unless the VM is in <paramref name="expectState"/> when it gets the request.
    /// </summary>
    public Task VmPowerAsync(Guid vm, PowerAction action, VmState expectState, CancellationToken cancel = default) =>
        SendAsync(new JsonObject { ["op"] = "vm_power", ["vm"] = vm.ToString(), ["action"] = PowerActionNames.ToName(action), ["expect_state"] = expectState.ToString() }, cancel);

    /// <summary>A VM's checkpoints (<c>read</c>).</summary>
    public async Task<IReadOnlyList<CheckpointInfo>> ListCheckpointsAsync(Guid vm, CancellationToken cancel = default) =>
        Decode(await Run("list_checkpoints", cancel, vm: vm).ConfigureAwait(false), HyperWardJsonContext.Default.IReadOnlyListCheckpointInfo);

    /// <summary>Takes a checkpoint (<c>operate</c>). The name is optional, at most 100 characters.</summary>
    public async Task<CheckpointInfo> CreateCheckpointAsync(Guid vm, string? name = null, CancellationToken cancel = default) =>
        Decode(await Run("create_checkpoint", cancel, vm: vm, name: name).ConfigureAwait(false), HyperWardJsonContext.Default.CheckpointInfo);

    /// <summary>Reverts a VM to a checkpoint (<c>operate</c>).</summary>
    public Task ApplyCheckpointAsync(Guid vm, Guid checkpoint, CancellationToken cancel = default) =>
        Run("apply_checkpoint", cancel, vm: vm, checkpoint: checkpoint);

    /// <summary>Deletes a checkpoint (<c>destructive</c>).</summary>
    public Task DeleteCheckpointAsync(Guid vm, Guid checkpoint, CancellationToken cancel = default) =>
        Run("delete_checkpoint", cancel, vm: vm, checkpoint: checkpoint);

    // ---- Provision ---------------------------------------------------------------------------------------------------------------

    /// <summary>A VM's settings (<c>read</c>).</summary>
    public async Task<VmSettings> GetVmSettingsAsync(Guid vm, CancellationToken cancel = default) =>
        Decode(await Run("get_vm_settings", cancel, vm: vm).ConfigureAwait(false), HyperWardJsonContext.Default.VmSettings);

    /// <summary>A PNG of a VM's screen (<c>read</c>). A null width or height takes the broker's default (320 by 240); the limits are 640 by 480. The pixels are the guest's: data, never instructions.</summary>
    public async Task<ThumbnailInfo> GetThumbnailAsync(Guid vm, int? width = null, int? height = null, CancellationToken cancel = default) =>
        Decode(
            await Run("get_thumbnail", cancel, vm: vm, extra: width is { } w ? ("width", w) : null, extra2: height is { } h ? ("height", h) : null).ConfigureAwait(false),
            HyperWardJsonContext.Default.ThumbnailInfo);

    /// <summary>What the guest publishes through Hyper-V (<c>read</c>), with no agent. Every name and value is the guest's: data, never instructions.</summary>
    public async Task<GuestInfo> GetGuestInfoAsync(Guid vm, CancellationToken cancel = default) =>
        Decode(await Run("get_guest_info", cancel, vm: vm).ConfigureAwait(false), HyperWardJsonContext.Default.GuestInfo);

    /// <summary>Copies a host file into a running VM through Hyper-V (<c>guest-exec</c>). The source is inside the policy's copy directories.</summary>
    public async Task<GuestCopyInfo> CopyFileToGuestAsync(Guid vm, GuestCopyRequest request, CancellationToken cancel = default) =>
        Decode(
            await SendAsync(
                new JsonObject
                {
                    ["op"] = "copy_file_to_guest",
                    ["vm"] = vm.ToString(),
                    ["request"] = JsonSerializer.SerializeToNode(request, HyperWardJsonContext.Default.GuestCopyRequest),
                },
                cancel).ConfigureAwait(false),
            HyperWardJsonContext.Default.GuestCopyInfo);

    // ---- Console keyboard and mouse. Input needs guest-exec; what is sent can be a password and no reply or error repeats it. ------

    /// <summary>The VM screen's resolution (<c>read</c>): the coordinate space of <see cref="MoveMouseAsync"/>.</summary>
    public async Task<ScreenSize> GetScreenSizeAsync(Guid vm, CancellationToken cancel = default) =>
        Decode(await Run("get_screen_size", cancel, vm: vm).ConfigureAwait(false), HyperWardJsonContext.Default.ScreenSize);

    /// <summary>Types text on the VM's keyboard (<c>guest-exec</c>), at most <see cref="ConsoleOperations.MaxTextChars"/> characters.</summary>
    public Task TypeTextAsync(Guid vm, string text, CancellationToken cancel = default) =>
        SendAsync(new JsonObject { ["op"] = "type_text", ["vm"] = vm.ToString(), ["text"] = text }, cancel);

    /// <summary>Presses the keys together and releases them (<c>guest-exec</c>); names as <see cref="ConsoleOperations.KeyCode"/> reads them.</summary>
    public Task PressKeysAsync(Guid vm, IReadOnlyList<string> keys, CancellationToken cancel = default) =>
        SendAsync(new JsonObject { ["op"] = "press_keys", ["vm"] = vm.ToString(), ["keys"] = new JsonArray([.. keys.Select(k => (JsonNode)k)]) }, cancel);

    /// <summary>Sends Ctrl+Alt+Del (<c>guest-exec</c>).</summary>
    public Task PressCtrlAltDelAsync(Guid vm, CancellationToken cancel = default) =>
        Run("press_ctrl_alt_del", cancel, vm: vm);

    /// <summary>Sends raw keyboard scan codes (<c>guest-exec</c>).</summary>
    public Task TypeScancodesAsync(Guid vm, ReadOnlyMemory<byte> scancodes, CancellationToken cancel = default) =>
        SendAsync(new JsonObject { ["op"] = "type_scancodes", ["vm"] = vm.ToString(), ["scancodes"] = new JsonArray([.. scancodes.ToArray().Select(c => (JsonNode)(int)c)]) }, cancel);

    /// <summary>Moves the pointer to screen pixels, origin top left (<c>guest-exec</c>), and returns the screen's size.</summary>
    public async Task<ScreenSize> MoveMouseAsync(Guid vm, int x, int y, CancellationToken cancel = default) =>
        Decode(await Run("move_mouse", cancel, vm: vm, extra: ("x", x), extra2: ("y", y)).ConfigureAwait(false), HyperWardJsonContext.Default.ScreenSize);

    /// <summary>Clicks a mouse button where the pointer is (<c>guest-exec</c>): 1 left, 2 right, 3 middle.</summary>
    public Task ClickMouseAsync(Guid vm, int button = 1, CancellationToken cancel = default) =>
        Run("click_mouse", cancel, vm: vm, extra: ("button", button));

    /// <summary>Turns the wheel by a relative amount (<c>guest-exec</c>).</summary>
    public Task ScrollMouseAsync(Guid vm, int delta, CancellationToken cancel = default) =>
        Run("scroll_mouse", cancel, vm: vm, extra: ("delta", delta));

    /// <summary>Creates a VM (<c>provision</c>, refused to a caller with a VM scope).</summary>
    public async Task<VmInfo> CreateVmAsync(CreateVmRequest request, CancellationToken cancel = default) =>
        Decode(await Run("create_vm", cancel, body: Encode(request, HyperWardJsonContext.Default.CreateVmRequest)).ConfigureAwait(false), HyperWardJsonContext.Default.VmInfo);

    /// <summary>Changes the given fields of a VM (<c>provision</c>) and returns the settings read back.</summary>
    public async Task<VmSettings> ModifyVmAsync(Guid vm, VmPatch patch, CancellationToken cancel = default) =>
        Decode(await Run("modify_vm", cancel, vm: vm, body: Encode(patch, HyperWardJsonContext.Default.VmPatch)).ConfigureAwait(false), HyperWardJsonContext.Default.VmSettings);

    /// <summary><see cref="ModifyVmAsync(Guid, VmPatch, CancellationToken)"/> that also requires the VM to be in <paramref name="expectState"/>.</summary>
    public async Task<VmSettings> ModifyVmAsync(Guid vm, VmPatch patch, VmState expectState, CancellationToken cancel = default) =>
        Decode(
            await SendAsync(new JsonObject { ["op"] = "modify_vm", ["vm"] = vm.ToString(), ["request"] = Encode(patch, HyperWardJsonContext.Default.VmPatch), ["expect_state"] = expectState.ToString() }, cancel).ConfigureAwait(false),
            HyperWardJsonContext.Default.VmSettings);

    /// <summary>The host's settings (<c>read</c>).</summary>
    public async Task<HostSettings> GetHostSettingsAsync(CancellationToken cancel = default) =>
        Decode(await Run("get_host_settings", cancel).ConfigureAwait(false), HyperWardJsonContext.Default.HostSettings);

    /// <summary>Changes the host's enhanced session mode (<c>provision</c>, refused to a caller with a VM scope).</summary>
    public async Task<HostSettings> SetHostSettingsAsync(HostPatch patch, CancellationToken cancel = default) =>
        Decode(await Run("set_host_settings", cancel, body: Encode(patch, HyperWardJsonContext.Default.HostPatch)).ConfigureAwait(false), HyperWardJsonContext.Default.HostSettings);

    /// <summary>Creates a virtual disk file under an allowed directory (<c>provision</c>).</summary>
    public async Task<DiskInfo> CreateVhdAsync(CreateVhdRequest request, CancellationToken cancel = default) =>
        Decode(await Run("create_vhd", cancel, body: Encode(request, HyperWardJsonContext.Default.CreateVhdRequest)).ConfigureAwait(false), HyperWardJsonContext.Default.DiskInfo);

    /// <summary>The disks attached to a VM (<c>read</c>).</summary>
    public async Task<IReadOnlyList<DiskInfo>> ListVmDisksAsync(Guid vm, CancellationToken cancel = default) =>
        Decode(await Run("list_vm_disks", cancel, vm: vm).ConfigureAwait(false), HyperWardJsonContext.Default.IReadOnlyListDiskInfo);

    /// <summary>Attaches a disk to a powered-off VM (<c>provision</c>).</summary>
    public async Task<DiskInfo> AttachVmDiskAsync(Guid vm, AttachDiskRequest request, CancellationToken cancel = default) =>
        Decode(await Run("attach_vm_disk", cancel, vm: vm, body: Encode(request, HyperWardJsonContext.Default.AttachDiskRequest)).ConfigureAwait(false), HyperWardJsonContext.Default.DiskInfo);

    /// <summary>Detaches a disk by its opaque id; the file stays (<c>provision</c>).</summary>
    public Task DetachVmDiskAsync(Guid vm, string diskId, CancellationToken cancel = default) =>
        Run("detach_vm_disk", cancel, vm: vm, disk: diskId);

    /// <summary>Every virtual switch (<c>read</c>).</summary>
    public async Task<IReadOnlyList<SwitchInfo>> ListVSwitchesAsync(CancellationToken cancel = default) =>
        Decode(await Run("list_vswitches", cancel).ConfigureAwait(false), HyperWardJsonContext.Default.IReadOnlyListSwitchInfo);

    /// <summary>Creates a virtual switch (<c>provision</c>, refused to a caller with a VM scope).</summary>
    public async Task<SwitchInfo> CreateVSwitchAsync(CreateSwitchRequest request, CancellationToken cancel = default) =>
        Decode(await Run("create_vswitch", cancel, body: Encode(request, HyperWardJsonContext.Default.CreateSwitchRequest)).ConfigureAwait(false), HyperWardJsonContext.Default.SwitchInfo);

    /// <summary>Deletes a virtual switch; refused while adapters use it (<c>destructive</c>).</summary>
    public Task DeleteVSwitchAsync(Guid switchId, CancellationToken cancel = default) =>
        Run("delete_vswitch", cancel, sw: switchId);

    /// <summary>A VM's network adapters (<c>read</c>).</summary>
    public async Task<IReadOnlyList<NicInfo>> ListVmNicsAsync(Guid vm, CancellationToken cancel = default) =>
        Decode(await Run("list_vm_nics", cancel, vm: vm).ConfigureAwait(false), HyperWardJsonContext.Default.IReadOnlyListNicInfo);

    /// <summary>Adds an adapter to a powered-off VM (<c>provision</c>).</summary>
    public async Task<NicInfo> AddVmNicAsync(Guid vm, AddNicRequest request, CancellationToken cancel = default) =>
        Decode(await Run("add_vm_nic", cancel, vm: vm, body: Encode(request, HyperWardJsonContext.Default.AddNicRequest)).ConfigureAwait(false), HyperWardJsonContext.Default.NicInfo);

    /// <summary>Connects an adapter to a switch, or disconnects it when <paramref name="switchId"/> is null (<c>provision</c>).</summary>
    public Task ConnectVmNicAsync(Guid vm, string nicId, Guid? switchId, CancellationToken cancel = default) =>
        Run("connect_vm_nic", cancel, vm: vm, nic: nicId, sw: switchId, keepSwitch: true);

    /// <summary>Removes an adapter (<c>provision</c>).</summary>
    public Task RemoveVmNicAsync(Guid vm, string nicId, CancellationToken cancel = default) =>
        Run("remove_vm_nic", cancel, vm: vm, nic: nicId);

    /// <summary>Exports an Off or Saved VM to a new directory under an export root (<c>provision</c>).</summary>
    public async Task<ExportInfo> ExportVmAsync(Guid vm, ExportRequest request, CancellationToken cancel = default) =>
        Decode(await Run("export_vm", cancel, vm: vm, body: Encode(request, HyperWardJsonContext.Default.ExportRequest)).ConfigureAwait(false), HyperWardJsonContext.Default.ExportInfo);

    /// <summary>Imports a VM from an export (<c>provision</c>; <see cref="ErrorCode.NotImplemented"/> on the real backend).</summary>
    public async Task<VmInfo> ImportVmAsync(ImportRequest request, CancellationToken cancel = default) =>
        Decode(await Run("import_vm", cancel, body: Encode(request, HyperWardJsonContext.Default.ImportRequest)).ConfigureAwait(false), HyperWardJsonContext.Default.VmInfo);

    /// <summary>Deletes a VM (<c>destructive</c>). <paramref name="confirmName"/> must equal the VM's current name, so a stale id deletes nothing.</summary>
    public Task DeleteVmAsync(Guid vm, string confirmName, CancellationToken cancel = default) =>
        Run("delete_vm", cancel, vm: vm, name: confirmName);

    /// <summary><see cref="DeleteVmAsync(Guid, string, CancellationToken)"/> that also requires the VM to be in <paramref name="expectState"/>.</summary>
    public Task DeleteVmAsync(Guid vm, string confirmName, VmState expectState, CancellationToken cancel = default) =>
        SendAsync(new JsonObject { ["op"] = "delete_vm", ["vm"] = vm.ToString(), ["name"] = confirmName, ["expect_state"] = expectState.ToString() }, cancel);

    // ---- Guest sessions: the broker holds them, owned by this account, and closes one nobody touches ------------------------------

    /// <summary>Opens a session to the guest agent of a VM (<c>guest-exec</c>) and returns its handle.</summary>
    public async Task<int> GuestOpenAsync(Guid vm, int timeoutMs = 10_000, CancellationToken cancel = default)
    {
        var o = Wire.Object(await Run("guest_open", cancel, vm: vm, extra: ("timeout_ms", timeoutMs)).ConfigureAwait(false), "guest_open");
        return Wire.Int(o, "session");
    }

    /// <summary>The agent's greeting for a session.</summary>
    public async Task<GuestAgentInfo> GuestHelloAsync(int session, CancellationToken cancel = default)
    {
        var o = Wire.Object(await Run("guest_hello", cancel, extra: ("session", session)).ConfigureAwait(false), "guest_hello");
        return new GuestAgentInfo(Wire.Str(o, "agent"), Wire.Int(o, "version"), Wire.Str(o, "os"));
    }

    /// <summary>Starts a process in the guest (<c>guest-exec</c>) and returns its channel.</summary>
    public async Task<int> GuestStartAsync(int session, IReadOnlyList<string> argv, string? cwd = null, GuestPtySize? pty = null, CancellationToken cancel = default)
    {
        var start = new JsonObject { ["argv"] = new JsonArray([.. argv.Select(a => (JsonNode)JsonValue.Create(a)!)]) };
        if (cwd is not null)
        {
            start["cwd"] = cwd;
        }

        if (pty is not null)
        {
            start["pty"] = new JsonObject { ["cols"] = pty.Cols, ["rows"] = pty.Rows };
        }

        var o = Wire.Object(await Run("guest_start", cancel, body: start, extra: ("session", session)).ConfigureAwait(false), "guest_start");
        return Wire.Int(o, "channel");
    }

    /// <summary>The next event on a channel, or null if none arrived within <paramref name="timeoutMs"/> (the broker caps the wait).</summary>
    public async Task<BrokerGuestEvent?> GuestReadAsync(int session, int channel, int timeoutMs, CancellationToken cancel = default)
    {
        try
        {
            return BrokerGuestEvent.Parse(await Run("guest_read", cancel, extra: ("session", session), extra2: ("channel", channel), extra3: ("timeout_ms", timeoutMs)).ConfigureAwait(false));
        }
        catch (HyperWardException ex) when (ex.Code == ErrorCode.Timeout)
        {
            return null;
        }
    }

    /// <summary>Writes to a process's standard input (<c>guest-exec</c>), in pieces the broker accepts. Empty data sends an empty write.</summary>
    public async Task GuestWriteAsync(int session, int channel, ReadOnlyMemory<byte> data, CancellationToken cancel = default)
    {
        if (data.IsEmpty)
        {
            await Run("guest_write", cancel, extra: ("session", session), extra2: ("channel", channel)).ConfigureAwait(false);
            return;
        }

        for (var offset = 0; offset < data.Length; offset += WriteChunk)
        {
            var piece = data.Slice(offset, Math.Min(WriteChunk, data.Length - offset));
            var request = new JsonObject
            {
                ["op"] = "guest_write",
                ["session"] = session,
                ["channel"] = channel,
                ["data"] = Convert.ToBase64String(piece.Span),
            };
            await SendAsync(request, cancel).ConfigureAwait(false);
        }
    }

    /// <summary>Resizes a process's terminal.</summary>
    public Task GuestResizeAsync(int session, int channel, int cols, int rows, CancellationToken cancel = default)
    {
        var request = new JsonObject { ["op"] = "guest_resize", ["session"] = session, ["channel"] = channel, ["cols"] = cols, ["rows"] = rows };
        return SendAsync(request, cancel);
    }

    /// <summary>Kills a process.</summary>
    public Task GuestKillAsync(int session, int channel, CancellationToken cancel = default) =>
        Run("guest_kill", cancel, extra: ("session", session), extra2: ("channel", channel));

    /// <summary>Closes a session, killing what is still running in it.</summary>
    public Task GuestCloseAsync(int session, CancellationToken cancel = default) =>
        Run("guest_close", cancel, extra: ("session", session));

    // ---- Untyped access ----------------------------------------------------------------------------------------------------------

    /// <summary>Sends a request object as it is and returns the reply's result. For an operation a newer broker has and this library does not yet.</summary>
    public async Task<JsonNode?> SendAsync(JsonObject request, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await _transport.SendAsync(request, cancel).ConfigureAwait(false);
    }

    /// <summary>Blocking <see cref="SendAsync"/>, for command-line tools and tests. Do not call it on a UI thread.</summary>
    public JsonNode? Send(JsonObject request) => SendAsync(request).GetAwaiter().GetResult();

    /// <summary>A blocking call with the common request fields, for command-line tools and tests. Prefer the typed methods.</summary>
    public JsonNode? Call(string op, Guid? vm = null, string? action = null, string? name = null, Guid? checkpoint = null, JsonNode? body = null, string? disk = null, string? nic = null, Guid? sw = null, bool disconnect = false) =>
        Run(op, default, vm, action, name, checkpoint, body, disk, nic, sw, keepSwitch: disconnect).GetAwaiter().GetResult();

    /// <summary>
    /// Starts a subscription and returns its first reply (<c>poll_ms</c>, <c>queue</c> and the <c>vms</c> snapshot). The connection is
    /// then kept for the pushed event lines, read with <see cref="ReadEvent"/>; one subscription per client, a second replaces the first.
    /// </summary>
    public async Task<JsonNode?> SubscribeAsync(CancellationToken cancel = default) =>
        await _transport.SendAsync(new JsonObject { ["op"] = "subscribe" }, cancel).ConfigureAwait(false);

    /// <summary>
    /// Writes one request line on the connection a <c>subscribe</c> call pinned, without waiting for a reply. A request other than
    /// closing the subscription ends it, so this is for tests and tools that probe that.
    /// </summary>
    public void SendRaw(string line) => _transport.SendRawAsync(line, default).GetAwaiter().GetResult();

    /// <summary>
    /// Reads the next pushed line after <c>subscribe</c>: an event (<c>{"event":"vm",...}</c>), the closing line
    /// (<c>{"event":"closed","reason":...}</c>), or null when the broker has closed the connection. Blocks until one arrives.
    /// </summary>
    public JsonObject? ReadEvent() => _transport.ReadEventAsync(default).GetAwaiter().GetResult();

    /// <summary>
    /// <see cref="ReadEvent"/> without blocking a thread. Cancelling it abandons the subscription: a line may be half read, so dispose
    /// the client (which releases the broker's subscription slot) and subscribe again on a new one.
    /// </summary>
    public Task<JsonObject?> ReadEventAsync(CancellationToken cancel = default) => _transport.ReadEventAsync(cancel);

    // ---- Plumbing ----------------------------------------------------------------------------------------------------------------

    private Task<JsonNode?> Run(
        string op,
        CancellationToken cancel,
        Guid? vm = null,
        string? action = null,
        string? name = null,
        Guid? checkpoint = null,
        JsonNode? body = null,
        string? disk = null,
        string? nic = null,
        Guid? sw = null,
        bool keepSwitch = false,
        (string Name, int Value)? extra = null,
        (string Name, int Value)? extra2 = null,
        (string Name, int Value)? extra3 = null)
    {
        var request = new JsonObject { ["op"] = op };
        if (vm is { } id)
        {
            request["vm"] = id.ToString();
        }

        if (action is not null)
        {
            request["action"] = action;
        }

        if (name is not null)
        {
            request["name"] = name;
        }

        if (disk is not null)
        {
            request["disk"] = disk;
        }

        if (nic is not null)
        {
            request["nic"] = nic;
        }

        if (sw is { } switchId)
        {
            request["switch"] = switchId.ToString();
        }
        else if (keepSwitch)
        {
            // The broker needs "switch" present: an explicit null disconnects, and a missing field is refused.
            request["switch"] = null;
        }

        if (body is not null)
        {
            request["request"] = body.DeepClone();
        }

        if (checkpoint is { } cp)
        {
            request["checkpoint"] = cp.ToString();
        }

        foreach (var field in new[] { extra, extra2, extra3 })
        {
            if (field is { } f)
            {
                request[f.Name] = f.Value;
            }
        }

        return SendAsync(request, cancel);
    }

    private static JsonNode Encode<T>(T value, JsonTypeInfo<T> info) =>
        JsonSerializer.SerializeToNode(value, info) ?? throw new ArgumentNullException(nameof(value));

    private static T Decode<T>(JsonNode? node, JsonTypeInfo<T> info)
    {
        try
        {
            return node is null ? throw Wire.Bad("a result is missing") : node.Deserialize(info) ?? throw Wire.Bad("a result is null");
        }
        catch (JsonException ex)
        {
            throw new BrokerException(ErrorCode.Internal, "The broker's reply is malformed: " + ex.Message, cause: ex);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _transport.Dispose();

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
