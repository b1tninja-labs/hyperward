using System.Text;
using HyperWard.Core;
using NativeCim;
using NativeCim.Interop;

namespace HyperWard.Wmi;

/// <summary>
/// The security settings of a VM, and the two methods that change them. Written from Microsoft's pages for
/// Msvm_SecuritySettingData and Msvm_SecurityService, read raw on 2026-12-10 (docs/sources.md), and from what Microsoft's own
/// WMI libraries do (openvmm's petri, and microsoft/wmi).
///
/// **Turning a TPM on has not worked on a real host and can disrupt Hyper-V management.** Do not run it on a host that
/// matters; the operation stays unverified and opt-in until this is understood.
///
/// Microsoft's petri (microsoft/openvmm, petri/src/vm/hyperv/hyperv.psm1, New-CustomVM) does the same thing petri's own way:
/// it reads the VM's associated Msvm_SecuritySettingData, copies it with TpmEnabled set, and calls ModifySecuritySettings with
/// that whole instance, with no key protector call at all. That is what <see cref="SecuritySettingXml"/> now produces, so the
/// shape of the request matches Microsoft's code; whether it stops the crash is unknown and untested.
/// </summary>
public sealed partial class WmiBackend
{
    /// <summary>
    /// The properties of Msvm_SecuritySettingData that Microsoft's class page lists, in the order the page lists them. Every one
    /// is marked Required and read-only on the page; a newly created VM's are all false. They are listed here so that the
    /// embedded instance carries the setting the host reported rather than a hand-built two-property one, and so that a host that
    /// adds a property is a visible difference rather than a silent one.
    /// </summary>
    internal static readonly string[] SecurityProperties =
    [
        "TpmEnabled",
        "KsdEnabled",
        "ShieldingRequested",
        "DataProtectionRequested",
        "EncryptStateAndVmMigrationTraffic",
        "VirtualizationBasedSecurityOptOut",
    ];

    /// <summary>
    /// The VM's Msvm_SecuritySettingData as an embedded instance string, carrying the InstanceID, every property of
    /// <see cref="SecurityProperties"/> the host reported, and <paramref name="tpmEnabled"/> where asked. Returns null when the
    /// host did not show exactly one security setting for the VM, which is a refusal, not a default.
    /// </summary>
    internal static string? SecuritySettingXml(MiApplication app, MiSession session, Guid vmId, bool? tpmEnabled)
    {
        var found = RelatedSettings(session, vmId, "Msvm_SecuritySettingData");
        if (found.Count != 1)
        {
            return null;
        }

        var setting = found[0];
        var instanceId = setting["InstanceID"] as string;
        if (string.IsNullOrEmpty(instanceId))
        {
            return null;
        }

        var xml = new StringBuilder($"<INSTANCE CLASSNAME=\"Msvm_SecuritySettingData\">");
        xml.Append(Property("InstanceID", "string", Escape(instanceId)));
        foreach (var name in SecurityProperties)
        {
            if (setting[name] is bool value)
            {
                xml.Append(Property(name, "boolean", value ? "true" : "false"));
            }
        }

        if (tpmEnabled is bool tpm)
        {
            xml.Append(Property("TpmEnabled", "boolean", tpm ? "true" : "false"));
        }

        return xml.Append("</INSTANCE>").ToString();
    }

    /// <summary>One property of an embedded instance, escaped as XML text.</summary>
    private static string Property(string name, string type, string value) =>
        $"<PROPERTY NAME=\"{name}\" TYPE=\"{type}\"><VALUE>{value}</VALUE></PROPERTY>";

    private static string Escape(string value) => System.Security.SecurityElement.Escape(value) ?? string.Empty;

    /// <summary>
    /// Msvm_SecurityService.ModifySecuritySettings with the VM's whole security setting and <paramref name="tpmEnabled"/> changed.
    /// Unsafe on a real host so far; see the class comment.
    /// </summary>
    internal static void SetTpmEnabled(MiApplication app, MiSession session, MiInstance service, Guid vmId, bool tpmEnabled)
    {
        var xml = SecuritySettingXml(app, session, vmId, tpmEnabled)
            ?? throw new HyperWardException(
                ErrorCode.BackendFailure,
                "The host did not show exactly one Msvm_SecuritySettingData for the VM, so its TPM cannot be changed.");

        using var parameters = app.NewParameterSet();
        parameters.AddString("SecuritySettingData", xml);
        WaitForMethod(
            session,
            session.Invoke(Ns, service, "ModifySecuritySettings", parameters),
            tpmEnabled ? "enable tpm" : "disable tpm",
            MethodFamily.Management);
    }
}