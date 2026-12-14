using System.Diagnostics;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>An in-memory map from path to what a reader would have found there.</summary>
public sealed class FakeVhdInspector : IVhdInspector
{
    private readonly Dictionary<string, object> _files = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Inspected { get; } = [];

    public FakeVhdInspector Add(string path, VhdInfo info)
    {
        _files[path] = info;
        return this;
    }

    public FakeVhdInspector Throw(string path, Exception ex)
    {
        _files[path] = ex;
        return this;
    }

    public VhdInfo Inspect(string canonicalPath)
    {
        Inspected.Add(canonicalPath);
        return _files.TryGetValue(canonicalPath, out var v)
            ? v is Exception ex ? throw ex : (VhdInfo)v
            : throw new VhdFormatException("not in the fake");
    }
}

public sealed class VhdChainTests : IDisposable
{
    private readonly string _base = TestTemp.NewPath("hw-chain");
    private readonly string _root;
    private readonly string _outside;
    private readonly Policy _policy;
    private readonly InMemoryBackend _backend = new([]);
    private readonly Guid _vm;

    public VhdChainTests()
    {
        _root = Path.Combine(_base, "root");
        _outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
        _policy = Policy.Parse("read,provision", null, null, _root);
        _vm = _backend.CreateVm(new CreateVmRequest("v")).Id;
    }

    public void Dispose()
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(_root))
            {
                if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    Directory.Delete(dir);
                }
            }

            TestTemp.Delete(_base);
        }
        catch (IOException)
        {
        }
    }

    private string Make(string dir, string name)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, [0]);
        return path;
    }

    private static VhdInfo Base() => new(true, VhdType.Dynamic, 1 << 30, [], "");

    private static VhdInfo Child(params string[] parents) => new(true, VhdType.Differencing, 1 << 30, parents, "");

    private ErrorCode Attach(IVhdInspector inspector, string path) =>
        Assert.Throws<HyperWardException>(() => DiskOperations.Attach(_policy, _backend, _vm, new AttachDiskRequest(path), inspector)).Code;

    private void AttachOk(IVhdInspector inspector, string path) =>
        Assert.Equal(path, DiskOperations.Attach(_policy, _backend, _vm, new AttachDiskRequest(path), inspector).Path);

    private string Junction()
    {
        var link = Path.Combine(_root, "link");
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{_outside}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!.WaitForExit();
        Assert.True(Directory.Exists(link), "the test could not create a junction");
        return link;
    }

    [Fact]
    public void ADiskWithNoParentIsAttached()
    {
        var a = Make(_root, "a.vhdx");
        var fake = new FakeVhdInspector().Add(a, Base());
        AttachOk(fake, a);
        Assert.Equal([a], fake.Inspected);
    }

    [Fact]
    public void AParentInsideTheRootsIsAttached()
    {
        var parent = Make(_root, "base.vhdx");
        var child = Make(_root, "child.vhdx");
        AttachOk(new FakeVhdInspector().Add(child, Child(parent)).Add(parent, Base()), child);
    }

    [Fact]
    public void ARelativeParentIsResolvedAgainstTheChildsDirectory()
    {
        var parent = Make(_root, "base.vhdx");
        var child = Make(_root, "child.vhdx");
        AttachOk(new FakeVhdInspector().Add(child, Child("base.vhdx")).Add(parent, Base()), child);
        var other = Make(_root, "other.vhdx");
        Assert.Equal(ErrorCode.PolicyDenied, Attach(new FakeVhdInspector().Add(other, Child(@"..\outside\base.vhdx")), other));
    }

    [Fact]
    public void AParentOutsideTheRootsRefusesTheWholeAttachAndNamesIt()
    {
        var parent = Make(_outside, "base.vhdx");
        var child = Make(_root, "child.vhdx");
        var ex = Assert.Throws<HyperWardException>(() => DiskOperations.Attach(
            _policy, _backend, _vm, new AttachDiskRequest(child), new FakeVhdInspector().Add(child, Child(parent)).Add(parent, Base())));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains(parent, ex.Message);
        Assert.Empty(_backend.ListDisks(_vm));
    }

    [Fact]
    public void AParentTwoLevelsUpThatLeavesTheRootsIsRefused()
    {
        var far = Make(_outside, "base.vhdx");
        var mid = Make(_root, "mid.vhdx");
        var child = Make(_root, "child.vhdx");
        var fake = new FakeVhdInspector().Add(child, Child(mid)).Add(mid, Child(far)).Add(far, Base());
        Assert.Equal(ErrorCode.PolicyDenied, Attach(fake, child));
    }

    [Fact]
    public void AnyOfSeveralNamedParentsOutsideRefuses()
    {
        var inside = Make(_root, "in.vhdx");
        var outside = Make(_outside, "out.vhdx");
        var child = Make(_root, "child.vhdx");
        var fake = new FakeVhdInspector().Add(child, Child(inside, outside)).Add(inside, Base()).Add(outside, Base());
        Assert.Equal(ErrorCode.PolicyDenied, Attach(fake, child));
    }

    [Theory]
    [InlineData(@"\\server\share\base.vhdx")]
    [InlineData(@"\\?\C:\x\base.vhdx")]
    [InlineData("C:base.vhdx")]
    [InlineData("")]
    public void AParentWithAShapeThePolicyRefusesIsDenied(string parent)
    {
        var child = Make(_root, "child.vhdx");
        Assert.Equal(ErrorCode.PolicyDenied, Attach(new FakeVhdInspector().Add(child, Child(parent)), child));
    }

    [Fact]
    public void AParentThroughAJunctionThatLeadsOutsideIsRefused()
    {
        var link = Junction();
        var real = Make(_outside, "base.vhdx");
        var viaLink = Path.Combine(link, "base.vhdx");
        Assert.True(File.Exists(viaLink));
        var child = Make(_root, "child.vhdx");
        var fake = new FakeVhdInspector().Add(child, Child(viaLink)).Add(real, Base());
        Assert.Equal(ErrorCode.PolicyDenied, Attach(fake, child));
        Assert.DoesNotContain(real, fake.Inspected);
    }

    [Fact]
    public void ALoopInTheChainIsRefused()
    {
        var a = Make(_root, "a.vhdx");
        var b = Make(_root, "b.vhdx");
        Assert.Equal(ErrorCode.PolicyDenied, Attach(new FakeVhdInspector().Add(a, Child(b)).Add(b, Child(a)), a));
        Assert.Equal(ErrorCode.PolicyDenied, Attach(new FakeVhdInspector().Add(a, Child(a)), a));
    }

    [Fact]
    public void AParentSharedByTwoBranchesIsNotALoop()
    {
        var baseDisk = Make(_root, "base.vhdx");
        var left = Make(_root, "left.vhdx");
        var top = Make(_root, "top.vhdx");
        var fake = new FakeVhdInspector().Add(top, Child(left, baseDisk)).Add(left, Child(baseDisk)).Add(baseDisk, Base());
        AttachOk(fake, top);
    }

    [Fact]
    public void AChainDeeperThanTheCapIsRefusedAndOneAtTheCapPasses()
    {
        var fake = new FakeVhdInspector();
        var paths = Enumerable.Range(0, DiskOperations.MaxChainDepth + 2).Select(i => Make(_root, $"d{i}.vhdx")).ToArray();
        for (var i = 0; i < paths.Length - 1; i++)
        {
            fake.Add(paths[i], Child(paths[i + 1]));
        }

        fake.Add(paths[^1], Base());

        // paths[0] has 17 parents: over the cap. paths[1] has 16: at it.
        Assert.Equal(ErrorCode.PolicyDenied, Attach(fake, paths[0]));
        AttachOk(fake, paths[1]);
    }

    [Fact]
    public void AMissingParentIsNotFound()
    {
        var child = Make(_root, "child.vhdx");
        var ghost = Path.Combine(_root, "ghost.vhdx");
        Assert.Equal(ErrorCode.NotFound, Attach(new FakeVhdInspector().Add(child, Child(ghost)), child));
    }

    [Fact]
    public void AnInvalidFileOrAnInconsistentHeaderIsRefused()
    {
        var a = Make(_root, "a.vhdx");
        Assert.Equal(ErrorCode.InvalidArgument, Attach(new FakeVhdInspector().Add(a, new VhdInfo(false, VhdType.Dynamic, 0, [], "")), a));
        Assert.Equal(ErrorCode.InvalidArgument, Attach(new FakeVhdInspector().Throw(a, new VhdFormatException("bad signature")), a));
        Assert.Equal(ErrorCode.InvalidArgument, Attach(new FakeVhdInspector().Add(a, Child()), a));
        Assert.Equal(ErrorCode.InvalidArgument, Attach(new FakeVhdInspector().Add(a, new VhdInfo(true, VhdType.Fixed, 1, ["x"], "")), a));
        var parent = Make(_root, "p.vhdx");
        Assert.Equal(ErrorCode.InvalidArgument, Attach(new FakeVhdInspector().Add(a, Child(parent)).Add(parent, new VhdInfo(false, VhdType.Dynamic, 0, [], "")), a));
    }

    [Fact]
    public void AnInspectorThatThrowsRefusesTheAttach()
    {
        var a = Make(_root, "a.vhdx");
        var ex = Assert.Throws<HyperWardException>(() => DiskOperations.Attach(
            _policy, _backend, _vm, new AttachDiskRequest(a), new FakeVhdInspector().Throw(a, new IOException("locked"))));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Empty(_backend.ListDisks(_vm));
    }

    [Fact]
    public void TheSameIdentityTwiceInOneChainIsALoop()
    {
        var a = Make(_root, "a.vhdx");
        var b = Make(_root, "b.vhdx");
        var fake = new FakeVhdInspector()
            .Add(a, new VhdInfo(true, VhdType.Differencing, 1, [b], "same"))
            .Add(b, new VhdInfo(true, VhdType.Differencing, 1, [Make(_root, "c.vhdx")], "same"));
        Assert.Equal(ErrorCode.PolicyDenied, Attach(fake, a));
    }

    [Fact]
    public void WithNoInspectorAnExistingFileIsRefusedUnlessMadeHereOrTrusted()
    {
        var foreign = Make(_root, "foreign.vhdx");
        var ex = Assert.Throws<HyperWardException>(() => DiskOperations.Attach(_policy, _backend, _vm, new AttachDiskRequest(foreign)));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("HYPERWARD_POLICY_TRUST_EXISTING_DISKS", ex.Message);

        // A file this process made is attached, whether made by create_vhd or by attach with create.
        var made = Path.Combine(_root, "made.vhdx");
        DiskOperations.CreateVhd(_policy, _backend, new CreateVhdRequest(made, 1));
        File.WriteAllBytes(made, [0]); // the in-memory backend makes no file
        Assert.Equal(made, DiskOperations.Attach(_policy, _backend, _vm, new AttachDiskRequest(made)).Path);

        var trusting = Policy.Parse("read,provision", null, null, _root, trustExistingDisks: "1");
        Assert.Equal(foreign, DiskOperations.Attach(trusting, _backend, _vm, new AttachDiskRequest(foreign)).Path);
    }

    [Fact]
    public void TheTrustFlagIsParsedStrictlyAndSurvivesNarrow()
    {
        Assert.False(Policy.Parse("read", null).TrustExistingDisks);
        Assert.True(Policy.Parse("read", null, trustExistingDisks: "true").TrustExistingDisks);
        Assert.False(Policy.Parse("read", null, trustExistingDisks: "0").TrustExistingDisks);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => Policy.Parse("read", null, trustExistingDisks: "maybe")).Code);
        Assert.True(Policy.Parse("read", null, trustExistingDisks: "1").Narrow([Tier.Read], null).TrustExistingDisks);
    }

    [Fact]
    public void AnInspectorRunsEvenWhenTheFileIsTrustedAndTheInspectorSaysNo()
    {
        var parent = Make(_outside, "base.vhdx");
        var child = Make(_root, "child.vhdx");
        var trusting = Policy.Parse("read,provision", null, null, _root, trustExistingDisks: "1");
        var fake = new FakeVhdInspector().Add(child, Child(parent)).Add(parent, Base());
        Assert.Equal(
            ErrorCode.PolicyDenied,
            Assert.Throws<HyperWardException>(() => DiskOperations.Attach(trusting, _backend, _vm, new AttachDiskRequest(child), fake)).Code);
    }
}
