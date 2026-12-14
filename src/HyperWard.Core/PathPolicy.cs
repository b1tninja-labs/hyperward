using System.Text.RegularExpressions;

namespace HyperWard.Core;

/// <summary>
/// Where a file may be created or attached: directory roots the operator names in
/// HYPERWARD_POLICY_PATHS, separated by ';' (a space cannot separate, because "C:\Program Files" has one).
/// <para>
/// With no roots, every path-taking operation is refused. That is the opposite of the VM scope, where
/// an unset list means any VM, because "any path" would make the provision tier a host-wide file writer.
/// A path is checked when it is requested and cannot be made atomic with Hyper-V's own open, so roots
/// should be directories only the operator can write. <see cref="RequireExistingFile"/> narrows that gap and refuses a
/// hard-linked file; Hyper-V's own later open is still a separate open.
/// </para>
/// </summary>
public sealed partial class PathPolicy
{
    private static readonly string[] Reserved =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM0", "LPT0", "CONIN$", "CONOUT$",
        "COM\u00B9", "COM\u00B2", "COM\u00B3", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
    ];

    /// <summary>The setting that names attach roots, used in messages.</summary>
    public const string AttachSetting = "HYPERWARD_POLICY_PATHS";

    /// <summary>The setting that names export roots, used in messages.</summary>
    public const string ExportSetting = "HYPERWARD_POLICY_EXPORT_PATHS";

    /// <summary>The setting that names the roots files may be copied into a guest from, used in messages.</summary>
    public const string CopySetting = "HYPERWARD_POLICY_COPY_PATHS";

    private readonly List<string> _roots;

    /// <summary>Creates a policy from roots that <see cref="NormalizeRoot(string)"/> accepted.</summary>
    /// <param name="roots">The canonical roots.</param>
    /// <param name="setting">The setting the roots came from, named in messages.</param>
    public PathPolicy(IEnumerable<string> roots, string setting = AttachSetting)
    {
        _roots = [.. roots];
        Setting = setting;
    }

    /// <summary>No roots: nothing may be created or attached.</summary>
    public static PathPolicy None { get; } = new([]);

    /// <summary>No export roots: nothing may be exported, and no definition is read from an export root.</summary>
    public static PathPolicy NoExport { get; } = new([], ExportSetting);

    /// <summary>No copy roots: no host file may be copied into a guest.</summary>
    public static PathPolicy NoCopy { get; } = new([], CopySetting);

    /// <summary>The setting these roots came from (<see cref="AttachSetting"/> or <see cref="ExportSetting"/>), named in messages.</summary>
    public string Setting { get; }

    /// <summary>The roots, canonical and without a trailing separator.</summary>
    public IReadOnlyList<string> Roots => _roots;

    /// <summary>Parses the ';'-separated roots. Null or empty means none.</summary>
    /// <exception cref="HyperWardException">With <see cref="ErrorCode.InvalidArgument"/> for a root that is not a plain absolute directory path.</exception>
    public static PathPolicy Parse(string? text) => Parse(text, AttachSetting);

    /// <summary>Like <see cref="Parse(string?)"/> for the roots of <paramref name="setting"/> (messages name it).</summary>
    public static PathPolicy Parse(string? text, string setting)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return setting == AttachSetting ? None : new PathPolicy([], setting);
        }

        var roots = new List<string>();
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            roots.Add(NormalizeRoot(part, static letter => new DriveInfo(letter).DriveType, setting));
        }

        return new PathPolicy(roots, setting);
    }

    /// <summary>
    /// Checks a root's shape without touching the disk (a root that does not exist yet fails when it is used, not when
    /// the policy loads). It must be an absolute drive path, not a drive's top, and not the Windows directory or below it.
    /// </summary>
    public static string NormalizeRoot(string root) => NormalizeRoot(root, static letter => new DriveInfo(letter).DriveType);

    /// <summary>
    /// <see cref="NormalizeRoot(string)"/> with the drive-type lookup injected, so the rule can be tested without a share or an optical
    /// drive. The lookup takes the drive letter and may throw <see cref="ArgumentException"/> for a drive it cannot inspect, which passes.
    /// </summary>
    public static string NormalizeRoot(string root, Func<string, DriveType> driveTypeOf) => NormalizeRoot(root, driveTypeOf, AttachSetting);

    /// <summary><see cref="NormalizeRoot(string, Func{string, DriveType})"/> naming <paramref name="setting"/> in its messages.</summary>
    public static string NormalizeRoot(string root, Func<string, DriveType> driveTypeOf, string setting)
    {
        var full = Shape(root, setting);
        if (full.Length <= 3)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"{setting}: '{root}' is a whole drive, which is too wide to be a root.");
        }

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (windows.Length > 0 && IsUnder(full, windows.TrimEnd('\\')))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"{setting}: '{root}' is the Windows directory or inside it.");
        }

        // Files made under a root should live on this machine's own disks, not on a share or a removable or optical drive.
        try
        {
            if (driveTypeOf(full[..1]) is DriveType.Network or DriveType.Removable or DriveType.CDRom)
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, $"{setting}: '{root}' is not on a local fixed drive.");
            }
        }
        catch (ArgumentException)
        {
        }

        return full.TrimEnd('\\');
    }

    /// <summary>A copy that keeps only roots both policies hold (a root inside one of the other's roots stays). It never widens.</summary>
    public PathPolicy Intersect(PathPolicy other) =>
        new(_roots.Where(r => other._roots.Any(o => IsUnder(r, o))).Concat(other._roots.Where(o => _roots.Any(r => IsUnder(o, r)))).Distinct(StringComparer.OrdinalIgnoreCase), Setting);

    /// <summary>
    /// The first pair of roots, one here and one in <paramref name="other"/>, where one is inside the other or they are equal
    /// (whole segments, after links are followed), as a message; null if the two sets are disjoint. Used to refuse a
    /// configuration whose export roots overlap its attach roots, which would let a caller attach back what it exported.
    /// </summary>
    public string? FindOverlap(PathPolicy other)
    {
        foreach (var mine in _roots)
        {
            var a = FollowLinks(mine);
            foreach (var theirs in other._roots)
            {
                var b = FollowLinks(theirs);
                if (IsUnder(a, b) || IsUnder(b, a) || IsUnder(mine, theirs) || IsUnder(theirs, mine))
                {
                    return $"{Setting} root '{mine}' is inside, contains or equals {other.Setting} root '{theirs}'";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Returns the canonical path if it may be created or attached: inside a root after links are followed,
    /// of the given extension, and a shape Windows treats as an ordinary file name.
    /// </summary>
    /// <param name="path">What the caller asked for.</param>
    /// <param name="extension">The extension it must have, with the dot (".vhdx").</param>
    /// <param name="operation">The operation, for the message.</param>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.InvalidArgument"/> for a malformed path, <see cref="ErrorCode.PolicyDenied"/> for one outside the roots.</exception>
    public string RequireFile(string? path, string extension, string operation)
    {
        var full = Shape(path, "path");
        if (!full.EndsWith(extension, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(full).Length == extension.Length)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"A path here must end in {extension}.");
        }

        // A link under a root can end in a file of another kind; the extension is checked on where the path really leads.
        var resolved = Contain(full, operation);
        return resolved.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
            ? resolved
            : throw new HyperWardException(ErrorCode.InvalidArgument, $"{full} leads to a file that does not end in {extension}.");
    }

    /// <summary>Like <see cref="RequireFile"/> for a directory, which has no extension.</summary>
    public string RequireDirectory(string? path, string operation) => Contain(Shape(path, "path"), operation);

    /// <summary>
    /// For a file that already exists and that hyperward is about to attach, export over or import from. It opens the file
    /// once, with no access rights, and refuses it if the file has more than one hard link (the in-root name may be a
    /// second name for a file outside the roots, which the string check cannot see), or if the path the open really
    /// reached is outside the roots (so a link swapped in between the string check and this open is caught). Any failure to
    /// learn either fact refuses. This is one open by hyperward; Hyper-V's own later open is a separate open, so a swap in
    /// that last window is still possible in a directory others can write.
    /// </summary>
    /// <param name="path">A path <see cref="RequireFile"/> or <see cref="RequireDirectory"/> already accepted.</param>
    /// <param name="operation">The operation, for the message.</param>
    /// <exception cref="HyperWardException"><see cref="ErrorCode.PolicyDenied"/>.</exception>
    public void RequireExistingFile(string path, string operation)
    {
        uint links;
        string final;
        try
        {
            (links, final) = FileHandleInfo.Inspect(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new HyperWardException(ErrorCode.PolicyDenied, $"Policy denies {operation}: {path} could not be checked for hard links ({ex.Message}).");
        }

        if (links != 1)
        {
            throw new HyperWardException(
                ErrorCode.PolicyDenied,
                $"Policy denies {operation}: {path} has {links} hard links, so its name here may be a second name for a file outside the allowed directories.");
        }

        if (!ContainsFinal(final))
        {
            throw new HyperWardException(ErrorCode.PolicyDenied, $"Policy denies {operation}: {path} opens to {final}, which is outside the allowed directories.");
        }
    }

    private bool ContainsFinal(string final)
    {
        foreach (var root in _roots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            string real;
            try
            {
                real = FileHandleInfo.FinalPathOf(root);
            }
            catch (IOException)
            {
                real = FollowLinks(root);
            }

            if (IsUnder(final, real) || IsUnder(final, FollowLinks(root)))
            {
                return true;
            }
        }

        return false;
    }

    private string Contain(string full, string operation)
    {
        if (_roots.Count == 0)
        {
            throw new HyperWardException(
                ErrorCode.PolicyDenied, $"Policy denies {operation}: no directory is allowed, so every call of this kind is refused. Only the operator can allow directories: set {Setting} (in the broker config, the matching key of the caller's entry).");
        }

        var resolved = FollowLinks(full);
        foreach (var root in _roots)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            if (IsUnder(resolved, FollowLinks(root)))
            {
                return resolved;
            }
        }

        throw new HyperWardException(ErrorCode.PolicyDenied, $"Policy denies {operation}: {full} is outside the allowed directories. Use a path inside one of them; only the operator can add directories (HYPERWARD_POLICY_PATHS, or \"paths\" in the broker config).");
    }

    /// <summary>
    /// The shape rules: an absolute local path with a drive letter and backslashes, no device or extended prefix, no
    /// stream, no wildcard, no ".." or "." segment, no reserved device name, no trailing dot or space.
    /// </summary>
    internal static string Shape(string? path, string what)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 240 || !DriveRoot().IsMatch(path))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"A {what} must be an absolute local path such as C:\\dir\\file, at most 240 characters.");
        }

        if (path.Any(c => char.IsControl(c) || c is '<' or '>' or '"' or '|' or '?' or '*' or '/') || path.IndexOf(':', 2) >= 0)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"A {what} has no slash, wildcard, control character or stream, and uses backslashes.");
        }

        var rest = path[3..].TrimEnd('\\');
        foreach (var segment in rest.Length == 0 ? [] : rest.Split('\\'))
        {
            var name = segment.Contains('.') ? segment[..segment.IndexOf('.')] : segment;
            if (segment.Length == 0 || segment is "." or ".." || segment.EndsWith('.') || segment.EndsWith(' ')
                || Reserved.Contains(name.TrimEnd(), StringComparer.OrdinalIgnoreCase))
            {
                throw new HyperWardException(ErrorCode.InvalidArgument, $"A {what} has a segment Windows does not treat as an ordinary name: '{segment}'.");
            }
        }

        return Path.GetFullPath(path);
    }

    /// <summary>Whole-segment, case-insensitive containment ("C:\vm" does not contain "C:\vm2").</summary>
    internal static bool IsUnder(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves junctions and symbolic links in every existing part of the path, so a link under a root cannot lead
    /// outside it. Parts that do not exist yet (the file about to be made) are kept as written.
    /// </summary>
    internal static string FollowLinks(string full)
    {
        var current = full[..3];
        foreach (var segment in full[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.ResolveLinkTarget(true) is { } target)
            {
                current = target.FullName;
            }
        }

        return current;
    }

    [GeneratedRegex(@"^[A-Za-z]:\\")]
    private static partial Regex DriveRoot();
}
