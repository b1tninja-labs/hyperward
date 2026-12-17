using System.Windows;
using System.Windows.Input;

namespace HyperWard.Gui;

public partial class ConnectDialog : Window
{
    public ConnectDialog()
    {
        InitializeComponent();
        Appearance.Apply(this);
        Loaded += (_, _) => Keyboard.Focus(AddressBox);
    }

    private void OnConnect(object sender, RoutedEventArgs e) => DialogResult = true;
}
