using System.IO.Compression;
using System.Runtime.InteropServices;
using HyperWard.Core;
using HyperWard.Wmi;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Counts what reaches the backend and lets a test change what comes back.</summary>
public sealed class Sweep3Backend(InMemoryBackend inner) : ForwardingBackend(inner)
{
    public int ModifyCalls;
    public int CreateVhdCalls;
    public CreateVhdRequest? LastVhd;
    public Func<VmSettings, VmSettings>? Settings;
    public Func<VmSettings, VmSettings>? Modified;
    public ThumbnailRaw? Thumbnail;
    public (int Width, int Height)? Asked;
    public int InFlight;
    public int MaxInFlight;
    public Barrier? CreateMeeting;

    public override VmSettings GetVmSettings(Guid vmId) => Settings is null ? base.GetVmSettings(vmId) : Settings(base.GetVmSettings(vmId));

    public override VmSettings ModifyVm(Guid vmId, VmPatch patch)
    {
        Interlocked.Increment(ref ModifyCalls);
        var after = base.ModifyVm(vmId, patch);
        return Modified is null ? after : Modified(after);
    }

    public override DiskInfo CreateVhd(CreateVhdRequest request)
    {
        Interlocked.Increment(ref CreateVhdCalls);
        LastVhd = request;
        var now = Interlocked.Increment(ref InFlight);
        int seen;
        while ((seen = Volatile.Read(ref MaxInFlight)) < now && Interlocked.CompareExchange(ref MaxInFlight, now, seen) != seen)
        {
        }

        try
        {
            // Held until the other creator is inside too. One that is locked out never comes, and this one goes on alone after a while.
            CreateMeeting?.SignalAndWait(TimeSpan.FromSeconds(30));

            return base.CreateVhd(request);
        }
        finally
        {
            Interlocked.Decrement(ref InFlight);
        }
    }

    public override ThumbnailRaw GetThumbnail(Guid vmId, int width, int height)
    {
        Asked = (width, height);
        return Thumbnail ?? base.GetThumbnail(vmId, width, height);
    }
}

/// <summary>Third mutation sweep: TPM and secure boot checks, differencing disks, switch policy and thumbnails (docs/mutation-sweep.md).</summary>
public sealed class Sweep3CoreTests : IDisposable
{
    private readonly string _base = TestTemp.NewPath("hw-s3core");
    private readonly string _root;

    public Sweep3CoreTests()
    {
        _root = Path.Combine(_base, "root");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            // A junction goes first, so deleting the tree never follows it.
            if (Directory.Exists(Path.Combine(_root, "via")))
            {
                Directory.Delete(Path.Combine(_root, "via"));
            }

            TestTemp.Delete(_base);
        }
        catch (IOException)
        {
        }
    }

    private static Policy Provision(bool tpm = true) => new([Tier.Read, Tier.Provision], limits: new PolicyLimits(8192, 8, 10, AllowTpm: tpm));

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    private static (Sweep3Backend Backend, Guid Vm) Vm(int generation = 2, VmState state = VmState.Off)
    {
        var inner = new InMemoryBackend([]);
        var id = inner.CreateVm(new CreateVmRequest("v", generation)).Id;
        if (state == VmState.Running)
        {
            inner.SetPower(id, PowerAction.Start);
        }
        else if (state == VmState.Saved)
        {
            inner.SetPower(id, PowerAction.Start);
            inner.SetPower(id, PowerAction.Save);
        }
        else if (state == VmState.Paused)
        {
            inner.SetPower(id, PowerAction.Start);
            inner.SetPower(id, PowerAction.Pause);
        }

        return (new Sweep3Backend(inner), id);
    }

    // ---- create: what the host did is read back ----

    [Fact]
    public void ACreateThatAskedForATemplateOrATpmIsReadBackAndEachMissIsNamed()
    {
        var request = new CreateVmRequest("t", 2, 1024, 1, null, "microsoft-windows", true);

        var (templateOnly, _) = (new Sweep3Backend(new InMemoryBackend([])), 0);
        templateOnly.Settings = s => s with { SecureBootTemplate = "microsoft-uefi-ca" };
        var ex = Assert.Throws<HyperWardException>(() => ConfigOperations.CreateVm(Provision(), templateOnly, new CreateVmRequest("a", 2, 1024, 1, null, "microsoft-windows", null)));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Contains("secure_boot_template is microsoft-uefi-ca", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("tpm", ex.Message, StringComparison.Ordinal);

        var unreported = new Sweep3Backend(new InMemoryBackend([])) { Settings = s => s with { Tpm = null } };
        ex = Assert.Throws<HyperWardException>(() => ConfigOperations.CreateVm(Provision(), unreported, new CreateVmRequest("b", 2, 1024, 1, null, null, true)));
        Assert.Contains("tpm is unreported", ex.Message, StringComparison.Ordinal);

        var wrongCase = new Sweep3Backend(new InMemoryBackend([])) { Settings = s => s with { SecureBootTemplate = "Microsoft-Windows" } };
        Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => ConfigOperations.CreateVm(Provision(), wrongCase, new CreateVmRequest("c", 2, 1024, 1, null, "microsoft-windows", null))));

        var both = new Sweep3Backend(new InMemoryBackend([])) { Settings = s => s with { Tpm = false, SecureBootTemplate = "microsoft-uefi-ca" } };
        ex = Assert.Throws<HyperWardException>(() => ConfigOperations.CreateVm(Provision(), both, request with { Name = "d" }));
        Assert.Contains("tpm is False", ex.Message, StringComparison.Ordinal);
        Assert.Contains("secure_boot_template is microsoft-uefi-ca", ex.Message, StringComparison.Ordinal);

        var good = new Sweep3Backend(new InMemoryBackend([]));
        Assert.Equal("e", ConfigOperations.CreateVm(Provision(), good, request with { Name = "e" }).Name);
    }

    // ---- modify: the checks that run before the backend, so every backend refuses the same way ----

    [Fact]
    public void ATemplateOrTpmChangeOnAGenerationOneVmIsRefusedBeforeTheBackendWithTheRightMessage()
    {
        var (backend, vm) = Vm(1);
        var tpm = Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(Tpm: true)));
        Assert.Equal(ErrorCode.InvalidArgument, tpm.Code);
        Assert.Contains("virtual TPM", tpm.Message, StringComparison.Ordinal);
        var template = Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(SecureBootTemplate: "microsoft-windows")));
        Assert.Equal(ErrorCode.InvalidArgument, template.Code);
        Assert.Contains("Secure boot", template.Message, StringComparison.Ordinal);
        Assert.Equal(0, backend.ModifyCalls);
    }

    [Theory]
    [InlineData(VmState.Running)]
    [InlineData(VmState.Saved)]
    [InlineData(VmState.Paused)]
    public void ATemplateOrTpmChangeOnAVmThatIsNotOffIsRefusedBeforeTheBackend(VmState state)
    {
        var (backend, vm) = Vm(2, state);
        Assert.Equal(state, backend.ListVms()[0].State);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(Tpm: true))));
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(SecureBootTemplate: "microsoft-uefi-ca"))));
        Assert.Equal(0, backend.ModifyCalls);
    }

    [Fact]
    public void AnOffGenerationTwoVmTakesTheTemplateAndTheTpm()
    {
        var (backend, vm) = Vm();
        var after = ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(SecureBootTemplate: "microsoft-uefi-ca", Tpm: true));
        Assert.Equal(("microsoft-uefi-ca", true), (after.SecureBootTemplate, after.Tpm));
        Assert.Equal(1, backend.ModifyCalls);
    }

    [Fact]
    public void ATransportIsOneOfTheTwoWordsExactlyAndNeverReachesTheBackendOtherwise()
    {
        var (backend, vm) = Vm();
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(EnhancedSessionTransport: "VMBUS"))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(EnhancedSessionTransport: "tcp"))));
        Assert.Equal(0, backend.ModifyCalls);
        Assert.Equal("hvsocket", ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(EnhancedSessionTransport: "hvsocket")).EnhancedSessionTransport);
    }

    [Fact]
    public void AModifyIsReadBackAndATpmThatTheHostDoesNotReportIsAFailure()
    {
        var (backend, vm) = Vm();
        backend.Modified = s => s with { Tpm = null };
        var ex = Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(Tpm: true)));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Contains("tpm is unreported", ex.Message, StringComparison.Ordinal);

        backend.Modified = s => s with { SecureBootTemplate = "microsoft-uefi-ca" };
        Assert.Contains("secure_boot_template is", Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(SecureBootTemplate: "microsoft-windows"))).Message, StringComparison.Ordinal);

        backend.Modified = s => s with { SecureBoot = false };
        Assert.Contains("secure_boot is False", Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(SecureBoot: true))).Message, StringComparison.Ordinal);

        backend.Modified = s => s with { EnhancedSessionTransport = null };
        Assert.Contains("enhanced_session_transport is unreported", Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(EnhancedSessionTransport: "vmbus"))).Message, StringComparison.Ordinal);

        backend.Modified = s => s with { MemoryMb = 4096 };
        Assert.Contains("memory_mb is 4096", Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(MemoryMb: 2048))).Message, StringComparison.Ordinal);
        backend.Modified = s => s with { MemoryMb = 1024 };
        Assert.Contains("memory_mb is 1024", Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(MemoryMb: 2048))).Message, StringComparison.Ordinal);

        backend.Modified = s => s with { ProcessorCount = 1 };
        Assert.Contains("processors is 1", Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(Processors: 4))).Message, StringComparison.Ordinal);
        backend.Modified = s => s with { ProcessorCount = 8 };
        Assert.Contains("processors is 8", Assert.Throws<HyperWardException>(() => ConfigOperations.ModifyVm(Provision(), backend, vm, new VmPatch(Processors: 4))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTemplateWordsAreExactlyTheTwoThatAreDocumented()
    {
        Assert.Equal(["microsoft-windows", "microsoft-uefi-ca"], ProvisionRules.SecureBootTemplates);
    }

    [Fact]
    public void TheKeyProtectorHelperHasATwoMinuteLimit()
    {
        var limit = typeof(PowerShellKeyProtectorProvisioner).GetField("Limit", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        Assert.Equal(TimeSpan.FromMinutes(2), (TimeSpan)limit.GetValue(null)!);
    }

    [Fact]
    public void AKeyProtectorForAVmThatDoesNotExistIsRefusedBeforeWindowsPowerShellIsStarted()
    {
        // A random GUID no VM has. The provisioner looks the name up over WMI first, so it must refuse here rather than run a
        // command for a VM that does not exist. The old form passed -VMId, which this host's Hyper-V module has no parameter
        // named, so it reached Windows PowerShell and failed there with a parameter-binding error that said nothing about it.
        var ex = Assert.Throws<HyperWardException>(() => new PowerShellKeyProtectorProvisioner().EnsureLocalKeyProtector(Guid.NewGuid()));
        Assert.Equal(ErrorCode.NotFound, ex.Code);
        Assert.Contains("list_vms", ex.Message, StringComparison.Ordinal);
    }

    // ---- differencing disks ----

    private Policy Granted(string? limits = null) => Policy.Parse("read,provision", null, limits, _root);

    private string Make(string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, [0]);
        return path;
    }

    private static VhdInfo Base(long bytes = 1L << 30) => new(true, VhdType.Dynamic, bytes, [], "");

    private static DiskInfo Diff(Policy policy, IHyperVBackend backend, IDiskOwnership ownership, string child, string parent, IVhdInspector? inspector) =>
        DiskOperations.CreateVhd(policy, backend, new CreateVhdRequest(child, 0, "differencing", parent), ownership, "alice", inspector);

    [Fact]
    public void ADiskCannotBeItsOwnParentWhateverTheCaseAndTheOrderOfTheChecksIsKept()
    {
        var backend = new Sweep3Backend(new InMemoryBackend([]));
        var ownership = new InMemoryDiskOwnership();
        var path = Path.Combine(_root, "same.vhdx");
        var ex = Assert.Throws<HyperWardException>(() => Diff(Granted(), backend, ownership, path, path, null));
        Assert.Equal(ErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("own parent", ex.Message, StringComparison.Ordinal);
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => Diff(Granted(), backend, ownership, path, Path.Combine(_root, "SAME.VHDX"), null)));
        Assert.Equal(0, backend.CreateVhdCalls);
        Assert.Null(ownership.Get(path));
    }

    [Fact]
    public void AParentWithAnotherHardLinkIsRefusedAndNothingIsCreated()
    {
        var parent = Make("base.vhdx");
        Assert.True(CreateHardLinkW(Path.Combine(_root, "alias.vhdx"), parent, 0));
        var backend = new Sweep3Backend(new InMemoryBackend([]));
        var ownership = new InMemoryDiskOwnership();
        var inspector = new FakeVhdInspector().Add(parent, Base());
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => Diff(Granted(), backend, ownership, Path.Combine(_root, "c.vhdx"), parent, inspector)));
        Assert.Equal(0, backend.CreateVhdCalls);
    }

    [Fact]
    public void TheBackendGetsTheCheckedSpellingOfBothPathsNotTheOneTheCallerTyped()
    {
        // A junction inside the root: the path the caller types goes through it, the path that was checked is where it leads.
        var real = Path.Combine(_root, "real");
        Directory.CreateDirectory(real);
        Fuzz.Cmd($"mklink /J \"{Path.Combine(_root, "via")}\" \"{real}\"");
        File.WriteAllBytes(Path.Combine(real, "base.vhdx"), [0]);
        var typedParent = Path.Combine(_root, "via", "base.vhdx");
        var typedChild = Path.Combine(_root, "via", "child.vhdx");
        var policy = Granted();
        var checkedParent = policy.Paths.RequireFile(typedParent, ".vhdx", "x");
        var checkedChild = policy.Paths.RequireFile(typedChild, ".vhdx", "x");
        Assert.Equal(Path.Combine(real, "base.vhdx"), checkedParent, ignoreCase: true);
        Assert.NotEqual(typedChild, checkedChild);

        var backend = new Sweep3Backend(new InMemoryBackend([]));
        var ownership = new InMemoryDiskOwnership();
        Diff(policy, backend, ownership, typedChild, typedParent, new FakeVhdInspector().Add(checkedParent, Base()));
        Assert.Equal(checkedChild, backend.LastVhd!.Path);
        Assert.Equal(checkedParent, backend.LastVhd.ParentPath);
        Assert.NotNull(ownership.Get(checkedChild));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string linkName, string existing, nint security);

    [Fact]
    public void AStaleAttachRecordOnTheParentDoesNotBlockItWhenTheVmNoLongerHasTheDisk()
    {
        var parent = Make("base.vhdx");
        var child = Path.Combine(_root, "c.vhdx");
        var inner = new InMemoryBackend([]);
        var vm = inner.CreateVm(new CreateVmRequest("v")).Id;
        var backend = new Sweep3Backend(inner);
        var ownership = new InMemoryDiskOwnership();
        ownership.Set(new DiskOwnerRecord(parent, vm, "alice", DateTime.UtcNow));
        var inspector = new FakeVhdInspector().Add(parent, Base());
        Assert.Equal(child, Diff(Granted(), backend, ownership, child, parent, inspector).Path);
    }

    [Fact]
    public void AChildMadeHereCanBeAttachedWithNoInspectorButAFileNobodyMadeCannot()
    {
        var parent = Make("base.vhdx");
        var child = Path.Combine(_root, "c.vhdx");
        var inner = new InMemoryBackend([]);
        var vm = inner.CreateVm(new CreateVmRequest("v")).Id;
        var ownership = new InMemoryDiskOwnership();
        var policy = Granted();
        Diff(policy, inner, ownership, child, parent, new FakeVhdInspector().Add(parent, Base()));
        File.WriteAllBytes(child, [0]);
        var attached = DiskOperations.Attach(policy, inner, vm, new AttachDiskRequest(child), null, ownership, "alice");
        Assert.Equal(child, attached.Path);

        var stranger = Make("stranger.vhdx");
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.Attach(policy, inner, vm, new AttachDiskRequest(stranger), null, ownership, "alice")));
    }

    [Fact]
    public void AnInspectorThatFailsOnTheSecondLookDecidesTheCodeByTheKindOfFailure()
    {
        var parent = Make("base.vhdx");
        var child = Path.Combine(_root, "c.vhdx");
        foreach (var (failure, code) in new (Exception, ErrorCode)[]
        {
            (new VhdFormatException("torn"), ErrorCode.InvalidArgument),
            (new InvalidOperationException("boom"), ErrorCode.BackendFailure),
        })
        {
            var ownership = new InMemoryDiskOwnership();
            var ex = Assert.Throws<HyperWardException>(() => Diff(Granted(), new Sweep3Backend(new InMemoryBackend([])), ownership, child, parent, new SecondLookFails(Base(), failure)));
            Assert.Equal(code, ex.Code);
            Assert.Contains(parent, ex.Message, StringComparison.Ordinal);
            Assert.Null(ownership.Get(child));
        }

        // An inspector that is not available the second time leaves the parent to the first gate's verdict.
        Assert.Equal(child, Diff(Granted(), new Sweep3Backend(new InMemoryBackend([])), new InMemoryDiskOwnership(), child, parent, new SecondLookFails(Base(), new VhdInspectorUnavailableException())).Path);
    }

    private sealed class SecondLookFails(VhdInfo info, Exception failure) : IVhdInspector
    {
        private int _calls;

        public VhdInfo Inspect(string canonicalPath) => Interlocked.Increment(ref _calls) == 1 ? info : throw failure;
    }

    [Fact]
    public async Task TheBackendIsAskedForTheCheckedPathsAndTheLockIsPerChildNotPerParent()
    {
        var parent = Make("base.vhdx");
        var inspector = new FakeVhdInspector().Add(parent, Base());
        using var meeting = new Barrier(2);
        var backend = new Sweep3Backend(new InMemoryBackend([])) { CreateMeeting = meeting };
        var ownership = new InMemoryDiskOwnership();
        // Dedicated threads: the assertion is that both are inside the backend at once. They wait for each other there, so a machine
        // that is slow to start the second cannot turn that into one after the other.
        var a = Task.Factory.StartNew(() => Diff(Granted(), backend, ownership, Path.Combine(_root, "a.vhdx"), parent, inspector), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var b = Task.Factory.StartNew(() => Diff(Granted(), backend, ownership, Path.Combine(_root, "b.vhdx"), parent, inspector), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await Task.WhenAll(a, b);
        Assert.Equal(2, backend.MaxInFlight);
        Assert.Equal(2, backend.CreateVhdCalls);

        var made = Diff(Granted(), new Sweep3Backend(new InMemoryBackend([])), ownership, Path.Combine(_root, "c.vhdx"), parent, inspector);
        Assert.Equal(Path.Combine(_root, "c.vhdx"), made.Path);
        var seen = new Sweep3Backend(new InMemoryBackend([]));
        Diff(Granted(), seen, ownership, Path.Combine(_root, "d.vhdx"), parent, inspector);
        Assert.Equal((Path.Combine(_root, "d.vhdx"), parent), (seen.LastVhd!.Path, seen.LastVhd.ParentPath));
    }

    // ---- switch policy ----

    [Fact]
    public void AnAdapterNameIsAtMostTwoHundredAndFiftySixCharactersWithNoEdgeSpaceControlOrFormatCharacter()
    {
        Assert.True(SwitchPolicy.IsValidAdapterName(new string('a', 256)));
        Assert.False(SwitchPolicy.IsValidAdapterName(new string('a', 257)));
        Assert.True(SwitchPolicy.IsValidAdapterName("Ethernet 2"));
        Assert.False(SwitchPolicy.IsValidAdapterName(" Ethernet"));
        Assert.False(SwitchPolicy.IsValidAdapterName("Ethernet "));
        Assert.False(SwitchPolicy.IsValidAdapterName("Eth\tnet"));
        Assert.False(SwitchPolicy.IsValidAdapterName("Eth​net"));
        Assert.False(SwitchPolicy.IsValidAdapterName(""));
        Assert.False(SwitchPolicy.IsValidAdapterName("  "));
        Assert.False(SwitchPolicy.IsValidAdapterName(null));
    }

    [Fact]
    public void TheAdapterPrefixIsReadWithoutRegardToCaseAndTheNameIsDecodedAndMatchedWithoutCase()
    {
        var policy = SwitchPolicy.Parse("EXTERNAL ADAPTER:Ethernet%202 Adapter:Wi-Fi");
        Assert.Equal(["Ethernet 2", "Wi-Fi"], policy.AllowedAdapters.Order());
        policy.RequireAdapter("ethernet 2", "x");
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => policy.RequireAdapter("Other", "x")));
        Assert.Equal(["external"], policy.AllowedTypes);
        Assert.Equal(["private", "internal", "external"], SwitchPolicy.Types);
    }

    [Fact]
    public void APolicyThatListsNothingAllowsNothingAndAScopedCallerCannotCreateASwitch()
    {
        var none = new SwitchPolicy([], []);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => none.RequireType("private", "x")));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => none.RequireAdapter("Ethernet", "x")));

        var scoped = new Policy([Tier.Read, Tier.Provision], vmScope: [Guid.NewGuid()]);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => NetworkOperations.CreateSwitch(scoped, new InMemoryBackend([]), new CreateSwitchRequest("s", "private"))));
    }

    // ---- thumbnails ----

    [Fact]
    public void WithNoSizeTheBackendIsAskedForTheDefaultsInTheRightOrder()
    {
        var inner = new InMemoryBackend([new VmInfo(Guid.NewGuid(), "run", VmState.Running, 2, 1024, 5)]);
        var backend = new Sweep3Backend(inner);
        ThumbnailOperations.Get(Policy.ReadOnly, backend, inner.ListVms()[0].Id, null, null);
        Assert.Equal((320, 240), backend.Asked);
        ThumbnailOperations.Get(Policy.ReadOnly, backend, inner.ListVms()[0].Id, 64, 32);
        Assert.Equal((64, 32), backend.Asked);
        Assert.Equal((320, 240), (ThumbnailOperations.DefaultWidth, ThumbnailOperations.DefaultHeight));
        Assert.Equal((640, 480), (ThumbnailOperations.MaxWidth, ThumbnailOperations.MaxHeight));
    }

    [Fact]
    public void ABackendThatAnswersWithNoRowsOrNoColumnsIsDiscardedAsABackendFailure()
    {
        var inner = new InMemoryBackend([new VmInfo(Guid.NewGuid(), "run", VmState.Running, 2, 1024, 5)]);
        var id = inner.ListVms()[0].Id;
        foreach (var raw in new[] { new ThumbnailRaw(4, 0, []), new ThumbnailRaw(0, 4, []), new ThumbnailRaw(4, 4, new byte[33]) })
        {
            Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => ThumbnailOperations.Get(Policy.ReadOnly, new Sweep3Backend(inner) { Thumbnail = raw }, id, 4, 4)));
        }

        Assert.Throws<ArgumentException>(() => ThumbnailOperations.EncodePng(2, 2, new byte[9]));
        Assert.Throws<ArgumentException>(() => ThumbnailOperations.EncodePng(2, 2, new byte[7]));
    }

    [Fact]
    public void AFullSizeImageOfNoiseIsAcceptedAndStaysUnderTheCap()
    {
        // The worst case for the encoder: nothing compresses. It is still under the cap, so the cap can refuse nothing legal, and
        // the cap is not set lower than that.
        var pixels = new byte[640 * 480 * 2];
        new Random(7).NextBytes(pixels);
        var inner = new InMemoryBackend([new VmInfo(Guid.NewGuid(), "run", VmState.Running, 2, 1024, 5)]);
        var info = ThumbnailOperations.Get(Policy.ReadOnly, new Sweep3Backend(inner) { Thumbnail = new ThumbnailRaw(640, 480, pixels) }, inner.ListVms()[0].Id, 640, 480);
        var png = Convert.FromBase64String(info.Data);
        Assert.InRange(png.Length, 600_000, ThumbnailOperations.MaxPngBytes - 1);
        Assert.Equal(1024 * 1024, ThumbnailOperations.MaxPngBytes);
        Assert.Equal("png", info.Format);
    }

    [Fact]
    public void ASolidImageIsCompressedAndItsDataChunkIsExactlyTheCompressedStream()
    {
        var pixels = new byte[64 * 64 * 2];
        for (var i = 0; i < pixels.Length; i += 2)
        {
            pixels[i] = 0x1F;
            pixels[i + 1] = 0xF8;
        }

        var png = ThumbnailOperations.EncodePng(64, 64, pixels);
        Assert.True(png.Length < 300, png.Length.ToString());
        var pos = 8;
        while (pos < png.Length)
        {
            var length = (int)((uint)(png[pos] << 24 | png[pos + 1] << 16 | png[pos + 2] << 8 | png[pos + 3]));
            if (System.Text.Encoding.ASCII.GetString(png, pos + 4, 4) == "IDAT")
            {
                using var stream = new MemoryStream(png, pos + 8, length);
                using var zlib = new ZLibStream(stream, CompressionMode.Decompress);
                var inflated = new MemoryStream();
                zlib.CopyTo(inflated);
                Assert.Equal(64 * (1 + 64 * 3), inflated.Length);
                // An exact stream ends where the chunk ends: a chunk that carried unused buffer bytes would be much longer.
                Assert.True(length < 200, length.ToString());
            }

            pos += 12 + length;
        }
    }
}
