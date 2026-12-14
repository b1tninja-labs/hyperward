namespace HyperWard.Core;

/// <summary>A file is not an ISO 9660 volume as far as the inspector can tell. The message is shown to the caller.</summary>
public sealed class IsoFormatException(string message) : Exception(message);

/// <summary>
/// Says whether a file is an ISO 9660 volume before a VM is given it as a DVD. Optional, unlike <see cref="IVhdInspector"/>:
/// an ISO image names no other host file, so nothing escapes the allowed directories when none is configured. Implementations
/// take a canonical path that already passed <see cref="PathPolicy"/>, open it read-only and throw
/// <see cref="IsoFormatException"/> for a file that is not such a volume. Any other exception is treated as a refusal too.
/// </summary>
public interface IIsoInspector
{
    /// <summary>Returns normally if the file may be inserted.</summary>
    void Inspect(string canonicalPath);
}

/// <summary>The default: no reader, so nothing is checked beyond the path rules.</summary>
public sealed class NoIsoInspector : IIsoInspector
{
    /// <summary>The shared instance.</summary>
    public static NoIsoInspector Instance { get; } = new();

    /// <inheritdoc />
    public void Inspect(string canonicalPath)
    {
    }
}
