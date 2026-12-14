using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// An imported definition names disks, and those that already exist go through the same gate as vm_disk_attach: made here or
/// trusted, the inspector, the parent chain, the .vhdx extension. And the parent-chain walk itself has a global work budget
/// and recognises one file under several spellings.
/// </summary>
public sealed class ImportDiskGateTests : IDisposable
{
    private readonly string _base = TestTemp.NewPath("hw-gate");
    private readonly string _root;
    private readonly string _outside;

    public ImportDiskGateTests()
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

    private Policy Provision(bool trust = false) => Policy.Parse("read,provision", null, null, _root, trustExistingDisks: trust ? "1" : null);

    private string Make(string dir, string name)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, [0]);
        return path;
    }

    private static VhdInfo Base() => new(true, VhdType.Dynamic, 1 << 30, [], "");

    private static VhdInfo Child(params string[] parents) => new(true, VhdType.Differencing, 1 << 30, parents, "");

    private (InMemoryBackend Backend, ImportRequest Request) Importing(params string[] storage)
    {
        var backend = new InMemoryBackend([]);
        backend.PlannedStoragePaths = storage;
        backend.PlannedMemoryMb = 1024;
        backend.PlannedProcessors = 1;
        return (backend, new ImportRequest(Make(_root, "def.xml")));
    }

    private static HyperWardException Refused(Action act) => Assert.Throws<HyperWardException>(act);

    [Fact]
    public void AnExistingDiskTheProcessDidNotMakeIsRefusedWithoutAnInspectorOrTrust()
    {
        var other = Make(_root, "someone-elses.vhdx");
        var (backend, request) = Importing(other);
        var ex = Refused(() => TransferOperations.Import(Provision(), backend, request));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("vm_import", ex.Message);
        Assert.Equal(0, backend.PendingPlans);
        Assert.Empty(backend.ListVms());
    }

    [Fact]
    public void WithTrustOrAMadeDiskTheSameFileIsAccepted()
    {
        var trusted = Make(_root, "trusted.vhdx");
        var (backend, request) = Importing(trusted);
        TransferOperations.Import(Provision(trust: true), backend, request);
        Assert.Single(backend.ListVms());

        var made = Path.Combine(_root, "made.vhdx");
        var maker = new InMemoryBackend([]);
        DiskOperations.CreateVhd(Provision(), maker, new CreateVhdRequest(made, 1));
        File.WriteAllBytes(made, [0]);
        maker.PlannedStoragePaths = [made];
        maker.PlannedMemoryMb = 1024;
        maker.PlannedProcessors = 1;
        TransferOperations.Import(Provision(), maker, new ImportRequest(Make(_root, "def2.xml")));
    }

    [Fact]
    public void ADifferencingDiskWhoseParentIsOutsideTheRootsIsRefusedAndOneInsideIsAccepted()
    {
        var parentOut = Make(_outside, "base.vhdx");
        var childOut = Make(_root, "child-out.vhdx");
        var fake = new FakeVhdInspector().Add(childOut, Child(parentOut)).Add(parentOut, Base());
        var (backend, request) = Importing(childOut);
        var ex = Refused(() => TransferOperations.Import(Provision(), backend, request, fake));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains(parentOut, ex.Message);
        Assert.Equal(0, backend.PendingPlans);
        Assert.Empty(backend.ListVms());

        var parentIn = Make(_root, "base.vhdx");
        var childIn = Make(_root, "child-in.vhdx");
        var ok = new FakeVhdInspector().Add(childIn, Child(parentIn)).Add(parentIn, Base());
        var (backend2, request2) = Importing(childIn);
        TransferOperations.Import(Provision(), backend2, request2, ok);
        Assert.Single(backend2.ListVms());
    }

    [Fact]
    public void EveryReportedStoragePathIsCheckedNotOnlyTheFirst()
    {
        var good = Make(_root, "good.vhdx");
        var bad = Make(_root, "bad.vhdx");
        var fake = new FakeVhdInspector().Add(good, Base()).Add(bad, new VhdInfo(true, VhdType.Dynamic, 1, [], "") with { Valid = false });
        var (backend, request) = Importing(good, bad);
        Assert.Equal(ErrorCode.InvalidArgument, Refused(() => TransferOperations.Import(Provision(), backend, request, fake)).Code);
        Assert.Equal(0, backend.PendingPlans);
    }

    [Fact]
    public void AnExistingStorageFileThatIsNotAVhdxIsRefused()
    {
        var iso = Make(_root, "other.iso");
        var (backend, request) = Importing(iso);
        Assert.Equal(ErrorCode.InvalidArgument, Refused(() => TransferOperations.Import(Provision(trust: true), backend, request, new FakeVhdInspector())).Code);
        Assert.Equal(0, backend.PendingPlans);
    }

    [Fact]
    public void ADiskTheInspectorCannotReadIsRefused()
    {
        var disk = Make(_root, "garbage.vhdx");
        var (backend, request) = Importing(disk);
        Assert.Equal(ErrorCode.InvalidArgument, Refused(() => TransferOperations.Import(Provision(trust: true), backend, request, new FakeVhdInspector())).Code);
    }

    // ---- the walk's budget and its recognition of one file under several spellings ----

    private (Policy Policy, string[] Files) Chain(int length)
    {
        var files = Enumerable.Range(0, length).Select(i => Make(_root, $"L{i}.vhdx")).ToArray();
        return (Provision(trust: true), files);
    }

    [Fact]
    public void ThreeCaseVariantsOfOneParentPerLevelAreOneFileNotThreeBranches()
    {
        const int levels = 12;
        var (policy, files) = Chain(levels);
        var fake = new FakeVhdInspector();
        for (var i = 0; i < levels - 1; i++)
        {
            var name = $"L{i + 1}.vhdx";
            fake.Add(files[i], Child(name, name.ToLowerInvariant(), name.ToUpperInvariant().Replace(".VHDX", ".Vhdx")));
        }

        fake.Add(files[^1], Base());
        DiskOperations.CheckExistingDisk(policy, fake, files[0], "vm_disk_attach");
        Assert.Equal(levels, fake.Inspected.Count);
    }

    [Fact]
    public void AChainWiderThanTheBudgetIsRefusedNamingTheBudgetAfterThatManyInspections()
    {
        // One header naming 60 distinct parents: no honest chain looks like that.
        var policy = Provision(trust: true);
        var fake = new FakeVhdInspector();
        var top = Enumerable.Range(0, 60).Select(i => $"t{i}.vhdx").ToArray();
        fake.Add(Make(_root, "a0.vhdx"), Child(top));
        foreach (var name in top)
        {
            Make(_root, name);
            fake.Add(Path.Combine(_root, name), Base());
        }

        var ex = Refused(() => DiskOperations.CheckExistingDisk(policy, fake, Path.Combine(_root, "a0.vhdx"), "vm_disk_attach"));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("budget of " + DiskOperations.MaxInspections, ex.Message);
        Assert.Equal(DiskOperations.MaxInspections, fake.Inspected.Count);
    }

    [Fact]
    public void ADeepChainWithinTheBudgetStillWorks()
    {
        var (policy, files) = Chain(DiskOperations.MaxChainDepth);
        var fake = new FakeVhdInspector();
        for (var i = 0; i < files.Length - 1; i++)
        {
            fake.Add(files[i], Child($"L{i + 1}.vhdx"));
        }

        fake.Add(files[^1], Base());
        DiskOperations.CheckExistingDisk(policy, fake, files[0], "vm_disk_attach");
        Assert.Equal(files.Length, fake.Inspected.Count);
    }

    [Fact]
    public void ASlowChainIsRefusedAtTheWallClockBudget()
    {
        var (policy, files) = Chain(6);
        var slow = new SlowInspector(TimeSpan.FromMilliseconds(120));
        for (var i = 0; i < files.Length - 1; i++)
        {
            slow.Inner.Add(files[i], Child($"L{i + 1}.vhdx"));
        }

        slow.Inner.Add(files[^1], Base());
        var ex = Refused(() => DiskOperations.CheckExistingDisk(
            policy, slow, files[0], "vm_disk_attach", new DiskOperations.ChainBudget(DiskOperations.MaxInspections, TimeSpan.FromMilliseconds(300))));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("time budget", ex.Message);
        Assert.True(slow.Inner.Inspected.Count < files.Length);
    }

    private sealed class SlowInspector(TimeSpan delay) : IVhdInspector
    {
        public FakeVhdInspector Inner { get; } = new();

        public VhdInfo Inspect(string canonicalPath)
        {
            Thread.Sleep(delay);
            return Inner.Inspect(canonicalPath);
        }
    }
}
