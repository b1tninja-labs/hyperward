using System.Windows;
using System.Windows.Input;

namespace HyperWard.Gui;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog()
    {
        InitializeComponent();
        Appearance.Apply(this);

        // Focus starts on Cancel, so a stray Enter or Space does nothing destructive.
        Loaded += (_, _) => Keyboard.Focus(Cancel);
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;
}
