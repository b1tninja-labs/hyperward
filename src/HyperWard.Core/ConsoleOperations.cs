using System.Globalization;

namespace HyperWard.Core;

/// <summary>The current resolution of a VM's screen, as a backend reports it.</summary>
/// <param name="Width">Horizontal pixels.</param>
/// <param name="Height">Vertical pixels.</param>
public sealed record ScreenResolution(int Width, int Height);

/// <summary>What <c>get_screen_size</c> and <c>move_mouse</c> return: the coordinate space of the pointer.</summary>
/// <param name="VmId">The VM.</param>
/// <param name="Width">Horizontal pixels: x runs from 0 to Width - 1, left to right.</param>
/// <param name="Height">Vertical pixels: y runs from 0 to Height - 1, top to bottom.</param>
public sealed record ScreenSize(Guid VmId, int Width, int Height);

/// <summary>
/// Keyboard and mouse input to a VM's console, with its checks, in the order every caller (the C ABI and the broker) must run
/// them: the tier on the VM, the bounds on the input, then the backend. Input can run anything in a logged-in guest, so every
/// operation that sends some needs <see cref="Tier.GuestExec"/>; reading the screen size needs <see cref="Tier.Read"/>.
/// <para>
/// Typed text, key names and scan codes can be a password. No message made here repeats any of them, and what a backend
/// throws while sending is replaced by a fixed message with the same code.
/// </para>
/// </summary>
public static class ConsoleOperations
{
    /// <summary>The most UTF-16 units one <c>type_text</c> takes: Microsoft's TypeText page gives 512 ASCII characters and fewer with surrogate pairs.</summary>
    public const int MaxTextChars = 512;

    /// <summary>The most keys held down together in one chord.</summary>
    public const int MaxChordKeys = 8;

    /// <summary>The most scan code bytes one <c>type_scancodes</c> takes.</summary>
    public const int MaxScancodes = 256;

    /// <summary>The highest mouse button index (the synthetic mouse reports five buttons).</summary>
    public const int MaxButton = 5;

    /// <summary>The largest scroll delta either way.</summary>
    public const int MaxScroll = 100;

    /// <summary>The key names a chord may use, besides single letters, single digits, f1 to f24 and <c>0xNN</c> virtual-key codes.</summary>
    private static readonly Dictionary<string, int> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["rctrl"] = 0xA3, ["alt"] = 0x12, ["ralt"] = 0xA5, ["shift"] = 0x10, ["rshift"] = 0xA1,
        ["win"] = 0x5B, ["apps"] = 0x5D, ["enter"] = 0x0D, ["return"] = 0x0D, ["tab"] = 0x09, ["esc"] = 0x1B, ["escape"] = 0x1B,
        ["space"] = 0x20, ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D, ["home"] = 0x24, ["end"] = 0x23,
        ["pageup"] = 0x21, ["pagedown"] = 0x22, ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
        ["capslock"] = 0x14, ["numlock"] = 0x90, ["scrolllock"] = 0x91, ["printscreen"] = 0x2C, ["pause"] = 0x13,
    };

    /// <summary>The screen's current resolution (<c>read</c>).</summary>
    public static ScreenSize GetScreenSize(Policy policy, IHyperVBackend backend, Guid vm)
    {
        policy.Require(Tier.Read, vm, "get_screen_size");
        return ScreenOf(backend, vm);
    }

    /// <summary>Types text (<c>guest-exec</c>). Returns the number of UTF-16 units typed.</summary>
    public static int TypeText(Policy policy, IHyperVBackend backend, Guid vm, string? text)
    {
        policy.Require(Tier.GuestExec, vm, "type_text");
        if (string.IsNullOrEmpty(text) || text.Length > MaxTextChars)
        {
            throw Invalid($"The text is 1 to {MaxTextChars} characters. Send longer text in several calls.");
        }

        if (text.Contains('\0') || !IsWellFormed(text))
        {
            throw Invalid("The text holds a NUL or an unpaired surrogate.");
        }

        Send("type_text", () => backend.TypeText(vm, text));
        return text.Length;
    }

    /// <summary>
    /// Presses the keys in order and releases them in reverse order (<c>guest-exec</c>); one key is a press and release.
    /// Returns the number of keys.
    /// </summary>
    public static int PressKeys(Policy policy, IHyperVBackend backend, Guid vm, IReadOnlyList<string?>? keys)
    {
        policy.Require(Tier.GuestExec, vm, "press_keys");
        if (keys is null || keys.Count is 0 or > MaxChordKeys)
        {
            throw Invalid($"A chord is 1 to {MaxChordKeys} keys.");
        }

        var codes = new int[keys.Count];
        for (var i = 0; i < codes.Length; i++)
        {
            codes[i] = KeyCode(keys[i])
                ?? throw Invalid($"Key {i + 1} of the chord is not a known key: use a name such as ctrl, alt, shift, win, enter, tab, esc, f4, a letter, a digit, or a virtual-key code as 0xNN.");
        }

        Send("press_keys", () => backend.PressKeys(vm, codes));
        return codes.Length;
    }

    /// <summary>The virtual-key code of a key name (ignoring case), or null if it is not one.</summary>
    public static int? KeyCode(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        if (Named.TryGetValue(name, out var code))
        {
            return code;
        }

        if (name.Length == 1 && char.IsAsciiLetterOrDigit(name[0]))
        {
            return char.ToUpperInvariant(name[0]);
        }

        if (name.Length is 2 or 3 && name[0] is 'f' or 'F' && int.TryParse(name.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 24)
        {
            return 0x70 + n - 1;
        }

        return name.Length is 3 or 4 && name.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(name.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex) && hex is >= 1 and <= 254
            ? hex
            : null;
    }

    /// <summary>Sends Ctrl+Alt+Del (<c>guest-exec</c>).</summary>
    public static void PressCtrlAltDel(Policy policy, IHyperVBackend backend, Guid vm)
    {
        policy.Require(Tier.GuestExec, vm, "press_ctrl_alt_del");
        Send("press_ctrl_alt_del", () => backend.PressCtrlAltDel(vm));
    }

    /// <summary>Sends raw keyboard scan codes (<c>guest-exec</c>). Returns how many bytes.</summary>
    public static int TypeScancodes(Policy policy, IHyperVBackend backend, Guid vm, IReadOnlyList<int>? scancodes)
    {
        policy.Require(Tier.GuestExec, vm, "type_scancodes");
        if (scancodes is null || scancodes.Count is 0 or > MaxScancodes || scancodes.Any(c => c is < 0 or > 255))
        {
            throw Invalid($"Scan codes are 1 to {MaxScancodes} numbers, each 0 to 255.");
        }

        var bytes = scancodes.Select(c => (byte)c).ToArray();
        Send("type_scancodes", () => backend.TypeScancodes(vm, bytes));
        return bytes.Length;
    }

    /// <summary>
    /// Moves the pointer to (x, y) in pixels of the screen's current resolution, origin top left (<c>guest-exec</c>).
    /// Returns that resolution. A point outside it is refused, not clamped.
    /// </summary>
    public static ScreenSize MoveMouse(Policy policy, IHyperVBackend backend, Guid vm, int x, int y)
    {
        policy.Require(Tier.GuestExec, vm, "move_mouse");
        var screen = ScreenOf(backend, vm);
        if (x < 0 || y < 0 || x >= screen.Width || y >= screen.Height)
        {
            throw Invalid($"The screen is {screen.Width} by {screen.Height}: x is 0 to {screen.Width - 1} and y is 0 to {screen.Height - 1}.");
        }

        Send("move_mouse", () => backend.MoveMouse(vm, x, y));
        return screen;
    }

    /// <summary>Clicks a button where the pointer is (<c>guest-exec</c>). Buttons are numbered from 1.</summary>
    public static void ClickMouse(Policy policy, IHyperVBackend backend, Guid vm, int button)
    {
        policy.Require(Tier.GuestExec, vm, "click_mouse");
        if (button is < 1 or > MaxButton)
        {
            throw Invalid($"A button is 1 to {MaxButton}.");
        }

        Send("click_mouse", () => backend.ClickMouse(vm, button));
    }

    /// <summary>Turns the wheel by a relative amount (<c>guest-exec</c>).</summary>
    public static void ScrollMouse(Policy policy, IHyperVBackend backend, Guid vm, int delta)
    {
        policy.Require(Tier.GuestExec, vm, "scroll_mouse");
        if (delta is 0 or < -MaxScroll or > MaxScroll)
        {
            throw Invalid($"A scroll delta is {-MaxScroll} to {MaxScroll} and not 0.");
        }

        Send("scroll_mouse", () => backend.ScrollMouse(vm, delta));
    }

    private static ScreenSize ScreenOf(IHyperVBackend backend, Guid vm)
    {
        var screen = backend.GetScreenResolution(vm);
        return screen is { Width: > 0, Height: > 0 }
            ? new ScreenSize(vm, screen.Width, screen.Height)
            : throw new HyperWardException(ErrorCode.InvalidState, "The VM reports no screen resolution. It must be running.");
    }

    private static HyperWardException Invalid(string message) => new(ErrorCode.InvalidArgument, message);

    private static bool IsWellFormed(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Runs a send. Whatever the backend or the provider under it says is not passed on, because it could quote what was being
    /// sent: the caller gets the same code and a fixed sentence.
    /// </summary>
    private static void Send(string operation, Action send)
    {
        try
        {
            send();
        }
        catch (Exception ex)
        {
            var code = ex is HyperWardException known ? known.Code : ErrorCode.BackendFailure;
            throw new HyperWardException(code, code switch
            {
                ErrorCode.NotFound => $"{operation}: no VM with that id. list_vms shows the VMs that exist.",
                ErrorCode.InvalidState => $"{operation}: the VM cannot take input now. It must be running.",
                ErrorCode.InvalidArgument => $"{operation}: Hyper-V did not accept the input; text may hold characters it cannot translate, and part of it may have been typed.",
                ErrorCode.AccessDenied => $"{operation}: access denied by Hyper-V.",
                ErrorCode.Timeout => $"{operation}: timed out; some of the input may have been sent.",
                _ => $"{operation}: Hyper-V failed to send the input; some of it may have been sent.",
            });
        }
    }
}
