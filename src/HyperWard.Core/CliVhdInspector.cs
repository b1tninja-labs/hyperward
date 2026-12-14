using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace HyperWard.Core;

/// <summary>Settings for <see cref="CliVhdInspector"/>.</summary>
public sealed class CliVhdInspectorOptions
{
    /// <summary>The environment variable that names the executable.</summary>
    public const string ExeVariable = "HYPERWARD_VHDKIT_CLI";

    /// <summary>The environment variable that sets <see cref="Timeout"/>, in milliseconds.</summary>
    public const string TimeoutVariable = "HYPERWARD_VHDKIT_CLI_TIMEOUT_MS";

    /// <summary>The longest wall-clock time one inspection may take before the process tree is killed.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>The most standard output read; one byte more kills the process.</summary>
    public int MaxOutputBytes { get; init; } = 1024 * 1024;

    /// <summary>Passed as <c>--max-bytes</c>: the most the CLI may read from the disk file.</summary>
    public long MaxFileBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>Passed as <c>--max-entries</c>: the most table entries the CLI may walk.</summary>
    public int MaxEntries { get; init; } = 256;

    /// <summary>Per-process memory limit of the job the child runs in; a child that needs more is killed by Windows.</summary>
    public long MaxProcessMemoryBytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>Most processes alive at once in the child's job. 1 means the child cannot start another process.</summary>
    public int MaxActiveProcesses { get; init; } = 1;

    /// <summary>For tests: runs with the child's process id after the child is in its job and before the supervisor waits, so a failing wait can be injected.</summary>
    internal Action<int>? BeforeWait { get; init; }

    /// <summary>For tests: runs with the child's process id as soon as the child has been created, while the pipe end it was given is still inheritable.</summary>
    internal Action<int>? AfterStart { get; init; }

    /// <summary>For tests: how long the pipes may stay open after the child itself exited (a descendant holding them open is not an inspection). Production keeps the 1 s default.</summary>
    internal TimeSpan DrainGrace { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Refuse an executable, or a directory holding it (or any ancestor of it), that anyone but SYSTEM, Administrators,
    /// TrustedInstaller and the service account may write. On by default; a test that builds its
    /// stub under a user-writable directory turns it off.
    /// </summary>
    public bool RequireProtectedLocation { get; init; } = true;
}

/// <summary>
/// Reads a virtual disk's header by running the <c>vhdkit-cli inspect</c> executable as a child process, so the parser of a
/// hostile file runs outside the privileged broker. The child gets the disk path as one argument (never a command line
/// string), an empty environment except SystemRoot, no standard input, an empty scratch directory as its working directory,
/// a 1 MiB cap on standard output and one total wall-clock deadline (process exit and output drain together), after which its
/// whole process tree is killed. It runs inside a job object (kill on close, 512 MiB per process, one process alive at once by
/// default), so every exit path of the supervisor, including an exception, ends the tree. The child runs with the broker's own
/// token (see docs/threat-model.md); the job, the empty environment and the read-only use of the disk are what confine it. Its single JSON line
/// is parsed strictly; anything else is a refusal. The CLI's own message text is never repeated to the caller, because it may
/// quote bytes from the file.
/// </summary>
public sealed class CliVhdInspector : IVhdInspector
{
    private const long MaxVirtualSize = 64L * 1024 * 1024 * 1024 * 1024;
    private const int MaxParentPaths = 16;
    private const int MaxParentEntries = 64;
    private const int MaxStringChars = 4096;

    private const string Name = "VHD inspector";

    private readonly string _exe;
    private readonly CliVhdInspectorOptions _options;

    /// <summary>Creates an inspector for the executable at <paramref name="exePath"/>.</summary>
    /// <exception cref="HyperWardException">With <see cref="ErrorCode.InvalidArgument"/> if the path is not an absolute path to an existing file, or is writable by non-administrators.</exception>
    public CliVhdInspector(string exePath, CliVhdInspectorOptions? options = null)
    {
        _options = options ?? new CliVhdInspectorOptions();
        if (_options.Timeout < TimeSpan.FromMilliseconds(100) || _options.Timeout > TimeSpan.FromMinutes(5))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, "The VHD inspector timeout must be between 100 ms and 5 minutes.");
        }

        _exe = ValidateExecutable(exePath, _options.RequireProtectedLocation, Name);
    }

    /// <summary>
    /// Builds the inspector the settings ask for: <see cref="NoVhdInspector"/> when <paramref name="exePath"/> is null or blank
    /// (deny by default stays), the CLI inspector when it is valid, and, when the setting is present but unusable, an inspector
    /// that refuses every disk with the reason. A bad setting must never fall back to trusting files.
    /// </summary>
    public static IVhdInspector FromSettings(string? exePath, string? timeoutMs = null)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return NoVhdInspector.Instance;
        }

        try
        {
            var options = new CliVhdInspectorOptions();
            if (!string.IsNullOrWhiteSpace(timeoutMs))
            {
                if (!int.TryParse(timeoutMs, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ms))
                {
                    throw new HyperWardException(ErrorCode.InvalidArgument, $"{CliVhdInspectorOptions.TimeoutVariable} must be a whole number of milliseconds.");
                }

                options = new CliVhdInspectorOptions { Timeout = TimeSpan.FromMilliseconds(ms) };
            }

            return new CliVhdInspector(exePath.Trim(), options);
        }
        catch (HyperWardException ex)
        {
            return new RefusingInspector(ex.Message);
        }
    }

    /// <summary>The same, read from HYPERWARD_VHDKIT_CLI and HYPERWARD_VHDKIT_CLI_TIMEOUT_MS.</summary>
    public static IVhdInspector FromEnvironment() =>
        FromSettings(
            Environment.GetEnvironmentVariable(CliVhdInspectorOptions.ExeVariable),
            Environment.GetEnvironmentVariable(CliVhdInspectorOptions.TimeoutVariable));

    /// <inheritdoc />
    public VhdInfo Inspect(string canonicalPath)
    {
        if (string.IsNullOrEmpty(canonicalPath) || !Path.IsPathFullyQualified(canonicalPath) || canonicalPath.Any(c => c < ' ' || c == '\u007f'))
        {
            throw new VhdFormatException("The disk path is not an absolute path.");
        }

        var run = Run(canonicalPath);
        return Interpret(run.ExitCode, run.Output);
    }

    private ConfinedProcess.Result Run(string diskPath) =>
        ConfinedProcess.Run(
            _exe,
            [
                "inspect",
                "--max-bytes",
                _options.MaxFileBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--max-entries",
                _options.MaxEntries.ToString(System.Globalization.CultureInfo.InvariantCulture),
                diskPath,
            ],
            new ConfinedProcess.Limits(Name, "hw-vhdkit-", _options.Timeout, _options.MaxOutputBytes, _options.MaxProcessMemoryBytes, _options.MaxActiveProcesses, _options.DrainGrace, _options.BeforeWait, _options.AfterStart));

    private VhdInfo Interpret(int exitCode, byte[] output)
    {
        switch (exitCode)
        {
            case 0:
                return Parse(output);
            case 2:
                throw new VhdFormatException("The disk file is not a valid VHDX (reported by the inspector).");
            case 3:
                throw new HyperWardException(ErrorCode.BackendFailure, "The VHD inspector refused the file as exceeding its limits (kind: limit).");
            case 4:
                throw new HyperWardException(ErrorCode.BackendFailure, "The VHD inspector could not read the file or was misused (kind: io or usage).");
            default:
                throw new HyperWardException(ErrorCode.BackendFailure, $"The VHD inspector failed with exit code {exitCode} (kind: crash).");
        }
    }

    private VhdInfo Parse(byte[] output)
    {
        try
        {
            return ParseCore(output);
        }
        catch (InvalidOperationException)
        {
            // A string that holds an escaped lone surrogate ("\ud800") cannot be read as text; that refuses the answer.
            throw Bad("a string in it is not valid text");
        }
    }

    private VhdInfo ParseCore(byte[] output)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(output);
        }
        catch (DecoderFallbackException)
        {
            throw Bad("its output is not UTF-8");
        }

        if (text.EndsWith("\r\n", StringComparison.Ordinal))
        {
            text = text[..^2];
        }
        else if (text.EndsWith('\n'))
        {
            text = text[..^1];
        }

        if (text.Length == 0)
        {
            throw Bad("it printed nothing");
        }

        if (text.Contains('\n') || text.Contains('\r'))
        {
            throw Bad("it printed more than one line");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 8, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, AllowDuplicateProperties = false });
        }
        catch (JsonException)
        {
            throw Bad("its output is not JSON");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw Bad("its output is not an object");
            }

            if (Field(root, "ok").ValueKind != JsonValueKind.True)
            {
                throw Bad("it exited 0 without ok:true");
            }

            var type = Str(root, "disk_type", 32);
            var virtualSize = Num(root, "virtual_size", 1, MaxVirtualSize);
            var blockSize = Num(root, "block_size", 1, 256L * 1024 * 1024);
            if ((blockSize & (blockSize - 1)) != 0)
            {
                throw Bad("block_size is not a power of two");
            }

            RequireSector(Num(root, "logical_sector_size", 1, 4096), "logical_sector_size");
            RequireSector(Num(root, "physical_sector_size", 1, 4096), "physical_sector_size");
            var diskId = Guid_(root, "virtual_disk_id", false);
            var dataWrite = Guid_(root, "data_write_guid", false);
            var fileWrite = Guid_(root, "file_write_guid", false);
            var logPending = Field(root, "log_pending");
            if (logPending.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw Bad("log_pending is not a boolean");
            }

            var bytesRead = Num(root, "bytes_read", 0, long.MaxValue);
            if (bytesRead > _options.MaxFileBytes)
            {
                throw Bad("bytes_read is above the limit it was given");
            }

            var parentPaths = StringArray(root, "parent_paths", MaxParentPaths, requireNoControl: true);
            ParentEntries(root);
            _ = Guid_(root, "parent_linkage", true);
            _ = Guid_(root, "parent_linkage2", true);

            if (logPending.ValueKind == JsonValueKind.True)
            {
                // Hyper-V replays the log on attach, and the replay can change the very metadata (the parent locator) read here.
                throw new VhdFormatException("The disk has an unreplayed write log, so its header cannot be trusted until Hyper-V or the owner replays it.");
            }

            VhdType kind;
            switch (type)
            {
                case "fixed":
                    kind = VhdType.Fixed;
                    break;
                case "dynamic":
                    kind = VhdType.Dynamic;
                    break;
                case "differencing":
                    kind = VhdType.Differencing;
                    if (parentPaths.Count == 0)
                    {
                        throw new VhdFormatException("The disk is differencing but names no parent.");
                    }

                    break;
                case "undetermined":
                    // The header cannot tell a fixed disk from a dynamic one, and either has no parent: report Dynamic.
                    // With parent paths the safe reading is differencing, so the chain is walked.
                    kind = parentPaths.Count == 0 ? VhdType.Dynamic : VhdType.Differencing;
                    break;
                default:
                    throw Bad("disk_type is not one of the known kinds");
            }

            // The FileWriteGuid is part of it: Windows gives a differencing child the same Virtual Disk ID and DataWriteGuid as its parent,
            // so those two alone would read every genuine two-level chain as a loop.
            var identity = diskId.ToString("D") + ":" + dataWrite.ToString("D") + ":" + fileWrite.ToString("D");
            return new VhdInfo(true, kind, virtualSize, parentPaths, identity);
        }
    }

    private static VhdFormatException Bad(string what) => new("The VHD inspector's answer was refused: " + what + ".");

    private static void RequireSector(long value, string name)
    {
        if (value is not (512 or 4096))
        {
            throw Bad(name + " is not 512 or 4096");
        }
    }

    private static JsonElement Field(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) ? v : throw Bad("the field " + name + " is missing");

    private static string Str(JsonElement obj, string name, int max)
    {
        var v = Field(obj, name);
        if (v.ValueKind != JsonValueKind.String)
        {
            throw Bad(name + " is not a string");
        }

        var s = v.GetString()!;
        return s.Length <= max ? s : throw Bad(name + " is too long");
    }

    private static long Num(JsonElement obj, string name, long min, long max)
    {
        var v = Field(obj, name);
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var n) || n < min || n > max)
        {
            throw Bad(name + " is not a whole number in range");
        }

        return n;
    }

    private static Guid Guid_(JsonElement obj, string name, bool nullable)
    {
        var v = Field(obj, name);
        if (nullable && v.ValueKind == JsonValueKind.Null)
        {
            return Guid.Empty;
        }

        if (v.ValueKind != JsonValueKind.String)
        {
            throw Bad(name + " is not a GUID string");
        }

        var s = v.GetString()!;
        if (s.Length != 36 || !Guid.TryParseExact(s, "D", out var g))
        {
            throw Bad(name + " is not a GUID in the 8-4-4-4-12 form");
        }

        return g;
    }

    private static List<string> StringArray(JsonElement obj, string name, int maxCount, bool requireNoControl)
    {
        var v = Field(obj, name);
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() > maxCount)
        {
            throw Bad(name + " is not a short enough array");
        }

        var list = new List<string>();
        foreach (var item in v.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw Bad(name + " holds a non-string");
            }

            var s = item.GetString()!;
            if (s.Length is 0 or > MaxStringChars || (requireNoControl && s.Any(c => c < ' ' || c == '\u007f' || (c >= '\u0080' && c <= '\u009f'))))
            {
                throw Bad(name + " holds an empty, oversized or control-character string");
            }

            list.Add(s);
        }

        return list;
    }

    private static void ParentEntries(JsonElement obj)
    {
        var v = Field(obj, "parent_entries");
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() > MaxParentEntries)
        {
            throw Bad("parent_entries is not a short enough array");
        }

        foreach (var e in v.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object)
            {
                throw Bad("parent_entries holds a non-object");
            }

            foreach (var key in new[] { "key", "value" })
            {
                if (!e.TryGetProperty(key, out var s) || s.ValueKind != JsonValueKind.String || s.GetString()!.Length > MaxStringChars)
                {
                    throw Bad("parent_entries holds a malformed entry");
                }
            }
        }
    }

    internal static string ValidateExecutable(string exePath, bool requireProtected, string name)
    {
        if (string.IsNullOrWhiteSpace(exePath) || exePath.Any(char.IsControl))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"The {name} path is empty or has control characters.");
        }

        if (!Path.IsPathFullyQualified(exePath) || exePath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"The {name} path must be an absolute local path (drive letter), not relative or a network path.");
        }

        var full = Path.GetFullPath(exePath);
        if (!File.Exists(full))
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"The {name} executable does not exist.");
        }

        if (requireProtected && UntrustedLocation(full) is { } why)
        {
            throw new HyperWardException(ErrorCode.InvalidArgument, $"The {name} " + why + ", so it could be replaced by an account that is not SYSTEM, Administrators or TrustedInstaller. Install it somewhere only those can write, such as under Program Files.");
        }

        return full;
    }

    private const FileSystemRights WriteLike =
        FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | FileSystemRights.WriteExtendedAttributes;

    // On an ancestor, adding a file or a subdirectory does not replace the child below it; these rights do.
    private const FileSystemRights ReplaceLike =
        FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    /// <summary>
    /// The writers that may own or change the executable and every directory above it: SYSTEM, Administrators, TrustedInstaller,
    /// CREATOR OWNER (an inheritance placeholder, never a real owner) and the service account. The service account counts only when it
    /// is a service identity (LocalSystem, LocalService, NetworkService, NT SERVICE\*, an app pool); a person's own account never does,
    /// so an executable under a user profile is refused even for the user who runs the broker.
    /// </summary>
    internal static IReadOnlyList<SecurityIdentifier> DefaultTrustedWriters()
    {
        var trusted = new List<SecurityIdentifier>
        {
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
            new(WellKnownSidType.CreatorOwnerSid, null),
            new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"),
        };
        try
        {
            using var self = WindowsIdentity.GetCurrent();
            var sid = self.User?.Value;
            if (sid is not null && IsServiceAccount(sid))
            {
                trusted.Add(self.User!);
            }
        }
        catch (Exception ex) when (ex is SystemException)
        {
        }

        return trusted;
    }

    /// <summary>Whether a SID is a service identity: LocalService, NetworkService, a service SID (NT SERVICE\*) or an app pool identity.</summary>
    internal static bool IsServiceAccount(string sid) =>
        sid is "S-1-5-19" or "S-1-5-20" || sid.StartsWith("S-1-5-80-", StringComparison.Ordinal) || sid.StartsWith("S-1-5-82-", StringComparison.Ordinal);

    /// <summary>
    /// Why the executable's location is not safe, or null. The location is safe only if the file, its directory and every
    /// ancestor up to the drive root are writable (and owned) only by <see cref="DefaultTrustedWriters"/>, on a local fixed drive
    /// (no UNC path, no removable, network or optical drive). Links are followed first, and everything is judged where the file
    /// really is. A permission that cannot be read refuses.
    /// </summary>
    public static string? UntrustedLocation(string fullPath) => UntrustedLocation(fullPath, DefaultTrustedWriters());

    internal static string? UntrustedLocation(string fullPath, IReadOnlyCollection<SecurityIdentifier> trusted, Func<string, DriveType>? driveTypeOf = null)
    {
        try
        {
            var real = FileHandleInfo.FinalPathOf(fullPath);
            if (real.StartsWith(@"\\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(real))
            {
                return "is on a network path";
            }

            var root = Path.GetPathRoot(real);
            if (string.IsNullOrEmpty(root) || root.Length < 3 || (driveTypeOf?.Invoke(root) ?? new DriveInfo(root).DriveType) != DriveType.Fixed)
            {
                return "is not on a local fixed drive";
            }

            if (Problem(new FileInfo(real).GetAccessControl(), trusted, ancestor: false, directory: false) is { } fileProblem)
            {
                return "file " + fileProblem;
            }

            var dir = Path.GetDirectoryName(real);
            var first = true;
            while (!string.IsNullOrEmpty(dir))
            {
                if (Problem(new DirectoryInfo(dir).GetAccessControl(), trusted, ancestor: !first, directory: true) is { } dirProblem)
                {
                    return (first ? "directory " : "ancestor directory " + dir + " ") + dirProblem;
                }

                first = false;
                dir = Path.GetDirectoryName(dir);
            }

            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Includes a missing file, a denied read of the ACL and a drive that cannot be queried: unknown is not safe.
            return "permissions could not be read";
        }
    }

    private static string? Problem(FileSystemSecurity security, IReadOnlyCollection<SecurityIdentifier> trusted, bool ancestor, bool directory)
    {
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner)
        {
            return "has no readable owner";
        }

        if (!trusted.Contains(owner))
        {
            return "is owned by " + owner.Value + ", and an owner can change the ACL";
        }

        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || trusted.Contains((SecurityIdentifier)rule.IdentityReference))
            {
                continue;
            }

            // An entry that only flows to children of the directory does not change the directory itself.
            if (directory && rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly))
            {
                continue;
            }

            var rights = (int)rule.FileSystemRights;
            var generic = (rights & 0x10000000) != 0 || (rights & 0x40000000) != 0; // GENERIC_ALL, GENERIC_WRITE
            if (generic || (rule.FileSystemRights & (ancestor ? ReplaceLike : WriteLike)) != 0)
            {
                return "can be changed by " + ((SecurityIdentifier)rule.IdentityReference).Value + " (" + rule.FileSystemRights + ")";
            }
        }

        return null;
    }

    /// <summary>Stands in for a CLI that was configured badly: every disk is refused, with the reason, rather than trusted.</summary>
    private sealed class RefusingInspector(string reason) : IVhdInspector
    {
        public VhdInfo Inspect(string canonicalPath) =>
            throw new HyperWardException(ErrorCode.BackendFailure, "The configured VHD inspector is unusable: " + reason);
    }
}
