using System.Windows;

namespace HyperWard.Gui;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Appearance.Apply(this);
        Appearance.FollowContrast(Mark);
    }
}
