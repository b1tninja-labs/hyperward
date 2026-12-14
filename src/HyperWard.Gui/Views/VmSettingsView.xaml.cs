using System.Windows.Controls;
using HyperWard.Gui.ViewModels;

namespace HyperWard.Gui.Views;

public partial class VmSettingsView : UserControl
{
    public VmSettingsView()
    {
        InitializeComponent();
        Loaded += (_, _) => (DataContext as VmSettingsViewModel)?.Activate();
    }
}
