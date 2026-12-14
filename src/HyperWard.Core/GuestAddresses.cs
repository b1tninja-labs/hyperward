using System.Net;
using System.Net.Sockets;

namespace HyperWard.Core;

/// <summary>
/// The filter for the IP addresses a guest reports about itself. A guest controls those strings, so only text that parses as a
/// unicast IP address leaves the core, in canonical form, and only so many of them. What passes is still the guest's claim: it
/// may be another machine's address.
/// </summary>
public static class GuestAddresses
{
    /// <summary>The most addresses reported for one adapter.</summary>
    public const int MaxPerAdapter = 16;

    // A guest can report a very long array; no more than this many entries are looked at.
    private const int MaxExamined = 256;

    // An IPv6 address with an embedded IPv4 address is 45 characters; the rest is room for a zone.
    private const int MaxLength = 64;

    /// <summary>
    /// The reported strings that are usable addresses, in the order reported, without repeats, at most <see cref="MaxPerAdapter"/>.
    /// IPv4 must be the usual dotted quad. An IPv6 zone is removed (it numbers an interface inside the guest), and an
    /// IPv4-mapped address becomes the IPv4 address. Unspecified, loopback, multicast and broadcast addresses are dropped: a
    /// client that connected to a reported loopback address would reach itself.
    /// </summary>
    public static IReadOnlyList<string> Filter(IEnumerable<string?>? reported)
    {
        var kept = new List<string>();
        foreach (var text in (reported ?? []).Take(MaxExamined))
        {
            if (Normalize(text) is { } address && !kept.Contains(address))
            {
                kept.Add(address);
                if (kept.Count == MaxPerAdapter)
                {
                    break;
                }
            }
        }

        return kept.Count == 0 ? [] : kept;
    }

    private static string? Normalize(string? text)
    {
        if (text is null || text.Length is 0 or > MaxLength)
        {
            return null;
        }

        var zone = text.IndexOf('%');
        var bare = zone < 0 ? text : text[..zone];

        // IPAddress.TryParse also takes "1", "0x7f.1" and "[::1]:80", so the characters and the IPv4 form are checked here.
        if (!bare.All(c => char.IsAsciiHexDigit(c) || c is '.' or ':') || !IPAddress.TryParse(bare, out var address))
        {
            return null;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            if (zone >= 0 || address.ToString() != bare)
            {
                return null;
            }
        }
        else if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        var unusable = IPAddress.IsLoopback(address)
            || (address.AddressFamily == AddressFamily.InterNetwork
                ? bytes[0] == 0 || bytes[0] >= 224
                : address.Equals(IPAddress.IPv6Any) || address.IsIPv6Multicast);
        return unusable ? null : address.ToString();
    }
}
