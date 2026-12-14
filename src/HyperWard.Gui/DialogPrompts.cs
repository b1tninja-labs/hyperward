using System.Windows;
using HyperWard.Gui.ViewModels;

namespace HyperWard.Gui;

/// <summary>The dialogs, modal over the main window.</summary>
internal sealed class DialogPrompts(Window owner) : IUserPrompts
{
    public Task<bool> ConfirmAsync(ConfirmationViewModel confirmation) =>
        Task.FromResult(new ConfirmDialog { Owner = owner, DataContext = confirmation }.ShowDialog() == true);

    public Task<bool> AskAddressAsync(ConnectViewModel connect) =>
        Task.FromResult(new ConnectDialog { Owner = owner, DataContext = connect }.ShowDialog() == true);

    public Task NotifyAsync(string title, string message)
    {
        MessageBox.Show(owner, message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        return Task.CompletedTask;
    }
}
