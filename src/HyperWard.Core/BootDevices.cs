namespace HyperWard.Core;

/// <summary>
/// The generation 1 boot devices and the rules for a boot order, from Microsoft's <c>Msvm_VirtualSystemSettingData.BootOrder</c>
/// page: four values, each device once, 0 floppy, 1 CD-ROM, 2 IDE hard drive, 3 PXE boot, 4 SCSI hard drive, 5 to 65535 reserved.
/// The words are hyperward's. Generation 2 has no part in this: reordering its <c>BootSourceOrder</c> is not implemented.
/// </summary>
public static class BootDevices
{
    /// <summary>How many values the host's <c>BootOrder</c> holds.</summary>
    public const int Slots = 4;

    /// <summary>The words a request may use, for error messages.</summary>
    public const string Known = "floppy, cd, ide, pxe (or network), scsi";

    /// <summary>Why a generation 2 boot order is refused.</summary>
    public const string Generation2Unconfirmed =
        "A generation 2 boot order is not implemented: it is Msvm_VirtualSystemSettingData.BootSourceOrder (the old BootOrder is not used by a generation 2 VM), "
        + "a list of Msvm_BootSourceSettingData objects, and which of them is the DVD drive or a given disk is unconfirmed by anything Microsoft documents. "
        + "Use Hyper-V Manager or Set-VMFirmware for now.";

    /// <summary>The device code for a word, or false if it is not one. Case-sensitive, like the other words of a patch.</summary>
    public static bool TryCode(string? word, out ushort code)
    {
        switch (word)
        {
            case "floppy": code = 0; return true;
            case "cd": code = 1; return true;
            case "ide": code = 2; return true;
            case "pxe" or "network": code = 3; return true;
            case "scsi": code = 4; return true;
            default: code = 0; return false;
        }
    }

    /// <summary>The word for a device code. A code Microsoft reserves is <c>codeN</c>, so it survives a read-modify-write unchanged.</summary>
    public static string NameOf(ushort code) => code switch
    {
        0 => "floppy",
        1 => "cd",
        2 => "ide",
        3 => "pxe",
        4 => "scsi",
        _ => $"code{code}",
    };

    /// <summary>The code for a word that <see cref="NameOf"/> produced, including <c>codeN</c>.</summary>
    public static bool TryCodeOfReported(string? word, out ushort code) =>
        TryCode(word, out code)
        || (word is { Length: > 4 } && word.StartsWith("code", StringComparison.Ordinal)
            && ushort.TryParse(word.AsSpan(4), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out code)
            && code > 4 && word == $"code{code}");

    /// <summary>
    /// Checks a requested list: one to four known words, none twice (<c>pxe</c> and <c>network</c> are the same device) and returns
    /// them as canonical words.
    /// </summary>
    public static IReadOnlyList<string> Canonical(IReadOnlyList<string?> requested)
    {
        if (requested.Count is < 1 or > Slots)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"boot_order names one to {Slots} devices from {Known}; this names {requested.Count}.");
        }

        var seen = new HashSet<ushort>();
        var words = new List<string>();
        foreach (var word in requested)
        {
            if (!TryCode(word, out var code))
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, $"Unknown boot device '{word}'. Known: {Known}.");
            }

            if (!seen.Add(code))
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, $"boot_order names the device '{NameOf(code)}' twice; each device appears once.");
            }

            words.Add(NameOf(code));
        }

        return words;
    }

    /// <summary>
    /// The full order to write: the requested devices first, then the others in the order the host reports them now. The host
    /// needs all four values and none twice, so a partial request is completed from the current order (read-modify-write), and a
    /// current order that is not four distinct values is a failure to report, not something to write over. The host's list holds
    /// four of the five devices, so naming the one that is absent (usually scsi) drops the last of the others.
    /// </summary>
    public static IReadOnlyList<string> Merge(IReadOnlyList<string>? current, IReadOnlyList<string> requested)
    {
        if (current is null || current.Count != Slots || current.Distinct(StringComparer.Ordinal).Count() != Slots
            || current.Any(w => !TryCodeOfReported(w, out _)))
        {
            throw new HyperWardException(
                ErrorCode.BackendFailure, "The host did not report the VM's current BootOrder as four distinct devices, so the new order is not written over it.");
        }

        var merged = new List<string>(requested);
        merged.AddRange(current.Where(device => !requested.Contains(device, StringComparer.Ordinal)));
        // The host holds four values out of five devices, so naming the one that is not in the list pushes the last of the others out.
        return merged.Take(Slots).ToList();
    }
}
