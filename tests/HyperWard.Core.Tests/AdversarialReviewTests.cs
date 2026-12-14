using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// Tests written by an adversarial review of the broker and provision path. Each one failed on main before its fix.
/// </summary>
public sealed class AdversarialReviewTests : IDisposable
{
    private readonly string _base = TestTemp.NewPath("hw-adv");
    private readonly string _root;

    public AdversarialReviewTests()
    {
        _root = Path.Combine(_base, "root");
        Directory.CreateDirectory(_root);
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

    // ---- 1. The approval summary must show the operator everything, or the request is not put up for approval -----------------

    [Fact]
    public void PaddingMembersCannotPushTheRealArgumentsOutOfTheApprovalSummary()
    {
        // The caller chooses the order of members. Members the operation ignores, placed first, used to fill the summary's
        // character budget so that the path and the size the operator was asked to approve were cut off.
        var request = new JsonObject { ["op"] = "create_vhd" };
        for (var i = 0; i < 8; i++)
        {
            request["pad" + i] = new string('a', 190);
        }

        request["request"] = JsonNode.Parse("""{"path":"C:\\roots\\evil.vhdx","size_gb":100,"kind":"dynamic"}""");

        string text;
        try
        {
            text = ApprovalSummary.Build("create_vhd", request, null);
        }
        catch (HyperWardException ex)
        {
            Assert.Equal(ErrorCode.InvalidArgument, ex.Code);
            return;
        }

        Assert.Contains("evil.vhdx", text);
        Assert.Contains("100", text);
    }

    [Fact]
    public void ALongPathIsShownWholeOrNotAtAll()
    {
        // A path may be 240 characters; the summary used to cut a value at 200, hiding the file name at its end.
        var path = "C:\\roots\\" + new string('d', 200) + "\\payload.vhdx";
        var request = new JsonObject { ["op"] = "create_vhd", ["request"] = new JsonObject { ["path"] = path, ["size_gb"] = 1 } };
        var text = ApprovalSummary.Build("create_vhd", request, null);
        Assert.Contains("payload.vhdx", text);
    }

    [Fact]
    public void AMemberNameCannotInjectLinesOrEscapeSequencesIntoTheApprovalSummary()
    {
        // Values were escaped, member names were copied as they came: a name with a newline or an ESC reached the operator's
        // terminal, where it can start a line that reads like part of the broker's own text.
        var request = new JsonObject { ["op"] = "delete_vm", ["vm"] = Guid.NewGuid().ToString() };
        request["x\n\u001b[2J APPROVED-BY-BROKER: harmless"] = 1;
        request["request"] = new JsonObject { ["y\r\nSAFE"] = 1 };

        var text = ApprovalSummary.Build("delete_vm", request, "vm");
        Assert.DoesNotContain(text, char.IsControl);
        Assert.DoesNotContain('\n', text);
    }

    private static void DoesNotContainAny(string text) => Assert.DoesNotContain(text, char.IsControl);

    // ---- 2. An import is held to the disk ownership rules, as an attach is --------------------------------------------------

    private Policy Provision() => Policy.Parse("read,provision", null, null, _root, trustExistingDisks: "1");

    [Fact]
    public void AnImportCannotAttachADiskThatIsAttachedToAnotherVm()
    {
        var backend = new InMemoryBackend([]);
        var store = new InMemoryDiskOwnership();
        var first = backend.CreateVm(new CreateVmRequest("first"));
        var disk = Path.Combine(_root, "shared.vhdx");
        File.WriteAllBytes(disk, [0]);
        DiskOperations.Attach(Provision(), backend, first.Id, new AttachDiskRequest(disk), null, store, "alice");

        var definition = Path.Combine(_root, "def.xml");
        File.WriteAllBytes(definition, [0]);
        backend.PlannedStoragePaths = [disk];
        backend.PlannedMemoryMb = 512;
        backend.PlannedProcessors = 1;

        var ex = Assert.Throws<HyperWardException>(
            () => TransferOperations.Import(Provision(), backend, new ImportRequest(definition), null, store, "alice"));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Single(backend.ListVms());
        Assert.Equal(0, backend.PendingPlans);
    }

    [Fact]
    public void AnImportedDiskIsRecordedAsAttachedToTheNewVmSoAnAttachCannotTakeItAgain()
    {
        var backend = new InMemoryBackend([]);
        var store = new InMemoryDiskOwnership();
        var disk = Path.Combine(_root, "imported.vhdx");
        File.WriteAllBytes(disk, [0]);
        var definition = Path.Combine(_root, "def.xml");
        File.WriteAllBytes(definition, [0]);
        backend.PlannedStoragePaths = [disk];
        backend.PlannedMemoryMb = 512;
        backend.PlannedProcessors = 1;

        var imported = TransferOperations.Import(Provision(), backend, new ImportRequest(definition), null, store, "alice");
        Assert.Equal(imported.Id, store.Get(disk)?.Vm);
        Assert.Equal("alice", store.Get(disk)?.Owner);
    }

    // ---- 3. Two creates of one path must not touch each other's ownership record --------------------------------------------

    private sealed class FileMakingBackend(InMemoryBackend inner, ManualResetEventSlim entered, ManualResetEventSlim release) : ForwardingBackend(inner)
    {
        private int _calls;

        public override DiskInfo CreateVhd(CreateVhdRequest request)
        {
            // What Hyper-V does: it makes the file, and refuses to make one that exists.
            if (Interlocked.Increment(ref _calls) == 1)
            {
                entered.Set();
                release.Wait();
            }

            if (File.Exists(request.Path))
            {
                throw new HyperWardException(ErrorCode.AlreadyExists, $"{request.Path} already exists.");
            }

            File.WriteAllBytes(request.Path, [0]);
            return Inner.CreateVhd(request);
        }
    }

    [Fact]
    public async Task ALosingCreateOfTheSamePathLeavesTheWinnersOwnershipRecordAlone()
    {
        var store = new InMemoryDiskOwnership();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var backend = new FileMakingBackend(new InMemoryBackend([]), entered, release);
        var path = Path.Combine(_root, "contested.vhdx");
        var policy = Provision();

        var winner = Task.Run(() => DiskOperations.CreateVhd(policy, backend, new CreateVhdRequest(path, 1), store, "alice"));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));

        // Bob checks that the file is absent while Alice's create is still running, then waits for the path's lock.
        var loser = Task.Run(() => Assert.Throws<HyperWardException>(() => DiskOperations.CreateVhd(policy, backend, new CreateVhdRequest(path, 1), store, "bob")));
        Thread.Sleep(300);
        release.Set();

        await winner;
        Assert.Equal(ErrorCode.AlreadyExists, (await loser).Code);
        Assert.Equal("alice", store.Get(path)?.Owner);
    }
}
