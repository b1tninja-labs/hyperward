using System.Windows;
using System.Windows.Controls;
using HyperWard.Gui.ViewModels;

namespace HyperWard.Gui.Views;

public partial class VmDetailView : UserControl
{
    private VmDetailViewModel? _shown;

    public VmDetailView()
    {
        InitializeComponent();

        // The view model reads from the broker only while it is on screen.
        Loaded += (_, _) =>
        {
            _shown = DataContext as VmDetailViewModel;
            if (_shown is not null)
            {
                _shown.IsShown = true;
            }
        };
        Unloaded += (_, _) =>
        {
            if (_shown is not null)
            {
                _shown.IsShown = false;
            }
        };
    }

    private void OnCheckpointSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is VmDetailViewModel detail)
        {
            detail.SelectedCheckpoint = e.NewValue as CheckpointNode;
        }
    }
}
