using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using HyperWard.Core;

namespace HyperWard.Gui.ViewModels;

/// <summary>One attached disk. The path is the host's text: shown cleaned.</summary>
public sealed record DiskRow(DiskInfo Info)
{
    public string Path => DisplayText.Clean(Info.Path, 1000);

    public string Controller => DisplayText.Clean(Info.Controller ?? "unknown");

    public string Location => Info.Location?.ToString(CultureInfo.InvariantCulture) ?? "unknown";

    public string Size => Info.SizeGb is { } gb ? gb.ToString(CultureInfo.InvariantCulture) + " GB" : "unknown";

    public string Kind => DisplayText.Clean(Info.Kind ?? "unknown");

    public string Access => Info.ReadOnly ? "Read only" : "Read and write";

    public string AccessibleName => $"{Path}, {Controller} location {Location}";
}

/// <summary>One DVD drive. The path of what is in it is the host's text: shown cleaned.</summary>
public sealed record DvdRow(DvdDriveInfo Info)
{
    public string Controller => DisplayText.Clean(Info.Controller ?? "unknown");

    public string Location => Info.Location?.ToString(CultureInfo.InvariantCulture) ?? "unknown";

    public string Media => Info.IsoPath is null ? "empty" : DisplayText.Clean(Info.IsoPath, 1000);

    public string AccessibleName => $"DVD drive, {Controller} location {Location}, {Media}";
}

/// <summary>An allowed disk directory: shown cleaned, sent as the broker reported it.</summary>
public sealed record DiskRoot(string Value)
{
    public override string ToString() => DisplayText.Clean(Value, 1000);
}

/// <summary>
/// Screen 3.6: the chosen VM's disks, DVD drives and ISO media. A path is always one of the broker's allowed directories plus a relative name; whether it is allowed is the broker's
/// decision alone.
/// </summary>
public sealed class DisksViewModel : DeviceScreenViewModel
{
    public const string DefaultController = "default";

    private DiskRow? _selected;
    private DiskRoot? _root;
    private string _fileName = "";
    private string _sizeGb = "20";
    private bool _fixedSize;
    private bool _createOnAttach;
    private string _controller = DefaultController;
    private string _location = "";
    private bool _readOnly;
    private DvdRow? _selectedDvd;
    private DiskRoot? _isoRoot;
    private string _isoName = "";
    private string _dvdController = DefaultController;
    private string _dvdLocation = "";
    private string _dvdStatus = "";

    public DisksViewModel(ActivityLog activity, IUserPrompts prompts, VmListViewModel vms)
        : base("3.6", "Disks and DVD drives", activity, prompts, vms,
            "list_vm_disks", "create_vhd", "attach_vm_disk", "detach_vm_disk",
            "list_vm_dvd_drives", "add_vm_dvd_drive", "insert_vm_dvd", "eject_vm_dvd", "remove_vm_dvd_drive")
    {
        Create = new UiAction("CreateDisk", "Create disk file", () => WhyNotHost("create_vhd") ?? PathError ?? SizeError, CreateAsync);
        Attach = new UiAction("AttachDisk", "Attach to VM", WhyNotAttach, AttachAsync);
        Detach = new UiAction(
            "DetachDisk",
            "Detach...",
            () => WhyNotOnMachine("detach_vm_disk") ?? (Selected?.Info.Id is null ? "Select a disk." : null),
            DetachAsync);
        AddDvd = new UiAction("AddDvdDrive", "Add DVD drive", WhyNotAddDvd, AddDvdAsync);
        Insert = new UiAction("InsertIso", "Insert ISO", WhyNotInsert, InsertAsync);
        Eject = new UiAction(
            "EjectIso",
            "Eject...",
            () => WhyNotOnDrive("eject_vm_dvd") ?? (SelectedDvd!.Info.IsoPath is null ? "The drive is already empty." : null),
            EjectAsync);
        RemoveDvd = new UiAction("RemoveDvdDrive", "Remove drive...", () => WhyNotOnDrive("remove_vm_dvd_drive"), RemoveDvdAsync);
        Refresh = new UiAction("RefreshDisks", "Refresh", () => Context is null ? "Not connected to the broker." : null, RefreshAsync);
    }

    public ObservableCollection<DiskRow> Disks { get; } = [];

    public ObservableCollection<DiskRoot> Roots { get; } = [];

    public IReadOnlyList<string> Controllers { get; } = [DefaultController, "scsi", "ide"];

    public UiAction Create { get; }

    public UiAction Attach { get; }

    public UiAction Detach { get; }

    public UiAction Refresh { get; }

    public ObservableCollection<DvdRow> Dvds { get; } = [];

    public UiAction AddDvd { get; }

    public UiAction Insert { get; }

    public UiAction Eject { get; }

    public UiAction RemoveDvd { get; }

    public DvdRow? SelectedDvd
    {
        get => _selectedDvd;
        set => Change(ref _selectedDvd, value);
    }

    public DiskRoot? IsoRoot
    {
        get => _isoRoot;
        set => Change(ref _isoRoot, value);
    }

    /// <summary>Relative to <see cref="IsoRoot"/>; ".iso" is added when it is left out.</summary>
    public string IsoName
    {
        get => _isoName;
        set => Change(ref _isoName, value);
    }

    /// <summary>For a new drive.</summary>
    public string DvdController
    {
        get => _dvdController;
        set => Change(ref _dvdController, value);
    }

    /// <summary>For a new drive, or empty.</summary>
    public string DvdLocation
    {
        get => _dvdLocation;
        set => Change(ref _dvdLocation, value);
    }

    public string DvdStatus
    {
        get => _dvdStatus;
        private set => Set(ref _dvdStatus, value);
    }

    /// <summary>The path an insert would carry, as shown, or what is wrong with it.</summary>
    public string IsoPreview => IsoError ?? DisplayText.Clean(IsoPath, 1000);

    public DiskRow? Selected
    {
        get => _selected;
        set => Change(ref _selected, value);
    }

    public DiskRoot? Root
    {
        get => _root;
        set => Change(ref _root, value);
    }

    /// <summary>Relative to <see cref="Root"/>; ".vhdx" is added when it is left out.</summary>
    public string FileName
    {
        get => _fileName;
        set => Change(ref _fileName, value);
    }

    public string SizeGb
    {
        get => _sizeGb;
        set => Change(ref _sizeGb, value);
    }

    public bool FixedSize
    {
        get => _fixedSize;
        set => Change(ref _fixedSize, value);
    }

    /// <summary>Attach makes the file first. The only way a caller with a VM scope can make a disk.</summary>
    public bool CreateOnAttach
    {
        get => _createOnAttach;
        set => Change(ref _createOnAttach, value);
    }

    public string Controller
    {
        get => _controller;
        set => Change(ref _controller, value);
    }

    public string Location
    {
        get => _location;
        set => Change(ref _location, value);
    }

    public bool ReadOnly
    {
        get => _readOnly;
        set => Change(ref _readOnly, value);
    }

    /// <summary>Why a fixed-size disk cannot be chosen, or empty.</summary>
    public string FixedReason => Context is { Who.Limits.FixedDisks: false } ? "Your policy does not allow fixed-size disks." : "";

    public bool CanChooseFixed => Context is not null && FixedReason.Length == 0;

    /// <summary>Why read only cannot be chosen, or empty.</summary>
    public string ReadOnlyReason =>
        Context?.Capabilities.Find("attach_vm_disk")?.Unimplemented.Contains("read_only") == true ? "Read-only attach is not available on this host." : "";

    public bool CanChooseReadOnly => Context is not null && ReadOnlyReason.Length == 0;

    /// <summary>The path a request would carry, as shown, or what is wrong with it.</summary>
    public string PathPreview => PathError ?? DisplayText.Clean(FullPath, 1000);

    protected override IEnumerable<UiAction> AllActions => [Create, Attach, Detach, AddDvd, Insert, Eject, RemoveDvd, Refresh];

    private string FullPath => Join(Root!, FileName, ".vhdx");

    private string IsoPath => Join(IsoRoot!, IsoName, ".iso");

    private string? PathError => RelativeError(Root, FileName);

    private string? IsoError => RelativeError(IsoRoot, IsoName);

    private static string Join(DiskRoot root, string fileName, string extension)
    {
        var name = fileName.Replace('/', '\\');
        if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            name += extension;
        }

        return root.Value.TrimEnd('\\') + "\\" + name;
    }

    /// <summary>Only what keeps the name relative to the chosen directory; every other rule about paths is the broker's.</summary>
    private string? RelativeError(DiskRoot? root, string fileName)
    {
        if (Context is not null && Roots.Count == 0)
        {
            return "No allowed directory is configured.";
        }

        if (root is null)
        {
            return "Choose a directory.";
        }

        if (fileName.Length == 0)
        {
            return "Enter a file name.";
        }

        return fileName.Contains(':') || fileName.Split('\\', '/').Any(p => p.TrimEnd('.', ' ').Length == 0)
            ? "Enter a name relative to the directory, without a drive, \".\" or \"..\" parts."
            : null;
    }

    private string? SizeError
    {
        get
        {
            if (!long.TryParse(SizeGb, NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size < 1)
            {
                return "Enter a size in whole gigabytes.";
            }

            if (Context is { } context && size > context.Who.Limits.DiskGb)
            {
                return $"Your policy allows at most {context.Who.Limits.DiskGb} GB.";
            }

            return FixedSize && FixedReason.Length > 0 ? FixedReason : null;
        }
    }

    protected override void OnConnected(BrokerContext context)
    {
        var (chosen, chosenIso) = (Root, IsoRoot);
        Replace(Roots, [.. context.Who.Paths.Select(p => new DiskRoot(p))]);
        Root = Roots.FirstOrDefault(r => r == chosen) ?? Roots.FirstOrDefault();
        IsoRoot = Roots.FirstOrDefault(r => r == chosenIso) ?? Roots.FirstOrDefault();
        FixedSize &= context.Who.Limits.FixedDisks;
        ReadOnly &= ReadOnlyReason.Length == 0;
        Raise(string.Empty);
    }

    protected override void ClearMachine()
    {
        Disks.Clear();
        Selected = null;
        Dvds.Clear();
        SelectedDvd = null;
        DvdStatus = "";
    }

    protected override async Task<string> LoadAsync(BrokerContext context)
    {
        if (context.WhyNot("list_vm_disks") is { } why)
        {
            return why;
        }

        if (Machine is not { } machine)
        {
            return "Select a virtual machine.";
        }

        var disks = await context.Client.ListVmDisksAsync(machine.Id);
        if (machine != Machine)
        {
            return "";
        }

        var chosen = Selected?.Info.Id;
        Replace(Disks, [.. disks.Select(d => new DiskRow(d))]);
        Selected = Disks.FirstOrDefault(d => d.Info.Id == chosen);
        await LoadDvdsAsync(context, machine);
        return disks.Count == 0 ? "No disks are attached." : "";
    }

    private async Task LoadDvdsAsync(BrokerContext context, VmRow machine)
    {
        if (context.WhyNot("list_vm_dvd_drives") is { } why)
        {
            DvdStatus = why;
            return;
        }

        var drives = await context.Client.ListVmDvdDrivesAsync(machine.Id);
        if (machine != Machine)
        {
            return;
        }

        var chosen = SelectedDvd?.Info.Id;
        Replace(Dvds, [.. drives.Select(d => new DvdRow(d))]);
        SelectedDvd = Dvds.FirstOrDefault(d => d.Info.Id == chosen);
        DvdStatus = drives.Count == 0 ? "The VM has no DVD drives." : "";
    }

    private string? WhyNotOnDrive(string op) => WhyNotOnMachine(op) ?? (SelectedDvd is null ? "Select a DVD drive." : null);

    private string? WhyNotAddDvd() =>
        WhyNotOnMachine("add_vm_dvd_drive") ?? (IsSlot(DvdLocation) ? null : "The location is a whole number, or empty.");

    private string? WhyNotInsert() =>
        WhyNotOnDrive("insert_vm_dvd")
        ?? (SelectedDvd!.Info.IsoPath is null ? null : "The drive is not empty; eject what is in it first.")
        ?? IsoError;

    private static bool IsSlot(string text) => text.Length == 0 || int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private Task AddDvdAsync()
    {
        var machine = Machine!;
        var request = new AddDvdDriveRequest(
            DvdController == DefaultController ? null : DvdController,
            DvdLocation.Length == 0 ? null : int.Parse(DvdLocation, CultureInfo.InvariantCulture));
        return ChangeAsync("add_vm_dvd_drive", machine.RawName, machine, (context, state) => context.Client.AddVmDvdDriveAsync(machine.Id, request, state));
    }

    private Task InsertAsync()
    {
        var machine = Machine!;
        var id = SelectedDvd!.Info.Id;
        var request = new InsertIsoRequest(IsoPath);
        return ChangeAsync("insert_vm_dvd", machine.RawName, machine, (context, state) => context.Client.InsertVmDvdAsync(machine.Id, id, request, state));
    }

    private Task EjectAsync()
    {
        var machine = Machine!;
        var drive = SelectedDvd!;
        return ChangeAsync(
            "eject_vm_dvd",
            machine.RawName,
            machine,
            (context, state) => context.Client.EjectVmDvdAsync(machine.Id, drive.Info.Id, state),
            new ConfirmationViewModel(
                "Eject ISO", $"{machine.Name} ({machine.ShortId}), {drive.Controller} location {drive.Location}: {drive.Media}. The ISO file stays.", "Eject"),
            context => DriveChangedAsync(context, drive.Info));
    }

    private Task RemoveDvdAsync()
    {
        var machine = Machine!;
        var drive = SelectedDvd!;
        var media = drive.Info.IsoPath is null ? "It is empty." : $"It holds {drive.Media}; the ISO file stays.";
        return ChangeAsync(
            "remove_vm_dvd_drive",
            machine.RawName,
            machine,
            (context, state) => context.Client.RemoveVmDvdDriveAsync(machine.Id, drive.Info.Id, state),
            new ConfirmationViewModel(
                "Remove DVD drive", $"{machine.Name} ({machine.ShortId}), {drive.Controller} location {drive.Location}. The drive is removed from the VM. {media}", "Remove"),
            context => DriveChangedAsync(context, drive.Info));
    }

    private static async Task<string?> DriveChangedAsync(BrokerContext context, DvdDriveInfo seen) =>
        (await context.Client.ListVmDvdDrivesAsync(seen.VmId)).Contains(seen) ? null : "The DVD drive changed while you were looking.";

    private string? WhyNotAttach()
    {
        if ((WhyNotOnMachine("attach_vm_disk") ?? PathError) is { } why)
        {
            return why;
        }

        if (CreateOnAttach && SizeError is { } size)
        {
            return size;
        }

        return IsSlot(Location) ? null : "The location is a whole number, or empty.";
    }

    private Task CreateAsync()
    {
        var request = new CreateVhdRequest(FullPath, long.Parse(SizeGb, CultureInfo.InvariantCulture), FixedSize ? "fixed" : "dynamic");
        return ChangeAsync("create_vhd", request.Path, null, (context, _) => context.Client.CreateVhdAsync(request));
    }

    private Task AttachAsync()
    {
        var machine = Machine!;
        var request = new AttachDiskRequest(
            FullPath,
            CreateOnAttach ? new NewDisk(long.Parse(SizeGb, CultureInfo.InvariantCulture), FixedSize ? "fixed" : "dynamic") : null,
            Controller == DefaultController ? null : Controller,
            Location.Length == 0 ? null : int.Parse(Location, CultureInfo.InvariantCulture),
            ReadOnly);
        return ChangeAsync("attach_vm_disk", machine.RawName, machine, (context, state) => context.Client.AttachVmDiskAsync(machine.Id, request, state));
    }

    private Task DetachAsync()
    {
        var machine = Machine!;
        var disk = Selected!;
        var id = disk.Info.Id!;
        return ChangeAsync(
            "detach_vm_disk",
            machine.RawName,
            machine,
            (context, state) => context.Client.DetachVmDiskAsync(machine.Id, id, state),
            new ConfirmationViewModel("Detach disk", $"{machine.Name} ({machine.ShortId}): {disk.Path}. The disk file stays.", "Detach"),
            async context => (await context.Client.ListVmDisksAsync(machine.Id)).Any(d => d.Id == id && d.Path == disk.Info.Path)
                ? null
                : "The disk changed while you were looking.");
    }

    private void Change<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Set(ref field, value, name))
        {
            Raise(nameof(PathPreview));
            Raise(nameof(IsoPreview));
            UpdateActions();
        }
    }
}
