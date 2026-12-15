using System.Security.AccessControl;
using System.Security.Principal;
using HyperWard.Core;

namespace HyperWard.Broker;

/// <summary>
/// Reads the broker's config file after checking who can change it, and warns about entries that are probably too wide.
/// Anyone who can write the file (or the directory it is in, which lets them replace it) can give themselves any tier on
/// the next start, so a file writable by anyone but the service account, Administrators and SYSTEM is refused before it is parsed.
/// Only allow ACEs are counted; a deny ACE does not cancel an allow ACE for the same account.
/// </summary>
public sealed class ConfigLoader
{
    private readonly Action<string> _warn;
    private readonly bool _skipAclCheck;
    private readonly HashSet<SecurityIdentifier> _trusted;

    /// <summary>Creates a loader. <paramref name="warn"/> receives each warning (the broker sends it to the audit line and stderr).</summary>
    public ConfigLoader(Action<string> warn)
        : this(warn, false, null)
    {
    }

    /// <summary>
    /// For tests only. <paramref name="skipAclCheck"/> turns the file check off; <paramref name="trusted"/> replaces the
    /// default trusted writers (the current account, Administrators, SYSTEM, TrustedInstaller, CREATOR OWNER).
    /// There is deliberately no environment variable or command-line switch for either.
    /// </summary>
    internal ConfigLoader(Action<string> warn, bool skipAclCheck, IEnumerable<SecurityIdentifier>? trusted)
    {
        _warn = warn;
        _skipAclCheck = skipAclCheck;
        _trusted = [.. trusted ?? DefaultTrusted()];
    }

    /// <summary>Whether a SID is a broad well-known group whose members would all be admitted (Everyone, Authenticated Users, Users, Domain Users).</summary>
    public static bool IsBroadSid(string sid) =>
        sid.Equals("S-1-1-0", StringComparison.OrdinalIgnoreCase)
        || sid.Equals("S-1-5-11", StringComparison.OrdinalIgnoreCase)
        || sid.Equals("S-1-5-32-545", StringComparison.OrdinalIgnoreCase)
        || (sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) && sid.EndsWith("-513", StringComparison.Ordinal));

    /// <summary>Checks the file and its directory, reads and parses the file, and warns about broad caller SIDs.</summary>
    /// <exception cref="HyperWardException">With <see cref="ErrorCode.AccessDenied"/> naming the file and the ACE if a writer is not trusted; <see cref="ErrorCode.InvalidArgument"/> for a bad file.</exception>
    /// <exception cref="IOException">If the file cannot be read.</exception>
    public BrokerConfig Load(string path)
    {
        var full = Path.GetFullPath(path);
        if (!_skipAclCheck)
        {
            Verify(full);
        }

        var config = BrokerConfig.Parse(File.ReadAllText(full));
        foreach (var sid in config.Sids.Distinct(StringComparer.OrdinalIgnoreCase).Where(IsBroadSid))
        {
            _warn($"WARNING config entry {sid} ({Name(sid)}) is a broad group: every member of it can connect to the broker and gets that entry's policy.");
        }

        return config;
    }

    /// <summary>Throws if the file, or the directory it is in, can be changed by anyone untrusted.</summary>
    internal void Verify(string fullPath)
    {
        var file = new FileInfo(fullPath);
        if (!file.Exists)
        {
            throw new FileNotFoundException($"Broker config {fullPath} does not exist.", fullPath);
        }

        if (Findings(file.GetAccessControl(), directory: false) is { Count: > 0 } fileFindings)
        {
            throw new HyperWardException(ErrorCode.AccessDenied, $"Refusing to start: config file {fullPath} {Problem(fileFindings)}");
        }

        var dirPath = file.DirectoryName!;
        if (Findings(new DirectoryInfo(dirPath).GetAccessControl(), directory: true) is { Count: > 0 } dirFindings)
        {
            throw new HyperWardException(ErrorCode.AccessDenied, $"Refusing to start: the directory {dirPath} of config file {fullPath} {Problem(dirFindings)}");
        }

        // A NULL DACL on any directory above lets everyone rename or delete the directory that holds the file, and so replace it.
        for (var parent = new DirectoryInfo(dirPath).Parent; parent is not null; parent = parent.Parent)
        {
            FileSystemSecurity? security = null;
            try
            {
                security = parent.GetAccessControl(AccessControlSections.Access);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
            {
                // Not readable by this account: nothing to say about it.
            }

            if (security is not null && HasNullDacl(security))
            {
                throw new HyperWardException(ErrorCode.AccessDenied, $"Refusing to start: the directory {parent.FullName} above config file {fullPath} has a NULL DACL, which gives every account full access, including the right to rename or delete {dirPath}. Give it a real ACL.");
            }
        }
    }

    /// <summary>The untrusted writers of a path, as texts naming the account and the rights. For a warning about a file that is not fatal (the audit file's directory).</summary>
    public IReadOnlyList<string> UntrustedWriters(string path, bool directory) =>
        Findings(directory ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl(), directory);

    private static string Problem(List<string> findings) =>
        $"can be changed by an account that is not the service account, Administrators or SYSTEM: {string.Join("; ", findings)}. Remove that ACE (or take ownership), then start the broker again.";

    private const string OwnerRightsSid = "S-1-3-4";

    private List<string> Findings(FileSystemSecurity security, bool directory)
    {
        var findings = new List<string>();

        // A NULL DACL (no list at all, not an empty one) grants everyone every right, yet it contains no ACE, so a walk over the
        // ACEs finds nothing wrong with it.
        if (HasNullDacl(security))
        {
            findings.Add("has a NULL DACL, which gives every account full access (everyone can write it)");
        }

        if (security.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && !_trusted.Contains(owner))
        {
            findings.Add($"owner is {Describe(owner)} (an owner can change the ACL)");
        }

        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            var who = (SecurityIdentifier)rule.IdentityReference;
            if (rule.AccessControlType != AccessControlType.Allow || _trusted.Contains(who))
            {
                continue;
            }

            // OWNER RIGHTS gives its rights to whoever owns the object, no one else, and the owner was checked above. (Some
            // build images add it to the temp directory.)
            if (who.Value == OwnerRightsSid)
            {
                continue;
            }

            // An ACE that only flows down to children does not let its holder change the directory itself.
            if (directory && rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly))
            {
                continue;
            }

            var rights = Writing(rule.FileSystemRights, directory);
            if (rights.Count > 0)
            {
                findings.Add($"allow ACE for {Describe(who)} grants {string.Join(", ", rights)}");
            }
        }

        return findings;
    }

    /// <summary>True for a descriptor with no DACL at all. An empty DACL (nobody may do anything) is not this and is safe.</summary>
    private static bool HasNullDacl(FileSystemSecurity security) =>
        new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl is null;

    private static List<string> Writing(FileSystemRights rights, bool directory)
    {
        var raw = (int)rights;
        var names = new List<string>();
        if ((raw & 0x10000000) != 0)
        {
            names.Add("generic all");
        }

        if ((raw & 0x40000000) != 0)
        {
            names.Add("generic write");
        }

        void Add(FileSystemRights bit, string name)
        {
            if ((rights & bit) != 0)
            {
                names.Add(name);
            }
        }

        Add(FileSystemRights.WriteData, directory ? "add file" : "write data");
        Add(FileSystemRights.AppendData, directory ? "add subdirectory" : "append data");
        Add(FileSystemRights.WriteExtendedAttributes, "write extended attributes");
        Add(FileSystemRights.Delete, "delete");
        Add(FileSystemRights.ChangePermissions, "change permissions");
        Add(FileSystemRights.TakeOwnership, "take ownership");
        if (directory)
        {
            Add(FileSystemRights.DeleteSubdirectoriesAndFiles, "delete child");
        }

        return names;
    }

    private static string Describe(SecurityIdentifier sid) => $"{sid.Value} ({Name(sid.Value)})";

    private static string Name(string sid)
    {
        try
        {
            return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
        {
            return "unresolved";
        }
    }

    private static IEnumerable<SecurityIdentifier> DefaultTrusted()
    {
        using (var self = WindowsIdentity.GetCurrent())
        {
            yield return self.User!;
        }

        yield return new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        yield return new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        yield return new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null);

        // NT SERVICE\TrustedInstaller owns and writes system directories; it is not an account a caller can become.
        yield return new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
    }
}
