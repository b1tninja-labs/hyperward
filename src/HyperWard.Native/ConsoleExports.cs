using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using HyperWard.Core;

namespace HyperWard.Native;

/// <summary>
/// Console keyboard and mouse input over the C ABI. The checks live in <see cref="ConsoleOperations"/>, shared with the broker.
/// What is typed can be a password: no error message here repeats an argument of type_text, press_keys or type_scancodes.
/// </summary>
public static unsafe partial class Exports
{
    /// <summary>The VM screen's resolution (read tier) as JSON {vm_id,width,height} in *outJson (free with hw_free).</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_screen_size", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmScreenSize(byte* vmId, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var screen = ConsoleOperations.GetScreenSize(CurrentPolicy(), s_backend.Value, ParseId(vmId, "VM id"));
        *outJson = AllocUtf8(JsonSerializer.Serialize(screen, HyperWardJsonContext.Default.ScreenSize));
    });

    /// <summary>Types the UTF-8 text on the VM's keyboard (guest-exec).</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_type_text", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmTypeText(byte* vmId, byte* text) => Guard(() =>
        ConsoleOperations.TypeText(CurrentPolicy(), s_backend.Value, ParseId(vmId, "VM id"), Marshal.PtrToStringUTF8((nint)text)));

    /// <summary>Presses a chord (guest-exec). keysJson is a JSON array of 1 to 8 key names, such as ["ctrl","alt","f4"].</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_press_keys", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmPressKeys(byte* vmId, byte* keysJson) => Guard(() =>
        ConsoleOperations.PressKeys(CurrentPolicy(), s_backend.Value, ParseId(vmId, "VM id"), KeyNames(Marshal.PtrToStringUTF8((nint)keysJson))));

    /// <summary>Sends Ctrl+Alt+Del (guest-exec).</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_ctrl_alt_del", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmCtrlAltDel(byte* vmId) => Guard(() =>
        ConsoleOperations.PressCtrlAltDel(CurrentPolicy(), s_backend.Value, ParseId(vmId, "VM id")));

    /// <summary>Sends count raw scan code bytes (guest-exec).</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_type_scancodes", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmTypeScancodes(byte* vmId, byte* scancodes, int count) => Guard(() =>
    {
        // Never read past what a legal call could hold: a count out of range becomes an empty or over-long list that is refused.
        var codes = scancodes == null || count < 0
            ? null
            : new ReadOnlySpan<byte>(scancodes, Math.Min(count, ConsoleOperations.MaxScancodes + 1)).ToArray().Select(c => (int)c).ToList();
        ConsoleOperations.TypeScancodes(CurrentPolicy(), s_backend.Value, ParseId(vmId, "VM id"), codes);
    });

    /// <summary>Moves the pointer to screen pixels (guest-exec); *outJson receives the screen {vm_id,width,height}.</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_mouse_move", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmMouseMove(byte* vmId, int x, int y, byte** outJson) => Guard(() =>
    {
        if (outJson == null)
        {
            throw new ArgumentException("outJson must not be null.");
        }

        *outJson = null;
        var screen = ConsoleOperations.MoveMouse(CurrentPolicy(), s_backend.Value, ParseId(vmId, "VM id"), x, y);
        *outJson = AllocUtf8(JsonSerializer.Serialize(screen, HyperWardJsonContext.Default.ScreenSize));
    });

    /// <summary>Clicks a button, 1 to 5 (guest-exec).</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_mouse_click", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmMouseClick(byte* vmId, int button) => Guard(() =>
        ConsoleOperations.ClickMouse(CurrentPolicy(), s_backend.Value, ParseId(vmId, "VM id"), button));

    /// <summary>Turns the wheel by a relative amount (guest-exec).</summary>
    [UnmanagedCallersOnly(EntryPoint = "hw_vm_mouse_scroll", CallConvs = [typeof(CallConvCdecl)])]
    public static int VmMouseScroll(byte* vmId, int delta) => Guard(() =>
        ConsoleOperations.ScrollMouse(CurrentPolicy(), s_backend.Value, ParseId(vmId, "VM id"), delta));

    // Not the Guard's own JsonException handling: a parser message can quote the text.
    private static List<string?> KeyNames(string? json)
    {
        try
        {
            if (json is not null && System.Text.Json.Nodes.JsonNode.Parse(json) is System.Text.Json.Nodes.JsonArray array)
            {
                return array.Select(k => k?.GetValue<string>()).ToList();
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }

        throw new ArgumentException("The keys are a JSON array of key names.");
    }
}
