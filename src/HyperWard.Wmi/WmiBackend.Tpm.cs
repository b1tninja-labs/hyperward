using System.Diagnostics;
using HyperWard.Core;
using NativeCim;
using NativeCim.Interop;

namespace HyperWard.Wmi;

/// <summary>
/// Gives a VM's virtual TPM a key protector without this process ever keeping one. Microsoft documents no WMI method that
/// creates a local key protector: Msvm_SecurityService.GetKeyProtector only reads the one in use and SetKeyProtector only applies
/// a blob the caller already has (the TPM setting data says that blob comes from the Host Guardian Service client). So a new
/// local key protector is made by Hyper-V's own cmdlet, and WMI GetKeyProtector is used only to ask whether one exists.
/// </summary>
public interface IKeyProtectorProvisioner
{
    /// <summary>
    /// Makes the host create a new local key protector for the VM and attach it, using the host's own local certificates.
    /// Implementations must not return, log or throw the protector's bytes or any key material.
    /// </summary>
    /// <exception cref="HyperWardException">With <see cref="ErrorCode.BackendFailure"/> when the host could not do it.</exception>
    void EnsureLocalKeyProtector(Guid vmId);
}

/// <summary>
/// Runs Hyper-V's own <c>Set-VMKeyProtector -NewLocalKeyProtector</c> (Microsoft's documented way to make a local key
/// protector from the host's local certificates). The VM is named on the command line, looked up from its GUID over WMI in this
/// process first: the cmdlet on the host tried has no <c>-VMId</c>, so passing one fails at parameter binding and makes nothing.
/// The cmdlet's output is read only as far as an error excerpt, which carries no key material because the cmdlet writes none.
/// </summary>
public sealed class PowerShellKeyProtectorProvisioner : IKeyProtectorProvisioner
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    /// <inheritdoc />
    public void EnsureLocalKeyProtector(Guid vmId)
    {
        // The name comes from the host, so that the command line carries only characters a VM name can hold.
        var name = WmiBackend.VmNameOf(vmId)
            ?? throw new HyperWardException(ErrorCode.NotFound, $"No VM {vmId:D} to make a key protector for. list_vms shows the VMs that exist.");

        // The full path, so a planted powershell.exe earlier on PATH is not run as the broker's account.
        var exe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(TpmKeyProtector.KeyProtectorCommand(name));
        using var process = Process.Start(psi)
            ?? throw new HyperWardException(ErrorCode.BackendFailure, "Windows PowerShell did not start, so no key protector could be made for the TPM.");
        var errors = process.StandardError.ReadToEndAsync();
        _ = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(Limit))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // It ended between the timeout and the kill.
            }

            throw new HyperWardException(ErrorCode.Timeout, "Making a local key protector for the TPM did not finish in time.");
        }

        if (process.ExitCode != 0)
        {
            var text = errors.Wait(TimeSpan.FromSeconds(5)) ? errors.Result.Trim() : string.Empty;
            throw new HyperWardException(
                ErrorCode.BackendFailure,
                $"Set-VMKeyProtector -NewLocalKeyProtector failed (exit {process.ExitCode}): {(text.Length > 400 ? text[..400] : text)}");
        }
    }
}

/// <summary>The decisions around a VM's key protector, kept apart from the host calls so they can be tested.</summary>
public static class TpmKeyProtector
{
    /// <summary>The size of a key protector value as the host returned it, or null when it is not a non-empty byte array.</summary>
    public static int? LengthOf(object? value) => value is byte[] { Length: > 0 } bytes ? bytes.Length : null;

    /// <summary>
    /// The PowerShell command that makes a local key protector for a named VM. <c>-VMName</c>, not <c>-VMId</c>: the Hyper-V
    /// module on the host tried (2.0.0.0, read 2026-12-06) has no <c>-VMId</c> on <c>Set-VMKeyProtector</c> or
    /// <c>Get-VMKeyProtector</c>, so an argument named <c>-VMId</c> fails at parameter binding and no protector is made. Public
    /// only so that the form can be tested without Hyper-V; a name that could not be put on a command line safely is refused
    /// rather than escaped, because a broken command line is a worse failure than a refusal.
    /// </summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.InvalidArgument"/> when the name cannot be quoted.</exception>
    public static string KeyProtectorCommand(string vmName)
    {
        if (string.IsNullOrWhiteSpace(vmName) || vmName.Any(c => c is '"' or '\'' or '\n' or '\r' or '\0'))
        {
            throw new HyperWardException(
                ErrorCode.InvalidArgument,
                "A VM name cannot be used to make a key protector when it is empty or holds a quote or a newline.");
        }

        return $"$ErrorActionPreference = 'Stop'; Set-VMKeyProtector -VMName '{vmName}' -NewLocalKeyProtector";
    }

    /// <summary>Runs <paramref name="create"/> only when <paramref name="lengthOnHost"/> reports no key protector. Returns whether it ran.</summary>
    public static bool EnsureExists(Func<int?> lengthOnHost, Action create)
    {
        if (lengthOnHost() is > 0)
        {
            return false;
        }

        create();
        return true;
    }
}

/// <summary>
/// The host's secure boot template ids, by the words a request may use. Microsoft's pages say
/// <c>Msvm_VirtualSystemSettingData.SecureBootTemplateId</c> is a GUID but list no values, so none is written in this tree:
/// the operator pins them from a VM Hyper-V Manager made with each template, with
/// <c>HYPERWARD_SECURE_BOOT_TEMPLATES="microsoft-windows=GUID;microsoft-uefi-ca=GUID"</c>. A word with no pinned id is refused.
/// </summary>
public sealed class SecureBootTemplateMap
{
    /// <summary>The environment variable the real backend reads.</summary>
    public const string EnvironmentVariable = "HYPERWARD_SECURE_BOOT_TEMPLATES";

    private readonly Lazy<IReadOnlyDictionary<string, Guid>> _ids;

    /// <summary>A map over pinned text, parsed on first use so a malformed value does not break listing VMs.</summary>
    public SecureBootTemplateMap(string? text) => _ids = new Lazy<IReadOnlyDictionary<string, Guid>>(() => Parse(text));

    /// <summary>A map over the environment variable.</summary>
    public static SecureBootTemplateMap FromEnvironment() => new(Environment.GetEnvironmentVariable(EnvironmentVariable));

    /// <summary>Parses "word=GUID;word=GUID". Unknown words, bad GUIDs and repeats are refused.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.InvalidArgument"/>.</exception>
    public static IReadOnlyDictionary<string, Guid> Parse(string? text)
    {
        var result = new Dictionary<string, Guid>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var part in text.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pair = part.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || !ProvisionRules.SecureBootTemplates.Contains(pair[0]) || !Guid.TryParse(pair[1], out var id)
                || id == Guid.Empty || !result.TryAdd(pair[0], id))
            {
                throw new HyperWardException(
                    ErrorCode.InvalidArgument,
                    $"{EnvironmentVariable}: '{part}' is not word=GUID with a known word ({string.Join(", ", ProvisionRules.SecureBootTemplates)}), a non-empty GUID and no repeat.");
            }
        }

        return result;
    }

    /// <summary>The pinned id for a template word.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.NotImplemented"/> when none is pinned.</exception>
    public Guid IdOf(string word) =>
        _ids.Value.TryGetValue(word, out var id)
            ? id
            : throw new HyperWardException(
                ErrorCode.NotImplemented,
                $"No secure boot template id is pinned for '{word}' on this host. Read it from a VM Hyper-V Manager made with that template "
                + "(Get-CimInstance -Namespace root\\virtualization\\v2 Msvm_VirtualSystemSettingData | Select ElementName, SecureBootTemplateId) "
                + $"and set {EnvironmentVariable}=\"{word}=<guid>\".");

    /// <summary>The word for an id the host reported, or null when it is not one that is pinned (or the pin is malformed).</summary>
    public string? WordOf(string? id)
    {
        if (!Guid.TryParse(id, out var guid))
        {
            return null;
        }

        try
        {
            foreach (var pair in _ids.Value)
            {
                if (pair.Value == guid)
                {
                    return pair.Key;
                }
            }
        }
        catch (HyperWardException)
        {
            // A malformed pin is reported when a template is asked for; reading a VM's settings still works.
        }

        return null;
    }
}

/// <summary>
/// Secure boot templates and the virtual TPM on the real backend. Written from Microsoft's pages for
/// Msvm_VirtualSystemSettingData (SecureBootTemplateId, a GUID string), Msvm_SecuritySettingData (TpmEnabled) and
/// Msvm_SecurityService.ModifySecuritySettings. None of it has run against Hyper-V. The unverified points: that the security
/// setting is reached from the system setting by association, that ModifySecuritySettings with only TpmEnabled and the setting's
/// InstanceID turns the TPM on once a key protector exists, and that ModifySystemSettings accepts SecureBootTemplateId although the
/// property is listed read-only.
/// </summary>
public sealed partial class WmiBackend
{
    private readonly IKeyProtectorProvisioner _keyProtector;
    private readonly SecureBootTemplateMap _templates;
    private readonly Func<string?> _keyProtectorSwitch;
    private readonly Func<MiApplication, MiSession, IHgsClient> _hgs;

    /// <summary>The real backend: local key protectors from Hyper-V's own cmdlet unless HYPERWARD_TPM_KEY_PROTECTOR=wmi, template ids from the environment.</summary>
    public WmiBackend()
        : this(
            new PowerShellKeyProtectorProvisioner(),
            SecureBootTemplateMap.FromEnvironment(),
            () => Environment.GetEnvironmentVariable(TpmLogic.SwitchVariable),
            (app, session) => new HgsWmiClient(app, session))
    {
    }

    /// <summary>A backend with its key protector source and template ids named, for tests. The PowerShell route is used.</summary>
    public WmiBackend(IKeyProtectorProvisioner keyProtector, SecureBootTemplateMap templates)
        : this(keyProtector, templates, () => null, (app, session) => new HgsWmiClient(app, session))
    {
    }

    /// <summary>A backend with the route switch and the HGS client named, for tests.</summary>
    public WmiBackend(IKeyProtectorProvisioner keyProtector, SecureBootTemplateMap templates, Func<string?> keyProtectorSwitch, IHgsClient hgs)
        : this(keyProtector, templates, keyProtectorSwitch, (_, _) => hgs)
    {
    }

    private WmiBackend(IKeyProtectorProvisioner keyProtector, SecureBootTemplateMap templates, Func<string?> keyProtectorSwitch, Func<MiApplication, MiSession, IHgsClient> hgs)
    {
        _keyProtector = keyProtector;
        _templates = templates;
        _keyProtectorSwitch = keyProtectorSwitch;
        _hgs = hgs;
    }

    /// <summary>The VM's one Msvm_SecuritySettingData, or null when the host does not show exactly one.</summary>
    private static CimInstance? SecuritySettingsOf(MiSession session, Guid vmId)
    {
        var found = RelatedSettings(session, vmId, "Msvm_SecuritySettingData");
        return found.Count == 1 ? found[0] : null;
    }

    /// <summary>Whether the VM's TPM is enabled, or null when the host did not show its security setting.</summary>
    private static bool? ReadTpmEnabled(MiSession session, Guid vmId) =>
        SecuritySettingsOf(session, vmId)?["TpmEnabled"] as bool?;

    /// <summary>
    /// Enables the VM's TPM with a local key protector and reads the setting back. Does nothing when it is already on. The
    /// key protector is made by the host; no key material passes through this process.
    /// </summary>
    private void EnableTpm(MiApplication app, MiSession session, Guid vmId)
    {
        var current = SecuritySettingsOf(session, vmId)
            ?? throw new HyperWardException(ErrorCode.BackendFailure, "The host did not show exactly one Msvm_SecuritySettingData for the VM, so its TPM cannot be changed.");
        if (current["TpmEnabled"] is true)
        {
            return;
        }

        var instanceId = current["InstanceID"] as string
            ?? throw new HyperWardException(ErrorCode.BackendFailure, "The VM's security setting has no InstanceID.");

        var services = session.QueryOwned(Ns, "SELECT * FROM Msvm_SecurityService");
        try
        {
            if (services.Count == 0)
            {
                throw new HyperWardException(
                    ErrorCode.AccessDenied,
                    "Msvm_SecurityService is not visible. Run elevated or as a member of Hyper-V Administrators.");
            }

            if (TpmLogic.ParseMode(_keyProtectorSwitch()) == TpmKeyProtectorMode.Wmi)
            {
                // The opt-in route: written from Microsoft's HGS client pages, unverified on a host. It reads back and rolls back itself.
                TpmLogic.EnableTpm(_hgs(app, session), new WmiTpmSecurityHost(app, session, vmId, services[0], instanceId));
            }
            else
            {
                // The TPM needs a key protector first. One the VM already has is kept (the cmdlet would replace it); otherwise the
                // host makes a local one from its own certificates. Only the presence of one is asked of WMI, never its bytes.
                TpmKeyProtector.EnsureExists(
                    () => KeyProtectorLength(app, session, services[0], instanceId),
                    () => _keyProtector.EnsureLocalKeyProtector(vmId));

                // Only the setting's identity and the one property to change. Unverified: that omitted properties stay as they are.
                SetTpmEnabledOnHost(app, session, services[0], instanceId, true);

                // Read back that the VM has a key protector now. GetKeyProtector's byte array is measured and dropped here.
                if (KeyProtectorLength(app, session, services[0], instanceId) is not > 0)
                {
                    throw new HyperWardException(ErrorCode.BackendFailure, "The host accepted the request but reports no key protector for the VM's TPM.");
                }
            }
        }
        finally
        {
            foreach (var s in services)
            {
                s.Dispose();
            }
        }

        if (ReadTpmEnabled(session, vmId) != true)
        {
            throw new HyperWardException(ErrorCode.BackendFailure, "The host accepted the request but the VM's TPM is not enabled.");
        }
    }

    /// <summary>Msvm_SecurityService.ModifySecuritySettings with the setting's identity and TpmEnabled only.</summary>
    private static void SetTpmEnabledOnHost(MiApplication app, MiSession session, MiInstance service, string instanceId, bool enabled)
    {
        using var change = app.NewInstance("Msvm_SecuritySettingData");
        using var parameters = app.NewParameterSet();
        change.AddString("InstanceID", instanceId);
        change.AddBoolean("TpmEnabled", enabled);
        parameters.AddString("SecuritySettingData", change.ToCimXml(app));
        WaitForMethod(session, session.Invoke(Ns, service, "ModifySecuritySettings", parameters), enabled ? "enable tpm" : "disable tpm", MethodFamily.Management);
    }

    /// <summary>The Hyper-V half of the opt-in WMI route, over the calls nativecim can make. The key protector bytes are never logged.</summary>
    private sealed class WmiTpmSecurityHost(MiApplication app, MiSession session, Guid vmId, MiInstance service, string instanceId) : ITpmSecurityHost
    {
        public int? KeyProtectorLength() => WmiBackend.KeyProtectorLength(app, session, service, instanceId);

        public void SetKeyProtector(byte[] keyProtector)
        {
            using var setting = app.NewInstance("Msvm_SecuritySettingData");
            using var parameters = app.NewParameterSet();
            setting.AddString("InstanceID", instanceId);
            parameters.AddString("SecuritySettingData", setting.ToCimXml(app));
            parameters.AddUInt8Array("KeyProtector", keyProtector);
            WaitForMethod(session, session.Invoke(Ns, service, "SetKeyProtector", parameters), "set key protector", FamilyOf("SetKeyProtector"));
        }

        public void SetTpmEnabled(bool enabled) => SetTpmEnabledOnHost(app, session, service, instanceId, enabled);

        public bool? ReadTpmEnabled() => WmiBackend.ReadTpmEnabled(session, vmId);
    }

    /// <summary>
    /// The length of the key protector Msvm_SecurityService.GetKeyProtector reports for the VM, or null when it reports none or
    /// could not say. The bytes are not kept, logged or put in an error. Unverified against a host.
    /// </summary>
    private static int? KeyProtectorLength(MiApplication app, MiSession session, MiInstance service, string instanceId)
    {
        using var setting = app.NewInstance("Msvm_SecuritySettingData");
        using var parameters = app.NewParameterSet();
        setting.AddString("InstanceID", instanceId);
        parameters.AddString("SecuritySettingData", setting.ToCimXml(app));
        try
        {
            var output = session.Invoke(Ns, service, "GetKeyProtector", parameters);
            WaitForMethod(session, output, "get key protector", FamilyOf("GetKeyProtector"));
            return TpmKeyProtector.LengthOf(output["KeyProtector"]);
        }
        catch (HyperWardException ex) when (ex.Code != ErrorCode.AccessDenied)
        {
            // A VM with no protector may answer with a failure rather than an empty array; that reads as "none".
            return null;
        }
    }

    /// <summary>Reads the VM's template id back and fails if it is not the one asked for.</summary>
    private static void RequireTemplateApplied(MiSession session, Guid vmId, Guid expected)
    {
        using var realized = FindRealizedSettings(session, "Msvm_VirtualSystemSettingData", vmId, exact: true);
        if (!Guid.TryParse(realized.Snapshot()["SecureBootTemplateId"] as string, out var actual) || actual != expected)
        {
            throw new HyperWardException(ErrorCode.BackendFailure, "The host accepted the request but the VM's secure boot template is not the one asked for.");
        }
    }
}
