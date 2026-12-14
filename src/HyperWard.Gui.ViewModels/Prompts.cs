using System.Net;

namespace HyperWard.Gui.ViewModels;

/// <summary>The dialogs, which the view draws and tests answer.</summary>
public interface IUserPrompts
{
    /// <summary>True when the person pressed the action button.</summary>
    Task<bool> ConfirmAsync(ConfirmationViewModel confirmation);

    /// <summary>True when the person pressed Connect.</summary>
    Task<bool> AskAddressAsync(ConnectViewModel connect);

    Task NotifyAsync(string title, string message);
}

/// <summary>
/// A level 1 or level 2 confirmation (docs/gui-design.md section 7). With a <see cref="RequiredText"/> (level 2) the action button
/// stays disabled until the person has typed exactly that name.
/// </summary>
public sealed class ConfirmationViewModel(string title, string body, string actionLabel, string? requiredText = null) : ObservableObject
{
    private string _typedText = "";

    /// <summary>The verb, for example "Delete virtual machine".</summary>
    public string Title { get; } = title;

    public string Body { get; } = body;

    /// <summary>The button's text: the verb, never "OK".</summary>
    public string ActionLabel { get; } = actionLabel;

    public string? RequiredText { get; } = requiredText;

    public bool NeedsText => RequiredText is not null;

    public string TextPrompt => NeedsText ? $"Type the name {RequiredText} to confirm" : "";

    public string TypedText
    {
        get => _typedText;
        set
        {
            if (Set(ref _typedText, value))
            {
                Raise(nameof(CanConfirm));
            }
        }
    }

    public bool CanConfirm => RequiredText is null || string.Equals(TypedText, RequiredText, StringComparison.Ordinal);
}

/// <summary>
/// Asks for the guest's address before starting the viewer. The addresses the guest reports are offered as choices; none is filled
/// in, and any other address can be typed.
/// </summary>
public sealed class ConnectViewModel(string vmName, IEnumerable<string>? reported = null) : ObservableObject
{
    private string _address = "";

    public string VmName { get; } = DisplayText.Clean(vmName);

    /// <summary>What the guest claims, without repeats and held to the same rule as typed text. Loopback would reach this computer.</summary>
    public IReadOnlyList<string> Reported { get; } =
        [.. (reported ?? []).Where(a => GuestAddress.TryParse(a, out var ip) && !IPAddress.IsLoopback(ip)).Distinct(StringComparer.OrdinalIgnoreCase)];

    public string ReportedNote => Reported.Count == 0
        ? "No guest-reported address is available. Type one."
        : "The list is guest-reported and not verified by hyperward. Choose one or type another.";

    public string Address
    {
        get => _address;
        set
        {
            if (Set(ref _address, value))
            {
                Raise(nameof(CanConnect));
                Raise(nameof(Error));
            }
        }
    }

    public bool CanConnect => GuestAddress.TryParse(Address, out _);

    public string Error => Address.Length == 0 || CanConnect ? "" : "Enter an IP address, such as 192.0.2.10 or 2001:db8::10.";
}
