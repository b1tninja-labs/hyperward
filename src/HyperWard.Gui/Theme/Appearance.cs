using System.Windows;
using System.Windows.Media;
using HyperWard.Gui.ViewModels;
using Microsoft.Win32;

namespace HyperWard.Gui;

/// <summary>
/// Makes a window follow the Windows "Text size" setting. WPF follows the display scale (the manifest asks for per-monitor DPI) but
/// not that setting, so the content is scaled by it with a layout transform and the window's own sizes are grown to match,
/// within the work area. Read once when a window is made: a change while the app runs shows at the next window.
/// </summary>
internal static class Appearance
{
    private static double? _factor;

    /// <summary>The factor for this run: 1 unless Windows is set to a larger text size.</summary>
    public static double Factor => _factor ??= Read();

    public static void Apply(Window window)
    {
        var factor = Factor;
        if (factor <= 1.0)
        {
            return;
        }

        if (window.Content is FrameworkElement content)
        {
            content.LayoutTransform = new ScaleTransform(factor, factor);
        }

        var area = SystemParameters.WorkArea;
        window.Width = TextScale.Fit(window.Width, factor, area.Width);
        window.Height = TextScale.Fit(window.Height, factor, area.Height);
        window.MinWidth = TextScale.Fit(window.MinWidth, factor, area.Width);
        window.MinHeight = TextScale.Fit(window.MinHeight, factor, area.Height);
    }

    /// <summary>
    /// Keeps the mark in the Windows contrast theme's colours while one is on, and in its own colours otherwise. Everything else
    /// follows the theme through the Fluent dictionary's dynamic brushes and needs no code.
    /// </summary>
    public static void FollowContrast(System.Windows.Shapes.Shape mark)
    {
        void Set() => mark.SetResourceReference(
            System.Windows.Shapes.Shape.FillProperty, SystemParameters.HighContrast ? "Brand.Mark.Contrast" : "Brand.Mark");

        Set();
        System.ComponentModel.PropertyChangedEventHandler changed = (_, e) =>
        {
            if (e.PropertyName == nameof(SystemParameters.HighContrast))
            {
                mark.Dispatcher.Invoke(Set);
            }
        };
        SystemParameters.StaticPropertyChanged += changed;
        mark.Unloaded += (_, _) => SystemParameters.StaticPropertyChanged -= changed;
    }

    private static double Read()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Accessibility");
            return TextScale.Factor(key?.GetValue("TextScaleFactor"));
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            return 1.0;
        }
    }
}
