using System.Collections.ObjectModel;
using System.Globalization;
using HyperWard.Broker.Client;
using HyperWard.Core;

namespace HyperWard.Gui.ViewModels;

/// <summary>One audit record as shown. Every string from the record is cleaned.</summary>
public sealed class AuditRow
{
    /// <param name="record">The record.</param>
    /// <param name="vmName">The cleaned name of a listed VM, or null. A record holds ids only.</param>
    public AuditRow(AuditRecord record, Func<Guid, string?> vmName)
    {
        Seq = record.Seq;
        Time = DateTimeOffset.TryParse(record.Ts, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : DisplayText.Clean(record.Ts, 40);
        Operation = DisplayText.Clean(record.Op);

        var vm = record.Ids.GetValueOrDefault("vm") ?? "";
        VirtualMachine = Named(vm) ?? DisplayText.Clean(vm, 80);
        var ids = record.Ids.Where(i => i.Key != "vm").OrderBy(i => i.Key, StringComparer.Ordinal)
            .Select(i => $"{DisplayText.Clean(i.Key, 40)} {DisplayText.Clean(i.Value, 80)}");
        if (record.ResultId is { } made)
        {
            ids = ids.Append("result " + (Named(made) ?? DisplayText.Clean(made, 80)));
        }

        Ids = string.Join(", ", ids);

        // Only an outcome record has a code. The others say which step of a request they are.
        Outcome = record.Code is not { } code ? DisplayText.Clean(record.Phase, 40)
            : Enum.IsDefined((ErrorCode)code) ? $"{ErrorText.Words((ErrorCode)code)} ({ErrorText.CodeName((ErrorCode)code)})"
            : string.Create(CultureInfo.InvariantCulture, $"Error (code {code})");

        string? Named(string id) =>
            Guid.TryParse(id, out var guid) && vmName(guid) is { } name ? $"{name} ({guid.ToString("N")[..8]})" : null;
    }

    public long Seq { get; }

    public string Time { get; }

    public string Operation { get; }

    public string VirtualMachine { get; }

    /// <summary>The other ids the request named, and what it made.</summary>
    public string Ids { get; }

    /// <summary>Words and the code name, or the phase. Never only a color.</summary>
    public string Outcome { get; }

    /// <summary>What UI Automation reads for the row.</summary>
    public string AccessibleName => $"{Time}, {Operation} {VirtualMachine}: {Outcome}";
}

/// <summary>
/// Screen 3.9, the audit half: the caller's own records from <c>audit_tail</c>, newest first, a page at a time. The operation takes
/// a limit and a cursor only, so there is no filtering. Each call is itself audited, so nothing here polls. Used from one thread.
/// </summary>
public sealed class AuditViewModel : ObservableObject
{
    public const int PageSize = 50;

    private readonly VmListViewModel _vms;
    private readonly ActivityLog _activity;
    private BrokerContext? _context;
    private long? _nextBefore;
    private bool _isBusy;
    private bool _loaded;
    private int _corrupt;
    private string _status = "Not connected to the broker.";
    private string _warning = "";

    public AuditViewModel(VmListViewModel vms, ActivityLog activity)
    {
        _vms = vms;
        _activity = activity;
        Refresh = new UiAction("AuditRefresh", "Refresh", WhyNot, () => LoadAsync(null));
        LoadOlder = new UiAction("AuditLoadOlder", "Load older", WhyNotLoadOlder, () => LoadAsync(_nextBefore));
        Actions = [Refresh, LoadOlder];
    }

    public ObservableCollection<AuditRow> Rows { get; } = [];

    public UiAction Refresh { get; }

    public UiAction LoadOlder { get; }

    public IReadOnlyList<UiAction> Actions { get; }

    /// <summary>What the table holds, or why it holds nothing.</summary>
    public string Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    /// <summary>Set when the broker skipped unreadable lines of the audit file.</summary>
    public string Warning
    {
        get => _warning;
        private set => Set(ref _warning, value);
    }

    public void Update(BrokerContext? context)
    {
        _context = context;
        if (context is null)
        {
            Status = Rows.Count == 0 ? "Not connected to the broker." : "Not connected: the entries may be out of date.";
        }
        else
        {
            // Another connection may be to another broker: its cursor and records are not carried over.
            Clear();
            Status = context.WhyNot("audit_tail") ?? "Choose Refresh to read your audit entries.";
        }

        UpdateActions();
    }

    private string? WhyNot() =>
        _context is null ? "Not connected to the broker."
        : _context.WhyNot("audit_tail") ?? (_isBusy ? "The audit entries are being read." : null);

    private string? WhyNotLoadOlder() =>
        WhyNot() ?? (!_loaded ? "Read the entries with Refresh first." : _nextBefore is null ? "There are no older entries." : null);

    private void Clear()
    {
        _loaded = false;
        Rows.Clear();
        _nextBefore = null;
        _corrupt = 0;
        Warning = "";
    }

    private void UpdateActions()
    {
        foreach (var action in Actions)
        {
            action.Refresh();
        }
    }

    private async Task LoadAsync(long? before)
    {
        if (_context is not { } context || _isBusy)
        {
            return;
        }

        _isBusy = true;
        UpdateActions();
        try
        {
            var page = await context.Client.AuditTailAsync(PageSize, before);
            if (_context != context)
            {
                return;
            }

            if (before is null)
            {
                Clear();
            }

            _loaded = true;
            if (!page.Enabled)
            {
                Status = "The broker keeps no audit file. This session's requests are in the activity pane.";
                return;
            }

            var names = _vms.Rows.ToDictionary(r => r.Id, r => r.Name);
            foreach (var record in page.Records)
            {
                Rows.Add(new AuditRow(record, names.GetValueOrDefault));
            }

            _nextBefore = page.NextBefore;

            // Pages read the same files again, so the counts are not added up.
            _corrupt = Math.Max(_corrupt, page.CorruptLines);
            Warning = _corrupt > 0 ? $"Unreadable lines skipped in the audit file: {_corrupt}." : "";
            Status = Rows.Count == 0 ? "No audit entries for your account."
                : $"Your entries, newest first: {Rows.Count} shown{(_nextBefore is null ? "." : ", older ones not loaded.")}";
        }
        catch (Exception ex) when (ex is HyperWardException or ObjectDisposedException)
        {
            var error = ex as HyperWardException ?? new HyperWardException(ErrorCode.Disconnected, "The broker connection is closed.");
            _activity.Add("audit_tail", "").Fail(error);
            Status = $"{ErrorText.Words(error.Code)} ({ErrorText.CodeName(error.Code)}): {ErrorText.Describe(error)}";
        }
        finally
        {
            _isBusy = false;
            UpdateActions();
        }
    }
}
