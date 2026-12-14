using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;

namespace HyperWard.Gui.ViewModels;

/// <summary>Where the console port is and which certificates it may present.</summary>
public interface IConsolePins
{
    /// <summary>The port the Hyper-V service listens on.</summary>
    ushort Port { get; }

    /// <summary>The SHA-256 fingerprints, 64 lower-case hex digits each, a console connection may pin. Empty: do not connect.</summary>
    IReadOnlyList<string> Trusted();
}

/// <summary>One fingerprint the person gave with <c>--console-pin</c>; nothing else is accepted.</summary>
public sealed class FixedPin(string sha256) : IConsolePins
{
    public ushort Port => VmmsCertificatePins.ReadPort();

    public static bool IsFingerprint(string text) => text.Length == 64 && text.All(char.IsAsciiHexDigit);

    public IReadOnlyList<string> Trusted() => [sha256.ToLowerInvariant()];
}

/// <summary>
/// The certificates this computer's own Hyper-V management service records for its console: the <c>vmms</c> service certificate store
/// under <c>HKLM</c>, and the certificate named by <c>AuthCertificateHash</c> when an administrator configured one. Users can read
/// them; only administrators and SYSTEM can write them. So the first pin needs no trust-on-first-use: whatever answers on the console
/// port must hold the private key of a certificate an administrator, or vmms itself, put there. This trusts the local machine's
/// administrators, who control Hyper-V anyway.
/// </summary>
public sealed class VmmsCertificatePins : IConsolePins
{
    private const string Virtualization = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Virtualization";
    private const string ServiceStore = @"SOFTWARE\Microsoft\Cryptography\Services\vmms\SystemCertificates\MY\Certificates";
    private const ushort DefaultPort = 2179;

    public ushort Port => ReadPort();

    public static ushort ReadPort()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(Virtualization);
        return key?.GetValue("ListenerPort") is int port and > 0 and <= ushort.MaxValue ? (ushort)port : DefaultPort;
    }

    public static string Fingerprint(byte[] der) => Convert.ToHexStringLower(SHA256.HashData(der));

    /// <summary>
    /// The DER certificate in a registry certificate store's <c>Blob</c>: a run of elements, each a property id, a reserved word, a
    /// length and that many octets; property 32 is the certificate itself.
    /// </summary>
    public static bool TryReadCertificate(ReadOnlySpan<byte> blob, out byte[] der)
    {
        const uint CertificateElement = 32;
        der = [];
        while (blob.Length >= 12)
        {
            var id = BinaryPrimitives.ReadUInt32LittleEndian(blob);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(blob[8..]);
            if (length > blob.Length - 12)
            {
                return false;
            }

            if (id == CertificateElement)
            {
                der = blob.Slice(12, (int)length).ToArray();
                return der.Length > 0;
            }

            blob = blob[(12 + (int)length)..];
        }

        return false;
    }

    public IReadOnlyList<string> Trusted()
    {
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            var found = new List<string>();
            using (var store = machine.OpenSubKey(ServiceStore))
            {
                foreach (var name in store?.GetSubKeyNames() ?? [])
                {
                    using var entry = store!.OpenSubKey(name);
                    if (entry?.GetValue("Blob") is byte[] blob && TryReadCertificate(blob, out var der))
                    {
                        found.Add(Fingerprint(der));
                    }
                }
            }

            using var virtualization = machine.OpenSubKey(Virtualization);
            if (virtualization?.GetValue("AuthCertificateHash") is byte[] { Length: > 0 } thumbprint)
            {
                using var computer = new X509Store(StoreName.My, StoreLocation.LocalMachine);
                computer.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                foreach (var certificate in computer.Certificates.Find(X509FindType.FindByThumbprint, Convert.ToHexString(thumbprint), validOnly: false))
                {
                    found.Add(Fingerprint(certificate.RawData));
                    certificate.Dispose();
                }
            }

            return [.. found.Distinct()];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or CryptographicException)
        {
            return [];
        }
    }
}
