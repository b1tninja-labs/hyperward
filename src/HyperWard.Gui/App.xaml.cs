using System.Windows;
using HyperWard.Gui.ViewModels;

namespace HyperWard.Gui;

public partial class App : Application
{
    private ConsoleWindows? _consoles;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (GuiOptions.Parse(e.Args, out var error) is not { } options)
        {
            MessageBox.Show(error, "hyperward", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(2);
            return;
        }

        var window = new MainWindow();
        var viewer = RdpViewer.Find(options.ViewerPath, Environment.GetEnvironmentVariable, AppContext.BaseDirectory);
        var (console, unavailable) = ConsoleLibrary.Load(options.ConsoleDllPath, Environment.GetEnvironmentVariable, AppContext.BaseDirectory);
        IConsolePins pins = options.ConsolePin is { } pin ? new FixedPin(pin) : new VmmsCertificatePins();
        var consoles = _consoles = console is null ? null : new ConsoleWindows(console, pins);
        var feature = new ConsoleFeature(unavailable, (vm, name) => consoles?.Open(vm, name));
        var main = new MainViewModel(options, new DialogPrompts(window), new ProcessStarter(), viewer, feature);
        window.DataContext = main;
        window.Closed += (_, _) =>
        {
            consoles?.CloseAll();
            _ = main.StopAsync();
        };
        MainWindow = window;
        window.Show();
        main.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Each console tells the server it is leaving on its own thread, which needs nothing from this one.
        _consoles?.Wait(TimeSpan.FromSeconds(5));
        base.OnExit(e);
    }
}
