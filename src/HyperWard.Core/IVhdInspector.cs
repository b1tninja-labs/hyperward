using System.Collections.Concurrent;

namespace HyperWard.Core;

/// <summary>The kind of a virtual disk file, as its header says.</summary>
public enum VhdType
{
    /// <summary>The whole size is allocated in the file.</summary>
    Fixed,
    /// <summary>Grows as it is written.</summary>
    Dynamic,
    /// <summary>Stores only the changes against a parent, so reading it reaches the parent file.</summary>
    Differencing,
}

/// <summary>What an inspector read from one disk file.</summary>
/// <param name="Valid">False if the file is not a usable virtual disk (the inspector may also throw <see cref="VhdFormatException"/>).</param>
/// <param name="Type">Fixed, dynamic or differencing.</param>
/// <param name="VirtualSizeBytes">The size the guest sees.</param>
/// <param name="ParentPaths">
/// Every path the parent locator names, as written (absolute or relative to the child's directory; the check resolves both).
/// Hyper-V tries them in turn, so each is treated as a parent. Empty unless <paramref name="Type"/> is differencing.
/// </param>
/// <param name="Identity">An opaque identifier for this file's contents (for a VHDX, the Virtual Disk ID, the DataWriteGuid and the FileWriteGuid joined with colons); empty if none. Used only to recognise a loop.</param>
public sealed record VhdInfo(bool Valid, VhdType Type, long VirtualSizeBytes, IReadOnlyList<string> ParentPaths, string Identity);

/// <summary>A file is not a well-formed virtual disk. The message is shown to the caller.</summary>
public sealed class VhdFormatException(string message) : Exception(message);

/// <summary>
/// Reads a virtual disk file's header. A VHDX reader plugs in here; nothing in this assembly parses the format.
/// Implementations take a canonical path that already passed <see cref="PathPolicy"/>, must open it read-only, and throw
/// <see cref="VhdFormatException"/> for a file that is malformed. Any other exception is treated as a refusal too.
/// </summary>
public interface IVhdInspector
{
    /// <summary>Reads the file's header.</summary>
    VhdInfo Inspect(string canonicalPath);
}

/// <summary>
/// The default: no reader. <see cref="Inspect"/> throws <see cref="VhdInspectorUnavailableException"/>, and
/// <see cref="DiskOperations.Attach"/> then attaches an existing file only if this process made it, or the policy's
/// <see cref="Policy.TrustExistingDisks"/> is on. Failing closed is the point: without a reader the parent chain of a file
/// someone else made cannot be known.
/// </summary>
public sealed class NoVhdInspector : IVhdInspector
{
    /// <summary>The shared instance.</summary>
    public static NoVhdInspector Instance { get; } = new();

    /// <inheritdoc />
    public VhdInfo Inspect(string canonicalPath) => throw new VhdInspectorUnavailableException();
}

/// <summary>Raised by <see cref="NoVhdInspector"/>: there is no disk reader in this process.</summary>
public sealed class VhdInspectorUnavailableException() : Exception("No VHD inspector is configured.");

/// <summary>Files this process made (standalone fixed or dynamic disks, with no parent), remembered by canonical path.</summary>
internal static class MadeDisks
{
    private static readonly ConcurrentDictionary<string, byte> Paths = new(StringComparer.OrdinalIgnoreCase);

    public static void Add(string canonicalPath) => Paths[canonicalPath] = 0;

    public static bool Contains(string canonicalPath) => Paths.ContainsKey(canonicalPath);
}
