using System.Windows.Controls;
using HyperWard.Gui.ViewModels;

namespace HyperWard.Gui.Views;

public partial class AuditView : UserControl
{
    public AuditView()
    {
        InitializeComponent();

        // Read when the screen is opened. UiAction does nothing when it is not available.
        Loaded += async (_, _) =>
        {
            if (DataContext is AuditViewModel audit)
            {
                await audit.Refresh.RunAsync();
            }
        };
    }
}
