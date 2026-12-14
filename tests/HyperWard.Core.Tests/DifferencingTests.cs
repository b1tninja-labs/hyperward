using HyperWard.Core;
using HyperWard.Wmi;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Creating a differencing disk: the parent is held to the existing-disk rules, the child is recorded, the caps hold.</summary>
public sealed class DifferencingTests : IDisposable
{
    private readonly string _base = TestTemp.NewPath("hw-diff");
    private readonly string _root;
    private readonly string _outside;
    private readonly InMemoryBackend _backend = new([]);
    private readonly InMemoryDiskOwnership _ownership = new();

    public DifferencingTests()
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

    private Policy Granted(string? limits = null, bool trust = false, string? vms = null) =>
        Policy.Parse("read,provision", vms, limits, _root, trustExistingDisks: trust ? "1" : null);

    private string Make(string dir, string name)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, [0]);
        return path;
    }

    private static VhdInfo Base(long bytes = 1L << 30) => new(true, VhdType.Dynamic, bytes, [], "");

    private DiskInfo Diff(Policy policy, string child, string? parent, IVhdInspector? inspector = null, string caller = "alice", long size = 0) =>
        DiskOperations.CreateVhd(policy, _backend, new CreateVhdRequest(child, size, "differencing", parent), _ownership, caller, inspector);

    private static ErrorCode CodeOf(Action action) => Assert.Throws<HyperWardException>(action).Code;

    [Fact]
    public void AChildOfAnInspectedParentIsMadeAndRecordedAsOwnedByItsCreator()
    {
        var parent = Make(_root, "base.vhdx");
        var child = Path.Combine(_root, "child.vhdx");
        var inspector = new FakeVhdInspector().Add(parent, Base());

        var made = Diff(Granted(), child, parent, inspector);

        Assert.Equal((child, "differencing", null), (made.Path, made.Kind, made.SizeGb));
        var record = _ownership.Get(child);
        Assert.NotNull(record);
        Assert.Equal(("alice", (Guid?)null), (record.Owner, record.Vm));
    }

    [Fact]
    public void AParentNobodyCanInspectIsRefusedUnlessThePolicyTrustsExistingDisks()
    {
        var parent = Make(_root, "base.vhdx");
        var child = Path.Combine(_root, "child.vhdx");

        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => Diff(Granted(), child, parent)));
        Assert.Null(_ownership.Get(child));

        Assert.Equal(child, Diff(Granted(trust: true), child, parent).Path);
    }

    [Fact]
    public void AParentThisProcessMadeNeedsNoInspector()
    {
        var parent = Path.Combine(_root, "made.vhdx");
        DiskOperations.CreateVhd(Granted(), _backend, new CreateVhdRequest(parent, 1), _ownership, "alice");
        File.WriteAllBytes(parent, [0]);

        Assert.Equal(Path.Combine(_root, "c.vhdx"), Diff(Granted(), Path.Combine(_root, "c.vhdx"), parent).Path);
    }

    [Fact]
    public void AParentOutsideTheRootsIsRefusedLikeAnyOtherDiskPath()
    {
        var parent = Make(_outside, "base.vhdx");
        var inspector = new FakeVhdInspector().Add(parent, Base());

        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => Diff(Granted(trust: true), Path.Combine(_root, "c.vhdx"), parent, inspector)));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => Diff(Granted(trust: true), Path.Combine(_outside, "c.vhdx"), Make(_root, "ok.vhdx"), inspector)));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => Diff(Granted(trust: true), Path.Combine(_root, "c.vhdx"), Path.Combine(_root, "..", "outside", "base.vhdx"), inspector)));
    }

    [Fact]
    public void AParentWhoseOwnChainLeavesTheRootsIsRefusedAndNothingIsRecorded()
    {
        var farParent = Make(_outside, "far.vhdx");
        var parent = Make(_root, "mid.vhdx");
        var child = Path.Combine(_root, "child.vhdx");
        var inspector = new FakeVhdInspector()
            .Add(parent, new VhdInfo(true, VhdType.Differencing, 1 << 30, [farParent], ""))
            .Add(farParent, Base());

        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => Diff(Granted(), child, parent, inspector)));
        Assert.Null(_ownership.Get(child));
        Assert.DoesNotContain(child, _backend.ListDisks(_backend.CreateVm(new CreateVmRequest("v")).Id).Select(d => d.Path));
    }

    [Fact]
    public void AParentThatIsNotAValidDiskOrDoesNotExistIsRefused()
    {
        var bad = Make(_root, "bad.vhdx");
        var child = Path.Combine(_root, "child.vhdx");

        Assert.Equal(ErrorCode.NotFound, CodeOf(() => Diff(Granted(trust: true), child, Path.Combine(_root, "missing.vhdx"))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => Diff(Granted(), child, bad, new FakeVhdInspector())));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => Diff(Granted(), child, bad, new FakeVhdInspector().Add(bad, new VhdInfo(false, VhdType.Dynamic, 0, [], "")))));
    }

    [Fact]
    public void TheRequestsShapeIsChecked()
    {
        var parent = Make(_root, "base.vhdx");
        var child = Path.Combine(_root, "child.vhdx");
        var inspector = new FakeVhdInspector().Add(parent, Base());

        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => Diff(Granted(), child, null, inspector)));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => Diff(Granted(), child, " ", inspector)));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => Diff(Granted(), child, parent, inspector, size: 5)));
        Assert.Equal(ErrorCode.AlreadyExists, CodeOf(() => Diff(Granted(), parent, parent, inspector)));
        Assert.Equal(
            ErrorCode.InvalidArgument,
            CodeOf(() => DiskOperations.CreateVhd(Granted(), _backend, new CreateVhdRequest(child, 1, "dynamic", parent), _ownership, "alice", inspector)));
        Assert.Equal(
            ErrorCode.InvalidArgument,
            CodeOf(() => DiskOperations.CreateVhd(Granted(), _backend, new CreateVhdRequest(child, 1, "fixed", parent), _ownership, "alice", inspector)));
    }

    [Fact]
    public void AnExistingChildIsNeverOverwritten()
    {
        var parent = Make(_root, "base.vhdx");
        var child = Make(_root, "child.vhdx");

        Assert.Equal(ErrorCode.AlreadyExists, CodeOf(() => Diff(Granted(trust: true), child, parent)));
        Assert.Equal([0], File.ReadAllBytes(child));
    }

    [Fact]
    public void TheTierAndTheVmScopeApplyAsForAnyDiskCreation()
    {
        var parent = Make(_root, "base.vhdx");
        var child = Path.Combine(_root, "child.vhdx");

        Assert.Equal(
            ErrorCode.PolicyDenied,
            CodeOf(() => DiskOperations.CreateVhd(Policy.Parse("read", null, null, _root, trustExistingDisks: "1"), _backend, new CreateVhdRequest(child, 0, "differencing", parent), _ownership, "alice")));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => Diff(Granted(trust: true, vms: Guid.NewGuid().ToString()), child, parent)));
    }

    [Fact]
    public void AParentLargerThanTheDiskCapIsRefusedBecauseTheChildIsAsLarge()
    {
        var parent = Make(_root, "base.vhdx");
        var child = Path.Combine(_root, "child.vhdx");
        var inspector = new FakeVhdInspector().Add(parent, Base(5L << 30));

        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => Diff(Granted("disk_gb=4"), child, parent, inspector)));
        Assert.Null(_ownership.Get(child));
        Assert.Equal(child, Diff(Granted("disk_gb=5"), child, parent, inspector).Path);
    }

    [Fact]
    public void AParentAttachedToAVmIsRefusedUntilItIsDetached()
    {
        var vm = _backend.CreateVm(new CreateVmRequest("v")).Id;
        var parent = Make(_root, "base.vhdx");
        var child = Path.Combine(_root, "child.vhdx");
        var inspector = new FakeVhdInspector().Add(parent, Base());
        var attached = DiskOperations.Attach(Granted(), _backend, vm, new AttachDiskRequest(parent), inspector, _ownership, "alice");

        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => Diff(Granted(), child, parent, inspector)));
        Assert.Null(_ownership.Get(child));

        DiskOperations.Detach(Granted(), _backend, vm, attached.Id, _ownership);
        Assert.Equal(child, Diff(Granted(), child, parent, inspector).Path);
    }

    [Fact]
    public void AFailedBackendLeavesNoOwnershipRecord()
    {
        var parent = Make(_root, "base.vhdx");
        var child = Path.Combine(_root, "child.vhdx");
        _backend.CreateVhd(new CreateVhdRequest(child, 1));

        Assert.Equal(ErrorCode.AlreadyExists, CodeOf(() => Diff(Granted(trust: true), child, parent)));
        Assert.Null(_ownership.Get(child));
    }

    [Fact]
    public void TheChildItselfIsHeldToTheChainRulesWhenItIsAttached()
    {
        var vm = _backend.CreateVm(new CreateVmRequest("v")).Id;
        var parent = Make(_root, "base.vhdx");
        var child = Path.Combine(_root, "child.vhdx");
        var inspector = new FakeVhdInspector().Add(parent, Base());
        Diff(Granted(), child, parent, inspector);
        File.WriteAllBytes(child, [0]);

        // The child's header says its parent is outside the roots, whatever was asked for when it was made.
        var far = Make(_outside, "far.vhdx");
        inspector.Add(child, new VhdInfo(true, VhdType.Differencing, 1 << 30, [far], ""));
        inspector.Add(far, Base());

        Assert.Equal(
            ErrorCode.PolicyDenied,
            CodeOf(() => DiskOperations.Attach(Granted(), _backend, vm, new AttachDiskRequest(child), inspector, _ownership, "alice")));
    }

    [Fact]
    public void AnAttachThatCreatesADifferencingDiskIsStillRefused()
    {
        var vm = _backend.CreateVm(new CreateVmRequest("v")).Id;

        Assert.Equal(
            ErrorCode.NotImplemented,
            CodeOf(() => DiskOperations.Attach(Granted(), _backend, vm, new AttachDiskRequest(Path.Combine(_root, "d.vhdx"), new NewDisk(1, "differencing")), null, _ownership, "alice")));
    }

    [Fact]
    public void TheInMemoryBackendReportsADifferencingDiskWithNoSize()
    {
        var made = _backend.CreateVhd(new CreateVhdRequest(Path.Combine(_root, "x.vhdx"), 0, "differencing", Path.Combine(_root, "p.vhdx")));

        Assert.Equal(("differencing", null), (made.Kind, made.SizeGb));
    }

    [Fact]
    public void TheWmiSettingDataIsTypeFourWithAParentPathAndNoSize()
    {
        var xml = WmiBackend.DifferencingXml(@"C:\v\a&b.vhdx", @"C:\v\<p>.vhdx");

        Assert.Contains("NAME=\"Type\" TYPE=\"uint16\"><VALUE>4<", xml);
        Assert.Contains("NAME=\"Format\" TYPE=\"uint16\"><VALUE>3<", xml);
        Assert.Contains("NAME=\"Path\" TYPE=\"string\"><VALUE>C:\\v\\a&amp;b.vhdx<", xml);
        Assert.Contains("NAME=\"ParentPath\" TYPE=\"string\"><VALUE>C:\\v\\&lt;p&gt;.vhdx<", xml);
        Assert.DoesNotContain("MaxInternalSize", xml);
        System.Xml.Linq.XDocument.Parse(xml);
    }

    [Fact]
    public void TheCatalogNoLongerListsDifferencingButStillListsReadOnlyAttach()
    {
        Assert.Empty(OpCatalog.Find("create_vhd")!.Unimplemented);
        Assert.Contains("read_only", OpCatalog.Find("attach_vm_disk")!.Unimplemented);
        Assert.Equal(OpStatus.Verified, OpCatalog.Find("create_vhd")!.Status);
    }
}
