using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using HyperWard.Core;
using HyperWard.Gui.ViewModels;

namespace HyperWard.Gui;

/// <summary>
/// Which drawing of Theme/Icons.xaml goes with what. The view models name actions and screens (<see cref="UiAction.Id"/>,
/// <see cref="ScreenViewModel.Section"/>) and know nothing of pictures; this table is the only place that joins the two. An id with no
/// entry simply gets no icon, so a new action works before it has one.
/// </summary>
public static class Glyphs
{
    private static readonly Dictionary<string, string> Actions = new(StringComparer.Ordinal)
    {
        // The VM list and the VM detail screen.
        ["Start"] = "Start",
        ["Shutdown"] = "Power",
        ["Save"] = "SaveState",
        ["Pause"] = "Pause",
        ["Resume"] = "Resume",
        ["TurnOff"] = "Stop",
        ["TurnOffFirst"] = "Stop",
        ["Reset"] = "Restart",
        ["Delete"] = "Trash",
        ["Console"] = "Console",
        ["Connect"] = "Remote",
        ["NewVm"] = "Add",
        ["Import"] = "Import",
        ["Refresh"] = "Refresh",
        ["Reconnect"] = "Refresh",
        ["CreateCheckpoint"] = "Add",
        ["ApplyCheckpoint"] = "Rewind",
        ["DeleteCheckpoint"] = "Trash",
        ["RefreshDetail"] = "Refresh",

        // The forms.
        ["CreateVm"] = "Add",
        ["ApplySettings"] = "Check",
        ["ReloadSettings"] = "Refresh",
        ["AllowEnhancedSession"] = "Check",
        ["ForbidEnhancedSession"] = "Forbid",

        // Disks and DVD drives.
        ["CreateDisk"] = "Add",
        ["AttachDisk"] = "Link",
        ["DetachDisk"] = "Unlink",
        ["AddDvdDrive"] = "Add",
        ["InsertIso"] = "Disc",
        ["EjectIso"] = "Eject",
        ["RemoveDvdDrive"] = "Trash",
        ["RefreshDisks"] = "Refresh",

        // Switches and adapters.
        ["CreateSwitch"] = "Add",
        ["DeleteSwitch"] = "Trash",
        ["AddAdapter"] = "Add",
        ["ConnectAdapter"] = "Link",
        ["DisconnectAdapter"] = "Unlink",
        ["RemoveAdapter"] = "Trash",
        ["RefreshNetwork"] = "Refresh",

        // Export and import, the audit table.
        ["ExportVm"] = "Export",
        ["ImportVm"] = "Import",
        ["UseExportedDefinition"] = "Forward",
        ["AuditRefresh"] = "Refresh",
        ["AuditLoadOlder"] = "Older",

        // The console window.
        ["ConsoleConnect"] = "Link",
        ["ConsoleDisconnect"] = "Unlink",
        ["ConsoleCancel"] = "Close",
        ["ConsoleTypeClipboard"] = "Clipboard",
        ["CtrlAltDel"] = "Keyboard",
    };

    private static readonly Dictionary<string, string> Screens = new(StringComparer.Ordinal)
    {
        ["3.2"] = "Machine",
        ["3.3"] = "Checkpoint",
        ["3.4"] = "Add",
        ["3.5"] = "Settings",
        ["3.6"] = "Disk",
        ["3.7"] = "Network",
        ["3.8"] = "Transfer",
        ["3.9"] = "Policy",
    };

    /// <summary>The actions that remove something for good (docs/gui-design.md section 7, level 2, and the removals beside them).</summary>
    private static readonly HashSet<string> Removals = new(StringComparer.Ordinal)
    {
        "Delete", "DeleteCheckpoint", "DeleteSwitch", "RemoveAdapter", "RemoveDvdDrive",
    };

    public static string? ForAction(string id) => Actions.GetValueOrDefault(id);

    public static string? ForScreen(string section) => Screens.GetValueOrDefault(section);

    public static bool IsRemoval(string id) => Removals.Contains(id);

    /// <summary>
    /// The kind of mark an outcome gets: <c>Done</c>, <c>Refused</c>, <c>Caution</c>, <c>Failed</c>, <c>Busy</c> or <c>NotSent</c>.
    /// The words beside the mark stay the broker's; the mark only repeats them as a shape.
    /// </summary>
    public static string ForCode(ErrorCode code) => code switch
    {
        ErrorCode.Ok => "Done",
        ErrorCode.PolicyDenied => "Refused",
        ErrorCode.ApprovalRequired or ErrorCode.InvalidArgument or ErrorCode.AlreadyExists or ErrorCode.InvalidState or ErrorCode.NotImplemented => "Caution",
        _ => "Failed",
    };
}

/// <summary>A <see cref="UiAction.Id"/> or a screen's section to its drawing, or null when it has none.</summary>
public sealed class IconConverter : IValueConverter
{
    /// <summary>True to read the value as a screen's section and not an action's id.</summary>
    public bool Screen { get; set; }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var name = value is string text ? (Screen ? Glyphs.ForScreen(text) : Glyphs.ForAction(text)) : null;
        return name is null ? null : Application.Current?.TryFindResource("Icon." + name) as Geometry;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>True for the id of an action that removes something for good.</summary>
public sealed class RemovalConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is string id && Glyphs.IsRemoval(id);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>
/// The kind of mark for a row of the activity pane or of the audit table. For an activity row the values are the entry and its result
/// text (bound so that the mark follows it); for an audit row the one value is the outcome text.
/// </summary>
public sealed class OutcomeConverter : IValueConverter, IMultiValueConverter
{
    // The text AuditRow writes for a code it knows: the words and the code name.
    private static readonly Dictionary<string, string> ByText =
        Enum.GetValues<ErrorCode>().ToDictionary(c => $"{ErrorText.Words(c)} ({ErrorText.CodeName(c)})", Glyphs.ForCode, StringComparer.Ordinal);

    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values.Length > 0 && values[0] is ActivityEntry entry
            ? entry.Code is { } code ? Glyphs.ForCode(code) : entry.Result == "Running" ? "Busy" : "NotSent"
            : "Busy";

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string outcome)
        {
            if (ByText.TryGetValue(outcome, out var kind))
            {
                return kind;
            }

            // "Error (code 42)" for a code this build does not know.
            if (outcome.StartsWith("Error", StringComparison.Ordinal))
            {
                return "Failed";
            }
        }

        // A phase of a request ("started", "ended"), not an outcome.
        return "Busy";
    }

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Visible for a count of zero: the note a table shows while it has no rows.</summary>
public sealed class EmptyConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
