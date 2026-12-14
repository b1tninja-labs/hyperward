namespace HyperWard.Gui.ViewModels;

/// <summary>One scan code as <c>rdpvm_send_scancode</c> takes it.</summary>
public readonly record struct KeyStroke(byte Scancode, uint Flags = 0)
{
    public const uint Release = 0x1;
    public const uint Extended = 0x2;
    public const uint Extended1 = 0x4;

    public const byte Control = 0x1D;
    public const byte Alt = 0x38;
    public const byte Delete = 0x53;
    public const byte End = 0x4F;
    public const byte LeftArrow = 0x4B;
    public const byte Enter = 0x1C;
    public const byte Tab = 0x0F;

    public bool IsRelease => (Flags & Release) != 0;
}

/// <summary>Turns a Windows key message into scan codes, so the guest's keyboard layout decides what a key means.</summary>
public static class KeyboardTranslator
{
    public const int KeyDown = 0x0100;
    public const int KeyUp = 0x0101;
    public const int SystemKeyDown = 0x0104;
    public const int SystemKeyUp = 0x0105;

    private const int VkPause = 0x13;
    private const int VkPrintScreen = 0x2C;
    private const int VkNumLock = 0x90;

    public static bool IsKeyMessage(int message) => message is KeyDown or KeyUp or SystemKeyDown or SystemKeyUp;

    /// <summary>The strokes for one message: none, one, or a whole sequence.</summary>
    public static IReadOnlyList<KeyStroke> Translate(int message, int virtualKey, long lParam)
    {
        if (!IsKeyMessage(message))
        {
            return [];
        }

        var up = message is KeyUp or SystemKeyUp;
        var scancode = (byte)(lParam >> 16);
        var extended = (lParam & (1L << 24)) != 0;
        if (virtualKey == VkPause)
        {
            // MS-RDPBCGR 2.2.8.1.2.2.1: Pause is Ctrl and NumLock codes, Ctrl marked EXTENDED1, pressed and released as one.
            return up
                ? []
                : [new(KeyStroke.Control, KeyStroke.Extended1), new(0x45), new(KeyStroke.Control, KeyStroke.Extended1 | KeyStroke.Release), new(0x45, KeyStroke.Release)];
        }

        if (scancode == 0)
        {
            return [];
        }

        // Windows marks NumLock as extended; on the wire it is not.
        var flags = extended && virtualKey != VkNumLock ? KeyStroke.Extended : 0;
        if (virtualKey == VkPrintScreen)
        {
            // Windows reports only the release of Print Screen.
            return up ? [new(scancode, flags), new(scancode, flags | KeyStroke.Release)] : [];
        }

        return [new(scancode, up ? flags | KeyStroke.Release : flags)];
    }
}

/// <summary>Where the guest's screen sits inside the view, which scales it to fit and centres it.</summary>
public static class ConsoleLayout
{
    /// <summary>
    /// The desktop pixel under a point of the view. The result is always on the desktop (clamped); false when the point is in the
    /// border around the picture, or when there is no picture.
    /// </summary>
    public static bool TryMap(double viewWidth, double viewHeight, int desktopWidth, int desktopHeight, double pointX, double pointY, out ushort x, out ushort y)
    {
        x = y = 0;
        if (!(viewWidth > 0 && viewHeight > 0) || desktopWidth <= 0 || desktopHeight <= 0)
        {
            return false;
        }

        var scale = Math.Min(viewWidth / desktopWidth, viewHeight / desktopHeight);
        var column = Math.Floor((pointX - ((viewWidth - (desktopWidth * scale)) / 2)) / scale);
        var row = Math.Floor((pointY - ((viewHeight - (desktopHeight * scale)) / 2)) / scale);
        x = (ushort)Math.Clamp(column, 0, Math.Min(desktopWidth - 1, ushort.MaxValue));
        y = (ushort)Math.Clamp(row, 0, Math.Min(desktopHeight - 1, ushort.MaxValue));
        return column >= 0 && column < desktopWidth && row >= 0 && row < desktopHeight;
    }
}
