using HyperWard.Core;

namespace HyperWard.Wmi;

/// <summary>
/// The Host Guardian Service client side of the opt-in WMI key protector route (namespace <c>root\Microsoft\Windows\Hgs</c>,
/// provider HgsClientWmi). Written from Microsoft Learn's hgsclientwmi pages, then confirmed against the provider's own MOF and
/// binary on 2026-12-10 (docs/sources.md). Nothing here has run on a host, and its equivalence to
/// <c>Set-VMKeyProtector -NewLocalKeyProtector</c> is unconfirmed.
/// </summary>
public interface IHgsClient
{
    /// <summary>Whether a guardian of that name is already on the host (a query of MSFT_HgsGuardian).</summary>
    bool GuardianExists(string name);

    /// <summary>MSFT_HgsGuardian.NewByGenerateCertificates(Name, GenerateCertificates=true). Makes certificates that outlive the VM.</summary>
    void CreateGuardian(string name);

    /// <summary>
    /// MSFT_HgsKeyProtector.NewByGuardians(AllowUntrustedRoot, AllowExpired, Owner, Guardian[]) and the RawData of its output.
    /// The caller owns the array and zeroes it after use; implementations must not log or keep it.
    /// </summary>
    byte[] NewKeyProtector(string guardianName);
}

/// <summary>The Hyper-V side (Msvm_SecurityService and the VM's Msvm_SecuritySettingData) of the WMI route.</summary>
public interface ITpmSecurityHost
{
    /// <summary>Length of the key protector the VM has, or null for none or unknown. Never the bytes.</summary>
    int? KeyProtectorLength();

    /// <summary>Msvm_SecurityService.SetKeyProtector. The caller zeroes the array afterwards.</summary>
    void SetKeyProtector(byte[] keyProtector);

    /// <summary>Msvm_SecurityService.ModifySecuritySettings with only TpmEnabled changed.</summary>
    void SetTpmEnabled(bool enabled);

    /// <summary>TpmEnabled read back from the host, or null when it could not be read.</summary>
    bool? ReadTpmEnabled();
}

/// <summary>Which source of a new local key protector the backend uses.</summary>
public enum TpmKeyProtectorMode
{
    /// <summary>Hyper-V's own cmdlet. The default.</summary>
    PowerShell,

    /// <summary>The documented HGS client WMI classes. Opt-in, written and unverified on a host.</summary>
    Wmi,
}

/// <summary>The sequence, switch parsing and return-code rules of the WMI key protector route, apart from any host call.</summary>
public static class TpmLogic
{
    /// <summary>The environment variable that selects the route.</summary>
    public const string SwitchVariable = "HYPERWARD_TPM_KEY_PROTECTOR";

    /// <summary>
        /// The guardian name. Fixed, and the one this host already has: a live <c>Get-CimInstance</c> on
    /// <c>root\Microsoft\Windows\Hgs</c> showed exactly one <c>MSFT_HgsGuardian</c>, <c>UntrustedGuardian</c>, which is the guardian
    /// Hyper-V's own <c>Set-VMKeyProtector -NewLocalKeyProtector</c> signs its protector under (the two certificates it leaves are
    /// named <c>Shielded VM Signing Certificate (UntrustedGuardian)</c> and <c>Shielded VM Encryption Certificate (UntrustedGuardian)</c>;
    /// docs/real-host-verification.md, 2026-12-10). A guardian and its generated certificates are host state that outlives any VM:
    /// they stay after the VM is removed, are shared by every VM made this way, and removing them would break those VMs' key protectors.
    /// </summary>
    public const string GuardianName = "UntrustedGuardian";

    /// <summary>Unset, empty or "powershell" is the cmdlet; "wmi" is the WMI route; anything else is refused so a typo cannot silently pick a route.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.InvalidArgument"/>.</exception>
    public static TpmKeyProtectorMode ParseMode(string? text)
    {
        var value = text?.Trim();
        if (string.IsNullOrEmpty(value) || string.Equals(value, "powershell", StringComparison.OrdinalIgnoreCase))
        {
            return TpmKeyProtectorMode.PowerShell;
        }

        if (string.Equals(value, "wmi", StringComparison.OrdinalIgnoreCase))
        {
            return TpmKeyProtectorMode.Wmi;
        }

        throw new HyperWardException(ErrorCode.InvalidArgument, $"{SwitchVariable} is 'wmi' or 'powershell'; leave it unset for the default.");
    }

    /// <summary>Success is exactly 0. A missing or non-numeric return value is a failure, never assumed success.</summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.BackendFailure"/>.</exception>
    public static void RequireSuccess(object? returnValue, string what)
    {
        uint code;
        try
        {
            code = returnValue is null ? throw new FormatException() : Convert.ToUInt32(returnValue);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            throw new HyperWardException(ErrorCode.BackendFailure, $"{what}: the host returned no usable return value.");
        }

        if (code != 0)
        {
            throw new HyperWardException(ErrorCode.BackendFailure, $"{what} failed with return value {code}.");
        }
    }

    /// <summary>
    /// Gives the VM a key protector (when it has none) and enables its TPM, then reads both back. The key protector is made before
    /// anything on the VM changes, so a refusal from the HGS side leaves nothing set. If the enable or the read-back fails the TPM
    /// is turned off again. A key protector already applied cannot be removed (Microsoft documents no such method), so it is left
    /// and the error says so. The blob is zeroed after use and appears in no message.
    /// </summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.BackendFailure"/> on any unexpected result.</exception>
    public static void EnableTpm(IHgsClient hgs, ITpmSecurityHost host)
    {
        var applied = false;
        if (host.KeyProtectorLength() is not > 0)
        {
            if (!hgs.GuardianExists(GuardianName))
            {
                hgs.CreateGuardian(GuardianName);
            }

            var blob = hgs.NewKeyProtector(GuardianName);
            try
            {
                if (blob is not { Length: > 0 })
                {
                    throw new HyperWardException(ErrorCode.BackendFailure, "The host's key protector service returned no key protector, so the TPM was not changed.");
                }

                host.SetKeyProtector(blob);
                applied = true;
            }
            finally
            {
                if (blob is not null)
                {
                    Array.Clear(blob);
                }
            }
        }

        try
        {
            host.SetTpmEnabled(true);
            if (host.ReadTpmEnabled() != true)
            {
                throw new HyperWardException(ErrorCode.BackendFailure, "The host accepted the request but the VM's TPM is not enabled.");
            }

            if (host.KeyProtectorLength() is not > 0)
            {
                throw new HyperWardException(ErrorCode.BackendFailure, "The host accepted the request but reports no key protector for the VM's TPM.");
            }
        }
        catch (HyperWardException failure)
        {
            string tail;
            try
            {
                host.SetTpmEnabled(false);
                tail = "The TPM was turned off again.";
            }
            catch (HyperWardException)
            {
                tail = "Turning the TPM off again also failed; check the VM's security settings.";
            }

            if (applied)
            {
                tail += " The key protector that was applied stays on the VM; Microsoft documents no method that removes it.";
            }

            throw new HyperWardException(failure.Code, $"{failure.Message} {tail}");
        }
    }
}
