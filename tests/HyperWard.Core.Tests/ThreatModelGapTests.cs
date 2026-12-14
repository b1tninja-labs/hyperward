using System.IO.Pipes;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using HyperWard.Broker;
using HyperWard.Broker.Client;
using HyperWard.Core;
using HyperWard.Wmi;
using Xunit;
using Xunit.Abstractions;

namespace HyperWard.Core.Tests;

/// <summary>
/// Tests for controls <c>docs/threat-model.md</c> found in the code and listed as not exercised by any test: the drive-type rule of
/// a policy root, symbolic links, the broker's request thread carrying no token, the broker's pipe ACL and the undo of a failed attach.
/// </summary>
public sealed class ThreatModelGapTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _base = TestTemp.NewPath("hw-gap");
    private readonly string _root;
    private readonly string _outside;

    public ThreatModelGapTests(ITestOutputHelper output)
    {
        _output = output;
        _root = Path.Combine(_base, "root");
        _outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        try
        {
            // Links first, so that deleting the tree never follows one.
            foreach (var entry in Directory.EnumerateFileSystemEntries(_root))
            {
                if (new FileInfo(entry).Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    if (Directory.Exists(entry))
                    {
                        Directory.Delete(entry);
                    }
                    else
                    {
                        File.Delete(entry);
                    }
                }
            }

            TestTemp.Delete(_base);
        }
        catch (IOException)
        {
        }
    }

    private static ErrorCode CodeOf(Action act) => Assert.ThrowsAny<HyperWardException>(act).Code;

    // ---- 1. The drive-type rule of a policy root -------------------------------------------------------------------------

    [Theory]
    [InlineData(DriveType.Network)]
    [InlineData(DriveType.Removable)]
    [InlineData(DriveType.CDRom)]
    public void ARootOnANetworkRemovableOrOpticalDriveIsRefused(DriveType type)
    {
        var ex = Assert.ThrowsAny<HyperWardException>(() => PathPolicy.NormalizeRoot(@"Z:\vm-roots", letter =>
        {
            Assert.Equal("Z", letter);
            return type;
        }));
        Assert.Equal(ErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("not on a local fixed drive", ex.Message);
    }

    [Theory]
    [InlineData(DriveType.Fixed)]
    [InlineData(DriveType.Ram)]
    [InlineData(DriveType.Unknown)]
    [InlineData(DriveType.NoRootDirectory)]
    public void ARootOnAFixedOrUnclassifiedDrivePasses(DriveType type) =>
        Assert.Equal(@"Z:\vm-roots", PathPolicy.NormalizeRoot(@"Z:\vm-roots\", _ => type));

    [Fact]
    public void ARootOnADriveThatCannotBeInspectedPassesSilently() =>
        // The threat model flags this: a drive the lookup cannot describe is accepted rather than refused.
        Assert.Equal(@"Z:\vm-roots", PathPolicy.NormalizeRoot(@"Z:\vm-roots", _ => throw new ArgumentException("no such drive")));

    [Fact]
    public void OnlyAnArgumentExceptionFromTheLookupIsSwallowed() =>
        Assert.Throws<InvalidOperationException>(() => PathPolicy.NormalizeRoot(@"Z:\vm-roots", _ => throw new InvalidOperationException()));

    [Fact]
    public void ParseAppliesTheDriveRuleThroughTheDefaultLookup()
    {
        var type = new DriveInfo(_root[..1]).DriveType;
        if (type is DriveType.Network or DriveType.Removable or DriveType.CDRom)
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => PathPolicy.Parse(_root)));
        }
        else
        {
            Assert.Equal([_root], PathPolicy.Parse(_root).Roots);
        }
    }

    // ---- 2. Symbolic links (not junctions) pointing outside a root --------------------------------------------------------

    private bool TrySymlink(Action create)
    {
        try
        {
            create();
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            // xunit 2 has no dynamic skip, so say so in the output and let the test end here.
            _output.WriteLine($"SKIPPED: the OS refused to create a symbolic link ({ex.GetType().Name}: {ex.Message}). Enable developer mode or run elevated.");
            return false;
        }
    }

    [Fact]
    public void AFileSymbolicLinkInsideTheRootDoesNotLeadOutsideIt()
    {
        var target = Path.Combine(_outside, "secret.vhdx");
        File.WriteAllText(target, "x");
        var link = Path.Combine(_root, "link.vhdx");
        if (!TrySymlink(() => File.CreateSymbolicLink(link, target)))
        {
            return;
        }

        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => PathPolicy.Parse(_root).RequireFile(link, ".vhdx", "t")));
    }

    [Fact]
    public void ADirectorySymbolicLinkInsideTheRootDoesNotLeadOutsideIt()
    {
        var link = Path.Combine(_root, "dirlink");
        if (!TrySymlink(() => Directory.CreateSymbolicLink(link, _outside)))
        {
            return;
        }

        var paths = PathPolicy.Parse(_root);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => paths.RequireFile(Path.Combine(link, "new.vhdx"), ".vhdx", "t")));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => paths.RequireDirectory(link, "t")));
    }

    [Fact]
    public void AChainOfSymbolicLinksIsFollowedToItsEnd()
    {
        var target = Path.Combine(_outside, "secret.vhdx");
        File.WriteAllText(target, "x");
        var middle = Path.Combine(_outside, "middle.vhdx");
        var link = Path.Combine(_root, "chain.vhdx");
        if (!TrySymlink(() => File.CreateSymbolicLink(middle, target)) || !TrySymlink(() => File.CreateSymbolicLink(link, middle)))
        {
            return;
        }

        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => PathPolicy.Parse(_root).RequireFile(link, ".vhdx", "t")));
    }

    [Fact]
    public void ASymbolicLinkThatStaysInsideTheRootIsAccepted()
    {
        var inner = Path.Combine(_root, "real");
        Directory.CreateDirectory(inner);
        var link = Path.Combine(_root, "alias");
        if (!TrySymlink(() => Directory.CreateSymbolicLink(link, inner)))
        {
            return;
        }

        Assert.Equal(Path.Combine(inner, "a.vhdx"), PathPolicy.Parse(_root).RequireFile(Path.Combine(link, "a.vhdx"), ".vhdx", "t"));
    }

    [Fact]
    public void ASymbolicLinkToAFileOfAnotherKindIsRefusedOnTheExtensionOfWhereItLeads()
    {
        var target = Path.Combine(_root, "plain.txt");
        File.WriteAllText(target, "x");
        var link = Path.Combine(_root, "looks-like.vhdx");
        if (!TrySymlink(() => File.CreateSymbolicLink(link, target)))
        {
            return;
        }

        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => PathPolicy.Parse(_root).RequireFile(link, ".vhdx", "t")));
    }

    // ---- 3. The broker's request thread carries no token ------------------------------------------------------------------

    public class Probe : DispatchProxy
    {
        public IHyperVBackend Inner { get; set; } = null!;

        public string? FileToCheck { get; set; }

        public List<(bool HadThreadToken, bool? FileExists)> Seen { get; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IHyperVBackend.ListVms))
            {
                // GetCurrent(true) is the thread's own token: null when the thread is not impersonating anybody.
                using var thread = WindowsIdentity.GetCurrent(true);
                lock (Seen)
                {
                    Seen.Add((thread is not null, FileToCheck is null ? null : File.Exists(FileToCheck)));
                }
            }

            return targetMethod.Invoke(Inner, args);
        }
    }

    [Fact]
    public async Task ARequestHandledAfterIdentifyRunsWithNoThreadTokenAndSeesFilesAsTheService()
    {
        var file = Path.Combine(_base, "visible.txt");
        File.WriteAllText(file, "x");
        var proxy = DispatchProxy.Create<IHyperVBackend, Probe>();
        var probe = (Probe)(object)proxy;
        probe.Inner = new InMemoryBackend([]);
        probe.FileToCheck = file;
        var pipe = "hw-gap-" + Guid.NewGuid().ToString("N");
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        using var stop = new CancellationTokenSource();
        var server = new BrokerServer(pipe, proxy, BrokerConfig.Parse($$"""{"callers":[{"sid":"{{sid}}","tiers":["read"]}]}"""), _ => { });
        var run = Task.Run(() => server.RunAsync(stop.Token));
        try
        {
            using var client = BrokerClient.Connect(pipe);
            // The first request is the one Identify's RunAsClient precedes; the later ones are what the bug affected as well.
            for (var i = 0; i < 4; i++)
            {
                client.Call("list_vms");
            }

            lock (probe.Seen)
            {
                Assert.Equal(4, probe.Seen.Count);
                Assert.All(probe.Seen, s =>
                {
                    Assert.False(s.HadThreadToken, "a request ran with the caller's token on its thread");
                    Assert.True(s.FileExists, "File.Exists reported no for a file that exists");
                });
            }
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await run;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    // ---- 6. The broker's pipe ACL -------------------------------------------------------------------------------------------

    [Fact]
    public void ThePipeAccessListHoldsExactlyTheDenyTheServiceAndEachCallerWithReadWrite()
    {
        const string One = "S-1-5-21-1-2-3-1001";
        const string Two = "S-1-5-21-1-2-3-1002";
        var self = WindowsIdentity.GetCurrent().User!.Value;
        var security = BrokerServer.BuildSecurity([One, Two]);

        // Read the descriptor back through its SDDL form, as the kernel would see it, not through the object that built it.
        var copy = new PipeSecurity();
        copy.SetSecurityDescriptorSddlForm(security.GetSecurityDescriptorSddlForm(AccessControlSections.Access), AccessControlSections.Access);
        var rules = copy.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();

        Assert.Equal(4, rules.Count);
        var deny = Assert.Single(rules, r => r.AccessControlType == AccessControlType.Deny);
        Assert.Equal("S-1-5-2", deny.IdentityReference.Value);
        Assert.Equal(PipeAccessRights.FullControl, deny.PipeAccessRights);
        Assert.Equal(AccessControlType.Deny, rules[0].AccessControlType);

        var service = Assert.Single(rules, r => r.IdentityReference.Value == self);
        Assert.Equal(AccessControlType.Allow, service.AccessControlType);
        Assert.Equal(PipeAccessRights.FullControl, service.PipeAccessRights);

        foreach (var sid in new[] { One, Two })
        {
            var rule = Assert.Single(rules, r => r.IdentityReference.Value == sid);
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            // The framework adds Synchronize to a rule; nothing else (no CreateNewInstance, no ChangePermissions) may be there.
            Assert.Equal(PipeAccessRights.ReadWrite, rule.PipeAccessRights & ~PipeAccessRights.Synchronize);
            Assert.False(rule.IsInherited);
        }
    }

    [Fact]
    public void ThePipeAccessListForNoCallersAdmitsOnlyTheService()
    {
        var self = WindowsIdentity.GetCurrent().User!.Value;
        var rules = BrokerServer.BuildSecurity([]).GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToList();
        Assert.Equal(2, rules.Count);
        Assert.Equal(self, Assert.Single(rules, r => r.AccessControlType == AccessControlType.Allow).IdentityReference.Value);
    }

    // ---- 5. The undo after a failed attach ----------------------------------------------------------------------------------

    [Fact]
    public void EveryStepIsUndoneNewestFirstAndTheOriginalFailureKeepsItsCode()
    {
        var order = new List<string>();
        var undo = new List<(string What, Action Run)>
        {
            ("the new file", () => order.Add("file")),
            ("the new SCSI controller", () => order.Add("controller")),
            ("the new disk drive", () => order.Add("drive")),
        };
        var result = WmiBackend.UndoAdds(new HyperWardException(ErrorCode.AccessDenied, "attach failed"), undo);
        Assert.Equal(["drive", "controller", "file"], order);
        Assert.Equal(ErrorCode.AccessDenied, result.Code);
        Assert.Equal("attach failed", result.Message);
    }

    [Fact]
    public void AnUnknownFailureBecomesABackendFailure()
    {
        var result = WmiBackend.UndoAdds(new InvalidOperationException("boom"), []);
        Assert.Equal(ErrorCode.BackendFailure, result.Code);
        Assert.Equal("boom", result.Message);
    }

    [Fact]
    public void AnUndoThatFailsIsNamedAndTheRestStillRun()
    {
        var order = new List<string>();
        var undo = new List<(string What, Action Run)>
        {
            ("the new file", () => order.Add("file")),
            ("the new SCSI controller", () => throw new IOException("busy")),
            ("the new disk drive", () => order.Add("drive")),
        };
        var result = WmiBackend.UndoAdds(new HyperWardException(ErrorCode.BackendFailure, "attach failed"), undo);
        Assert.Equal(["drive", "file"], order);
        Assert.Contains("attach failed", result.Message);
        Assert.Contains("by hand", result.Message);
        Assert.Contains("the new SCSI controller (busy)", result.Message);
        Assert.DoesNotContain("the new file", result.Message);
        Assert.DoesNotContain("the new disk drive", result.Message);
    }

    [Fact]
    public void AFailureInTheBodyRunsTheRecordedUndoSteps()
    {
        var undone = new List<string>();
        var ex = Assert.ThrowsAny<HyperWardException>(() => WmiBackend.RunWithUndo(undo =>
        {
            undo.Add(("the new file", () => undone.Add("file")));
            throw new InvalidOperationException("step failed");
        }));
        Assert.Equal(["file"], undone);
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
    }

    [Fact]
    public void ATimeoutRunsNoUndoBecauseTheJobMayStillFinish()
    {
        var undone = new List<string>();
        var timeout = new HyperWardException(ErrorCode.Timeout, "job still running");
        var ex = Assert.ThrowsAny<HyperWardException>(() => WmiBackend.RunWithUndo(undo =>
        {
            undo.Add(("the new file", () => undone.Add("file")));
            throw timeout;
        }));
        Assert.Empty(undone);
        Assert.Same(timeout, ex);
    }

    [Fact]
    public void ABodyThatSucceedsUndoesNothing()
    {
        var undone = new List<string>();
        WmiBackend.RunWithUndo(undo => undo.Add(("the new file", () => undone.Add("file"))));
        Assert.Empty(undone);
    }
}
