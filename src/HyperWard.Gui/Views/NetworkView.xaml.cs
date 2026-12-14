using System.Windows.Controls;
using HyperWard.Gui.ViewModels;

namespace HyperWard.Gui.Views;

public partial class NetworkView : UserControl
{
    public NetworkView()
    {
        InitializeComponent();
        Loaded += (_, _) => _ = (DataContext as NetworkViewModel)?.ActivateAsync();
    }
}
