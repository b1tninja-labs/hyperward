using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HyperWard.Gui.ViewModels;

namespace HyperWard.Gui;

/// <summary>Bindings, drawing and input only; what they mean is in <see cref="ConsoleViewModel"/>.</summary>
public partial class ConsoleWindow : Window
{
    private readonly ConsoleViewModel _console;
    private WriteableBitmap? _bitmap;

    public ConsoleWindow(ConsoleViewModel console)
    {
        InitializeComponent();
        DataContext = _console = console;
        console.FrameReady += OnFrameReady;
        console.Clipboard = ReadClipboard;

        // Before WPF sees a key, so that Tab, Alt, F10 and the arrows reach the guest and move nothing here.
        ComponentDispatcher.ThreadPreprocessMessage += OnMessage;
        Screen.LostKeyboardFocus += (_, _) => _console.ReleaseAll();
        Screen.LostMouseCapture += (_, _) => _console.ReleaseButtons();
        Screen.MouseMove += OnMouseMove;
        Screen.MouseDown += OnMouseButton;
        Screen.MouseUp += OnMouseButton;
        Screen.MouseWheel += OnMouseWheel;
        Deactivated += (_, _) => _console.ReleaseAll();
        Closed += (_, _) =>
        {
            ComponentDispatcher.ThreadPreprocessMessage -= OnMessage;
            console.FrameReady -= OnFrameReady;
        };
        console.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ConsoleViewModel.State))
            {
                return;
            }

            if (console.State == ConsoleState.Connecting)
            {
                // The last connection's picture is not this one's.
                Picture.Source = _bitmap = null;
            }
            else if (console.State == ConsoleState.Connected)
            {
                Screen.Focus();
            }
        };
    }

    // Raised on the session's thread. Input priority, so a busy screen cannot keep the keyboard and mouse waiting.
    private void OnFrameReady(object? sender, EventArgs e) => Dispatcher.BeginInvoke(DispatcherPriority.Input, Draw);

    private void Draw() => _console.Frame?.Take((pixels, width, height, dirty) =>
    {
        var rect = new Int32Rect((int)dirty.X, (int)dirty.Y, (int)dirty.Width, (int)dirty.Height);
        if (_bitmap is null || _bitmap.PixelWidth != width || _bitmap.PixelHeight != height)
        {
            Picture.Source = _bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
            rect = new Int32Rect(0, 0, width, height);
        }

        _bitmap.WritePixels(rect, pixels, width * 4, rect.X, rect.Y);
    });

    private void OnMessage(ref MSG message, ref bool handled)
    {
        if (handled || !KeyboardTranslator.IsKeyMessage(message.message) || !Screen.IsKeyboardFocused
            || _console.State != ConsoleState.Connected || message.hwnd != new WindowInteropHelper(this).Handle)
        {
            return;
        }

        var virtualKey = (int)message.wParam;
        long lParam = message.lParam;
        if (((lParam >> 16) & 0xFF) == 0)
        {
            // A key injected without a scan code (an on-screen keyboard, say): take the one this layout gives the virtual key.
            var code = MapVirtualKeyW((uint)virtualKey, 4 /* MAPVK_VK_TO_VSC_EX */);
            lParam |= ((long)(code & 0xFF) << 16) | ((code & 0xFF00) != 0 ? 1L << 24 : 0);
        }

        handled = true;
        if (_console.Key(KeyboardTranslator.Translate(message.message, virtualKey, lParam)))
        {
            MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }
    }

    private bool Map(MouseEventArgs e, out ushort x, out ushort y)
    {
        var point = e.GetPosition(Screen);
        var frame = _console.Frame;
        return ConsoleLayout.TryMap(Screen.ActualWidth, Screen.ActualHeight, frame?.Width ?? 0, frame?.Height ?? 0, point.X, point.Y, out x, out y);
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        // Outside the picture only a drag that began inside it is followed, held to the edge.
        if (Map(e, out var x, out var y) || Screen.IsMouseCaptured)
        {
            _console.MouseMove(x, y);
        }
    }

    private void OnMouseButton(object sender, MouseButtonEventArgs e)
    {
        uint button = e.ChangedButton switch
        {
            MouseButton.Left => 1,
            MouseButton.Right => 2,
            MouseButton.Middle => 3,
            MouseButton.XButton1 => 4,
            _ => 5,
        };
        var inside = Map(e, out var x, out var y);
        var down = e.ButtonState == MouseButtonState.Pressed;
        if (down)
        {
            Screen.Focus();
            if (!inside)
            {
                return;
            }

            _console.MouseButton(button, down: true, x, y);
            Screen.CaptureMouse();
        }
        else
        {
            _console.MouseButton(button, down: false, x, y);
            if (e is { LeftButton: MouseButtonState.Released, RightButton: MouseButtonState.Released, MiddleButton: MouseButtonState.Released, XButton1: MouseButtonState.Released, XButton2: MouseButtonState.Released })
            {
                Screen.ReleaseMouseCapture();
            }
        }

        e.Handled = true;
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Map(e, out var x, out var y))
        {
            _console.Wheel(e.Delta, x, y);
            e.Handled = true;
        }
    }

    // For the buttons that act on the guest: the keyboard goes back to its screen.
    private void OnCtrlAltDel(object sender, RoutedEventArgs e) => Screen.Focus();

    private static string? ReadClipboard()
    {
        try
        {
            return System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : null;
        }
        catch (ExternalException)
        {
            // Another program holds the clipboard open.
            return null;
        }
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint MapVirtualKeyW(uint code, uint mapType);
}
