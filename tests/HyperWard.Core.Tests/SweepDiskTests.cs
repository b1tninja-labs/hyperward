using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Tests added by the mutation sweep (docs/mutation-sweep.md) for <see cref="DiskOperations"/>.</summary>
public sealed class SweepDiskTests : IDisposable
{
    private readonly string _base = TestTemp.NewPath("hw-sweepdisk");
    private readonly string _root;
    private readonly string _outside;
    private readonly InMemoryBackend _backend = new([]);

    public SweepDiskTests()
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

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    private Policy Granted(bool trust = false, string tiers = "read,provision") => Policy.Parse(tiers, null, null, _root, trustExistingDisks: trust ? "1" : null);

    private Guid NewVm(int generation = 2) => _backend.CreateVm(new CreateVmRequest("v" + Guid.NewGuid().ToString("N")[..6], Generation: generation)).Id;

    private string Existing(string name = "e.vhdx")
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, [0]);
        return path;
    }

    [Fact]
    public void CreateChecksTheCapsBeforeThePathAndTheShapeOfAKindBeforeTheRoots()
    {
        // Over the cap and a path that is not even absolute: the cap is what is reported.
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.CreateVhd(Granted(), _backend, new("relative.vhdx", 9999))));
        // An unknown kind and a path outside the roots: the kind is what is reported.
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DiskOperations.CreateVhd(Granted(), _backend, new(Path.Combine(_outside, "a.vhdx"), 1, "huge"))));
    }

    [Fact]
    public void CreateNeedsProvisionBeforeAnythingElseIsLookedAt()
    {
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.CreateVhd(Granted(tiers: "read"), _backend, new("relative.vhdx", 9999, "huge"))));
    }

    [Fact]
    public void AttachChecksTheTierBeforeTheShapeOfTheRequest()
    {
        var vm = NewVm();
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.Attach(Granted(tiers: "read"), _backend, vm, new(Existing(), Controller: "nvme"))));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.Attach(Granted(tiers: "read,operate"), _backend, vm, new(Existing()))));
    }

    [Fact]
    public void AGenerationOneVmDefaultsToIdeWhichHasTwoSlots()
    {
        var gen1 = NewVm(1);
        var path = Existing();
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DiskOperations.Attach(Granted(true), _backend, gen1, new(path, Location: 2))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DiskOperations.Attach(Granted(true), _backend, gen1, new(path, Location: 5))));
        Assert.Empty(_backend.ListDisks(gen1));
        // Slot 1 is still IDE's, and a generation 2 VM takes slot 2 on SCSI.
        DiskOperations.Attach(Granted(true), _backend, gen1, new(path, Location: 1));
        var gen2 = NewVm(2);
        DiskOperations.Attach(Granted(true), _backend, gen2, new(Existing("two.vhdx"), Location: 2));
        // An explicit SCSI controller on a generation 1 VM is not limited to two slots.
        DiskOperations.Attach(Granted(true), _backend, gen1, new(Existing("three.vhdx"), Controller: "scsi", Location: 2));
    }

    [Fact]
    public void AttachWithCreateHoldsTheNewDiskToTheCapsKindAndExistenceRules()
    {
        var vm = NewVm();
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.Attach(Granted(), _backend, vm, new(Path.Combine(_root, "big.vhdx"), new NewDisk(129)))));
        Assert.Equal(ErrorCode.NotImplemented, CodeOf(() => DiskOperations.Attach(Granted(), _backend, vm, new(Path.Combine(_root, "d.vhdx"), new NewDisk(1, "differencing")))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DiskOperations.Attach(Granted(), _backend, vm, new(Path.Combine(_root, "z.vhdx"), new NewDisk(0)))));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.Attach(Granted(), _backend, vm, new(Path.Combine(_root, "f.vhdx"), new NewDisk(1, "fixed")))));
        var existing = Existing("there.vhdx");
        Assert.Equal(ErrorCode.AlreadyExists, CodeOf(() => DiskOperations.Attach(Granted(), _backend, vm, new(existing, new NewDisk(1)))));
        Assert.Equal([0], File.ReadAllBytes(existing));
        Assert.Empty(_backend.ListDisks(vm));
    }

    [Fact]
    public void ADiskMadeByAttachWithCreateIsKnownToThisProcessAndCanBeAttachedAgainWithoutAnInspector()
    {
        var vm = NewVm();
        var path = Path.Combine(_root, "mine.vhdx");
        var made = DiskOperations.Attach(Granted(), _backend, vm, new(path, new NewDisk(1)));
        DiskOperations.Detach(Granted(), _backend, vm, made.Id);
        File.WriteAllBytes(path, [0]);
        DiskOperations.Attach(Granted(), _backend, vm, new(path));
    }

    [Fact]
    public void AttachingAnExistingFileDoesNotMakeItKnownToThisProcess()
    {
        var vm = NewVm();
        var other = NewVm();
        var path = Existing("theirs.vhdx");
        // The operator vouched for the directory in one policy; that does not carry over to another policy without the flag.
        var attached = DiskOperations.Attach(Granted(true), _backend, vm, new(path));
        DiskOperations.Detach(Granted(), _backend, vm, attached.Id);
        var denied = Assert.Throws<HyperWardException>(() => DiskOperations.Attach(Granted(), _backend, other, new(path)));
        Assert.Equal(ErrorCode.PolicyDenied, denied.Code);
        Assert.Contains("not made by this process", denied.Message);
    }

    [Fact]
    public void ADiskCreatedWithCreateVhdIsKnownToThisProcess()
    {
        var vm = NewVm();
        var path = Path.Combine(_root, "viavhd.vhdx");
        DiskOperations.CreateVhd(Granted(), _backend, new(path, 1));
        File.WriteAllBytes(path, [0]);
        DiskOperations.Attach(Granted(), _backend, vm, new(path));
    }
}
