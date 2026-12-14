using HyperWard.Gui.ViewModels;

namespace HyperWard.Gui;

/// <summary>The open console windows, one per VM, and the connections still ending after their window has gone.</summary>
internal sealed class ConsoleWindows(IRdpvmApi api, IConsolePins pins)
{
    private readonly Dictionary<Guid, ConsoleWindow> _open = [];
    private readonly List<Task> _ending = [];

    public void Open(Guid vm, string name)
    {
        if (_open.TryGetValue(vm, out var window))
        {
            window.Activate();
            return;
        }

        var console = new ConsoleViewModel(api, pins, vm, name);
        window = new ConsoleWindow(console);
        _open.Add(vm, window);
        window.Closed += (_, _) =>
        {
            _open.Remove(vm);
            _ending.RemoveAll(t => t.IsCompleted);
            _ending.Add(console.CloseAsync());
        };
        window.Show();
        _ = console.Connect.RunAsync();
    }

    public void CloseAll()
    {
        foreach (var window in _open.Values.ToArray())
        {
            window.Close();
        }
    }

    /// <summary>Waits for the connections to end, so that the process does not take their threads with it.</summary>
    public void Wait(TimeSpan patience) => Task.WaitAll([.. _ending], patience);
}
