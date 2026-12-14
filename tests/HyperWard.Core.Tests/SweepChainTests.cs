using System.Runtime.InteropServices;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Tests added by the mutation sweep (docs/mutation-sweep.md) for the parent-chain walk, detach and import checks.</summary>
public sealed class SweepChainTests : IDisposable
{
    private readonly string _base = TestTemp.NewPath("hw-sweepchain");
    private readonly string _root;
    private readonly Policy _policy;
    private readonly InMemoryBackend _backend = new([]);
    private readonly Guid _vm;

    public SweepChainTests()
    {
        _root = Path.Combine(_base, "root");
        Directory.CreateDirectory(_root);
        _policy = Policy.Parse("read,provision", null, null, _root);
        _vm = _backend.CreateVm(new CreateVmRequest("v")).Id;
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string linkName, string existing, nint security);

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    private string Make(string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, [0]);
        return path;
    }

    private static VhdInfo Base(string identity = "") => new(true, VhdType.Dynamic, 1 << 30, [], identity);

    private static VhdInfo Child(string identity, params string[] parents) => new(true, VhdType.Differencing, 1 << 30, parents, identity);

    private HyperWardException Refused(IVhdInspector inspector, string path) =>
        Assert.Throws<HyperWardException>(() => DiskOperations.Attach(_policy, _backend, _vm, new AttachDiskRequest(path), inspector));

    private void Accepted(IVhdInspector inspector, string path) =>
        Assert.Equal(path, DiskOperations.Attach(_policy, _backend, _vm, new AttachDiskRequest(path), inspector).Path);

    [Fact]
    public void ALoopThroughFilesWithNoIdentityIsStillCaughtByPath()
    {
        var a = Make("a.vhdx");
        var b = Make("b.vhdx");
        var fake = new FakeVhdInspector().Add(a, Child("", b)).Add(b, Child("", a));
        var ex = Refused(fake, a);
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("loops", ex.Message);
    }

    [Fact]
    public void ALoopThatDoesNotIncludeTheAttachedDiskIsCaughtAsALoopNotByTheDepthCap()
    {
        var a = Make("a.vhdx");
        var b = Make("b.vhdx");
        var c = Make("c.vhdx");
        var fake = new FakeVhdInspector().Add(a, Child("", b)).Add(b, Child("", c)).Add(c, Child("", b));
        var ex = Refused(fake, a);
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("loops", ex.Message);
        Assert.DoesNotContain("deeper", ex.Message);
    }

    [Fact]
    public void ASharedParentIsReadOnceAndTwoSiblingsWithOneIdentityAreNotALoop()
    {
        var top = Make("top.vhdx");
        var left = Make("left.vhdx");
        var right = Make("right.vhdx");
        var shared = Make("shared.vhdx");
        var fake = new FakeVhdInspector()
            .Add(top, Child("t", left, right))
            .Add(left, Child("l", shared))
            .Add(right, Child("r", shared))
            .Add(shared, Base("s"));
        Accepted(fake, top);
        Assert.Equal(1, fake.Inspected.Count(p => string.Equals(p, shared, StringComparison.OrdinalIgnoreCase)));

        var twin1 = Make("twin1.vhdx");
        var twin2 = Make("twin2.vhdx");
        var parent = Make("parent.vhdx");
        var leaf1 = Make("leaf1.vhdx");
        var leaf2 = Make("leaf2.vhdx");
        var copies = new FakeVhdInspector()
            .Add(parent, Child("same", twin1, twin2))
            .Add(twin1, Child("copy", leaf1))
            .Add(twin2, Child("copy", leaf2))
            .Add(leaf1, Base("l1"))
            .Add(leaf2, Base("l2"));
        Accepted(copies, parent);
    }

    [Fact]
    public void TheParentChainMayHaveSixteenParentsAndNotSeventeen()
    {
        FakeVhdInspector Chain(int disks)
        {
            var fake = new FakeVhdInspector();
            var paths = Enumerable.Range(0, disks).Select(i => Make($"link{disks}-{i}.vhdx")).ToList();
            for (var i = 0; i < disks - 1; i++)
            {
                fake.Add(paths[i], Child("id" + disks + "-" + i, paths[i + 1]));
            }

            fake.Add(paths[^1], Base("id" + disks + "-end"));
            Assert.Equal(paths[0], Path.Combine(_root, $"link{disks}-0.vhdx"));
            return fake;
        }

        Accepted(Chain(17), Path.Combine(_root, "link17-0.vhdx"));
        var ex = Refused(Chain(18), Path.Combine(_root, "link18-0.vhdx"));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("deeper than 16", ex.Message);
    }

    [Fact]
    public void AParentWithTwoHardLinksIsRefused()
    {
        var parent = Make("base.vhdx");
        var child = Make("child.vhdx");
        Assert.True(CreateHardLinkW(Path.Combine(_root, "alias.vhdx"), parent, 0));
        var ex = Refused(new FakeVhdInspector().Add(child, Child("c", parent)).Add(parent, Base("p")), child);
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("hard links", ex.Message);
    }

    [Fact]
    public void AParentThatIsNotAVhdxFileIsRefused()
    {
        var parent = Make("base.txt");
        var child = Make("child.vhdx");
        var ex = Refused(new FakeVhdInspector().Add(child, Child("c", parent)).Add(parent, Base("p")), child);
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
    }

    [Fact]
    public void AMissingParentIsNotFound()
    {
        var child = Make("child.vhdx");
        var ex = Refused(new FakeVhdInspector().Add(child, Child("c", Path.Combine(_root, "gone.vhdx"))), child);
        Assert.Equal(ErrorCode.NotFound, ex.Code);
    }

    [Fact]
    public void ARelativeParentIsResolvedAgainstTheChildsDirectoryNotTheWorkingDirectory()
    {
        var sub = Path.Combine(_root, "sub");
        Directory.CreateDirectory(sub);
        var parent = Path.Combine(sub, "base.vhdx");
        File.WriteAllBytes(parent, [0]);
        var child = Path.Combine(sub, "child.vhdx");
        File.WriteAllBytes(child, [0]);
        Accepted(new FakeVhdInspector().Add(child, Child("c", "base.vhdx")).Add(parent, Base("p")), child);
    }

    [Fact]
    public void ADifferencingDiskThatNamesNoParentAndAPlainDiskThatNamesOneAreInvalid()
    {
        var a = Make("a.vhdx");
        Assert.Equal(ErrorCode.InvalidArgument, Refused(new FakeVhdInspector().Add(a, Child("c")), a).Code);
        var b = Make("b.vhdx");
        var plainWithParent = new VhdInfo(true, VhdType.Dynamic, 1, [a], "x");
        Assert.Equal(ErrorCode.InvalidArgument, Refused(new FakeVhdInspector().Add(b, plainWithParent), b).Code);
        var c = Make("c.vhdx");
        Assert.Equal(ErrorCode.InvalidArgument, Refused(new FakeVhdInspector().Add(c, new VhdInfo(false, VhdType.Dynamic, 1, [], "")), c).Code);
    }

    [Fact]
    public void DetachRefusesABadDiskIdAndListNeedsTheReadTier()
    {
        var provision = Policy.Parse("read,provision", null);
        string Id(int length) => new('d', length);
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => DiskOperations.Detach(provision, _backend, _vm, Id(300))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DiskOperations.Detach(provision, _backend, _vm, Id(301))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DiskOperations.Detach(provision, _backend, _vm, "a\u0001b")));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DiskOperations.Detach(provision, _backend, _vm, "   ")));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DiskOperations.Detach(provision, _backend, _vm, null)));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.List(Policy.Parse("operate,provision", null), _backend, _vm)));
    }

    // ---- Import ---------------------------------------------------------------------------------------------------------

    private string Definition()
    {
        var path = Path.Combine(_root, "def.xml");
        File.WriteAllText(path, "<x/>");
        return path;
    }

    [Fact]
    public void ADefinitionThatDoesNotSayWhichSwitchesItUsesIsRefused()
    {
        var backend = new InMemoryBackend([]) { PlannedMemoryMb = 512, PlannedProcessors = 1, PlannedSwitchIds = null! };
        var ex = Assert.Throws<HyperWardException>(() => TransferOperations.Import(_policy, backend, new ImportRequest(Definition())));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Contains("could not tell", ex.Message);
        Assert.Equal(0, backend.PendingPlans);
    }

    [Fact]
    public void AStoragePathTheShapeRulesRefuseIsReportedAsAPolicyDenial()
    {
        var backend = new InMemoryBackend([]) { PlannedMemoryMb = 512, PlannedProcessors = 1, PlannedStoragePaths = ["relative\\x.vhdx"] };
        var ex = Assert.Throws<HyperWardException>(() => TransferOperations.Import(_policy, backend, new ImportRequest(Definition())));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("outside the allowed directories", ex.Message);
        Assert.Equal(0, backend.PendingPlans);
    }

    [Theory]
    [InlineData(4096, 4, true)]
    [InlineData(4097, 4, false)]
    [InlineData(4096, 5, false)]
    [InlineData(4095, 3, true)]
    public void AnImportedDefinitionMayUseExactlyTheCapsAndNotOneMore(long memory, int processors, bool allowed)
    {
        var backend = new InMemoryBackend([]) { PlannedMemoryMb = memory, PlannedProcessors = processors };
        var policy = Policy.Parse("read,provision", null, "memory_mb=4096,processors=4", _root);
        if (allowed)
        {
            Assert.Equal("def", TransferOperations.Import(policy, backend, new ImportRequest(Definition())).Name);
        }
        else
        {
            Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Import(policy, backend, new ImportRequest(Definition()))));
            Assert.Equal(0, backend.PendingPlans);
        }
    }

    private sealed class SlowList(IReadOnlyList<string> inner) : IReadOnlyList<string>
    {
        public string this[int index] => inner[index];

        public int Count
        {
            get
            {
                Thread.Sleep(40);
                return inner.Count;
            }
        }

        public IEnumerator<string> GetEnumerator() => inner.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void ParallelImportsCannotExceedTheVmCap()
    {
        var backend = new InMemoryBackend([]) { PlannedMemoryMb = 512, PlannedProcessors = 1, PlannedStoragePaths = new SlowList([Path.Combine(_root, "d.vhdx")]) };
        var policy = Policy.Parse("read,provision", null, "vms=3", _root);
        var definition = Definition();
        var results = Enumerable.Range(0, 12).AsParallel().WithDegreeOfParallelism(12).Select(_ =>
        {
            try
            {
                TransferOperations.Import(policy, backend, new ImportRequest(definition));
                return true;
            }
            catch (HyperWardException e) when (e.Code == ErrorCode.PolicyDenied)
            {
                return false;
            }
        }).ToList();
        Assert.Equal(3, results.Count(r => r));
        Assert.Equal(3, backend.ListVms().Count);
    }

    [Theory]
    [InlineData("vmcx")]
    [InlineData("exp")]
    public void ADefinitionHyperVWritesIsAcceptedAndAnyOtherExtensionIsNot(string extension)
    {
        var path = Path.Combine(_root, "def." + extension);
        File.WriteAllText(path, "<x/>");
        var backend = new InMemoryBackend([]) { PlannedMemoryMb = 512, PlannedProcessors = 1 };
        Assert.Equal("def", TransferOperations.Import(_policy, backend, new ImportRequest(path)).Name);
        var other = Path.Combine(_root, "def.txt");
        File.WriteAllText(other, "<x/>");
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => TransferOperations.Import(_policy, backend, new ImportRequest(other))));
    }

    [Fact]
    public void AnExportTargetThatIsAnExistingFileOrDirectoryIsRefused()
    {
        var file = Path.Combine(_root, "afile");
        File.WriteAllBytes(file, [0]);
        var dir = Path.Combine(_root, "adir");
        Directory.CreateDirectory(dir);
        foreach (var target in new[] { file, dir })
        {
            Assert.Equal(ErrorCode.AlreadyExists, CodeOf(() => TransferOperations.Export(Policy.Parse("read,provision", null, null, null, null, null, _root), _backend, _vm, new ExportRequest(target))));
        }

        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Export(Policy.Parse("read,operate", null, null, _root), _backend, _vm, new ExportRequest(Path.Combine(_root, "new")))));
    }

    [Fact]
    public void ListingAdaptersAndSwitchesNeedsTheReadTierAndAnAdapterIdIsBounded()
    {
        var noRead = Policy.Parse("provision", null);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => NetworkOperations.ListNics(noRead, _backend, _vm)));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => NetworkOperations.ListSwitches(noRead, _backend)));
        var provision = Policy.Parse("read,provision", null);
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => NetworkOperations.RemoveNic(provision, _backend, _vm, new string('n', 300))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => NetworkOperations.RemoveNic(provision, _backend, _vm, new string('n', 301))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => NetworkOperations.RemoveNic(provision, _backend, _vm, "   ")));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => NetworkOperations.RemoveNic(provision, _backend, _vm, "a\u0001b")));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => NetworkOperations.ConnectNic(provision, _backend, _vm, "  ", null)));
    }
}
