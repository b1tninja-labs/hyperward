using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using HyperWard.Core;

namespace HyperWard.Gui.ViewModels;

/// <summary>A directory <c>whoami</c> named. Shown cleaned; requests carry <see cref="Path"/>.</summary>
public sealed record PathChoice(string Path)
{
    public string Display => DisplayText.Clean(Path, 1000);

    public override string ToString() => Display;
}

/// <summary>
/// Screen 3.8. A path is one of the directories <c>whoami</c> named plus what the person types below it; the two are joined and sent
/// as they are, because the broker alone decides whether a path is allowed. Both operations are level 0 (no dialog), each one request
/// and one activity row. Used from one thread (the UI's).
/// </summary>
public sealed class ExportImportViewModel : ScreenViewModel
{
    private readonly ActivityLog _activity;
    private readonly IUserPrompts _prompts;
    private readonly VmListViewModel _list;
    private readonly HashSet<string> _noticed = new(StringComparer.Ordinal);
    private BrokerContext? _context;
    private VmRow? _vm;
    private PathChoice? _exportRoot;
    private PathChoice? _definitionRoot;
    private PathChoice? _snapshotRoot;
    private string _exportName = "";
    private string _definitionName = "";
    private string _snapshotName = "";
    private bool _copyStorage = true;
    private bool _includeCheckpoints;
    private bool _importing;
    private string _exportResult = "";
    private string _importResult = "";
    private string? _exportedDefinition;

    public ExportImportViewModel(ActivityLog activity, IUserPrompts prompts, VmListViewModel list)
        : base("3.8", "Export and import", "export_vm", "import_vm")
    {
        _activity = activity;
        _prompts = prompts;
        _list = list;
        Export = new UiAction("ExportVm", "Export", WhyNotExport, ExportAsync);
        Import = new UiAction("ImportVm", "Import", WhyNotImport, ImportAsync);
        UseExported = new UiAction("UseExportedDefinition", "Use as import path", WhyNotUseExported, UseExportedAsync);
        list.Rows.CollectionChanged += OnRowsChanged;
    }

    public override bool IsBuilt => true;

    /// <summary>The VM list's rows, so their state stays current.</summary>
    public ObservableCollection<VmRow> Vms => _list.Rows;

    public ObservableCollection<PathChoice> ExportRoots { get; } = [];

    /// <summary>The export and the disk directories: the broker reads a definition from either.</summary>
    public ObservableCollection<PathChoice> ImportRoots { get; } = [];

    public UiAction Export { get; }

    public UiAction Import { get; }

    /// <summary>Puts the definition file the last export wrote into the import fields. Sends nothing.</summary>
    public UiAction UseExported { get; }

    /// <summary>The VM to export.</summary>
    public VmRow? Vm
    {
        get => _vm;
        set
        {
            if (_vm == value)
            {
                return;
            }

            if (_vm is not null)
            {
                _vm.PropertyChanged -= OnVmChanged;
            }

            _vm = value;
            if (value is not null)
            {
                value.PropertyChanged += OnVmChanged;
            }

            Raise();
            UpdateActions();
        }
    }

    public PathChoice? ExportRoot
    {
        get => _exportRoot;
        set => Field(ref _exportRoot, value);
    }

    /// <summary>The new folder, below <see cref="ExportRoot"/>.</summary>
    public string ExportName
    {
        get => _exportName;
        set => Field(ref _exportName, value);
    }

    public string ExportTarget => ExportRoot is null || string.IsNullOrWhiteSpace(ExportName)
        ? ""
        : DisplayText.Clean(Path.Join(ExportRoot.Path, ExportName), 1000);

    public bool CopyStorage
    {
        get => _copyStorage;
        set => Set(ref _copyStorage, value);
    }

    public bool IncludeCheckpoints
    {
        get => _includeCheckpoints;
        set => Set(ref _includeCheckpoints, value);
    }

    public PathChoice? DefinitionRoot
    {
        get => _definitionRoot;
        set => Field(ref _definitionRoot, value);
    }

    /// <summary>The definition file, below <see cref="DefinitionRoot"/>.</summary>
    public string DefinitionName
    {
        get => _definitionName;
        set => Field(ref _definitionName, value);
    }

    public PathChoice? SnapshotRoot
    {
        get => _snapshotRoot;
        set => Field(ref _snapshotRoot, value);
    }

    /// <summary>The optional snapshot folder, below <see cref="SnapshotRoot"/>. Empty sends none.</summary>
    public string SnapshotName
    {
        get => _snapshotName;
        set => Field(ref _snapshotName, value);
    }

    /// <summary>What the last export came back with.</summary>
    public string ExportResult
    {
        get => _exportResult;
        private set => Set(ref _exportResult, value);
    }

    /// <summary>What the last import came back with.</summary>
    public string ImportResult
    {
        get => _importResult;
        private set => Set(ref _importResult, value);
    }

    public override void Update(BrokerContext? context)
    {
        base.Update(context);
        _context = context;

        // While disconnected the choices stay, so a reconnect does not empty the form.
        if (context is not null)
        {
            var exports = context.Who.ExportPaths;
            var readable = exports.Concat(context.Who.Paths).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            ExportRoot = Offer(ExportRoots, exports, ExportRoot);
            var snapshot = SnapshotRoot;
            DefinitionRoot = Offer(ImportRoots, readable, DefinitionRoot);
            SnapshotRoot = ImportRoots.FirstOrDefault(r => r == snapshot) ?? ImportRoots.FirstOrDefault();
        }

        UpdateActions();
    }

    private static PathChoice? Offer(ObservableCollection<PathChoice> choices, IReadOnlyList<string> paths, PathChoice? chosen)
    {
        if (!choices.Select(c => c.Path).SequenceEqual(paths))
        {
            choices.Clear();
            foreach (var path in paths)
            {
                choices.Add(new PathChoice(path));
            }
        }

        return choices.FirstOrDefault(c => c == chosen) ?? choices.FirstOrDefault();
    }

    private void Field<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (Set(ref field, value, name))
        {
            Raise(nameof(ExportTarget));
            UpdateActions();
        }
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e) => UpdateActions();

    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (Vm is not null && !Vms.Contains(Vm))
        {
            Vm = null;
        }
    }

    private void UpdateActions()
    {
        Export?.Refresh();
        Import?.Refresh();
        UseExported?.Refresh();
    }

    private string? WhyNotExport()
    {
        if (_context is null)
        {
            return "Not connected to the broker.";
        }

        if (_context.WhyNot("export_vm", Vm?.Id) is { } why)
        {
            return why;
        }

        if (ExportRoots.Count == 0)
        {
            return "No allowed directory is configured.";
        }

        if (Vm is not { } row)
        {
            return "Select a virtual machine.";
        }

        if (row.IsBusy)
        {
            return "An operation on this VM is still running.";
        }

        if (row.State is not (VmState.Off or VmState.Saved))
        {
            return "The VM must be off or saved.";
        }

        return ExportRoot is null || string.IsNullOrWhiteSpace(ExportName) ? "Enter a name for the new folder." : null;
    }

    private string? WhyNotImport()
    {
        if (_context is null)
        {
            return "Not connected to the broker.";
        }

        if (_context.WhyNot("import_vm") is { } why)
        {
            return why;
        }

        if (ImportRoots.Count == 0)
        {
            return "No allowed directory is configured.";
        }

        if (_importing)
        {
            return "An import is still running.";
        }

        return DefinitionRoot is null || string.IsNullOrWhiteSpace(DefinitionName) ? "Enter the definition file below the directory." : null;
    }

    /// <summary>
    /// The import directory that holds the last export's definition and the name below it, which join back to the path the broker
    /// gave. This is only splitting text to fill the two fields; whether the path is allowed stays the broker's decision.
    /// </summary>
    private (PathChoice Root, string Name)? ExportedBelowRoot()
    {
        if (_exportedDefinition is not { } path)
        {
            return null;
        }

        foreach (var root in ImportRoots)
        {
            var prefix = root.Path.TrimEnd('\\') + "\\";
            if (path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return (root, path[prefix.Length..]);
            }
        }

        return null;
    }

    private string? WhyNotUseExported()
    {
        if (_context is null)
        {
            return "Not connected to the broker.";
        }

        if (_context.WhyNot("import_vm") is { } why)
        {
            return why;
        }

        if (_exportedDefinition is not { } path)
        {
            return "No export has named its definition file.";
        }

        // The name goes into a text box as it is, so it is offered only when it shows as it is.
        if (!string.Equals(DisplayText.Clean(path, 1000), path, StringComparison.Ordinal))
        {
            return "The definition file's path holds characters that cannot be shown safely.";
        }

        return ExportedBelowRoot() is null ? "The definition file is not below a directory the broker named." : null;
    }

    private Task UseExportedAsync()
    {
        if (ExportedBelowRoot() is { } found)
        {
            DefinitionRoot = found.Root;
            DefinitionName = found.Name;

            // A snapshot folder typed for some other definition must not go out with this one.
            SnapshotName = "";
        }

        return Task.CompletedTask;
    }

    private async Task NoticeAsync(BrokerContext context, string op)
    {
        if (context.IsUnverified(op) && _noticed.Add(op))
        {
            await _prompts.NotifyAsync("Not verified on a real host", "This operation has not been verified on a real Hyper-V host. Use a scratch VM.");
        }
    }

    private async Task ExportAsync()
    {
        if (_context is not { } context || Vm is not { } row || ExportRoot is not { } root)
        {
            return;
        }

        // Taken before the first await: what was on screen at the click is what is sent.
        var request = new ExportRequest(Path.Join(root.Path, ExportName), CopyStorage, IncludeCheckpoints);
        var seen = row.State;
        var name = row.RawName;
        row.IsBusy = true;
        ExportResult = "";
        _exportedDefinition = null;
        UpdateActions();
        ActivityEntry? entry = null;
        try
        {
            await NoticeAsync(context, "export_vm");
            entry = _activity.Add("export_vm", name);
            ExportResult = "Exporting...";
            var done = await context.Client.ExportVmAsync(row.Id, request, seen);
            entry.Succeed();
            ExportResult = $"Exported {DisplayText.Clean(name)} ({done.VmId}) to {DisplayText.Clean(done.Directory, 1000)}. "
                + $"Storage copied: {YesNo(done.CopiedStorage)}. Checkpoints included: {YesNo(done.IncludedCheckpoints)}. "
                + (done.DefinitionPath is { } definition
                    ? $"Definition file: {DisplayText.Clean(definition, 1000)}."
                    : "The definition file it wrote could not be identified.");
            _exportedDefinition = done.DefinitionPath;
        }
        catch (Exception ex) when (ex is HyperWardException or ObjectDisposedException)
        {
            ExportResult = Failed(entry ?? _activity.Add("export_vm", name), ex);
        }
        finally
        {
            row.IsBusy = false;
            UpdateActions();
            await _list.RefreshAsync();
        }
    }

    private async Task ImportAsync()
    {
        if (_context is not { } context || DefinitionRoot is not { } root)
        {
            return;
        }

        var snapshots = SnapshotRoot is null || string.IsNullOrWhiteSpace(SnapshotName) ? null : Path.Join(SnapshotRoot.Path, SnapshotName);
        var request = new ImportRequest(Path.Join(root.Path, DefinitionName), snapshots);
        var target = DefinitionName;
        _importing = true;
        UpdateActions();
        ImportResult = "";
        ActivityEntry? entry = null;
        try
        {
            await NoticeAsync(context, "import_vm");
            entry = _activity.Add("import_vm", target);
            ImportResult = "Importing...";
            var vm = await context.Client.ImportVmAsync(request);
            entry.Succeed();
            ImportResult = $"Imported {DisplayText.Clean(vm.Name)} as a new virtual machine with id {vm.Id}, state {vm.State}.";
        }
        catch (Exception ex) when (ex is HyperWardException or ObjectDisposedException)
        {
            ImportResult = Failed(entry ?? _activity.Add("import_vm", target), ex);

            // The broker's wording for a storage path outside the roots (TransferOperations.CheckPlan); a test holds the two together.
            if (ex is HyperWardException { Code: ErrorCode.PolicyDenied } denied && denied.Message.Contains("the definition would attach", StringComparison.Ordinal))
            {
                ImportResult += " The planned VM was discarded.";
            }
        }
        finally
        {
            _importing = false;
            UpdateActions();
            await _list.RefreshAsync();
        }
    }

    /// <summary>Ends the activity row and returns the same words for the screen. Nothing is retried.</summary>
    private static string Failed(ActivityEntry entry, Exception ex)
    {
        entry.Fail(ex as HyperWardException ?? new HyperWardException(ErrorCode.Disconnected, "The broker connection is closed."));
        return $"{entry.Result}: {entry.Message}";
    }

    private static string YesNo(bool value) => value ? "yes" : "no";
}
