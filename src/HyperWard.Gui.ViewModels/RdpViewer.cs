using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace HyperWard.Gui.ViewModels;

/// <summary>
/// An address to hand to the viewer. Whatever its source (typed, or chosen from what the guest reports) it is untrusted: only a literal IP
/// address in its usual spelling passes, never a host name, an option or anything with a space.
/// </summary>
public static class GuestAddress
{
    public static bool TryParse(string? text, out IPAddress address)
    {
        address = IPAddress.None;
        if (text is null || text.Length is 0 or > 45 || !text.All(c => char.IsAsciiHexDigit(c) || c is ':' or '.'))
        {
            return false;
        }

        if (!text.Contains(':'))
        {
            // IPAddress.TryParse also takes "1", "0x7f.1" and octal parts; only plain dotted decimal is accepted here.
            var parts = text.Split('.');
            if (parts.Length != 4 || !parts.All(p => byte.TryParse(p, out var b) && b.ToString(System.Globalization.CultureInfo.InvariantCulture) == p))
            {
                return false;
            }
        }

        if (!IPAddress.TryParse(text, out var parsed))
        {
            return false;
        }

        var multicast = parsed.AddressFamily == AddressFamily.InterNetworkV6 ? parsed.IsIPv6Multicast : parsed.GetAddressBytes()[0] is >= 224 and <= 239;
        if (multicast || parsed.Equals(IPAddress.Any) || parsed.Equals(IPAddress.IPv6Any) || parsed.Equals(IPAddress.Broadcast))
        {
            return false;
        }

        address = parsed;
        return true;
    }
}

/// <summary>Starts a program. Tests replace it.</summary>
public interface IProcessStarter
{
    void Start(ProcessStartInfo start);
}

/// <inheritdoc />
public sealed class ProcessStarter : IProcessStarter
{
    public void Start(ProcessStartInfo start)
    {
        using var process = Process.Start(start);
    }
}

/// <summary>
/// The external RDP viewer, rdpkit's <c>rdpwin</c>. Its command line takes <c>--host HOST[:PORT]</c> and no account or password; it
/// asks for those in its own window and shows the server's certificate fingerprint before signing in. hyperward passes the address
/// and nothing else.
/// </summary>
public static class RdpViewer
{
    public const string PathVariable = "HYPERWARD_GUI_VIEWER";
    public const string FileName = "rdpwin.exe";

    // rdpwin reads these when they are set, and with all of them would sign in to --host without asking.
    private static readonly string[] AccountVariables = ["RDP_USER", "RDP_DOMAIN", "RDP_PASSWORD"];

    /// <summary>
    /// <c>--viewer</c>, else <c>HYPERWARD_GUI_VIEWER</c>, else <c>rdpwin.exe</c> beside the GUI. The PATH and the working directory are
    /// not searched. A configured path that does not qualify is not replaced by another.
    /// </summary>
    public static string? Find(string? configured, Func<string, string?> environment, string appDirectory)
    {
        var path = configured ?? environment(PathVariable);
        if (string.IsNullOrEmpty(path))
        {
            path = Path.Combine(appDirectory, FileName);
        }

        return IsUsable(path) ? path : null;
    }

    public static bool IsUsable(string path) =>
        Path.IsPathFullyQualified(path)
        && !path.StartsWith(@"\\", StringComparison.Ordinal)
        && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        && File.Exists(path);

    /// <summary>The process to start: no shell, the address as its own argument, and no account in the environment.</summary>
    public static ProcessStartInfo StartInfo(string viewer, IPAddress address)
    {
        var start = new ProcessStartInfo(viewer)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(viewer)!,
        };
        start.ArgumentList.Add("--host");

        // rdpwin adds the default port itself, except to a text with a colon, where an IPv6 address needs [..]:port.
        start.ArgumentList.Add(address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]:3389" : address.ToString());
        foreach (var name in AccountVariables)
        {
            start.Environment.Remove(name);
        }

        return start;
    }
}
