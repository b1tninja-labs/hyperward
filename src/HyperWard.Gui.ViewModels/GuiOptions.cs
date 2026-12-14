using HyperWard.Broker.Client;

namespace HyperWard.Gui.ViewModels;

/// <summary>What the GUI is started with.</summary>
/// <param name="PipeName">The broker's pipe name.</param>
/// <param name="ViewerPath">The RDP viewer from <c>--viewer</c>, or null (see <see cref="RdpViewer.Find"/>).</param>
public sealed record GuiOptions(string PipeName = BrokerClient.DefaultPipeName, string? ViewerPath = null)
{
    public const string Usage =
        "usage: hyperward-gui [--pipe <name>] [--viewer <full path to rdpwin.exe>] [--console-dll <full path to rdpvm_ffi.dll>] [--console-pin <SHA-256>]";

    /// <summary>The console library from <c>--console-dll</c>, or null (see <see cref="ConsoleLibrary.Find"/>).</summary>
    public string? ConsoleDllPath { get; init; }

    /// <summary>The only certificate the console accepts, or null to accept what <see cref="VmmsCertificatePins"/> finds.</summary>
    public string? ConsolePin { get; init; }

    /// <summary>How long to wait before looking for the broker again.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>How often to re-list when events cannot cover the whole list.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Parses the command line, or returns null with an error.</summary>
    public static GuiOptions? Parse(IReadOnlyList<string> args, out string? error)
    {
        var options = new GuiOptions();
        error = null;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--pipe" && i + 1 < args.Count && args[i + 1].Length > 0 && !args[i + 1].Contains('\\'))
            {
                options = options with { PipeName = args[++i] };
            }
            else if (args[i] == "--viewer" && i + 1 < args.Count)
            {
                options = options with { ViewerPath = args[++i] };
            }
            else if (args[i] == "--console-dll" && i + 1 < args.Count)
            {
                options = options with { ConsoleDllPath = args[++i] };
            }
            else if (args[i] == "--console-pin" && i + 1 < args.Count && FixedPin.IsFingerprint(args[i + 1]))
            {
                options = options with { ConsolePin = args[++i] };
            }
            else
            {
                error = Usage;
                return null;
            }
        }

        return options;
    }
}
