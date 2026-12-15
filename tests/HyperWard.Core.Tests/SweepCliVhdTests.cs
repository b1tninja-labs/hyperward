using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Tests added by the mutation sweep (docs/mutation-sweep.md): strictness checks of <see cref="CliVhdInspector"/> that no earlier test pinned.</summary>
public sealed class SweepCliVhdTests : IDisposable
{
    private const string Id = "11111111-2222-3333-4444-555555555555";
    private const string Dw = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string Fw = "99999999-8888-7777-6666-555555555555";
    private static readonly string Stub = Path.Combine(AppContext.BaseDirectory, "hw-vhdstub.exe");

    private readonly string _base = TestTemp.NewPath("hw-sweepcli");

    public SweepCliVhdTests() => Directory.CreateDirectory(_base);

    public void Dispose()
    {
        try
        {
            TestTemp.Delete(_base);
        }
        catch (IOException)
        {
        }
    }

    private static CliVhdInspector Inspector(int maxOutput = 1024 * 1024, long maxFile = 16L * 1024 * 1024) =>
        new(Stub, new CliVhdInspectorOptions { RequireProtectedLocation = false, MaxOutputBytes = maxOutput, MaxFileBytes = maxFile });

    private static JsonObject Answer() => (JsonObject)JsonNode.Parse(
        $$"""{"ok":true,"disk_type":"dynamic","virtual_size":1073741824,"block_size":33554432,"logical_sector_size":512,"physical_sector_size":4096,"virtual_disk_id":"{{Id}}","data_write_guid":"{{Dw}}","file_write_guid":"{{Fw}}","log_pending":false,"parent_paths":[],"parent_entries":[],"parent_linkage":null,"parent_linkage2":null,"bytes_read":4096}""")!;

    private string Disk(string mode, string payload)
    {
        var path = Path.Combine(_base, Guid.NewGuid().ToString("N") + ".vhdx");
        File.WriteAllBytes(path, [0]);
        File.WriteAllText(path + ".stub", mode + "\n" + payload);
        return path;
    }

    private static string Differencing(params string[] parents)
    {
        var json = Answer();
        json["disk_type"] = "differencing";
        json["parent_paths"] = new JsonArray(parents.Select(p => (JsonNode)p).ToArray());
        return json.ToJsonString();
    }

    private static VhdFormatException Refused(CliVhdInspector inspector, string path) =>
        CliVhdInspectorTests.IsFormatRefusal(Record.Exception(() => inspector.Inspect(path)));

    private static string Hex(string text) => Convert.ToHexString(Encoding.UTF8.GetBytes(text));

    // ---- the answer's text ----------------------------------------------------------------------------------------------

    [Fact]
    public void InvalidUtf8InsideAnOtherwiseValidStringIsRefused()
    {
        var json = Differencing("PLACEHOLDER");
        var hex = Hex(json).Replace(Hex("PLACEHOLDER"), Hex("a") + "FF" + Hex("b"));
        Refused(Inspector(), Disk("hex", hex));
        Assert.Equal(VhdType.Differencing, Inspector().Inspect(Disk("json", Differencing("ab.vhdx"))).Type);
    }

    [Fact]
    public void NoOutputAtAllIsSaidToBeNothingNotGarbage()
    {
        Assert.Contains("printed nothing", Refused(Inspector(), Disk("json", "")).Message);
    }

    [Fact]
    public void AnAnswerSpreadOverSeveralLinesIsRefusedEvenIfItIsValidJson()
    {
        var pretty = Answer().ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        Assert.Contains("more than one line", Refused(Inspector(), Disk("json", pretty)).Message);
    }

    [Fact]
    public void NestingDeeperThanEightLevelsTrailingCommasAndCommentsAreRefused()
    {
        var deep = Answer().ToJsonString().TrimEnd('}') + ",\"future\":[[[[[[[[[1]]]]]]]]]}";
        Refused(Inspector(), Disk("json", deep));
        var shallow = Answer().ToJsonString().TrimEnd('}') + ",\"future\":[[[[[[1]]]]]]}";
        Assert.Equal(VhdType.Dynamic, Inspector().Inspect(Disk("json", shallow)).Type);

        Refused(Inspector(), Disk("json", Answer().ToJsonString().TrimEnd('}') + ",}"));
        Refused(Inspector(), Disk("json", Answer().ToJsonString().TrimEnd('}') + "/*x*/}"));
    }

    [Fact]
    public void AnAnswerThatSaysOkIsNotTrueIsRefusedWhateverElseItHolds()
    {
        var json = Answer();
        json["ok"] = false;
        Refused(Inspector(), Disk("json", json.ToJsonString()));
        json["ok"] = 1;
        Refused(Inspector(), Disk("json", json.ToJsonString()));
        json["ok"] = "true";
        Refused(Inspector(), Disk("json", json.ToJsonString()));
    }

    // ---- fields ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("logical_sector_size", 1024)]
    [InlineData("logical_sector_size", 2048)]
    [InlineData("physical_sector_size", 1024)]
    [InlineData("physical_sector_size", 1)]
    [InlineData("physical_sector_size", 256)]
    public void OnlyTheTwoRealSectorSizesAreAccepted(string field, int value)
    {
        var json = Answer();
        json[field] = value;
        Refused(Inspector(), Disk("json", json.ToJsonString()));
    }

    [Theory]
    [InlineData(512, 512)]
    [InlineData(4096, 4096)]
    [InlineData(512, 4096)]
    public void BothSectorSizesMayBeEitherOfTheTwo(int logical, int physical)
    {
        var json = Answer();
        json["logical_sector_size"] = logical;
        json["physical_sector_size"] = physical;
        Assert.Equal(VhdType.Dynamic, Inspector().Inspect(Disk("json", json.ToJsonString())).Type);
    }

    [Fact]
    public void TheDiskIdMayNotBeNullButTheLinkageMayBe()
    {
        var json = Answer();
        json["virtual_disk_id"] = null;
        Refused(Inspector(), Disk("json", json.ToJsonString()));
        json = Answer();
        json["data_write_guid"] = null;
        Refused(Inspector(), Disk("json", json.ToJsonString()));
        json = Answer();
        json["parent_linkage"] = Id;
        json["parent_linkage2"] = Dw;
        Assert.Equal(VhdType.Dynamic, Inspector().Inspect(Disk("json", json.ToJsonString())).Type);
    }

    [Fact]
    public void BytesReadMayEqualTheLimitItWasGivenAndNotExceedIt()
    {
        var json = Answer();
        json["bytes_read"] = 5000;
        Assert.Equal(VhdType.Dynamic, Inspector(maxFile: 5000).Inspect(Disk("json", json.ToJsonString())).Type);
        Refused(Inspector(maxFile: 4999), Disk("json", json.ToJsonString()));
    }

    [Theory]
    [InlineData("\u0085")]
    [InlineData("\u009f")]
    [InlineData("\u007f")]
    [InlineData("\u0001")]
    public void ControlCharactersOfEveryKindInAParentPathAreRefused(string control)
    {
        Refused(Inspector(), Disk("json", Differencing("C:\\a\\p" + control + ".vhdx")));
    }

    [Fact]
    public void ParentEntriesAreCappedAtSixtyFourOfAtMostFourThousandCharacters()
    {
        JsonNode Entries(int count, int valueLength) =>
            new JsonArray(Enumerable.Range(0, count).Select(i => (JsonNode)new JsonObject { ["key"] = "k" + i, ["value"] = new string('v', valueLength) }).ToArray());

        var ok = Answer();
        ok["parent_entries"] = Entries(64, 4096);
        Assert.Equal(VhdType.Dynamic, Inspector().Inspect(Disk("json", ok.ToJsonString())).Type);
        var many = Answer();
        many["parent_entries"] = Entries(65, 1);
        Refused(Inspector(), Disk("json", many.ToJsonString()));
        var wide = Answer();
        wide["parent_entries"] = Entries(1, 4097);
        Refused(Inspector(), Disk("json", wide.ToJsonString()));
        var notString = Answer();
        notString["parent_entries"] = new JsonArray(new JsonObject { ["key"] = "k", ["value"] = 5 });
        Refused(Inspector(), Disk("json", notString.ToJsonString()));
    }

    [Fact]
    public void TheOutputCapIsInclusiveAndOneByteMoreIsStopped()
    {
        var payload = Answer().ToJsonString();
        var size = Encoding.UTF8.GetByteCount(payload) + 1;
        Assert.Equal(VhdType.Dynamic, Inspector(maxOutput: size).Inspect(Disk("json", payload)).Type);
        var ex = Assert.IsType<HyperWardException>(Record.Exception(() => Inspector(maxOutput: size - 1).Inspect(Disk("json", payload))));
        Assert.Contains("exceeded", ex.Message);
    }

    [Fact]
    public void ADiskPathWithAControlCharacterIsRefusedBeforeAnythingRuns()
    {
        Assert.Contains("not an absolute path", Refused(Inspector(), "C:\\a\\b\u0001.vhdx").Message);
        Assert.Contains("not an absolute path", Refused(Inspector(), "").Message);
    }

    // ---- the configuration ----------------------------------------------------------------------------------------------

    [Fact]
    public void TheTimeoutMustBeBetweenOneHundredMillisecondsAndFiveMinutes()
    {
        foreach (var bad in new[] { TimeSpan.FromMilliseconds(99), TimeSpan.FromMinutes(5) + TimeSpan.FromMilliseconds(1) })
        {
            Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => new CliVhdInspector(Stub, new CliVhdInspectorOptions { Timeout = bad, RequireProtectedLocation = false })).Code);
        }

        foreach (var good in new[] { TimeSpan.FromMilliseconds(100), TimeSpan.FromMinutes(5) })
        {
            _ = new CliVhdInspector(Stub, new CliVhdInspectorOptions { Timeout = good, RequireProtectedLocation = false });
        }
    }

    [Fact]
    public void ARelativeUncOrExtendedExecutablePathIsRefusedEvenWhenTheFileExists()
    {
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, Stub);
        Assert.True(File.Exists(Path.GetFullPath(relative)));
        var options = new CliVhdInspectorOptions { RequireProtectedLocation = false };
        Assert.Contains("absolute", Assert.Throws<HyperWardException>(() => new CliVhdInspector(relative, options)).Message);
        Assert.Contains("absolute", Assert.Throws<HyperWardException>(() => new CliVhdInspector(@"\\?\" + Stub, options)).Message);
        Assert.Contains("does not exist", Assert.Throws<HyperWardException>(() => new CliVhdInspector(Path.Combine(_base, "missing.exe"), options)).Message);
    }

    // A directory with no inherited entries, so the only non-administrator entry is the one the test adds (a temp directory on
    // some machines inherits Authenticated Users, which would make every case look writable).
    private string ProtectedDir(SecurityIdentifier? who = null, FileSystemRights rights = default, AccessControlType type = AccessControlType.Allow, InheritanceFlags inherit = InheritanceFlags.None, PropagationFlags propagation = PropagationFlags.None)
    {
        var dir = Path.Combine(_base, "prot-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var security = new DirectoryInfo(dir).GetAccessControl();
        security.SetAccessRuleProtection(true, false);
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList())
        {
            security.RemoveAccessRuleAll(rule);
        }

        var me = WindowsIdentity.GetCurrent().User!;
        security.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        if (who is not null)
        {
            security.AddAccessRule(new FileSystemAccessRule(who, rights, inherit, propagation, type));
        }

        new DirectoryInfo(dir).SetAccessControl(security);
        return dir;
    }

    private string StubIn(string dir)
    {
        var exe = Path.Combine(dir, "cli.exe");
        File.Copy(Stub, exe);
        return exe;
    }

    private static readonly SecurityIdentifier Self = WindowsIdentity.GetCurrent().User!;

    // UntrustedLocation names who MAY write (the trusted list) and refuses everyone else, up to the drive root. The temp tree
    // above the test directory belongs to the test user and inherits broad entries, so the trusted list for these cases is the
    // default list, the test user and every account named in that tree; only the entry a test adds can then be the finding.
    private List<SecurityIdentifier> TrustedHere(SecurityIdentifier? except = null)
    {
        var trusted = CliVhdInspector.DefaultTrustedWriters().ToList();
        trusted.Add(Self);
        for (var dir = _base; !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            var security = new DirectoryInfo(dir).GetAccessControl();
            trusted.Add((SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier))!);
            foreach (FileSystemAccessRule r in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                trusted.Add((SecurityIdentifier)r.IdentityReference);
            }
        }

        return except is null ? trusted : trusted.Where(t => t != except).ToList();
    }

    private string? Screen(string exe, SecurityIdentifier? except = null) => CliVhdInspector.UntrustedLocation(exe, TrustedHere(except));

    private static SecurityIdentifier Users => new(WellKnownSidType.BuiltinUsersSid, null);

    private static InheritanceFlags Both => InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    [Fact]
    public void AnExecutableInADirectoryOnlyTrustedAccountsCanWriteIsAccepted()
    {
        Assert.Null(Screen(StubIn(ProtectedDir())));
    }

    [Fact]
    public void TheDefaultTrustedWritersAreTheAdministrativeAccountsAndNeverABroadGroup()
    {
        var trusted = CliVhdInspector.DefaultTrustedWriters();
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.CreatorOwnerSid })
        {
            Assert.Contains(new SecurityIdentifier(sid, null), trusted);
        }

        Assert.Contains(new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"), trusted);
        foreach (var sid in new[] { WellKnownSidType.WorldSid, WellKnownSidType.AuthenticatedUserSid, WellKnownSidType.BuiltinUsersSid, WellKnownSidType.InteractiveSid, WellKnownSidType.NetworkSid })
        {
            Assert.DoesNotContain(new SecurityIdentifier(sid, null), trusted);
        }
    }

    [Theory]
    [InlineData("S-1-5-19", true)]
    [InlineData("S-1-5-20", true)]
    [InlineData("S-1-5-80-1-2-3-4-5", true)]
    [InlineData("S-1-5-82-1-2-3-4-5", true)]
    [InlineData("S-1-5-18", false)]
    [InlineData("S-1-5-21-1-2-3-1001", false)]
    [InlineData("S-1-5-32-544", false)]
    [InlineData("S-1-5-81-1-2-3-4-5", false)]
    [InlineData("S-1-5-190", false)]
    [InlineData("S-1-5-200", false)]
    public void OnlyAServiceIdentityCountsAsTheServiceAccount(string sid, bool service)
    {
        Assert.Equal(service, CliVhdInspector.IsServiceAccount(sid));
    }

    [Theory]
    [InlineData(WellKnownSidType.WorldSid)]
    [InlineData(WellKnownSidType.AuthenticatedUserSid)]
    [InlineData(WellKnownSidType.BuiltinUsersSid)]
    [InlineData(WellKnownSidType.InteractiveSid)]
    [InlineData(WellKnownSidType.NetworkSid)]
    public void EveryAccountOffTheTrustedListIsScreened(WellKnownSidType sidType)
    {
        var sid = new SecurityIdentifier(sidType, null);
        var dir = ProtectedDir(sid, FileSystemRights.Modify, inherit: Both);
        Assert.Contains("can be changed by " + sid.Value, Screen(StubIn(dir), sid));
    }

    [Fact]
    public void AnArbitraryDomainAccountIsScreenedToo()
    {
        var stranger = new SecurityIdentifier("S-1-5-21-11-22-33-1234");
        var dir = ProtectedDir(stranger, FileSystemRights.Write, inherit: Both);
        Assert.Contains("can be changed by S-1-5-21-11-22-33-1234", Screen(StubIn(dir)));
    }

    [Theory]
    [InlineData(FileSystemRights.WriteData)]
    [InlineData(FileSystemRights.AppendData)]
    [InlineData(FileSystemRights.Delete)]
    [InlineData(FileSystemRights.DeleteSubdirectoriesAndFiles)]
    [InlineData(FileSystemRights.ChangePermissions)]
    [InlineData(FileSystemRights.TakeOwnership)]
    [InlineData(FileSystemRights.WriteExtendedAttributes)]
    public void EveryWriteLikeRightOnTheDirectoryItselfCounts(FileSystemRights right)
    {
        var dir = ProtectedDir(Users, right);
        Assert.Contains("directory can be changed by", Screen(StubIn(dir), Users));
    }

    [Theory]
    [InlineData(FileSystemRights.ReadAndExecute)]
    [InlineData(FileSystemRights.ReadAttributes)]
    [InlineData(FileSystemRights.ReadPermissions)]
    public void ReadOnlyRightsForAStrangerAreFine(FileSystemRights right)
    {
        Assert.Null(Screen(StubIn(ProtectedDir(Users, right, inherit: Both)), Users));
    }

    [Fact]
    public void ADenyEntryIsNotAGrant()
    {
        var dir = ProtectedDir();
        var exe = StubIn(dir);
        var security = new DirectoryInfo(dir).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.WriteData, AccessControlType.Deny));
        new DirectoryInfo(dir).SetAccessControl(security);
        Assert.Null(Screen(exe, Users));
    }

    [Fact]
    public void AnEntryThatOnlyFlowsToSubdirectoriesDoesNotMakeTheDirectoryWritable()
    {
        var dir = ProtectedDir(Users, FileSystemRights.Modify, inherit: InheritanceFlags.ContainerInherit, propagation: PropagationFlags.InheritOnly);
        Assert.Null(Screen(StubIn(dir), Users));
    }

    [Fact]
    public void AnEntryThatFlowsToTheFileMakesTheFileTheFinding()
    {
        // Inherited by objects, so the file carries it; the file is judged first.
        var dir = ProtectedDir(Users, FileSystemRights.Modify, inherit: InheritanceFlags.ObjectInherit);
        var result = Screen(StubIn(dir), Users)!;
        Assert.StartsWith("file can be changed by", result);
    }

    [Fact]
    public void AFileWritableByAStrangerIsRefusedEvenInAProtectedDirectory()
    {
        var dir = ProtectedDir();
        var exe = StubIn(dir);
        var file = new FileInfo(exe);
        var security = file.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.WriteData, AccessControlType.Allow));
        file.SetAccessControl(security);
        Assert.StartsWith("file can be changed by", Screen(exe, Users));
    }

    [Fact]
    public void OnAnAncestorOnlyTheRightsThatReplaceTheChildCount()
    {
        var parent = ProtectedDir();
        var child = Path.Combine(parent, "bin");
        Directory.CreateDirectory(child);
        var exe = StubIn(child);

        void Grant(FileSystemRights right)
        {
            var sec = new DirectoryInfo(parent).GetAccessControl();
            foreach (FileSystemAccessRule r in sec.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Where(r => r.IdentityReference == Users).ToList())
            {
                sec.RemoveAccessRuleSpecific(r);
            }

            sec.AddAccessRule(new FileSystemAccessRule(Users, right, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(parent).SetAccessControl(sec);
        }

        // Adding entries below an ancestor does not replace the executable's own directory.
        Grant(FileSystemRights.WriteData | FileSystemRights.AppendData);
        Assert.Null(Screen(exe, Users));
        foreach (var right in new[] { FileSystemRights.Delete, FileSystemRights.DeleteSubdirectoriesAndFiles, FileSystemRights.ChangePermissions, FileSystemRights.TakeOwnership })
        {
            Grant(right);
            Assert.Contains("ancestor directory " + parent, Screen(exe, Users));
        }
    }

    // An elevated process (a CI runner) creates files owned by Administrators, not by its user, so say who the owner is.
    private static void OwnedBySelf(string file)
    {
        var info = new FileInfo(file);
        var security = info.GetAccessControl();
        // Writing the owner needs its own right, so only do it when the owner is someone else.
        if (!Self.Equals(security.GetOwner(typeof(SecurityIdentifier))))
        {
            security.SetOwner(Self);
            info.SetAccessControl(security);
        }
    }

    [Fact]
    public void AnUntrustedOwnerOfTheDirectoryIsRefusedBecauseAnOwnerCanChangeTheAcl()
    {
        var dir = ProtectedDir();
        var exe = StubIn(dir);
        OwnedBySelf(exe);
        var result = Screen(exe, Self);
        Assert.NotNull(result);
        Assert.Contains("is owned by " + Self.Value, result);
    }

    [Theory]
    [InlineData(DriveType.Removable)]
    [InlineData(DriveType.Network)]
    [InlineData(DriveType.CDRom)]
    [InlineData(DriveType.Ram)]
    [InlineData(DriveType.Unknown)]
    [InlineData(DriveType.NoRootDirectory)]
    public void OnlyALocalFixedDriveIsAcceptable(DriveType type)
    {
        var exe = StubIn(ProtectedDir());
        Assert.Null(CliVhdInspector.UntrustedLocation(exe, TrustedHere(), _ => DriveType.Fixed));
        Assert.Equal("is not on a local fixed drive", CliVhdInspector.UntrustedLocation(exe, TrustedHere(), _ => type));
    }

    [Fact]
    public void AGenericAllEntryIsRefusedBecauseTheAclCannotBeRead()
    {
        // GENERIC_ALL is stored as it is; the screen must refuse the location, whichever way it comes to know.
        var dir = ProtectedDir();
        var exe = StubIn(dir);
        var security = new DirectoryInfo(dir).GetAccessControl(AccessControlSections.Access);
        security.SetSecurityDescriptorSddlForm("D:PAI(A;;FA;;;SY)(A;;FA;;;" + Self.Value + ")(A;;GA;;;BU)", AccessControlSections.Access);
        new DirectoryInfo(dir).SetAccessControl(security);
        // The framework cannot even represent a generic right in a FileSystemRights, so reading the ACL fails, and failing refuses.
        Assert.NotNull(Screen(exe, Users));
    }

    [Fact]
    public void ADescendantThatHoldsTheOutputOpenIsCutOffByTheDeadlineNotAFreshGracePeriod()
    {
        // The inspector exits once its descendant runs, and the descendant keeps the pipe; the deadline is 15 s and the drain grace a
        // deliberately huge 120 s. One total deadline ends the call at 15 s; a grace period counted from the exit would run past 120 s.
        // The 75 s bound and the deadline are both far from what process start-up takes on a loaded machine.
        var pidFile = Path.Combine(_base, "slow.pid");
        var inspector = new CliVhdInspector(Stub, new CliVhdInspectorOptions { RequireProtectedLocation = false, Timeout = TimeSpan.FromSeconds(15), MaxActiveProcesses = 4, DrainGrace = TimeSpan.FromSeconds(120) });
        var disk = Disk("slowleak", pidFile + "\n500\n" + Answer().ToJsonString());
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var ex = Assert.IsType<HyperWardException>(Record.Exception(() => inspector.Inspect(disk)));
        watch.Stop();
        Assert.Contains("kept its output open", ex.Message);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(75), $"took {watch.Elapsed.TotalSeconds:0.00} s for a 15 s deadline");
    }

    [Fact]
    public void ACheckThatCannotReadPermissionsRefuses()
    {
        Assert.Equal("permissions could not be read", CliVhdInspector.UntrustedLocation(Path.Combine(_base, "nothing-here", "x.exe")));
    }

    [Fact]
    public void ASettingIsTrimmedAndANumericTimeoutIsParsedStrictly()
    {
        // The default options require a protected location, so the executable has to be one only administrators can write.
        var exe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        Assert.IsType<CliVhdInspector>(CliVhdInspector.FromSettings("  " + exe + "  "));
        Assert.IsType<CliVhdInspector>(CliVhdInspector.FromSettings(exe, "5000"));
        foreach (var bad in new[] { "+5000", " 5000", "-5000", "5000ms", "abc", "5.5" })
        {
            var inspector = CliVhdInspector.FromSettings(exe, bad);
            Assert.IsNotType<CliVhdInspector>(inspector);
            Assert.NotSame(NoVhdInspector.Instance, inspector);
            var ex = Assert.Throws<HyperWardException>(() => inspector.Inspect(@"C:\a.vhdx"));
            Assert.Contains("unusable", ex.Message);
        }
    }

    [Fact]
    public void ABadExecutableSettingRefusesEveryDiskEvenWhenExistingDisksAreTrusted()
    {
        var root = Path.Combine(_base, "root");
        Directory.CreateDirectory(root);
        var disk = Path.Combine(root, "a.vhdx");
        File.WriteAllBytes(disk, [0]);
        var policy = Policy.Parse("read,provision", null, null, root, trustExistingDisks: "1");
        var backend = new InMemoryBackend([]);
        var vm = backend.CreateVm(new CreateVmRequest("v")).Id;
        var inspector = CliVhdInspector.FromSettings(Path.Combine(_base, "missing.exe"));
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => DiskOperations.Attach(policy, backend, vm, new AttachDiskRequest(disk), inspector)).Code);
        Assert.Empty(backend.ListDisks(vm));
        // With no setting at all, the same trust flag lets the file through: that is the documented difference.
        DiskOperations.Attach(policy, backend, vm, new AttachDiskRequest(disk), CliVhdInspector.FromSettings(null));
    }

    [Fact]
    public void AnAnswerWhoseWriterLeftSomethingHoldingTheOutputOpenIsATimeoutNotAnAnswer()
    {
        var pidFile = Path.Combine(_base, "leak.pid");
        var inspector = new CliVhdInspector(Stub, new CliVhdInspectorOptions { RequireProtectedLocation = false, Timeout = TimeSpan.FromSeconds(60), MaxActiveProcesses = 4 });
        var ex = Assert.IsType<HyperWardException>(Record.Exception(() => inspector.Inspect(Disk("leak", pidFile + "\n" + Answer().ToJsonString()))));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Contains("kept its output open", ex.Message);
    }

    [Fact]
    public void TheChildGetsSystemRootAndNothingElseInItsEnvironment()
    {
        var report = Path.Combine(_base, "env.txt");
        Inspector().Inspect(Disk("probe", report + "\n" + Answer().ToJsonString()));
        var env = File.ReadAllLines(report).Single(l => l.StartsWith("env=", StringComparison.Ordinal))[4..].Split(',', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["SYSTEMROOT"], env.Select(e => e.ToUpperInvariant()));
    }
}
