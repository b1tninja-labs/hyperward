namespace HyperWard.Core;

/// <summary>
/// The operations a Hyper-V backend provides. Phase 0 covers inventory and power; later phases
/// add checkpoints, provisioning and guest sessions. A backend does no policy checking: callers
/// (the C ABI and the broker) check the policy first.
/// </summary>
public interface IHyperVBackend
{
    /// <summary>Lists VMs on the local host.</summary>
    IReadOnlyList<VmInfo> ListVms();

    /// <summary>
    /// Performs a power action on a VM and waits for it to finish. Does nothing about the VM's
    /// state beyond what Hyper-V does: an action that does not fit the current state fails.
    /// </summary>
    /// <exception cref="HyperWardException">
    /// <see cref="ErrorCode.NotFound"/>, <see cref="ErrorCode.InvalidState"/>, <see cref="ErrorCode.Timeout"/>,
    /// <see cref="ErrorCode.AccessDenied"/> or <see cref="ErrorCode.BackendFailure"/>.
    /// </exception>
    void SetPower(Guid vmId, PowerAction action);

    /// <summary>Lists a VM's checkpoints, oldest first.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/> for an unknown VM.</exception>
    IReadOnlyList<CheckpointInfo> ListCheckpoints(Guid vmId);

    /// <summary>Takes a checkpoint of a VM and returns it. A null name leaves Hyper-V's default.</summary>
    CheckpointInfo CreateCheckpoint(Guid vmId, string? name);

    /// <summary>Reverts a VM to one of its checkpoints. The VM's current state is lost unless it was checkpointed.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/> if the VM has no such checkpoint.</exception>
    void ApplyCheckpoint(Guid vmId, Guid checkpointId);

    /// <summary>Deletes one checkpoint of a VM. Its changes are merged into the checkpoint after it, or into the VM.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/> if the VM has no such checkpoint.</exception>
    void DeleteCheckpoint(Guid vmId, Guid checkpointId);

    /// <summary>
    /// Creates a VM from an already validated request and returns it. Refuses a name another VM has,
    /// as a best-effort check (it is racy, so it is not a security property). If anything fails after
    /// the VM exists, the backend removes what it made before it reports the failure.
    /// </summary>
    /// <exception cref="HyperWardException">
    /// <see cref="ErrorCode.AlreadyExists"/>, <see cref="ErrorCode.AccessDenied"/>, <see cref="ErrorCode.Timeout"/> or <see cref="ErrorCode.BackendFailure"/>.
    /// </exception>
    VmInfo CreateVm(CreateVmRequest request);

    /// <summary>Reads one VM's settings back from the host.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/> for an unknown VM.</exception>
    VmSettings GetVmSettings(Guid vmId);

    /// <summary>
    /// Changes the fields the patch names (already validated against the policy's caps) and returns the settings read back.
    /// Memory, processors and secure boot need the VM off, otherwise <see cref="ErrorCode.InvalidState"/>. Secure boot on a
    /// generation 1 VM is <see cref="ErrorCode.InvalidArgument"/>. The same holds for <c>NetworkBootProtocol</c> (generation 2 only,
    /// VM off) and <c>BootOrder</c> (generation 1 only, VM off; a generation 2 VM is <see cref="ErrorCode.NotImplemented"/>). A
    /// <c>BootOrder</c> that reaches the backend is already complete: four distinct device words, merged by the caller with the
    /// current order, so the backend writes it as given and refuses anything else with <see cref="ErrorCode.InvalidArgument"/>.
    /// </summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/>, <see cref="ErrorCode.InvalidState"/>, <see cref="ErrorCode.InvalidArgument"/>, <see cref="ErrorCode.AccessDenied"/> or <see cref="ErrorCode.BackendFailure"/>.</exception>
    VmSettings ModifyVm(Guid vmId, VmPatch patch);

    /// <summary>
    /// Deletes a VM that is Off or Saved, with its configuration, checkpoints and adapters. Its disk files stay. The caller has
    /// checked the tier, the confirmation name and the state; the backend rechecks the state because it can change between.
    /// </summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/>, <see cref="ErrorCode.InvalidState"/>, <see cref="ErrorCode.AccessDenied"/>, <see cref="ErrorCode.Timeout"/> or <see cref="ErrorCode.BackendFailure"/>.</exception>
    void DeleteVm(Guid vmId);

    /// <summary>Reads the host's settings.</summary>
    HostSettings GetHostSettings();

    /// <summary>Changes the host's enhanced session mode and returns the settings read back.</summary>
    HostSettings SetHostSettings(HostPatch patch);

    /// <summary>
    /// Makes a virtual disk file. The caller has already checked the path against the policy's directories and that
    /// the file does not exist, and passes the canonical path. The backend does not check policy.
    /// </summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.AlreadyExists"/>, <see cref="ErrorCode.AccessDenied"/>, <see cref="ErrorCode.Timeout"/> or <see cref="ErrorCode.BackendFailure"/>.</exception>
    DiskInfo CreateVhd(CreateVhdRequest request);

    /// <summary>Lists the virtual disks attached to a VM.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/> for an unknown VM.</exception>
    IReadOnlyList<DiskInfo> ListDisks(Guid vmId);

    /// <summary>
    /// Attaches a disk to a powered-off VM, making the file first when the request says so. The path is already
    /// checked and canonical. A VM that is not off is <see cref="ErrorCode.InvalidState"/>.
    /// </summary>
    DiskInfo AttachDisk(Guid vmId, AttachDiskRequest request);

    /// <summary>Detaches one disk from a powered-off VM. The file stays where it is.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/> if the VM has no such disk.</exception>
    void DetachDisk(Guid vmId, string diskId);

    /// <summary>Lists a VM's virtual DVD drives.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/> for an unknown VM.</exception>
    IReadOnlyList<DvdDriveInfo> ListDvdDrives(Guid vmId);

    /// <summary>Adds an empty DVD drive to a powered-off VM. A VM that is not off is <see cref="ErrorCode.InvalidState"/>.</summary>
    DvdDriveInfo AddDvdDrive(Guid vmId, AddDvdDriveRequest request);

    /// <summary>
    /// Puts a file into an empty DVD drive of a powered-off VM. The path is already checked and canonical. A drive that holds
    /// something is <see cref="ErrorCode.InvalidState"/>.
    /// </summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/> if the VM has no such drive.</exception>
    DvdDriveInfo InsertDvd(Guid vmId, string driveId, string isoPath);

    /// <summary>Empties a DVD drive of a powered-off VM. The file stays. An empty drive is <see cref="ErrorCode.InvalidState"/>.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/> if the VM has no such drive.</exception>
    DvdDriveInfo EjectDvd(Guid vmId, string driveId);

    /// <summary>Removes a DVD drive, and what is in it, from a powered-off VM. The file stays.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/> if the VM has no such drive.</exception>
    void RemoveDvdDrive(Guid vmId, string driveId);

    /// <summary>
    /// Exports a VM to a directory the caller has already checked and found absent. The VM must be Off or Saved, otherwise
    /// <see cref="ErrorCode.InvalidState"/>. The backend does not check policy.
    /// </summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/>, <see cref="ErrorCode.InvalidState"/>, <see cref="ErrorCode.AlreadyExists"/>, <see cref="ErrorCode.Timeout"/> or <see cref="ErrorCode.BackendFailure"/>.</exception>
    ExportInfo ExportVm(Guid vmId, ExportRequest request);

    /// <summary>
    /// Reads a definition into a planned VM (always with a new identity) and reports the storage it would attach. Nothing
    /// is attached or started. The caller checks the storage paths, then calls <see cref="RealizeImport"/> or <see cref="DiscardImport"/>.
    /// </summary>
    ImportPlan PlanImport(ImportRequest request);

    /// <summary>Makes a planned VM real and returns it.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/> for an unknown plan, <see cref="ErrorCode.AlreadyExists"/> or <see cref="ErrorCode.BackendFailure"/>.</exception>
    VmInfo RealizeImport(string planId);

    /// <summary>Destroys a planned VM. Idempotent: an unknown plan is not an error.</summary>
    void DiscardImport(string planId);

    /// <summary>Lists the host's virtual switches.</summary>
    IReadOnlyList<SwitchInfo> ListSwitches();

    /// <summary>
    /// Makes a switch of the type the request names (the caller has checked the type against the policy). A name that
    /// is taken is <see cref="ErrorCode.AlreadyExists"/> (best effort, racy).
    /// </summary>
    SwitchInfo CreateSwitch(CreateSwitchRequest request);

    /// <summary>Deletes a switch. One that adapters are connected to is <see cref="ErrorCode.InvalidState"/>.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/> for an unknown switch.</exception>
    void DeleteSwitch(Guid switchId);

    /// <summary>Lists a VM's network adapters.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/> for an unknown VM.</exception>
    IReadOnlyList<NicInfo> ListNics(Guid vmId);

    /// <summary>Adds an adapter to a powered-off VM, connected when the request names a switch (already checked against the policy).</summary>
    NicInfo AddNic(Guid vmId, AddNicRequest request);

    /// <summary>Connects an adapter to a switch (already checked against the policy), or disconnects it when null. The VM must be off.</summary>
    void ConnectNic(Guid vmId, string nicId, Guid? switchId);

    /// <summary>Removes an adapter from a powered-off VM.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/> if the VM has no such adapter.</exception>
    void RemoveNic(Guid vmId, string nicId);

    /// <summary>
    /// Takes a thumbnail of a VM's screen: raw RGB 565 pixels, <paramref name="width"/> by <paramref name="height"/> if the backend
    /// honors the size (the caller checks). The caller has checked the tier and the size limits.
    /// </summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/> for an unknown VM.</exception>
    ThumbnailRaw GetThumbnail(Guid vmId, int width, int height);

    /// <summary>What the guest publishes through its data exchange service, unbounded and untrusted. See <see cref="GuestServiceOperations"/>.</summary>
    GuestInfoRaw GetGuestInfo(Guid vmId);

    /// <summary>Copies a host file into a running VM through the guest service interface, which the VM must have on. The paths are already checked.</summary>
    void CopyFileToGuest(Guid vmId, GuestCopyRequest request);

    // Console input. The caller (ConsoleOperations) has checked the tier and the bounds. A backend must never put what it was
    // given to send (text, keys, scan codes) into an exception message or a log.

    /// <summary>The current resolution of the VM's screen. A VM that is not running is <see cref="ErrorCode.InvalidState"/>.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotFound"/> or <see cref="ErrorCode.InvalidState"/>.</exception>
    ScreenResolution GetScreenResolution(Guid vmId);

    /// <summary>Types text on the VM's keyboard.</summary>
    void TypeText(Guid vmId, string text);

    /// <summary>Presses the virtual-key codes in order and releases them in reverse order. Every pressed key is released even when a press fails.</summary>
    void PressKeys(Guid vmId, IReadOnlyList<int> keyCodes);

    /// <summary>Sends Ctrl+Alt+Del.</summary>
    void PressCtrlAltDel(Guid vmId);

    /// <summary>Sends raw scan codes.</summary>
    void TypeScancodes(Guid vmId, byte[] scancodes);

    /// <summary>Moves the pointer to a point inside the screen.</summary>
    void MoveMouse(Guid vmId, int x, int y);

    /// <summary>Clicks a button, numbered from 1.</summary>
    void ClickMouse(Guid vmId, int button);

    /// <summary>Turns the wheel by a relative amount.</summary>
    void ScrollMouse(Guid vmId, int delta);
}

/// <summary>
/// One input an <see cref="InMemoryBackend"/> received, for tests. What was sent may be a password, so <see cref="ToString"/>
/// gives the kind and a length only.
/// </summary>
public sealed class ConsoleEvent(Guid vmId, string kind, string? text = null, IReadOnlyList<int>? values = null)
{
    /// <summary>The VM.</summary>
    public Guid VmId { get; } = vmId;

    /// <summary><c>text</c>, <c>keys</c>, <c>ctrl_alt_del</c>, <c>scancodes</c>, <c>move</c>, <c>click</c> or <c>scroll</c>.</summary>
    public string Kind { get; } = kind;

    /// <summary>The typed text, for <c>text</c>.</summary>
    public string? Text => text;

    /// <summary>The key codes, scan codes, coordinates, button or delta.</summary>
    public IReadOnlyList<int> Values => values ?? [];

    /// <inheritdoc />
    public override string ToString() => $"{Kind} (length {text?.Length ?? Values.Count})";
}

/// <summary>A backend with a fixed VM list that models power state, for tests and for running without Hyper-V.</summary>
public sealed class InMemoryBackend(IEnumerable<VmInfo> vms) : IHyperVBackend
{
    private readonly List<VmInfo> _vms = [.. vms];
    private readonly List<CheckpointInfo> _checkpoints = [];
    private readonly Dictionary<Guid, VmState> _checkpointState = [];
    private static readonly string[] DefaultBootOrder = ["floppy", "cd", "ide", "pxe"];
    private readonly Dictionary<Guid, VmSettings> _created = [];
    private readonly HashSet<string> _vhds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DiskInfo> _disks = [];
    private readonly List<DvdDriveInfo> _dvds = [];
    private readonly List<SwitchInfo> _switches = [];
    private readonly Dictionary<Guid, string> _boundAdapters = [];
    private HostSettings _host = new(false, @"C:\ProgramData\Microsoft\Windows\Virtual Hard Disks");
    private readonly List<NicInfo> _nics = [];
    private readonly Dictionary<string, IReadOnlyList<string>> _guestAddresses = [];
    private readonly Dictionary<string, (Guid VmId, ExportRequest Request)> _exports = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ImportPlan> _plans = [];

    private readonly List<ConsoleEvent> _console = [];

    /// <summary>The screen resolution every running VM reports.</summary>
    public ScreenResolution Screen { get; set; } = new(1024, 768);

    /// <summary>The input received, oldest first.</summary>
    public IReadOnlyList<ConsoleEvent> ConsoleEvents
    {
        get
        {
            lock (_vms)
            {
                return [.. _console];
            }
        }
    }

    /// <inheritdoc />
    public ScreenResolution GetScreenResolution(Guid vmId)
    {
        lock (_vms)
        {
            RequireRunning(vmId);
            return Screen;
        }
    }

    /// <inheritdoc />
    public void TypeText(Guid vmId, string text) => Record(new ConsoleEvent(vmId, "text", text));

    /// <inheritdoc />
    public void PressKeys(Guid vmId, IReadOnlyList<int> keyCodes) => Record(new ConsoleEvent(vmId, "keys", values: [.. keyCodes]));

    /// <inheritdoc />
    public void PressCtrlAltDel(Guid vmId) => Record(new ConsoleEvent(vmId, "ctrl_alt_del"));

    /// <inheritdoc />
    public void TypeScancodes(Guid vmId, byte[] scancodes) => Record(new ConsoleEvent(vmId, "scancodes", values: [.. scancodes.Select(c => (int)c)]));

    /// <inheritdoc />
    public void MoveMouse(Guid vmId, int x, int y) => Record(new ConsoleEvent(vmId, "move", values: [x, y]));

    /// <inheritdoc />
    public void ClickMouse(Guid vmId, int button) => Record(new ConsoleEvent(vmId, "click", values: [button]));

    /// <inheritdoc />
    public void ScrollMouse(Guid vmId, int delta) => Record(new ConsoleEvent(vmId, "scroll", values: [delta]));

    private void Record(ConsoleEvent input)
    {
        lock (_vms)
        {
            RequireRunning(input.VmId);
            _console.Add(input);
        }
    }

    private void RequireRunning(Guid vmId)
    {
        var vm = RequireVm(vmId);
        if (vm.State != VmState.Running)
        {
            throw new HyperWardException(ErrorCode.InvalidState, $"The VM has a keyboard, mouse and screen only while it is Running, and it is {vm.State}.");
        }
    }

    /// <summary>The storage paths the next planned import will report, standing in for what a definition file lists.</summary>
    public IReadOnlyList<string> PlannedStoragePaths { get; set; } = [];

    /// <summary>The memory the next planned import will report, in megabytes, or null.</summary>
    public long? PlannedMemoryMb { get; set; }

    /// <summary>Whether exports report no definition file, as a backend does when it cannot tell which file it wrote.</summary>
    public bool ExportDefinitionUnknown { get; set; }

    /// <summary>Whether the next planned import reports a virtual TPM in the definition.</summary>
    public bool PlannedTpm { get; set; }

    /// <summary>The processor count the next planned import will report, or null.</summary>
    public int? PlannedProcessors { get; set; }

    /// <summary>The host's physical adapters an external switch can bind (by name); none by default.</summary>
    public IReadOnlyList<string> PhysicalAdapters { get; set; } = [];

    /// <summary>The adapter an external switch is bound to, or null for a switch that is not external.</summary>
    public string? AdapterOf(Guid switchId)
    {
        lock (_vms)
        {
            return _boundAdapters.GetValueOrDefault(switchId);
        }
    }

    /// <summary>The switches the next planned import will report an adapter on.</summary>
    public IReadOnlyList<Guid> PlannedSwitchIds { get; set; } = [];

    /// <summary>Whether the next planned import claims to have read the whole definition. A test sets it false to stand in for a backend that did not.</summary>
    public bool PlannedReported { get; set; } = true;

    /// <summary>How many planned imports are waiting to be realized or discarded.</summary>
    public int PendingPlans
    {
        get
        {
            lock (_vms)
            {
                return _plans.Count;
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<VmInfo> ListVms()
    {
        lock (_vms)
        {
            return [.. _vms];
        }
    }

    /// <inheritdoc />
    public void SetPower(Guid vmId, PowerAction action)
    {
        lock (_vms)
        {
            var index = _vms.FindIndex(v => v.Id == vmId);
            if (index < 0)
            {
                throw new HyperWardException(ErrorCode.NotFound, $"No VM {vmId}. list_vms shows the VMs that exist.");
            }

            var vm = _vms[index];
            VmState? next = (action, vm.State) switch
            {
                (PowerAction.Start, VmState.Off or VmState.Saved) => VmState.Running,
                (PowerAction.Shutdown or PowerAction.TurnOff, VmState.Running or VmState.Paused) => VmState.Off,
                (PowerAction.Save, VmState.Running or VmState.Paused) => VmState.Saved,
                (PowerAction.Pause, VmState.Running) => VmState.Paused,
                (PowerAction.Resume, VmState.Paused) => VmState.Running,
                (PowerAction.Reset, VmState.Running) => VmState.Running,
                _ => null,
            };
            _vms[index] = next is { } state
                ? vm with { State = state, UptimeSeconds = state == VmState.Off ? 0 : vm.UptimeSeconds }
                : throw new HyperWardException(
                    ErrorCode.InvalidState, $"Cannot {PowerActionNames.ToName(action)} a VM that is {vm.State}.");
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<CheckpointInfo> ListCheckpoints(Guid vmId)
    {
        lock (_vms)
        {
            RequireVm(vmId);
            return [.. _checkpoints.Where(c => c.VmId == vmId).OrderBy(c => c.CreatedUnix)];
        }
    }

    /// <inheritdoc />
    public CheckpointInfo CreateCheckpoint(Guid vmId, string? name)
    {
        lock (_vms)
        {
            var vm = RequireVm(vmId);
            var last = _checkpoints.Where(c => c.VmId == vmId).MaxBy(c => c.CreatedUnix);
            var created = new CheckpointInfo(
                Guid.NewGuid(), vmId, name ?? $"{vm.Name} - checkpoint {_checkpoints.Count + 1}", (last?.CreatedUnix ?? 0) + 1, last?.Id);
            _checkpoints.Add(created);
            _checkpointState[created.Id] = vm.State;
            return created;
        }
    }

    /// <inheritdoc />
    public void ApplyCheckpoint(Guid vmId, Guid checkpointId)
    {
        lock (_vms)
        {
            var vm = RequireVm(vmId);
            var checkpoint = RequireCheckpoint(vmId, checkpointId);
            _vms[_vms.IndexOf(vm)] = vm with { State = _checkpointState[checkpoint.Id] };
        }
    }

    /// <inheritdoc />
    public void DeleteCheckpoint(Guid vmId, Guid checkpointId)
    {
        lock (_vms)
        {
            RequireVm(vmId);
            var checkpoint = RequireCheckpoint(vmId, checkpointId);
            _checkpoints.Remove(checkpoint);
            _checkpointState.Remove(checkpoint.Id);
            for (var i = 0; i < _checkpoints.Count; i++)
            {
                if (_checkpoints[i].ParentId == checkpoint.Id)
                {
                    _checkpoints[i] = _checkpoints[i] with { ParentId = checkpoint.ParentId };
                }
            }
        }
    }

    /// <inheritdoc />
    public VmInfo CreateVm(CreateVmRequest request)
    {
        lock (_vms)
        {
            if (_vms.Any(v => v.Name == request.Name))
            {
                throw new HyperWardException(ErrorCode.AlreadyExists, $"A VM named '{request.Name}' already exists.");
            }

            var vm = new VmInfo(Guid.NewGuid(), request.Name, VmState.Off, request.Generation, 0, 0);
            _vms.Add(vm);
            _created[vm.Id] = new VmSettings(
                vm.Id,
                vm.Name,
                VmState.Off,
                request.Generation,
                request.MemoryMb,
                request.ProcessorCount,
                request.Generation == 2 ? request.SecureBoot ?? true : null,
                request.Generation == 2 ? request.SecureBootTemplate ?? "microsoft-windows" : null,
                "vmbus",
                request.Generation == 2 ? request.Tpm == true : null,
                request.Generation == 2 ? "ipv4" : null,
                request.Generation == 1 ? DefaultBootOrder : null);
            return vm;
        }
    }

    /// <inheritdoc />
    public VmSettings GetVmSettings(Guid vmId)
    {
        lock (_vms)
        {
            var vm = RequireVm(vmId);
            return _created.TryGetValue(vmId, out var settings)
                ? settings with { State = vm.State }
                : new VmSettings(vm.Id, vm.Name, vm.State, vm.Generation, vm.MemoryAssignedMb, 1, null, null, null);
        }
    }

    /// <inheritdoc />
    public VmSettings ModifyVm(Guid vmId, VmPatch patch)
    {
        lock (_vms)
        {
            var vm = RequireVm(vmId);
            var current = GetVmSettings(vmId);
            if (current.Generation == 1 && (patch.SecureBoot is not null || patch.SecureBootTemplate is not null || patch.Tpm is not null))
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, "Secure boot is a generation 2 setting.");
            }

            if (current.Generation == 1 && patch.NetworkBootProtocol is not null)
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, "A network boot protocol is a generation 2 setting.");
            }

            if (current.Generation == 2 && patch.BootOrder is not null)
            {
                throw new HyperWardException(ErrorCode.NotImplemented, BootDevices.Generation2Unconfirmed);
            }

            if ((patch.MemoryMb is not null || patch.Processors is not null || patch.SecureBoot is not null || patch.SecureBootTemplate is not null || patch.Tpm is not null
                    || patch.NetworkBootProtocol is not null || patch.BootOrder is not null)
                && vm.State != VmState.Off)
            {
                throw new HyperWardException(ErrorCode.InvalidState, $"Memory, processors, secure boot and boot settings change only on a VM that is Off, and this one is {vm.State}.");
            }

            if (patch.BootOrder is { } order
                && (order.Count != BootDevices.Slots || order.Distinct(StringComparer.Ordinal).Count() != BootDevices.Slots
                    || order.Any(w => !BootDevices.TryCodeOfReported(w, out _))))
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, "A boot order given to the backend is four distinct devices.");
            }

            var updated = current with
            {
                MemoryMb = patch.MemoryMb ?? current.MemoryMb,
                ProcessorCount = patch.Processors ?? current.ProcessorCount,
                SecureBoot = patch.SecureBoot ?? current.SecureBoot,
                SecureBootTemplate = patch.SecureBootTemplate ?? current.SecureBootTemplate,
                EnhancedSessionTransport = patch.EnhancedSessionTransport ?? current.EnhancedSessionTransport,
                Tpm = patch.Tpm is true ? true : current.Tpm,
                NetworkBootProtocol = patch.NetworkBootProtocol ?? current.NetworkBootProtocol,
                BootOrder = patch.BootOrder ?? current.BootOrder,
            };
            _created[vmId] = updated;
            return updated;
        }
    }

    /// <inheritdoc />
    public void DeleteVm(Guid vmId)
    {
        lock (_vms)
        {
            var vm = RequireVm(vmId);
            if (vm.State is not (VmState.Off or VmState.Saved))
            {
                throw new HyperWardException(ErrorCode.InvalidState, $"A VM is deleted only when it is Off or Saved, and this one is {vm.State}.");
            }

            _vms.Remove(vm);
            _created.Remove(vmId);
            _disks.RemoveAll(d => d.VmId == vmId);
            _dvds.RemoveAll(d => d.VmId == vmId);
            _nics.RemoveAll(n => n.VmId == vmId);
            foreach (var checkpoint in _checkpoints.Where(c => c.VmId == vmId).ToList())
            {
                _checkpoints.Remove(checkpoint);
                _checkpointState.Remove(checkpoint.Id);
            }
        }
    }

    /// <inheritdoc />
    public HostSettings GetHostSettings()
    {
        lock (_vms)
        {
            return _host;
        }
    }

    /// <inheritdoc />
    public HostSettings SetHostSettings(HostPatch patch)
    {
        lock (_vms)
        {
            _host = _host with { EnhancedSessionMode = patch.EnhancedSessionMode ?? _host.EnhancedSessionMode };
            return _host;
        }
    }

    // Stands in for a Hyper-V job when the caller watches it, before anything changes, so a cancel leaves nothing behind.
    private static void SimulateJob(string what)
    {
        foreach (var percent in (int[])[0, 50, 100])
        {
            if (JobWatch.Report(percent))
            {
                throw JobWatch.Cancelled(what);
            }
        }
    }

    /// <inheritdoc />
    public DiskInfo CreateVhd(CreateVhdRequest request)
    {
        SimulateJob("create_vhd");
        lock (_vms)
        {
            if (!_vhds.Add(request.Path))
            {
                throw new HyperWardException(ErrorCode.AlreadyExists, $"{request.Path} already exists.");
            }

            return new DiskInfo(null, null, request.Path, request.Kind == "differencing" ? null : request.SizeGb, request.Kind, null, null, false);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<DiskInfo> ListDisks(Guid vmId)
    {
        lock (_vms)
        {
            RequireVm(vmId);
            return [.. _disks.Where(d => d.VmId == vmId)];
        }
    }

    /// <inheritdoc />
    public DiskInfo AttachDisk(Guid vmId, AttachDiskRequest request)
    {
        lock (_vms)
        {
            var vm = RequireVm(vmId);
            if (vm.State != VmState.Off)
            {
                throw new HyperWardException(ErrorCode.InvalidState, $"Disks are attached only to a VM that is Off, and this one is {vm.State}.");
            }

            if (request.Create is not null && _vhds.Contains(request.Path))
            {
                throw new HyperWardException(ErrorCode.AlreadyExists, $"{request.Path} already exists.");
            }

            if (_disks.Any(d => string.Equals(d.Path, request.Path, StringComparison.OrdinalIgnoreCase)))
            {
                throw new HyperWardException(ErrorCode.InvalidState, $"{request.Path} is already attached to a VM.");
            }

            var controller = request.Controller ?? (vm.Generation == 1 ? "ide" : "scsi");
            var taken = TakenSlots(vmId, controller);
            var location = request.Location ?? Enumerable.Range(0, 64).First(i => !taken.Contains(i));
            if (taken.Contains(location))
            {
                throw new HyperWardException(ErrorCode.InvalidState, $"Slot {location} on {controller} is taken.");
            }

            if (request.Create is { } create && !_vhds.Add(request.Path))
            {
                throw new HyperWardException(ErrorCode.AlreadyExists, $"{request.Path} already exists.");
            }

            var disk = new DiskInfo(
                $"Microsoft:{vmId:D}\\{controller}\\{location}", vmId, request.Path, request.Create?.SizeGb, request.Create?.Kind, controller, location, request.ReadOnly);
            _disks.Add(disk);
            return disk;
        }
    }

    /// <inheritdoc />
    public void DetachDisk(Guid vmId, string diskId)
    {
        lock (_vms)
        {
            var vm = RequireVm(vmId);
            var disk = _disks.FirstOrDefault(d => d.VmId == vmId && d.Id == diskId)
                ?? throw new HyperWardException(ErrorCode.NotFound, $"VM {vmId} has no disk {diskId}.");
            if (vm.State != VmState.Off)
            {
                throw new HyperWardException(ErrorCode.InvalidState, $"Disks are detached only from a VM that is Off, and this one is {vm.State}.");
            }

            _disks.Remove(disk);
        }
    }

    // A DVD drive takes a slot as a disk drive does.
    private HashSet<int?> TakenSlots(Guid vmId, string controller) =>
        _disks.Where(d => d.VmId == vmId && d.Controller == controller).Select(d => d.Location)
            .Concat(_dvds.Where(d => d.VmId == vmId && d.Controller == controller).Select(d => d.Location))
            .ToHashSet();

    /// <inheritdoc />
    public IReadOnlyList<DvdDriveInfo> ListDvdDrives(Guid vmId)
    {
        lock (_vms)
        {
            RequireVm(vmId);
            return [.. _dvds.Where(d => d.VmId == vmId)];
        }
    }

    /// <inheritdoc />
    public DvdDriveInfo AddDvdDrive(Guid vmId, AddDvdDriveRequest request)
    {
        lock (_vms)
        {
            var vm = RequireVm(vmId);
            if (vm.State != VmState.Off)
            {
                throw new HyperWardException(ErrorCode.InvalidState, $"DVD drives are added only to a VM that is Off, and this one is {vm.State}.");
            }

            var controller = request.Controller ?? (vm.Generation == 1 ? "ide" : "scsi");
            if (controller == "ide" && vm.Generation != 1)
            {
                throw new HyperWardException(ErrorCode.InvalidState, "The VM has no IDE controller, and adding one is not offered.");
            }

            var taken = TakenSlots(vmId, controller);
            var slots = controller == "ide" ? 2 : 64;
            var location = request.Location ?? Enumerable.Range(0, slots).FirstOrDefault(i => !taken.Contains(i), -1);
            if (location < 0 || taken.Contains(location))
            {
                throw new HyperWardException(
                    ErrorCode.InvalidState, location < 0 ? $"Every slot on the VM's {controller} controllers is taken." : $"Slot {location} on {controller} is taken.");
            }

            var drive = new DvdDriveInfo($"Microsoft:{vmId:D}\\dvd\\{controller}\\{location}", vmId, controller, location, null);
            _dvds.Add(drive);
            return drive;
        }
    }

    /// <inheritdoc />
    public DvdDriveInfo InsertDvd(Guid vmId, string driveId, string isoPath)
    {
        lock (_vms)
        {
            var drive = RequireDvd(vmId, driveId, "A DVD is inserted only into a VM");
            if (drive.IsoPath is not null)
            {
                throw new HyperWardException(ErrorCode.InvalidState, "The drive is not empty; eject what is in it first.");
            }

            return Replace(drive, drive with { IsoPath = isoPath });
        }
    }

    /// <inheritdoc />
    public DvdDriveInfo EjectDvd(Guid vmId, string driveId)
    {
        lock (_vms)
        {
            var drive = RequireDvd(vmId, driveId, "A DVD is ejected only from a VM");
            if (drive.IsoPath is null)
            {
                throw new HyperWardException(ErrorCode.InvalidState, "The drive is already empty.");
            }

            return Replace(drive, drive with { IsoPath = null });
        }
    }

    /// <inheritdoc />
    public void RemoveDvdDrive(Guid vmId, string driveId)
    {
        lock (_vms)
        {
            _dvds.Remove(RequireDvd(vmId, driveId, "DVD drives are removed only from a VM"));
        }
    }

    private DvdDriveInfo RequireDvd(Guid vmId, string driveId, string what)
    {
        var vm = RequireVm(vmId);
        var drive = _dvds.FirstOrDefault(d => d.VmId == vmId && d.Id == driveId)
            ?? throw new HyperWardException(ErrorCode.NotFound, $"VM {vmId} has no DVD drive {driveId}.");
        return vm.State == VmState.Off
            ? drive
            : throw new HyperWardException(ErrorCode.InvalidState, $"{what} that is Off, and this one is {vm.State}.");
    }

    private DvdDriveInfo Replace(DvdDriveInfo old, DvdDriveInfo now)
    {
        _dvds[_dvds.IndexOf(old)] = now;
        return now;
    }

    /// <inheritdoc />
    public ExportInfo ExportVm(Guid vmId, ExportRequest request)
    {
        SimulateJob("export vm");
        lock (_vms)
        {
            var vm = RequireVm(vmId);
            if (vm.State is not (VmState.Off or VmState.Saved))
            {
                throw new HyperWardException(ErrorCode.InvalidState, $"A VM is exported only when it is Off or Saved, and this one is {vm.State}.");
            }

            if (_exports.ContainsKey(request.Directory))
            {
                throw new HyperWardException(ErrorCode.AlreadyExists, $"{request.Directory} already exists.");
            }

            _exports[request.Directory] = (vmId, request);
            // Nothing is written here; the path is the one Hyper-V's layout would have.
            var definition = ExportDefinitionUnknown ? null : Path.Combine(request.Directory, "Virtual Machines", $"{vmId}.vmcx");
            return new ExportInfo(vmId, request.Directory, request.CopyStorage, request.IncludeCheckpoints, definition);
        }
    }

    /// <inheritdoc />
    public ImportPlan PlanImport(ImportRequest request)
    {
        lock (_vms)
        {
            var plan = new ImportPlan(Guid.NewGuid().ToString("N"), Path.GetFileNameWithoutExtension(request.DefinitionPath), PlannedStoragePaths,
                PlannedMemoryMb, PlannedProcessors, PlannedSwitchIds, Reported: PlannedReported, HasTpm: PlannedTpm);
            _plans[plan.PlanId] = plan;
            return plan;
        }
    }

    /// <inheritdoc />
    public VmInfo RealizeImport(string planId)
    {
        SimulateJob("import vm");
        lock (_vms)
        {
            if (!_plans.Remove(planId, out var plan))
            {
                throw new HyperWardException(ErrorCode.NotFound, $"No planned import {planId}.");
            }

            var vm = new VmInfo(Guid.NewGuid(), plan.Name, VmState.Off, 2, 0, 0);
            _vms.Add(vm);
            _created[vm.Id] = new VmSettings(vm.Id, vm.Name, VmState.Off, 2, 2048, 2, true, "microsoft-windows", "vmbus", NetworkBootProtocol: "ipv4");
            return vm;
        }
    }

    /// <inheritdoc />
    public void DiscardImport(string planId)
    {
        lock (_vms)
        {
            _plans.Remove(planId);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<SwitchInfo> ListSwitches()
    {
        lock (_vms)
        {
            return [.. _switches];
        }
    }

    /// <inheritdoc />
    public SwitchInfo CreateSwitch(CreateSwitchRequest request)
    {
        lock (_vms)
        {
            if (_switches.Any(s => string.Equals(s.Name, request.Name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new HyperWardException(ErrorCode.AlreadyExists, $"A switch named '{request.Name}' already exists.");
            }

            string? adapter = null;
            if (string.Equals(request.Type, "external", StringComparison.OrdinalIgnoreCase))
            {
                adapter = PhysicalAdapters.FirstOrDefault(a => string.Equals(a, request.Adapter, StringComparison.OrdinalIgnoreCase))
                    ?? throw new HyperWardException(ErrorCode.NotFound, $"No physical adapter '{request.Adapter}' on this host.");
                if (_boundAdapters.Values.Contains(adapter, StringComparer.OrdinalIgnoreCase))
                {
                    throw new HyperWardException(ErrorCode.InvalidState, $"Physical adapter '{adapter}' is already bound to another switch.");
                }
            }

            var sw = new SwitchInfo(Guid.NewGuid(), request.Name, request.Type);
            _switches.Add(sw);
            if (adapter is not null)
            {
                _boundAdapters[sw.Id] = adapter;
            }

            return sw;
        }
    }

    /// <inheritdoc />
    public void DeleteSwitch(Guid switchId)
    {
        lock (_vms)
        {
            var sw = _switches.FirstOrDefault(s => s.Id == switchId) ?? throw new HyperWardException(ErrorCode.NotFound, $"No switch {switchId}. list_vswitches shows the switches that exist.");
            if (_nics.Any(n => n.SwitchId == switchId))
            {
                throw new HyperWardException(ErrorCode.InvalidState, $"Switch {switchId} still has adapters connected; disconnect them first.");
            }

            _switches.Remove(sw);
            _boundAdapters.Remove(switchId);
        }
    }

    /// <inheritdoc />
    /// <remarks>A running VM shows a gradient (red by column, green by row, blue from the VM id); any other state shows black. Deterministic.</remarks>
    public ThumbnailRaw GetThumbnail(Guid vmId, int width, int height)
    {
        VmInfo vm;
        lock (_vms)
        {
            vm = RequireVm(vmId);
        }

        var pixels = new byte[width * height * 2];
        var blue = vmId.ToByteArray()[0] % 32;
        if (vm.State == VmState.Running)
        {
            var i = 0;
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var r = width > 1 ? x * 31 / (width - 1) : 0;
                    var g = height > 1 ? y * 63 / (height - 1) : 0;
                    var pixel = (r << 11) | (g << 5) | blue;
                    pixels[i++] = (byte)pixel;
                    pixels[i++] = (byte)(pixel >> 8);
                }
            }
        }

        return new ThumbnailRaw(width, height, pixels);
    }

    private readonly HashSet<Guid> _guestServiceOn = [];
    private readonly List<(Guid VmId, GuestCopyRequest Request)> _copies = [];

    /// <summary>The copies asked for so far, for tests.</summary>
    public IReadOnlyList<(Guid VmId, GuestCopyRequest Request)> Copies
    {
        get
        {
            lock (_vms)
            {
                return [.. _copies];
            }
        }
    }

    /// <summary>Turns a VM's guest service interface on, as an operator would. It is off by default, as on a real host.</summary>
    public void EnableGuestServiceInterface(Guid vmId)
    {
        lock (_vms)
        {
            RequireVm(vmId);
            _guestServiceOn.Add(vmId);
        }
    }

    /// <inheritdoc />
    public GuestInfoRaw GetGuestInfo(Guid vmId)
    {
        lock (_vms)
        {
            var vm = RequireVm(vmId);
            return vm.State == VmState.Running
                ? new GuestInfoRaw(true, [new("OSName", "In-memory OS"), new("FullyQualifiedDomainName", vm.Name)], [])
                : new GuestInfoRaw(false, [], []);
        }
    }

    /// <inheritdoc />
    public void CopyFileToGuest(Guid vmId, GuestCopyRequest request)
    {
        SimulateJob("copy file to guest");
        lock (_vms)
        {
            if (RequireVm(vmId).State != VmState.Running)
            {
                throw new HyperWardException(ErrorCode.InvalidState, "The VM is not running, so nothing was copied.");
            }

            if (!_guestServiceOn.Contains(vmId))
            {
                throw new HyperWardException(ErrorCode.InvalidState, "The Guest Service Interface is off for this VM, so nothing was copied.");
            }

            _copies.Add((vmId, request));
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<NicInfo> ListNics(Guid vmId)
    {
        lock (_vms)
        {
            var running = RequireVm(vmId).State == VmState.Running;
            return [.. _nics.Where(n => n.VmId == vmId).Select(n => (running ? n with { IpAddresses = GuestAddressesOf(n) } : n) with { PortFeatures = n.SwitchId is null ? null : new PortFeatures() })];
        }
    }

    /// <summary>
    /// Sets what the guest "reports" for an adapter, unfiltered, as a hostile guest could. Without it a running VM's connected
    /// adapter reports one documentation address (RFC 5737) and an unconnected one reports none.
    /// </summary>
    public void ReportGuestAddresses(Guid vmId, string nicId, params string[] addresses)
    {
        lock (_vms)
        {
            RequireNic(vmId, nicId);
            _guestAddresses[nicId] = addresses;
        }
    }

    private IReadOnlyList<string> GuestAddressesOf(NicInfo nic) =>
        _guestAddresses.TryGetValue(nic.Id, out var set) ? set : nic.SwitchId is null ? [] : ["192.0.2.10"];

    /// <inheritdoc />
    public NicInfo AddNic(Guid vmId, AddNicRequest request)
    {
        lock (_vms)
        {
            var kind = NicKinds.Normalize(request.AdapterKind);
            NicKinds.RequireSupported(kind, RequireVm(vmId).Generation);
            RequireOff(vmId, "Adapters are added only to");
            if (request.SwitchId is { } id && _switches.All(s => s.Id != id))
            {
                throw new HyperWardException(ErrorCode.NotFound, $"No switch {id}. list_vswitches shows the switches that exist.");
            }

            var mac = request.MacAddress is null ? null : MacAddresses.Normalize(request.MacAddress);
            var nic = new NicInfo(
                $"Microsoft:{vmId:D}\\{Guid.NewGuid():D}", vmId, request.Name ?? (kind == NicKinds.Legacy ? "Legacy Network Adapter" : "Network Adapter"), request.SwitchId, mac, kind);
            _nics.Add(nic);
            return nic;
        }
    }

    /// <inheritdoc />
    public void ConnectNic(Guid vmId, string nicId, Guid? switchId)
    {
        lock (_vms)
        {
            var nic = RequireNic(vmId, nicId);
            RequireOff(vmId, "Adapters are connected only on");
            if (switchId is { } id && _switches.All(s => s.Id != id))
            {
                throw new HyperWardException(ErrorCode.NotFound, $"No switch {id}. list_vswitches shows the switches that exist.");
            }

            _nics[_nics.IndexOf(nic)] = nic with { SwitchId = switchId };
        }
    }

    /// <inheritdoc />
    public void RemoveNic(Guid vmId, string nicId)
    {
        lock (_vms)
        {
            var nic = RequireNic(vmId, nicId);
            RequireOff(vmId, "Adapters are removed only from");
            _nics.Remove(nic);
        }
    }

    private NicInfo RequireNic(Guid vmId, string nicId)
    {
        RequireVm(vmId);
        return _nics.FirstOrDefault(n => n.VmId == vmId && n.Id == nicId)
            ?? throw new HyperWardException(ErrorCode.NotFound, $"VM {vmId} has no adapter {nicId}.");
    }

    private void RequireOff(Guid vmId, string what)
    {
        var vm = RequireVm(vmId);
        if (vm.State != VmState.Off)
        {
            throw new HyperWardException(ErrorCode.InvalidState, $"{what} a VM that is Off, and this one is {vm.State}.");
        }
    }

    private VmInfo RequireVm(Guid vmId) =>
        _vms.FirstOrDefault(v => v.Id == vmId) ?? throw new HyperWardException(ErrorCode.NotFound, $"No VM {vmId}. list_vms shows the VMs that exist.");

    private CheckpointInfo RequireCheckpoint(Guid vmId, Guid checkpointId) =>
        _checkpoints.FirstOrDefault(c => c.VmId == vmId && c.Id == checkpointId)
        ?? throw new HyperWardException(ErrorCode.NotFound, $"VM {vmId} has no checkpoint {checkpointId}. Checkpoint ids come from list_vm_checkpoints; a name is not accepted.");
}
