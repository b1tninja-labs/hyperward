using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// <see cref="CliVhdInspector"/> against a stub executable (tests/HyperWard.VhdStub) that does whatever the "&lt;disk&gt;.stub" file
/// beside the disk says. No real vhdkit-cli is involved: these tests pin the process handling and the strict parsing.
/// </summary>
public sealed class CliVhdInspectorTests : IDisposable
{
    private const string Id = "11111111-2222-3333-4444-555555555555";
    private const string Dw = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string Fw = "99999999-8888-7777-6666-555555555555";

    private readonly string _base = TestTemp.NewPath("hw-cli");
    private readonly string _root;
    private readonly string _outside;
    private static readonly string Stub = Path.Combine(AppContext.BaseDirectory, "hw-vhdstub.exe");

    public CliVhdInspectorTests()
    {
        _root = Path.Combine(_base, "root");
        _outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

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

    private static CliVhdInspector Inspector(TimeSpan? timeout = null, int maxOutput = 1024 * 1024, int processes = 1, long memory = 512L * 1024 * 1024, Action<int>? beforeWait = null, Action<int>? afterStart = null) =>
        new(Stub, new CliVhdInspectorOptions
        {
            RequireProtectedLocation = false,
            Timeout = timeout ?? TimeSpan.FromSeconds(10),
            MaxOutputBytes = maxOutput,
            MaxActiveProcesses = processes,
            MaxProcessMemoryBytes = memory,
            BeforeWait = beforeWait,
            AfterStart = afterStart,
        });

    private static string Ok(string diskType = "dynamic", string parents = "", string extra = "", string logPending = "false", string size = "1073741824", string block = "33554432") =>
        $$"""{"ok":true,"disk_type":"{{diskType}}","virtual_size":{{size}},"block_size":{{block}},"logical_sector_size":512,"physical_sector_size":4096,"virtual_disk_id":"{{Id}}","data_write_guid":"{{Dw}}","file_write_guid":"{{Fw}}","log_pending":{{logPending}},"parent_paths":[{{parents}}],"parent_entries":[{"key":"parent_linkage","value":"x"}],"parent_linkage":null,"parent_linkage2":null,"bytes_read":4096{{extra}}}""";

    private string Disk(string dir, string name, string mode, string payload = "")
    {
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, [0]);
        File.WriteAllText(path + ".stub", mode + "\n" + payload);
        return path;
    }

    private string Disk(string mode, string payload = "") => Disk(_root, Guid.NewGuid().ToString("N") + ".vhdx", mode, payload);

    private static void RefusedAsFormat(CliVhdInspector inspector, string path) => IsFormatRefusal(Record.Exception(() => inspector.Inspect(path)));

    // Names the real exception when the type is wrong, so a flake says what happened rather than only "wrong type".
    internal static VhdFormatException IsFormatRefusal(Exception? ex) =>
        ex as VhdFormatException ?? throw new Xunit.Sdk.XunitException("Expected VhdFormatException but got: " + (ex?.ToString() ?? "no exception"));

    private static HyperWardException Backend(CliVhdInspector inspector, string path)
    {
        var ex = Assert.IsType<HyperWardException>(Record.Exception(() => inspector.Inspect(path)));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        return ex;
    }

    [Fact]
    public void ADynamicDiskIsMapped()
    {
        var info = Inspector().Inspect(Disk("json", Ok()));
        Assert.True(info.Valid);
        Assert.Equal(VhdType.Dynamic, info.Type);
        Assert.Equal(1073741824, info.VirtualSizeBytes);
        Assert.Empty(info.ParentPaths);
        Assert.Equal($"{Id}:{Dw}:{Fw}", info.Identity);
    }

    [Fact]
    public void FixedAndDifferencingAreMapped()
    {
        Assert.Equal(VhdType.Fixed, Inspector().Inspect(Disk("json", Ok("fixed"))).Type);
        var diff = Inspector().Inspect(Disk("json", Ok("differencing", "\"C:\\\\a\\\\p.vhdx\",\"q.vhdx\"")));
        Assert.Equal(VhdType.Differencing, diff.Type);
        Assert.Equal([@"C:\a\p.vhdx", "q.vhdx"], diff.ParentPaths);
    }

    [Fact]
    public void UndeterminedIsDynamicWithoutParentsAndDifferencingWithThem()
    {
        Assert.Equal(VhdType.Dynamic, Inspector().Inspect(Disk("json", Ok("undetermined"))).Type);
        Assert.Equal(VhdType.Differencing, Inspector().Inspect(Disk("json", Ok("undetermined", "\"p.vhdx\""))).Type);
    }

    [Fact]
    public void ADifferencingDiskWithoutParentsIsInvalid() => RefusedAsFormat(Inspector(), Disk("json", Ok("differencing")));

    [Fact]
    public void ACrLfLineAndAMissingFinalNewlineAreAccepted()
    {
        Assert.Equal(VhdType.Dynamic, Inspector().Inspect(Disk("crlf", Ok())).Type);
        Assert.Equal(VhdType.Dynamic, Inspector().Inspect(Disk("nonl", Ok())).Type);
    }

    [Fact]
    public void ALogPendingDiskIsRefused() => RefusedAsFormat(Inspector(), Disk("json", Ok(logPending: "true")));

    [Fact]
    public void ExitTwoIsAFormatErrorAndTheMessageIsNotRepeated()
    {
        const string secret = "SECRETBYTES-from-the-file";
        var ex = IsFormatRefusal(Record.Exception(() =>
            Inspector().Inspect(Disk("exit:2", $$$"""{"ok":false,"error":{"kind":"invalid","message":"{{{secret}}}"}}"""))));
        Assert.DoesNotContain(secret, ex.Message);
    }

    [Theory]
    [InlineData(3, "limit")]
    [InlineData(4, "io or usage")]
    [InlineData(101, "crash")]
    [InlineData(1, "crash")]
    [InlineData(77, "crash")]
    public void OtherExitCodesAreBackendFailuresThatNameTheKind(int code, string kind)
    {
        const string secret = "SECRETBYTES-from-the-file";
        var ex = Backend(Inspector(), Disk($"exit:{code}", $$$"""{"ok":false,"error":{"kind":"limit","message":"{{{secret}}}"}}"""));
        Assert.Contains(kind, ex.Message);
        Assert.DoesNotContain(secret, ex.Message);
    }

    [Fact]
    public void ExitZeroWithOkFalseOrNoOutputIsRefused()
    {
        RefusedAsFormat(Inspector(), Disk("json", """{"ok":false,"error":{"kind":"io","message":"m"}}"""));
        RefusedAsFormat(Inspector(), Disk("json", ""));
    }

    [Fact]
    public void GarbageTwoLinesAndBadUtf8AreRefused()
    {
        RefusedAsFormat(Inspector(), Disk("json", "this is not json"));
        RefusedAsFormat(Inspector(), Disk("json", "[1,2]"));
        RefusedAsFormat(Inspector(), Disk("two", Ok()));
        RefusedAsFormat(Inspector(), Disk("utf8bad"));
        RefusedAsFormat(Inspector(), Disk("json", Ok() + " trailing"));
        RefusedAsFormat(Inspector(), Disk("json", Ok().Replace("\"ok\":true,", "\"ok\":true,\"ok\":true,")));
    }

    [Theory]
    [InlineData("disk_type", "\"vhd\"")]
    [InlineData("disk_type", "7")]
    [InlineData("virtual_size", "-1")]
    [InlineData("virtual_size", "0")]
    [InlineData("virtual_size", "70368744177665")]
    [InlineData("virtual_size", "1.5")]
    [InlineData("virtual_size", "\"1\"")]
    [InlineData("block_size", "3")]
    [InlineData("block_size", "0")]
    [InlineData("block_size", "4294967296")]
    [InlineData("logical_sector_size", "1000")]
    [InlineData("physical_sector_size", "0")]
    [InlineData("virtual_disk_id", "\"11111111222233334444555555555555\"")]
    [InlineData("virtual_disk_id", "\"{11111111-2222-3333-4444-555555555555}\"")]
    [InlineData("data_write_guid", "\"zzzzzzzz-2222-3333-4444-555555555555\"")]
    [InlineData("file_write_guid", "null")]
    [InlineData("parent_linkage", "\"nope\"")]
    [InlineData("parent_linkage2", "5")]
    [InlineData("log_pending", "\"false\"")]
    [InlineData("bytes_read", "-5")]
    [InlineData("bytes_read", "99999999999")]
    [InlineData("parent_paths", "\"p.vhdx\"")]
    [InlineData("parent_paths", "[\"\"]")]
    [InlineData("parent_paths", "[1]")]
    [InlineData("parent_entries", "{}")]
    [InlineData("parent_entries", "[{\"key\":1,\"value\":\"v\"}]")]
    public void AFieldOfTheWrongShapeIsRefused(string field, string value)
    {
        // Replace the field's value in the canned answer.
        var json = System.Text.RegularExpressions.Regex.Replace(Ok(), "\"" + field + "\":(\"[^\"]*\"|\\[[^\\]]*\\]|[^,}]*)", "\"" + field + "\":" + value.Replace("$", "$$"));
        Assert.NotEqual(Ok(), json);
        RefusedAsFormat(Inspector(), Disk("json", json));
    }

    [Theory]
    [InlineData("disk_type")]
    [InlineData("virtual_size")]
    [InlineData("block_size")]
    [InlineData("logical_sector_size")]
    [InlineData("physical_sector_size")]
    [InlineData("virtual_disk_id")]
    [InlineData("data_write_guid")]
    [InlineData("file_write_guid")]
    [InlineData("log_pending")]
    [InlineData("parent_paths")]
    [InlineData("parent_entries")]
    [InlineData("parent_linkage")]
    [InlineData("parent_linkage2")]
    [InlineData("bytes_read")]
    public void AMissingFieldIsRefused(string field)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(Ok())!.AsObject();
        json.Remove(field);
        RefusedAsFormat(Inspector(), Disk("json", json.ToJsonString()));
    }

    [Fact]
    public void ControlCharactersNulsAndOversizedParentPathsAreRefused()
    {
        RefusedAsFormat(Inspector(), Disk("json", Ok("differencing", "\"C:\\\\a\\\\p\\u0000.vhdx\"")));
        RefusedAsFormat(Inspector(), Disk("json", Ok("differencing", "\"C:\\\\a\\\\p\\n.vhdx\"")));
        RefusedAsFormat(Inspector(), Disk("json", Ok("differencing", "\"C:\\\\a\\\\p\\u001b[2J.vhdx\"")));
        RefusedAsFormat(Inspector(), Disk("json", Ok("differencing", "\"C:\\\\" + new string('a', 5000) + ".vhdx\"")));
        RefusedAsFormat(Inspector(), Disk("json", Ok("differencing", string.Join(',', Enumerable.Range(0, 17).Select(i => $"\"p{i}.vhdx\"")))));
    }

    [Fact]
    public void AnUnknownExtraFieldIsIgnored() => Assert.Equal(VhdType.Dynamic, Inspector().Inspect(Disk("json", Ok(extra: ",\"future\":1"))).Type);

    [Fact]
    public void AHangIsKilledAtTheTimeout()
    {
        var sw = Stopwatch.StartNew();
        var ex = Backend(Inspector(TimeSpan.FromMilliseconds(1500)), Disk("hang"));
        Assert.Contains("timed out", ex.Message);
        // Without the deadline the stub hangs for ever, so the upper bound only has to be finite; a tight one measured the machine's load.
        Assert.InRange(sw.Elapsed.TotalSeconds, 1.0, 60.0);
    }

    [Fact]
    public void TheWholeProcessTreeIsKilled()
    {
        var pidFile = Path.Combine(_base, "child.pid");
        // The wait for the grandchild counts against the deadline, so the call times out as soon as the grandchild is known to run
        // (or 3 s in). Without the wait, two .NET start-ups had to fit inside the deadline, which a loaded machine does not give.
        Backend(Inspector(TimeSpan.FromSeconds(3), processes: 4, beforeWait: _ => WaitForFile(pidFile)), Disk("hangtree", pidFile));
        Assert.True(File.Exists(pidFile), "the stub's child never started");
        AssertDies(int.Parse(File.ReadAllText(pidFile)), "the grandchild survived the timeout");
    }

    /// <summary>Waits for the stub to write a file. The bound is far above any load delay; the callers assert on the file afterwards.</summary>
    private static void WaitForFile(string path, int seconds = 60)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!File.Exists(path) && DateTime.UtcNow < until)
        {
            Thread.Sleep(20);
        }
    }

    private static void WaitForProcessExit(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            Assert.True(process.WaitForExit(60_000), "the child did not exit");
        }
        catch (ArgumentException)
        {
            // Already gone.
        }
    }

    // The next two hold the supervisor back right after it created the child, which is what a busy machine does by itself.

    [Fact]
    public void AChildThatFinishedBeforeTheSupervisorRanAgainIsStillAnswered()
    {
        var info = Inspector(afterStart: WaitForProcessExit).Inspect(Disk("json", Ok()));
        Assert.Equal(VhdType.Dynamic, info.Type);
    }

    [Fact]
    public void ADescendantStartedBeforeTheSupervisorRanAgainIsStillUnderTheJobsProcessLimit()
    {
        var pidFile = Path.Combine(_base, "early.pid");
        var inspector = Inspector(TimeSpan.FromSeconds(3), afterStart: _ => WaitForFile(pidFile, 3));
        Backend(inspector, Disk("hangtree", pidFile));
        Assert.False(File.Exists(pidFile), "a second process ran inside a job limited to one");
    }

    [Fact]
    public void AnUnrelatedProcessThatInheritedTheOutputPipeDoesNotTurnAFinishedAnswerIntoARefusal()
    {
        // The pipe end given to the child is inheritable for a moment, and Process.Start elsewhere in the same program passes on every
        // inheritable handle. Nothing of the inspector's is left alive, so the unrelated holder is not a reason to refuse.
        Process? unrelated = null;
        try
        {
            var inspector = Inspector(afterStart: _ => unrelated = Process.Start(new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
            }));
            Assert.Equal(VhdType.Dynamic, inspector.Inspect(Disk("json", Ok())).Type);
            Assert.False(unrelated!.HasExited, "the holder of the pipe should have been alive all along");
        }
        finally
        {
            unrelated?.Kill();
            unrelated?.Dispose();
        }
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("tab\there")]
    [InlineData("say \"hi\"")]
    [InlineData("C:\\dir with space\\")]
    [InlineData("trailing\\\\")]
    [InlineData("\\\"")]
    [InlineData("a & b ^ %PATH% ;x|<>")]
    public unsafe void TheCommandLineSplitsBackIntoExactlyTheArgumentsGiven(string argument)
    {
        var line = ConfinedChild.CommandLine(@"C:\Program Files\x\y.exe", [argument, "next"]);
        var parts = CommandLineToArgvW(line, out var count);
        try
        {
            var split = Enumerable.Range(0, count).Select(i => new string(parts[i])).ToArray();
            Assert.Equal([@"C:\Program Files\x\y.exe", argument, "next"], split);
        }
        finally
        {
            _ = LocalFree((nint)parts);
        }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern unsafe char** CommandLineToArgvW(string commandLine, out int count);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);

    private static void AssertDies(int pid, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && IsAlive(pid))
        {
            Thread.Sleep(50);
        }

        Assert.False(IsAlive(pid), message);
    }

    [Fact]
    public void AGrandchildThatKeepsStdoutOpenAfterTheChildExitedFailsPromptlyAndIsKilled()
    {
        var pidFile = Path.Combine(_base, "leak.pid");
        var sw = Stopwatch.StartNew();
        var ex = Backend(Inspector(TimeSpan.FromSeconds(90), processes: 4), Disk("leak", pidFile + "\n" + Ok()));
        Assert.Contains("kept its output open", ex.Message);
        Assert.True(sw.Elapsed.TotalSeconds < 60, "the descendant holding stdout was waited for too long");
        AssertDies(int.Parse(File.ReadAllText(pidFile)), "the descendant that held stdout survived");
    }

    [Fact]
    public void TheTimeoutIsOneTotalDeadlineNotOneForTheExitAndAnotherForTheOutput()
    {
        // The child itself exits; only the descendant keeps the pipe, and the drain grace is far longer than the deadline. One total
        // deadline ends the call at 15 s; a grace counted from the exit would run for 120 s. The bound sits far from both.
        var pidFile = Path.Combine(_base, "total.pid");
        var sw = Stopwatch.StartNew();
        var inspector = new CliVhdInspector(Stub, new CliVhdInspectorOptions { RequireProtectedLocation = false, Timeout = TimeSpan.FromSeconds(15), MaxActiveProcesses = 4, DrainGrace = TimeSpan.FromSeconds(120) });
        var ex = Backend(inspector, Disk("leak", pidFile + "\n" + Ok()));
        Assert.Contains("kept its output open", ex.Message);
        Assert.True(sw.Elapsed.TotalSeconds < 75, $"took {sw.Elapsed.TotalSeconds:0.0} s for a 15 s deadline");
        AssertDies(int.Parse(File.ReadAllText(pidFile)), "the descendant survived");
    }

    [Fact]
    public void AnExceptionWhileWaitingStillKillsTheWholeTree()
    {
        var pidFile = Path.Combine(_base, "boom.pid");
        var childPid = 0;
        var inspector = Inspector(TimeSpan.FromSeconds(60), processes: 4, beforeWait: pid =>
        {
            childPid = pid;
            WaitForFile(pidFile);
            throw new InvalidOperationException("injected wait failure");
        });
        Assert.Throws<InvalidOperationException>(() => inspector.Inspect(Disk("hangtree", pidFile)));
        Assert.True(File.Exists(pidFile), "the grandchild never started");
        AssertDies(int.Parse(File.ReadAllText(pidFile)), "the grandchild survived an exception in the supervisor");
        AssertDies(childPid, "the child survived an exception in the supervisor");
    }

    [Fact]
    public void TheJobAllowsOnlyOneProcessByDefaultSoTheChildCannotStartAnother()
    {
        var pidFile = Path.Combine(_base, "limit.pid");
        Backend(Inspector(TimeSpan.FromSeconds(5)), Disk("hangtree", pidFile));
        Assert.False(File.Exists(pidFile), "a second process ran inside a job limited to one");
    }

    [Fact]
    public void TheJobCapsTheMemoryOfTheChild()
    {
        var path = Disk("alloc", Ok());
        Assert.Equal(VhdType.Dynamic, Inspector(memory: 3L * 1024 * 1024 * 1024).Inspect(path).Type);
        Backend(Inspector(memory: 200L * 1024 * 1024), path);
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Fact]
    public void FloodedOutputIsCutOffAndKilled()
    {
        var sw = Stopwatch.StartNew();
        var ex = Backend(Inspector(TimeSpan.FromSeconds(90), maxOutput: 256 * 1024), Disk("flood"));
        Assert.Contains("exceeded", ex.Message);
        Assert.True(sw.Elapsed.TotalSeconds < 60, "the flood was not stopped promptly");
    }

    [Fact]
    public void TheCommandLineEnvironmentAndWorkingDirectoryAreMinimal()
    {
        Environment.SetEnvironmentVariable("HW_SECRET_FOR_TEST", "hunter2");
        try
        {
            var report = Path.Combine(_base, "probe.txt");
            var tricky = Disk(_root, "a & b ^ %PATH% ;x.vhdx", "probe", report + "\n" + Ok());
            Inspector().Inspect(tricky);
            var lines = File.ReadAllLines(report);
            Assert.Equal("args=" + string.Join('\u0001', "inspect", "--max-bytes", "16777216", "--max-entries", "256", tricky), lines[0]);
            var env = lines[2][4..].Split(',', StringSplitOptions.RemoveEmptyEntries);
            Assert.DoesNotContain("HW_SECRET_FOR_TEST", env);
            Assert.DoesNotContain(env, e => e.Equals("PATH", StringComparison.OrdinalIgnoreCase));
            Assert.All(env, e => Assert.Contains(e.ToUpperInvariant(), new[] { "SYSTEMROOT" }));
            var cwd = lines[1][4..];
            Assert.StartsWith(Path.GetTempPath(), cwd + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(cwd), "the scratch directory was left behind");
            Assert.Equal("cwdfiles=0", lines[3]);
            Assert.Equal("stdin=closed", lines[4]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HW_SECRET_FOR_TEST", null);
        }
    }

    [Fact]
    public void ARelativeDiskPathIsRefused() => RefusedAsFormat(Inspector(), @"root\a.vhdx");

    // ---- configuration ----

    [Fact]
    public void ARelativeOrNetworkOrMissingExecutableIsRefused()
    {
        foreach (var bad in new[] { "hw-vhdstub.exe", @".\hw-vhdstub.exe", @"\\server\share\x.exe", Path.Combine(_base, "missing.exe"), "", "C:\\x\u0001.exe" })
        {
            Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => new CliVhdInspector(bad)).Code);
        }
    }

    private static readonly SecurityIdentifier Self = WindowsIdentity.GetCurrent().User!;

    private static List<SecurityIdentifier> TrustedPlusSelf()
    {
        var trusted = CliVhdInspector.DefaultTrustedWriters().ToList();
        trusted.Add(Self);
        return trusted;
    }

    private static List<SecurityIdentifier> TrustedWithoutSelf() => CliVhdInspector.DefaultTrustedWriters().Where(s => s != Self).ToList();

    [Fact]
    public void AnExecutableUnderAUserProfileWithFullControlForThatUserIsRefused()
    {
        var dir = Path.Combine(_base, "bin");
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "cli.exe");
        File.Copy(Stub, exe);
        // The user's own full control is not a trusted writer: the check names who may write, not who may not.
        Assert.NotNull(CliVhdInspector.UntrustedLocation(exe, TrustedWithoutSelf()));
        if (CliVhdInspector.DefaultTrustedWriters().All(s => s != Self))
        {
            Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => new CliVhdInspector(exe)).Code);
        }
    }

    [Fact]
    public void AnAccountNotOnTheTrustedListThatCanWriteTheFileTheDirectoryOrAnAncestorIsRefused()
    {
        var parent = Path.Combine(_base, "ancestor");
        var dir = Path.Combine(parent, "bin");
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "cli.exe");
        File.Copy(Stub, exe);
        // A temp directory inherits broad ACEs (Authenticated Users and others) from above; trust every account named anywhere in
        // the chain so that only the stranger added below can be the finding.
        var trusted = TrustedPlusSelf();
        trusted.AddRange(AccountsInChain(exe));
        Assert.Null(CliVhdInspector.UntrustedLocation(exe, trusted));

        // An ACE on the file itself.
        var stranger = new SecurityIdentifier("S-1-5-21-1-2-3-1234");
        var fileSecurity = new FileInfo(exe).GetAccessControl();
        fileSecurity.AddAccessRule(new FileSystemAccessRule(stranger, FileSystemRights.Write, AccessControlType.Allow));
        new FileInfo(exe).SetAccessControl(fileSecurity);
        Assert.Contains("file", CliVhdInspector.UntrustedLocation(exe, trusted));
        fileSecurity.RemoveAccessRule(new FileSystemAccessRule(stranger, FileSystemRights.Write, AccessControlType.Allow));
        new FileInfo(exe).SetAccessControl(fileSecurity);
        Assert.Null(CliVhdInspector.UntrustedLocation(exe, trusted));

        // An ACE on a directory above the executable's own directory lets its holder replace the whole subtree.
        var parentSecurity = new DirectoryInfo(parent).GetAccessControl();
        parentSecurity.AddAccessRule(new FileSystemAccessRule(stranger, FileSystemRights.DeleteSubdirectoriesAndFiles, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(parent).SetAccessControl(parentSecurity);
        Assert.Contains("ancestor", CliVhdInspector.UntrustedLocation(exe, trusted));
    }

    private static IEnumerable<SecurityIdentifier> AccountsInChain(string exe)
    {
        var sids = new List<SecurityIdentifier>();
        foreach (FileSystemAccessRule r in new FileInfo(exe).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            sids.Add((SecurityIdentifier)r.IdentityReference);
        }

        for (var dir = Path.GetDirectoryName(exe); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            var security = new DirectoryInfo(dir).GetAccessControl();
            sids.Add((SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier))!);
            foreach (FileSystemAccessRule r in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                sids.Add((SecurityIdentifier)r.IdentityReference);
            }
        }

        return sids;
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
    public void AnUntrustedOwnerIsRefused()
    {
        var dir = Path.Combine(_base, "owned");
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "cli.exe");
        File.Copy(Stub, exe);
        OwnedBySelf(exe);
        // Leaving Self off the trusted list is the same as an owner that is not trusted.
        Assert.Contains("owned by", CliVhdInspector.UntrustedLocation(exe, TrustedWithoutSelf()));
    }

    [Fact]
    public void ANetworkPathAMissingFileAndAnUnreadableAclRefuse()
    {
        Assert.NotNull(CliVhdInspector.UntrustedLocation(@"\\localhost\c$\Windows\System32\notepad.exe"));
        Assert.Equal("permissions could not be read", CliVhdInspector.UntrustedLocation(Path.Combine(_base, "nope.exe")));
    }

    [Fact]
    public void AnExecutableInADirectoryNonAdministratorsCanWriteIsRefused()
    {
        var dir = Path.Combine(_base, "bin");
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "cli.exe");
        File.Copy(Stub, exe);
        var security = new DirectoryInfo(dir).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(dir).SetAccessControl(security);
        Assert.NotNull(CliVhdInspector.UntrustedLocation(exe, TrustedPlusSelf()));
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => new CliVhdInspector(exe)).Code);
        Assert.IsType<VhdFormatException>(Record.Exception(() => new CliVhdInspector(exe, new CliVhdInspectorOptions { RequireProtectedLocation = false }).Inspect(@"rel.vhdx")));
    }

    [Fact]
    public void ProgramFilesStyleLocationsPassTheCheck()
    {
        // The shared runtime's own dotnet.exe sits where only administrators write.
        var dotnet = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe");
        if (File.Exists(dotnet))
        {
            Assert.Null(CliVhdInspector.UntrustedLocation(dotnet));
        }
    }

    [Fact]
    public void FromSettingsDeniesByDefaultAndNeverFallsBackToTrust()
    {
        Assert.Same(NoVhdInspector.Instance, CliVhdInspector.FromSettings(null));
        Assert.Same(NoVhdInspector.Instance, CliVhdInspector.FromSettings("  "));
        var broken = CliVhdInspector.FromSettings(@"relative\cli.exe");
        Assert.IsNotType<NoVhdInspector>(broken);
        var ex = Assert.Throws<HyperWardException>(() => broken.Inspect(@"C:\x.vhdx"));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.IsNotType<NoVhdInspector>(CliVhdInspector.FromSettings(Stub, "notanumber"));
        Assert.Throws<HyperWardException>(() => CliVhdInspector.FromSettings(Stub, "5").Inspect(@"C:\x.vhdx"));
        Assert.Throws<HyperWardException>(() => new CliVhdInspector(Stub, new CliVhdInspectorOptions { Timeout = TimeSpan.FromHours(1), RequireProtectedLocation = false }));
    }

    [Fact]
    public void TheBrokerConfigCarriesTheCliSetting()
    {
        var none = HyperWard.Broker.BrokerConfig.Parse("""{"callers":[]}""");
        Assert.Null(none.VhdkitCli);
        var set = HyperWard.Broker.BrokerConfig.Parse($$$"""{"callers":[],"vhdkit_cli":"{{{Json(Stub)}}}","vhdkit_cli_timeout_ms":2500}""");
        Assert.Equal(Stub, set.VhdkitCli);
        Assert.Equal(2500, set.VhdkitCliTimeoutMs);
        // Whether the build directory passes the permission check or not, a configured CLI never yields NoVhdInspector.
        Assert.IsNotType<NoVhdInspector>(set.CreateVhdInspector());
        var relative = HyperWard.Broker.BrokerConfig.Parse("""{"callers":[],"vhdkit_cli":"cli.exe"}""");
        Assert.Throws<HyperWardException>(() => relative.CreateVhdInspector().Inspect(@"C:\x.vhdx"));
    }

    // ---- end to end through DiskOperations.Attach ----

    private (Policy Policy, InMemoryBackend Backend, Guid Vm) Attach()
    {
        var backend = new InMemoryBackend([]);
        return (Policy.Parse("read,provision", null, null, _root), backend, backend.CreateVm(new CreateVmRequest("v")).Id);
    }

    private static string Json(string text) => text.Replace(@"\", @"\\");

    [Fact]
    public void AParentOutsideTheRootsIsRefusedAndOneInsideIsAttached()
    {
        var (policy, backend, vm) = Attach();
        var inspector = Inspector();

        var outsideParent = Disk(_outside, "base.vhdx", "json", Ok());
        var childOut = Disk(_root, "childout.vhdx", "json", Ok("differencing", $"\"{Json(outsideParent)}\""));
        var denied = Assert.Throws<HyperWardException>(() => DiskOperations.Attach(policy, backend, vm, new AttachDiskRequest(childOut), inspector));
        Assert.Equal(ErrorCode.PolicyDenied, denied.Code);
        Assert.Empty(backend.ListDisks(vm));

        var insideParent = Disk(_root, "base.vhdx", "json", Ok());
        var childIn = Disk(_root, "childin.vhdx", "json", Ok("differencing", "\"base.vhdx\""));
        Assert.Equal(childIn, DiskOperations.Attach(policy, backend, vm, new AttachDiskRequest(childIn), inspector).Path);
        Assert.Single(backend.ListDisks(vm));
        Assert.True(File.Exists(insideParent));
    }

    [Fact]
    public void AChainLoopThroughCopiesIsDetectedByIdentity()
    {
        var (policy, backend, vm) = Attach();
        // Two files that claim the same identity, each naming the other.
        var a = Disk(_root, "a.vhdx", "json", Ok("differencing", "\"b.vhdx\""));
        Disk(_root, "b.vhdx", "json", Ok("differencing", "\"a.vhdx\""));
        Assert.Equal(ErrorCode.PolicyDenied, Assert.Throws<HyperWardException>(() => DiskOperations.Attach(policy, backend, vm, new AttachDiskRequest(a), Inspector())).Code);
    }

    // Windows gives a differencing child the same Virtual Disk ID and header DataWriteGuid as its parent (observed by vhdkit on
    // Hyper-V-made images, docs/research/vhdx-guid-and-parent-locator.md); only the FileWriteGuid differs. A chain of two
    // differencing disks is therefore not a loop, and the identity that recognises a loop must include the FileWriteGuid.
    [Fact]
    public void ADifferencingChainWhoseFilesShareDiskIdAndDataWriteGuidIsNotALoop()
    {
        const string childFw = "77777777-6666-5555-4444-333333333333";
        var (policy, backend, vm) = Attach();
        var top = Disk(_root, "top.vhdx", "json", Ok("differencing", "\"mid.vhdx\""));
        Disk(_root, "mid.vhdx", "json", Ok("differencing", "\"base.vhdx\"").Replace(Fw, childFw));
        Disk(_root, "base.vhdx", "json", Ok().Replace(Fw, "12121212-3434-5656-7878-909090909090"));
        Assert.Equal(top, DiskOperations.Attach(policy, backend, vm, new AttachDiskRequest(top), Inspector()).Path);
    }

    [Fact]
    public void TheIdentityNamesTheFileWriteGuidToo()
    {
        var a = Inspector().Inspect(Disk("json", Ok()));
        var b = Inspector().Inspect(Disk("json", Ok().Replace(Fw, "77777777-6666-5555-4444-333333333333")));
        Assert.NotEqual(a.Identity, b.Identity);
    }

    [Fact]
    public void ACliFailureRefusesTheAttach()
    {
        var (policy, backend, vm) = Attach();
        var crash = Disk(_root, "crash.vhdx", "exit:101", "");
        Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => DiskOperations.Attach(policy, backend, vm, new AttachDiskRequest(crash), Inspector())).Code);
        var bad = Disk(_root, "bad.vhdx", "exit:2", "{}");
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => DiskOperations.Attach(policy, backend, vm, new AttachDiskRequest(bad), Inspector())).Code);
        Assert.Empty(backend.ListDisks(vm));
    }
}
