namespace HyperWard.Gui.ViewModels;

/// <summary>
/// The Windows "Text size" setting (Settings, Accessibility, Text size) as a layout factor, and the arithmetic that keeps a window
/// scaled by it on the screen. UI-free: the registry read and the WPF transform live in <c>Theme/Appearance.cs</c>.
/// </summary>
public static class TextScale
{
    /// <summary>Windows offers 100 to 225 percent.</summary>
    public const int MinPercent = 100;

    public const int MaxPercent = 225;

    /// <summary>The factor for a percent read from the system. Nothing usable, or anything out of range, is clamped; null is 1.</summary>
    public static double Factor(int? percent) =>
        percent is { } p ? Math.Clamp(p, MinPercent, MaxPercent) / 100.0 : 1.0;

    /// <summary>The registry value (a DWORD, so an int, but read as <see cref="object"/>) as a factor; anything else is 1.</summary>
    public static double Factor(object? registryValue) =>
        registryValue is int p ? Factor((int?)p) : 1.0;

    /// <summary>
    /// A window dimension after scaling, never more than the room there is. A size that is not set (NaN or infinite) stays as it is,
    /// and a size is never made smaller than it was.
    /// </summary>
    public static double Fit(double size, double factor, double available)
    {
        if (double.IsNaN(size) || double.IsInfinity(size) || size <= 0)
        {
            return size;
        }

        var scaled = size * factor;
        return available > 0 && scaled > available ? Math.Max(size, available) : scaled;
    }
}
