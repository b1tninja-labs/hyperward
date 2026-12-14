using HyperWard.Core;
using NativeCim;

namespace HyperWard.Wmi;

/// <summary>
/// The Host Guardian Service client of the real backend: namespace <c>root\Microsoft\Windows\Hgs</c>, provider HgsClientWmi.
/// Written from Microsoft Learn's hgsclientwmi pages (<c>msft-hgsguardian-newbygeneratecertificates</c>,
/// <c>msft-hgskeyprotector-newbyguardians</c>), then confirmed against the MOF the provider installs
/// (<c>C:\Windows\System32\wbem\HgsClientWmi.mof</c>), read on 2026-12-10 (docs/sources.md). Never run against a host.
/// </summary>
/// <remarks>
/// The native calls are kept to this class's three methods. Everything that can be decided without a provider (the WQL text, the
/// parameter sets, reading RawData out of the output) is in <see cref="HgsWmi"/> and is tested.
/// </remarks>
public sealed class HgsWmiClient(MiApplication app, MiSession session) : IHgsClient
{
    /// <inheritdoc />
    public bool GuardianExists(string name) => session.QueryInstances(HgsWmi.Namespace, HgsWmi.GuardianQuery(name)).Count > 0;

    /// <inheritdoc />
    public void CreateGuardian(string name)
    {
        using var parameters = HgsWmi.NewGuardianParameters(app, name);
        var output = session.InvokeStatic(HgsWmi.Namespace, HgsWmi.GuardianClass, HgsWmi.NewGuardianMethod, parameters);
        TpmLogic.RequireSuccess(output["ReturnValue"], "Creating the guardian");
    }

    /// <inheritdoc />
    public byte[] NewKeyProtector(string guardianName)
    {
        // The guardian is read back by name, also right after it was created, because NewByGenerateCertificates's output reaches
        // nativecim only as a snapshot, not as an instance that can be passed on as Owner.
        var guardians = session.QueryOwned(HgsWmi.Namespace, HgsWmi.GuardianQuery(guardianName));
        try
        {
            if (guardians.Count != 1)
            {
                throw new HyperWardException(
                    ErrorCode.BackendFailure,
                    $"The host shows {guardians.Count} guardians named '{guardianName}', not exactly one, so no key protector was made.");
            }

            using var parameters = HgsWmi.NewKeyProtectorParameters(app, guardians[0]);
            var output = session.InvokeStatic(HgsWmi.Namespace, HgsWmi.KeyProtectorClass, HgsWmi.NewKeyProtectorMethod, parameters);
            TpmLogic.RequireSuccess(output["ReturnValue"], "Creating the key protector");
            return HgsWmi.RawDataOf(output);
        }
        finally
        {
            foreach (var guardian in guardians)
            {
                guardian.Dispose();
            }
        }
    }
}

/// <summary>The parts of the HGS client WMI calls that need no provider: names, WQL, parameter sets and output reading.</summary>
public static class HgsWmi
{
    /// <summary>The namespace of the HGS client provider, in the slash form nativecim and the Hyper-V namespace use.</summary>
    public const string Namespace = "root/Microsoft/Windows/Hgs";

    /// <summary>MSFT_HgsGuardian.</summary>
    public const string GuardianClass = "MSFT_HgsGuardian";

    /// <summary>MSFT_HgsGuardian's class method that makes a guardian and its certificates.</summary>
    public const string NewGuardianMethod = "NewByGenerateCertificates";

    /// <summary>MSFT_HgsKeyProtector.</summary>
    public const string KeyProtectorClass = "MSFT_HgsKeyProtector";

    /// <summary>MSFT_HgsKeyProtector's class method that makes a key protector.</summary>
    public const string NewKeyProtectorMethod = "NewByGuardians";

    /// <summary>WQL for the guardian of that name. The name is escaped as a WQL string literal.</summary>
    public static string GuardianQuery(string name) =>
        $"SELECT * FROM {GuardianClass} WHERE Name = '{WmiBackend.WqlString(name)}'";

    /// <summary>NewByGenerateCertificates(Name, GenerateCertificates=true). The caller disposes the set.</summary>
    public static MiInstance NewGuardianParameters(MiApplication app, string name)
    {
        var parameters = app.NewParameterSet();
        try
        {
            parameters.AddString("Name", name);
            parameters.AddBoolean("GenerateCertificates", true);
            return parameters;
        }
        catch
        {
            parameters.Dispose();
            throw;
        }
    }

        /// <summary>
    /// NewByGuardians(AllowUntrustedRoot=true, Owner=guardian). The MOF the provider installs declares five parameters:
    /// <c>AllowUntrustedRoot</c>, <c>AllowExpired</c>, <c>Owner</c>, <c>Guardian[]</c> and the out <c>cmdletOutput</c>; the provider
    /// binary's internal <c>KeyProtectorFromGuardians(const HgsGuardian*, void*, int, int, HgsKeyProtector*, ErrorContext*)</c> has
    /// the two booleans as real parameters. <c>AllowExpired</c> and <c>Guardian[]</c> are still left out here: neither is set by
    /// this route (an <c>AllowUntrustedRoot</c> guardian is self-signed and its certificates are made now, so none can be expired,
    /// and <c>Guardian[]</c> names extra guardians to grant access to, which a fresh protector has none of). Whether the provider
    /// requires them to be present rather than defaulted is unconfirmed and is row <c>wmi.keyprotector-equivalence</c>.
    /// The caller disposes the set.
    /// </summary>
    public static MiInstance NewKeyProtectorParameters(MiApplication app, MiInstance guardian)
    {
        var parameters = app.NewParameterSet();
        try
        {
            parameters.AddBoolean("AllowUntrustedRoot", true);
            parameters.AddInstance("Owner", guardian);
            return parameters;
        }
        catch
        {
            parameters.Dispose();
            throw;
        }
    }

    /// <summary>
    /// <c>cmdletOutput.RawData</c> of NewByGuardians's output. The returned array is the one in the snapshot (no copy is made), so the
    /// caller's zeroing clears it. Its contents are never put in an error.
    /// </summary>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.BackendFailure"/> when the output has no byte array.</exception>
    public static byte[] RawDataOf(CimInstance output)
    {
        if (output["cmdletOutput"] is CimInstance nested && nested["RawData"] is byte[] raw)
        {
            return raw;
        }

        throw new HyperWardException(ErrorCode.BackendFailure, "The host's key protector service returned no RawData, so the TPM was not changed.");
    }
}
