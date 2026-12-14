using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace HyperWard.Gui;

/// <summary>
/// An <see cref="ItemsControl"/> that lays out buttons and is not itself in the UI Automation control view. The stock control shows each
/// item as a data item named after the view model's type, and once the view had been left and re-entered those items had no button inside
/// them. Returning no peer does not help: WPF then gives an <see cref="ItemsControl"/> its own list peer, with the same data items. A plain
/// element peer walks the visual tree, so the buttons are its children.
/// </summary>
public sealed class ButtonsControl : ItemsControl
{
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(ButtonsControl owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override bool IsControlElementCore() => false;

        protected override bool IsContentElementCore() => false;
    }
}
