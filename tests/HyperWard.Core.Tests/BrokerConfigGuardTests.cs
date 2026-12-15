using System.Security.AccessControl;
using System.Security.Principal;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

public sealed class BrokerConfigGuardTests : IDisposable
{
    private static readonly SecurityIdentifier Me = WindowsIdentity.GetCurrent().User!;
    private static readonly SecurityIdentifier UsersGroup = new(WellKnownSidType.BuiltinUsersSid, null);
    private const string UsersSid = "S-1-5-32-545";

    private readonly string _root = TestTemp.NewPath("hw-cfg");
    private readonly List<string> _warnings = [];

    public void Dispose()
    {
        try
        {
            TestTemp.Delete(_root);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>A directory and file only the current account can write: the temp directory's inherited ACEs (often "Authenticated Users: modify" on a non-system drive) are removed.</summary>
    private string Config(string json)
    {
        var dir = new DirectoryInfo(Path.Combine(_root, Guid.NewGuid().ToString("N")));
        dir.Create();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(Me, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        dir.SetAccessControl(security);
        var path = Path.Combine(dir.FullName, "broker.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static string Json(params string[] sids) =>
        "{\"callers\":[" + string.Join(",", sids.Select(s => $"{{\"sid\":\"{s}\"}}")) + "]}";

    private ConfigLoader Loader() => new(_warnings.Add);

    private static void Grant(string path, SecurityIdentifier who, FileSystemRights rights)
    {
        if (Directory.Exists(path))
        {
            var d = new DirectoryInfo(path);
            var s = d.GetAccessControl();
            s.AddAccessRule(new FileSystemAccessRule(who, rights, AccessControlType.Allow));
            d.SetAccessControl(s);
        }
        else
        {
            var f = new FileInfo(path);
            var s = f.GetAccessControl();
            s.AddAccessRule(new FileSystemAccessRule(who, rights, AccessControlType.Allow));
            f.SetAccessControl(s);
        }
    }

    [Fact]
    public void AFileOnlyTheServiceAccountCanWriteLoads()
    {
        var path = Config(Json(Me.Value));
        Assert.Single(Loader().Load(path).Sids);
        Assert.Empty(_warnings);
    }

    [Fact]
    public void AFileAnotherAccountCanWriteIsRefusedNamingTheFileAndTheAce()
    {
        var path = Config(Json(Me.Value));
        Grant(path, UsersGroup, FileSystemRights.Write);

        var ex = Assert.Throws<HyperWardException>(() => Loader().Load(path));

        Assert.Contains(path, ex.Message, StringComparison.Ordinal);
        Assert.Contains(UsersSid, ex.Message, StringComparison.Ordinal);
        Assert.Contains("write data", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Refusing to start", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadAccessForAnotherAccountIsFine()
    {
        var path = Config(Json(Me.Value));
        Grant(path, UsersGroup, FileSystemRights.ReadAndExecute);
        Grant(Path.GetDirectoryName(path)!, UsersGroup, FileSystemRights.ReadAndExecute);
        Assert.Single(Loader().Load(path).Sids);
    }

    [Fact]
    public void ADirectoryAnotherAccountCanAddFilesToIsRefused()
    {
        var path = Config(Json(Me.Value));
        var dir = Path.GetDirectoryName(path)!;
        Grant(dir, UsersGroup, FileSystemRights.CreateFiles);

        var ex = Assert.Throws<HyperWardException>(() => Loader().Load(path));

        Assert.Contains(dir, ex.Message, StringComparison.Ordinal);
        Assert.Contains(path, ex.Message, StringComparison.Ordinal);
        Assert.Contains(UsersSid, ex.Message, StringComparison.Ordinal);
        Assert.Contains("add file", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOwnerThatIsNotTrustedIsRefusedBecauseAnOwnerCanRewriteTheAcl()
    {
        var path = Config(Json(Me.Value));

        // The service account is not the current account here, so the current account is just another writer.
        var other = new ConfigLoader(_warnings.Add, skipAclCheck: false, trusted: [new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)]);
        var ex = Assert.Throws<HyperWardException>(() => other.Load(path));
        Assert.Contains(Me.Value, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOwnerRightsEntryAddsNoWriterWhileTheOwnerIsTrusted()
    {
        var path = Config(Json(Me.Value));
        var ownerRights = new SecurityIdentifier("S-1-3-4");
        Grant(Path.GetDirectoryName(path)!, ownerRights, FileSystemRights.Write);
        Grant(path, ownerRights, FileSystemRights.Write);

        Assert.Single(Loader().Load(path).Sids);

        // It lends its rights to the owner and no one else, so an owner that is not trusted is still the finding.
        var other = new ConfigLoader(_warnings.Add, skipAclCheck: false, trusted: [new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)]);
        var ex = Assert.Throws<HyperWardException>(() => other.Load(path));
        Assert.Contains("owner is", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTestOnlyArgumentSkipsTheCheck()
    {
        var path = Config(Json(Me.Value));
        Grant(path, UsersGroup, FileSystemRights.Write);
        var loader = new ConfigLoader(_warnings.Add, skipAclCheck: true, trusted: null);
        Assert.Single(loader.Load(path).Sids);
    }

    [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint SetNamedSecurityInfoW(string name, int objectType, uint info, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

    /// <summary>Gives a file or directory a NULL DACL (no list at all, which means every account has every right), protected from inheritance.</summary>
    private static void SetNullDacl(string path)
    {
        const uint DaclSecurityInformation = 4;
        const uint ProtectedDacl = 0x80000000;
        Assert.Equal(0u, SetNamedSecurityInfoW(path, 1, DaclSecurityInformation | ProtectedDacl, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
    }

    [Fact]
    public void AFileWithANullDaclIsRefusedBecauseThatMeansEveryoneCanWriteIt()
    {
        var path = Config(Json(Me.Value));
        SetNullDacl(path);

        var ex = Assert.Throws<HyperWardException>(() => Loader().Load(path));

        Assert.Contains("NULL DACL", ex.Message, StringComparison.Ordinal);
        Assert.Contains(path, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADirectoryWithANullDaclIsRefused()
    {
        var path = Config(Json(Me.Value));
        var dir = Path.GetDirectoryName(path)!;
        SetNullDacl(dir);

        var ex = Assert.Throws<HyperWardException>(() => Loader().Load(path));

        Assert.Contains("NULL DACL", ex.Message, StringComparison.Ordinal);
        Assert.Contains(dir, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADirectoryAboveWithANullDaclIsRefusedBecauseItsHolderCanRenameTheDirectoryBelow()
    {
        var path = Config(Json(Me.Value));
        var parent = Path.GetDirectoryName(Path.GetDirectoryName(path))!;
        SetNullDacl(parent);

        var ex = Assert.Throws<HyperWardException>(() => Loader().Load(path));

        Assert.Contains("NULL DACL", ex.Message, StringComparison.Ordinal);
        Assert.Contains(parent, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEmptyDaclIsNotANullDacl()
    {
        // An empty list grants nobody anything, so it cannot be an "everyone can write" finding (the service account owns the file and can still read the descriptor).
        var path = Config(Json(Me.Value));
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(Me, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);

        Assert.Single(Loader().Load(path).Sids);
    }

    [Fact]
    public void WriteGrantedToAnOutsiderThroughInheritanceFromTheParentIsRefused()
    {
        var parent = new DirectoryInfo(Path.Combine(_root, "parent-" + Guid.NewGuid().ToString("N")));
        parent.Create();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(Me, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(UsersGroup, FileSystemRights.CreateFiles | FileSystemRights.Delete, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        parent.SetAccessControl(security);
        var dir = parent.CreateSubdirectory("conf");
        var path = Path.Combine(dir.FullName, "broker.json");
        File.WriteAllText(path, Json(Me.Value));

        var ex = Assert.Throws<HyperWardException>(() => Loader().Load(path));

        Assert.Contains(UsersSid, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ABadFileStillFailsClosedAfterTheAclCheck()
    {
        var path = Config("{ not json");
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => Loader().Load(path)).Code);
    }

    [Theory]
    [InlineData("S-1-1-0")]
    [InlineData("S-1-5-11")]
    [InlineData("S-1-5-32-545")]
    [InlineData("S-1-5-21-1111-2222-3333-513")]
    public void ABroadWellKnownGroupInTheConfigWarns(string sid)
    {
        var path = Config(Json(sid, Me.Value));
        Loader().Load(path);
        var warning = Assert.Single(_warnings);
        Assert.Contains(sid, warning, StringComparison.Ordinal);
        Assert.Contains("broad group", warning, StringComparison.Ordinal);
    }

    [Fact]
    public void ANarrowEntryDoesNotWarn()
    {
        var path = Config(Json(Me.Value, "S-1-5-21-1111-2222-3333-1105", "S-1-5-32-578"));
        Loader().Load(path);
        Assert.Empty(_warnings);
    }

    [Fact]
    public void ACallerMatchingSeveralEntriesGetsTheIntersectionInAnyOrder()
    {
        var vmA = Guid.NewGuid();
        var vmB = Guid.NewGuid();
        var vmC = Guid.NewGuid();
        var wide = $$"""{"sid":"S-1-5-32-578","tiers":["read","operate","provision"],"vms":["{{vmA}}","{{vmB}}"],"limits":"memory_mb=8192,processors=4,disk_gb=100","paths":"C:\\hw\\one;C:\\hw\\two","switches":"private,internal"}""";
        var narrow = $$"""{"sid":"S-1-5-18","tiers":["read","operate"],"vms":["{{vmB}}","{{vmC}}"],"limits":"memory_mb=4096,processors=8,disk_gb=50","paths":"C:\\hw\\one","switches":"private"}""";
        var sids = new[] { "S-1-5-18", "S-1-5-32-578" };

        foreach (var order in new[] { new[] { wide, narrow }, new[] { narrow, wide } })
        {
            var config = BrokerConfig.Parse("{\"callers\":[" + string.Join(",", order) + "]}");
            var policy = config.PolicyFor(sids, out var matched)!;
            Assert.Equal(2, matched);
            Assert.Equal([Tier.Read, Tier.Operate], policy.Granted.OrderBy(t => t));
            Assert.Equal([vmB], policy.VmScope);
            Assert.Equal(4096, policy.Limits.MemoryMb);
            Assert.Equal(4, policy.Limits.Processors);
            Assert.Equal(50, policy.Limits.DiskGb);
            Assert.Equal(["C:\\hw\\one"], policy.Paths.Roots);
            Assert.Equal(["private"], policy.Switches.AllowedTypes);
        }
    }

    [Fact]
    public void AnEntryWithNoVmScopeDoesNotWidenAScopedOneAndAnotherSidIsStillIgnored()
    {
        var vm = Guid.NewGuid();
        var config = BrokerConfig.Parse($$"""{"callers":[{"sid":"S-1-5-32-578","tiers":["read","operate"]},{"sid":"S-1-5-18","tiers":["read","operate"],"vms":["{{vm}}"]}]}""");

        Assert.Equal([vm], config.PolicyFor(["S-1-5-18", "S-1-5-32-578"])!.VmScope);
        Assert.Null(config.PolicyFor(["S-1-5-19"]));

        // One match is that entry unchanged.
        var single = config.PolicyFor(["S-1-5-32-578"], out var matched)!;
        Assert.Equal(1, matched);
        Assert.Null(single.VmScope);
    }

    [Fact]
    public void AGroupCannotWidenAUsersEntryAndAnEntryWithNoTiersIsReadOnly()
    {
        var config = BrokerConfig.Parse("""{"callers":[{"sid":"S-1-5-32-545"},{"sid":"S-1-5-18","tiers":["read","destructive"]}]}""");
        var both = config.PolicyFor(["S-1-5-18", "S-1-5-32-545"])!;
        Assert.Equal([Tier.Read], both.Granted);
    }
}
