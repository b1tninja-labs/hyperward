using System.Diagnostics;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

public sealed class DiskTests : IDisposable
{
    private readonly string _base = TestTemp.NewPath("hw-disk");
    private readonly string _root;
    private readonly string _outside;
    private readonly PathPolicy _paths;

    public DiskTests()
    {
        _root = Path.Combine(_base, "root");
        _outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
        Directory.CreateDirectory(_root + "2");
        _paths = PathPolicy.Parse(_root);
    }

    public void Dispose()
    {
        try
        {
            // A junction is removed first, so deleting the tree never follows it.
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

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    [Fact]
    public void AFileInsideARootPasses()
    {
        Assert.Equal(Path.Combine(_root, "a.vhdx"), _paths.RequireFile(Path.Combine(_root, "a.vhdx"), ".vhdx", "t"));
        Assert.Equal(Path.Combine(_root, "new", "a.VHDX"), _paths.RequireFile(Path.Combine(_root, "new", "a.VHDX"), ".vhdx", "t"));
    }

    [Fact]
    public void NoRootsMeansNothingIsAllowed()
    {
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => PathPolicy.None.RequireFile(Path.Combine(_root, "a.vhdx"), ".vhdx", "t")));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => PathPolicy.Parse(" ").RequireFile(Path.Combine(_root, "a.vhdx"), ".vhdx", "t")));
    }

    [Fact]
    public void APathOutsideTheRootIsDeniedIncludingASiblingThatSharesItsPrefix()
    {
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => _paths.RequireFile(Path.Combine(_outside, "a.vhdx"), ".vhdx", "t")));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => _paths.RequireFile(Path.Combine(_root + "2", "a.vhdx"), ".vhdx", "t")));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => _paths.RequireFile(_root + ".vhdx", ".vhdx", "t")));
    }

    [Theory]
    [InlineData("a.vhdx")]
    [InlineData(@"\\server\share\a.vhdx")]
    [InlineData(@"\\?\C:\a.vhdx")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"C:a.vhdx")]
    [InlineData(@"C:/a/b.vhdx")]
    [InlineData(@"C:\a\b.vhdx:stream")]
    [InlineData(@"C:\a\*.vhdx")]
    [InlineData(@"C:\a\CON.vhdx")]
    [InlineData(@"C:\a\nul")]
    [InlineData(@"C:\a\b.vhdx.")]
    [InlineData("C:\\a\\b.vhdx ")]
    [InlineData(@"C:\a\..\b.vhdx")]
    [InlineData(@"C:\a\\b.vhdx")]
    [InlineData("")]
    public void MalformedPathsAreInvalidBeforeAnyRootIsConsulted(string path) =>
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => _paths.RequireFile(path, ".vhdx", "t")));

    [Fact]
    public void TheWrongExtensionIsInvalid()
    {
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => _paths.RequireFile(Path.Combine(_root, "a.vhd"), ".vhdx", "t")));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => _paths.RequireFile(Path.Combine(_root, ".vhdx"), ".vhdx", "t")));
    }

    [Fact]
    public void AJunctionInsideTheRootDoesNotLeadOutsideIt()
    {
        var link = Path.Combine(_root, "link");
        var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{_outside}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        made.WaitForExit();
        Assert.True(Directory.Exists(link), "the test could not create a junction");
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => _paths.RequireFile(Path.Combine(link, "a.vhdx"), ".vhdx", "t")));
    }

    [Fact]
    public void RootsAreCheckedForShapeWhenTheyAreParsed()
    {
        foreach (var bad in new[] { @"C:\", "relative", @"\\server\share", Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"C:\a\..\b" })
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => PathPolicy.Parse(bad)));
        }

        var two = PathPolicy.Parse($"{_root};{_outside}\\");
        Assert.Equal([_root, _outside], two.Roots);
    }

    [Fact]
    public void ARootThatDoesNotExistAllowsNothing() =>
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => PathPolicy.Parse(Path.Combine(_base, "gone")).RequireFile(Path.Combine(_base, "gone", "a.vhdx"), ".vhdx", "t")));

    private Policy Granted(string tiers = "read,provision", string? limits = null, bool trust = false) =>
        Policy.Parse(tiers, null, limits, _root, trustExistingDisks: trust ? "1" : null);

    [Fact]
    public void CreatingADiskChecksTierShapeCapsPathAndExistenceInThatOrder()
    {
        var backend = new InMemoryBackend([]);
        var path = Path.Combine(_root, "a.vhdx");

        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.CreateVhd(Policy.Parse("read", null, null, _root), backend, new(path, 1))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DiskOperations.CreateVhd(Granted(), backend, new(path, 0))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DiskOperations.CreateVhd(Granted(), backend, new(path, 1, "huge"))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DiskOperations.CreateVhd(Granted(), backend, new(path, 0, "differencing"))));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.CreateVhd(Granted(), backend, new(path, 129))));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.CreateVhd(Granted(), backend, new(path, 1, "fixed"))));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.CreateVhd(Granted(), backend, new(Path.Combine(_outside, "a.vhdx"), 1))));

        var made = DiskOperations.CreateVhd(Granted(), backend, new(path, 10));
        Assert.Equal((path, 10L, "dynamic"), (made.Path, made.SizeGb, made.Kind));
        Assert.Equal(ErrorCode.AlreadyExists, CodeOf(() => DiskOperations.CreateVhd(Granted(), backend, new(path, 10))));

        File.WriteAllBytes(Path.Combine(_root, "there.vhdx"), [0]);
        Assert.Equal(ErrorCode.AlreadyExists, CodeOf(() => DiskOperations.CreateVhd(Granted(), backend, new(Path.Combine(_root, "there.vhdx"), 1))));
        Assert.Equal([0], File.ReadAllBytes(Path.Combine(_root, "there.vhdx")));
    }

    [Fact]
    public void AFixedDiskNeedsAnExplicitDiskCap()
    {
        var backend = new InMemoryBackend([]);
        var made = DiskOperations.CreateVhd(Granted(limits: "disk_gb=4"), backend, new(Path.Combine(_root, "f.vhdx"), 4, "fixed"));
        Assert.Equal("fixed", made.Kind);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.CreateVhd(Granted(limits: "disk_gb=4"), backend, new(Path.Combine(_root, "g.vhdx"), 5, "fixed"))));
    }

    [Fact]
    public void AttachListAndDetachOnAPoweredOffVm()
    {
        var backend = new InMemoryBackend([]);
        var vm = backend.CreateVm(new CreateVmRequest("v")).Id;
        var existing = Path.Combine(_root, "have.vhdx");
        File.WriteAllBytes(existing, [0]);

        Assert.Equal(ErrorCode.NotFound, CodeOf(() => DiskOperations.Attach(Granted(trust: true), backend, vm, new(Path.Combine(_root, "missing.vhdx")))));
        var first = DiskOperations.Attach(Granted(trust: true), backend, vm, new(existing, ReadOnly: true));
        Assert.Equal(("scsi", 0, true), (first.Controller, first.Location, first.ReadOnly));
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => DiskOperations.Attach(Granted(trust: true), backend, vm, new(existing))));

        var made = DiskOperations.Attach(Granted(trust: true), backend, vm, new(Path.Combine(_root, "new.vhdx"), new NewDisk(2)));
        Assert.Equal(1, made.Location);
        Assert.Equal(2, DiskOperations.List(Granted(), backend, vm).Count);
        Assert.Equal(ErrorCode.AlreadyExists, CodeOf(() => DiskOperations.Attach(Granted(trust: true), backend, vm, new(Path.Combine(_root, "new.vhdx"), new NewDisk(2)))));

        DiskOperations.Detach(Granted(), backend, vm, first.Id);
        Assert.Single(DiskOperations.List(Granted(), backend, vm));
        Assert.True(File.Exists(existing));
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => DiskOperations.Detach(Granted(), backend, vm, first.Id)));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DiskOperations.Attach(Granted(trust: true), backend, vm, new(existing, Controller: "nvme"))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DiskOperations.Attach(Granted(trust: true), backend, vm, new(existing, Controller: "ide", Location: 2))));
    }

    [Fact]
    public void AVmThatIsNotOffRefusesAttachAndDetach()
    {
        var backend = new InMemoryBackend([new VmInfo(Guid.NewGuid(), "run", VmState.Running, 2, 512, 1)]);
        var vm = backend.ListVms()[0].Id;
        File.WriteAllBytes(Path.Combine(_root, "r.vhdx"), [0]);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => DiskOperations.Attach(Granted(trust: true), backend, vm, new(Path.Combine(_root, "r.vhdx")))));
    }

    [Fact]
    public void AVmScopeAllowsDisksOnAScopedVmOnly()
    {
        var backend = new InMemoryBackend([]);
        var mine = backend.CreateVm(new CreateVmRequest("mine")).Id;
        var other = backend.CreateVm(new CreateVmRequest("other")).Id;
        var scoped = Policy.Parse("read,provision", mine.ToString(), null, _root);
        var path = Path.Combine(_root, "s.vhdx");

        DiskOperations.Attach(scoped, backend, mine, new(path, new NewDisk(1)));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.Attach(scoped, backend, other, new(Path.Combine(_root, "t.vhdx"), new NewDisk(1)))));
        // Creating a bare disk names no VM, so a scope refuses it; adding to a scoped VM is the way.
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.CreateVhd(scoped, backend, new(Path.Combine(_root, "u.vhdx"), 1))));
    }

    [Fact]
    public void NarrowingKeepsThePathsAndLimitsPathsParseFromThePolicy()
    {
        var policy = Granted();
        Assert.Equal([_root], policy.Paths.Roots);
        Assert.Equal([_root], policy.Narrow([Tier.Read], null).Paths.Roots);
        Assert.Empty(Policy.ReadOnly.Paths.Roots);
        // Intersecting keeps only what both hold: a root inside another's root narrows to the inner one, and unrelated roots drop.
        var sub = Path.Combine(_root, "sub");
        Assert.Equal([sub], _paths.Intersect(PathPolicy.Parse(sub)).Roots);
        Assert.Empty(_paths.Intersect(PathPolicy.Parse(_outside)).Roots);
    }
}
