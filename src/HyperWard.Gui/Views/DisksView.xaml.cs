using System.Windows.Controls;
using HyperWard.Gui.ViewModels;

namespace HyperWard.Gui.Views;

public partial class DisksView : UserControl
{
    public DisksView()
    {
        InitializeComponent();
        Loaded += (_, _) => _ = (DataContext as DisksViewModel)?.ActivateAsync();
    }
}
