namespace HyperWard.Gui.ViewModels;

/// <summary>Whether a form field can be edited and, when it cannot, why (docs/gui-design.md section 6).</summary>
/// <param name="Reason">Empty when the field can be edited; the control's accessible help text.</param>
public sealed record FieldGate(string Reason)
{
    public bool IsEnabled => Reason.Length == 0;

    /// <summary>Null when enabled, so no empty tooltip appears.</summary>
    public string? ToolTip => IsEnabled ? null : Reason;

    internal static FieldGate From(string? why) => new(why ?? "");
}
