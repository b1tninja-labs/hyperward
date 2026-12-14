using System.Runtime.CompilerServices;
using HyperWard.Core;
using NativeCim.Interop;

namespace HyperWard.Wmi;

/// <summary>
/// Keyboard and mouse input over <c>Msvm_Keyboard</c> and <c>Msvm_SyntheticMouse</c>, and the screen size from
/// <c>Msvm_VideoHead</c>, all reached by association from the VM's <c>Msvm_ComputerSystem</c>. Written from Microsoft's method
/// pages (docs/sources.md, "Console input"); no method here has been run on a host. On a host (2026-12-13, read-only) a running
/// VM associated one of each of the three, and a VM that was not running none. The pages give return 0 for success, list 4096
/// although no method has a Job output, and give no scan code set, button numbering or scroll direction.
/// No message here carries what was sent: it can be a password.
/// </summary>
public sealed partial class WmiBackend
{
    /// <inheritdoc />
    public ScreenResolution GetScreenResolution(Guid vmId) => WithVm(vmId, (_, session, _, _) =>
    {
        foreach (var head in session.QueryInstances(Ns, AssociatedWithVm(vmId, "Msvm_VideoHead")))
        {
            var width = Convert.ToInt32(head["CurrentHorizontalResolution"] ?? 0u);
            var height = Convert.ToInt32(head["CurrentVerticalResolution"] ?? 0u);
            if (width > 0 && height > 0)
            {
                return new ScreenResolution(width, height);
            }
        }

        throw new HyperWardException(ErrorCode.InvalidState, "The VM has no screen with a resolution. It must be running.");
    });

    /// <inheritdoc />
    public void TypeText(Guid vmId, string text) => WithDevice(vmId, "Msvm_Keyboard", (session, keyboard, app) =>
    {
        using var parameters = app.NewParameterSet();
        parameters.AddString("asciiText", text);
        var code = Convert.ToUInt32(session.Invoke(Ns, keyboard, "TypeText", parameters)["ReturnValue"]);

        // The TypeText page: 1 is a failure caused by characters that cannot be translated.
        if (code == 1)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "type_text: Hyper-V could not translate some characters.");
        }

        Check(code, "type_text", "TypeText");
    });

    /// <inheritdoc />
    public void PressKeys(Guid vmId, IReadOnlyList<int> keyCodes) => WithDevice(vmId, "Msvm_Keyboard", (session, keyboard, app) =>
    {
        void Key(string method, int keyCode)
        {
            using var parameters = app.NewParameterSet();
            parameters.AddUInt32("keyCode", (uint)keyCode);
            Check(Convert.ToUInt32(session.Invoke(Ns, keyboard, method, parameters)["ReturnValue"]), "press_keys", method);
        }

        if (keyCodes.Count == 1)
        {
            Key("TypeKey", keyCodes[0]);
            return;
        }

        SendChord(keyCodes, k => Key("PressKey", k), k => Key("ReleaseKey", k));
    });

    /// <summary>
    /// Presses in order, then releases in reverse order every key a press was tried on, whatever happened: a modifier left down
    /// would change every later input. All releases are tried; the first failure is thrown.
    /// </summary>
    public static void SendChord(IReadOnlyList<int> keyCodes, Action<int> press, Action<int> release)
    {
        var tried = 0;
        Exception? failure = null;
        try
        {
            while (tried < keyCodes.Count)
            {
                press(keyCodes[tried++]);
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        while (tried > 0)
        {
            try
            {
                release(keyCodes[--tried]);
            }
            catch (Exception ex)
            {
                failure ??= ex;
            }
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    /// <inheritdoc />
    public void PressCtrlAltDel(Guid vmId) => WithDevice(vmId, "Msvm_Keyboard", (session, keyboard, _) =>
        Check(Convert.ToUInt32(session.Invoke(Ns, keyboard, "TypeCtrlAltDel", null)["ReturnValue"]), "press_ctrl_alt_del", "TypeCtrlAltDel"));

    /// <inheritdoc />
    public void TypeScancodes(Guid vmId, byte[] scancodes) => WithDevice(vmId, "Msvm_Keyboard", (session, keyboard, app) =>
    {
        using var parameters = app.NewParameterSet();
        parameters.AddUInt8Array("Scancodes", scancodes);
        Check(Convert.ToUInt32(session.Invoke(Ns, keyboard, "TypeScancodes", parameters)["ReturnValue"]), "type_scancodes", "TypeScancodes");
    });

    /// <inheritdoc />
    public void MoveMouse(Guid vmId, int x, int y) => WithDevice(vmId, "Msvm_SyntheticMouse", (session, mouse, app) =>
    {
        using var parameters = app.NewParameterSet();
        AddSInt32(parameters, "horizontalPosition", x);
        AddSInt32(parameters, "verticalPosition", y);
        Check(Convert.ToUInt32(session.Invoke(Ns, mouse, "SetAbsolutePosition", parameters)["ReturnValue"]), "move_mouse", "SetAbsolutePosition");
    });

    /// <inheritdoc />
    public void ClickMouse(Guid vmId, int button) => WithDevice(vmId, "Msvm_SyntheticMouse", (session, mouse, app) =>
    {
        using var parameters = app.NewParameterSet();
        parameters.AddUInt32("buttonIndex", (uint)button);
        Check(Convert.ToUInt32(session.Invoke(Ns, mouse, "ClickButton", parameters)["ReturnValue"]), "click_mouse", "ClickButton");
    });

    /// <inheritdoc />
    public void ScrollMouse(Guid vmId, int delta) => WithDevice(vmId, "Msvm_SyntheticMouse", (session, mouse, app) =>
    {
        using var parameters = app.NewParameterSet();
        AddSInt32(parameters, "scrollPositionDelta", delta);
        Check(Convert.ToUInt32(session.Invoke(Ns, mouse, "SetScrollPosition", parameters)["ReturnValue"]), "scroll_mouse", "SetScrollPosition");
    });

    private static string AssociatedWithVm(Guid vmId, string resultClass) =>
        $"ASSOCIATORS OF {{Msvm_ComputerSystem.CreationClassName=\"Msvm_ComputerSystem\",Name=\"{vmId:D}\"}} WHERE ResultClass = {resultClass}";

    private static void WithDevice(Guid vmId, string deviceClass, Action<NativeCim.MiSession, NativeCim.MiInstance, NativeCim.MiApplication> body) =>
        WithVm(vmId, (app, session, _, _) =>
        {
            var devices = session.QueryOwned(Ns, AssociatedWithVm(vmId, deviceClass));
            try
            {
                if (devices.Count == 0)
                {
                    throw new HyperWardException(ErrorCode.InvalidState, $"The VM has no {deviceClass}. It must be running.");
                }

                body(session, devices[0], app);
                return true;
            }
            finally
            {
                foreach (var device in devices)
                {
                    device.Dispose();
                }
            }
        });

    private static void Check(uint returnValue, string what, string method)
    {
        if (returnValue != 0)
        {
            throw MethodFailure(what, returnValue, null, FamilyOf(method));
        }
    }

    /// <summary>
    /// Adds a sint32 element. The pinned CimSharp has no method for this type, so this calls the instance's AddElement through its
    /// public function table, reaching only the handle, which is internal. Replace it with CimSharp's own method once it has one.
    /// </summary>
    public static unsafe void AddSInt32(NativeCim.MiInstance instance, string name, int value)
    {
        var handle = HandleOf(instance);
        fixed (char* n = name)
        {
            MI_Value mv = default;
            mv.SInt32 = value;
            var result = handle->Ft->AddElement(handle, n, &mv, MiType.SInt32, 0);
            if (result != MiResult.Ok)
            {
                throw new HyperWardException(ErrorCode.BackendFailure, $"AddElement {name} failed (MI_Result {(uint)result}).");
            }
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Handle")]
    private static extern unsafe MI_Instance* HandleOf(NativeCim.MiInstance instance);
}
