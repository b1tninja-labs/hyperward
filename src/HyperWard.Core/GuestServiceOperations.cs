using System.Xml;

namespace HyperWard.Core;

/// <summary>What a backend reads from a VM's data exchange service. Every name and value was written by the guest, unbounded.</summary>
/// <param name="Reporting">Whether the service inside the guest is answering.</param>
/// <param name="Intrinsic">The items the guest operating system publishes itself (its name, version, addresses).</param>
/// <param name="Guest">The items other programs in the guest published.</param>
public sealed record GuestInfoRaw(bool Reporting, IReadOnlyList<KeyValuePair<string, string>> Intrinsic, IReadOnlyList<KeyValuePair<string, string>> Guest);

/// <summary>
/// What <c>get_guest_info</c> returns. Every name and value in <see cref="Os"/> and <see cref="Items"/> is untrusted: whoever
/// controls the guest chose it. It needs no agent and no password, only the guest's data exchange integration service.
/// </summary>
/// <param name="VmId">The VM.</param>
/// <param name="Reporting">False when the VM is off or its data exchange service does not answer; the maps are then empty.</param>
/// <param name="Os">What the guest operating system reports about itself, such as OSName, OSVersion and FullyQualifiedDomainName.</param>
/// <param name="Items">What programs in the guest published.</param>
/// <param name="Truncated">Whether items were left out because there were too many or one was too long.</param>
public sealed record GuestInfo(
    Guid VmId, bool Reporting, IReadOnlyDictionary<string, string> Os, IReadOnlyDictionary<string, string> Items, bool Truncated);

/// <summary>One file to copy from the host into a running VM.</summary>
/// <param name="Source">An absolute local path on the host, inside the policy's copy directories.</param>
/// <param name="Destination">An absolute path in the guest: a file, or an existing directory to put it in.</param>
/// <param name="Overwrite">Whether an existing file in the guest is replaced.</param>
/// <param name="CreateDirectories">Whether missing directories in the guest are made.</param>
public sealed record GuestCopyRequest(string Source, string Destination, bool Overwrite = false, bool CreateDirectories = false);

/// <summary>What <c>copy_file_to_guest</c> returns once Hyper-V reports the copy done.</summary>
/// <param name="VmId">The VM.</param>
/// <param name="Source">The host file that was read, with links resolved.</param>
/// <param name="Destination">The guest path asked for.</param>
/// <param name="Bytes">The host file's length when the copy was asked for.</param>
public sealed record GuestCopyInfo(Guid VmId, string Source, string Destination, long Bytes);

/// <summary>
/// The two operations that reach a guest through Hyper-V's integration services, with no agent, password or guest network:
/// reading what the guest publishes, and copying a host file into it. The C ABI and the broker both run these checks.
/// </summary>
public static class GuestServiceOperations
{
    /// <summary>The most items kept from each of the guest's two lists.</summary>
    public const int MaxItems = 128;

    /// <summary>The longest name kept, in characters (the longest Microsoft's data item page allows).</summary>
    public const int MaxNameChars = 1024;

    /// <summary>The longest value kept, in characters.</summary>
    public const int MaxValueChars = 1024;

    /// <summary>The longest guest destination path accepted.</summary>
    public const int MaxDestinationChars = 1024;

    /// <summary>Reads what a VM's guest publishes. Read, on the VM.</summary>
    public static GuestInfo GetInfo(Policy policy, IHyperVBackend backend, Guid vm)
    {
        policy.Require(Tier.Read, vm, "get_guest_info");
        var raw = backend.GetGuestInfo(vm);
        var truncated = false;
        var os = Bounded([.. raw.Intrinsic.Where(i => !IsDeprecationNotice(i))], ref truncated);
        var items = Bounded(raw.Guest, ref truncated);
        return new GuestInfo(vm, raw.Reporting, os, items, truncated);
    }

    /// <summary>
    /// Copies a host file into a running VM. Guest-exec, on the VM: a file put in a guest can be run there. The source must be
    /// an existing file, with one name, inside the policy's copy directories.
    /// </summary>
    public static GuestCopyInfo CopyFile(Policy policy, IHyperVBackend backend, Guid vm, GuestCopyRequest request)
    {
        policy.Require(Tier.GuestExec, vm, "copy_file_to_guest");
        if (request is null)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "A copy needs a source and a destination.");
        }

        var destination = RequireDestination(request.Destination);

        // Hyper-V expands environment variables in the source on the host, so a '%' could name a file the checks below never saw.
        if (request.Source?.Contains('%') == true)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "A source path cannot contain '%': Hyper-V would expand it on the host.");
        }

        var source = policy.CopyPaths.RequireDirectory(request.Source, "copy_file_to_guest");
        if (source.Contains('%') || !File.Exists(source))
        {
            throw new HyperWardException(ErrorCode.NotFound, $"There is no file at {source} that can be copied.");
        }

        policy.CopyPaths.RequireExistingFile(source, "copy_file_to_guest");
        var length = new FileInfo(source).Length;
        backend.CopyFileToGuest(vm, request with { Source = source, Destination = destination });
        return new GuestCopyInfo(vm, source, destination, length);
    }

    /// <summary>
    /// Reads one embedded Msvm_KvpExchangeDataItem as Hyper-V returns it (CIM-XML: PROPERTY elements named Name and Data).
    /// Returns null for anything else.
    /// </summary>
    public static KeyValuePair<string, string>? ParseDataItem(string? xml)
    {
        // The host builds this text around guest strings, so it is parsed with no DTD and no resolver, and only up to a bound.
        if (string.IsNullOrEmpty(xml) || xml.Length > 65536)
        {
            return null;
        }

        string? name = null;
        var data = string.Empty;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            string? property = null;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && reader.Name == "PROPERTY")
                {
                    property = reader.GetAttribute("NAME");
                }
                else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace)
                {
                    if (property == "Name")
                    {
                        name = reader.Value;
                    }
                    else if (property == "Data")
                    {
                        data = reader.Value;
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement && reader.Name == "PROPERTY")
                {
                    property = null;
                }
            }
        }
        catch (XmlException)
        {
            return null;
        }

        return string.IsNullOrEmpty(name) ? null : new KeyValuePair<string, string>(name, data);
    }

    /// <summary>
    /// A current host puts a sentence saying the key is deprecated where the guest's addresses used to be (seen 2026-12-14).
    /// That is not an address, so it is left out; list_vm_nics reports addresses.
    /// </summary>
    private static bool IsDeprecationNotice(KeyValuePair<string, string> item) =>
        item.Key is "NetworkAddressIPv4" or "NetworkAddressIPv6" or "RDPAddressIPv4" or "RDPAddressIPv6"
        && item.Value.StartsWith("The following Msvm_KvpExchangeDataItem.Name keys are deprecated", StringComparison.Ordinal);

    private static SortedDictionary<string, string> Bounded(IReadOnlyList<KeyValuePair<string, string>> items, ref bool truncated)
    {
        var kept = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in items)
        {
            if (kept.Count >= MaxItems || name.Length > MaxNameChars || value.Length > MaxValueChars)
            {
                truncated = true;
                continue;
            }

            kept[name] = value;
        }

        return kept;
    }

    private static string RequireDestination(string? destination)
    {
        var absolute = destination is { Length: > 0 and <= MaxDestinationChars }
            && !destination.Any(char.IsControl)
            && (destination[0] is '/' or '%' || (destination.Length >= 3 && char.IsAsciiLetter(destination[0]) && destination[1] == ':' && destination[2] == '\\'));
        return absolute
            ? destination!
            : throw new HyperWardException(
                ErrorCode.InvalidArgument,
                $"A destination is an absolute path in the guest, such as C:\\Temp\\file.txt or /tmp/file.txt, at most {MaxDestinationChars} characters.");
    }
}
