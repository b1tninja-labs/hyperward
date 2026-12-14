using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Which VM and which caller each disk file belongs to (risk R1), and the export-root settings that go with it.</summary>
public sealed class OwnershipTests : IDisposable
{
    private const string Alice = "S-1-5-21-1-2-3-1001";
    private const string Bob = "S-1-5-21-1-2-3-1002";

    private readonly string _base = TestTemp.NewPath("hw-own");
    private readonly string _root;
    private readonly string _exports;
    private readonly InMemoryBackend _backend = new([]);
    private readonly Guid _vmA;
    private readonly Guid _vmB;
    private readonly IDiskOwnership _store = new InMemoryDiskOwnership();

    public OwnershipTests()
    {
        _root = Path.Combine(_base, "attach");
        _exports = Path.Combine(_base, "exports");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_exports);
        _vmA = _backend.CreateVm(new CreateVmRequest("a")).Id;
        _vmB = _backend.CreateVm(new CreateVmRequest("b")).Id;
    }

    public void Dispose() => TestTemp.Delete(_base);

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    private string Disk(string name) => Path.Combine(_root, name);

    private Policy Open() => Policy.Parse("read,provision", null, null, paths: _root, exportPaths: _exports, trustExistingDisks: "1");

    private Policy ScopedTo(params Guid[] vms) =>
        Policy.Parse("read,provision", string.Join(',', vms), null, paths: _root, exportPaths: _exports, trustExistingDisks: "1");

    private DiskInfo Create(string name, string caller, IDiskOwnership? store = null) =>
        DiskOperations.CreateVhd(Open(), _backend, new CreateVhdRequest(Disk(name), 1), store ?? _store, caller);

    private DiskInfo Attach(Policy policy, Guid vm, string name, string caller, IDiskOwnership? store = null) =>
        DiskOperations.Attach(policy, _backend, vm, new AttachDiskRequest(Disk(name)), null, store ?? _store, caller);

    // The in-memory backend makes no file, so a created disk needs one on disk for attach to find it.
    private void Touch(string name) => File.WriteAllBytes(Disk(name), [0]);

    [Fact]
    public void CreatingADiskRecordsItUnattachedAndOwnedByTheCaller()
    {
        Create("a.vhdx", Alice);
        var record = _store.Get(Disk("a.vhdx"));
        Assert.NotNull(record);
        Assert.Null(record.Vm);
        Assert.Equal(Alice, record.Owner);
        Assert.Equal(DateTimeKind.Utc, record.AtUtc.Kind);
    }

    [Fact]
    public void AttachingRecordsTheVmAndDetachReleasesIt()
    {
        Create("a.vhdx", Alice);
        Touch("a.vhdx");
        var disk = Attach(Open(), _vmA, "a.vhdx", Alice);
        Assert.Equal(_vmA, _store.Get(Disk("a.vhdx"))!.Vm);

        DiskOperations.Detach(Open(), _backend, _vmA, disk.Id, _store);
        var released = _store.Get(Disk("a.vhdx"))!;
        Assert.Null(released.Vm);
        Assert.Equal(Alice, released.Owner);

        // Released, so it can go to the other VM.
        Attach(Open(), _vmB, "a.vhdx", Alice);
        Assert.Equal(_vmB, _store.Get(Disk("a.vhdx"))!.Vm);
    }

    [Fact]
    public void AFileAttachedToOneVmIsRefusedOnAnotherEvenForAnUnscopedCaller()
    {
        Create("a.vhdx", Alice);
        Touch("a.vhdx");
        Attach(Open(), _vmA, "a.vhdx", Alice);

        var ex = Assert.Throws<HyperWardException>(() => Attach(Open(), _vmB, "a.vhdx", Alice));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains(_vmA.ToString(), ex.Message);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => Attach(Open(), _vmB, "a.vhdx", Bob)));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => Attach(ScopedTo(_vmB), _vmB, "a.vhdx", Alice)));
        Assert.Equal(_vmA, _store.Get(Disk("a.vhdx"))!.Vm);
    }

    [Fact]
    public void AFileAlreadyAttachedToTheSameVmIsRefusedAsInvalidState()
    {
        Create("a.vhdx", Alice);
        Touch("a.vhdx");
        Attach(Open(), _vmA, "a.vhdx", Alice);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => Attach(Open(), _vmA, "a.vhdx", Alice)));
    }

    [Fact]
    public void AVmScopedCallerAttachesOnlyFilesItOwnsAndAnUnscopedCallerMayTakeAnyUnattachedOne()
    {
        Create("alice.vhdx", Alice);
        Touch("alice.vhdx");

        // Bob is limited to VM B and did not create the file.
        var denied = Assert.Throws<HyperWardException>(() => Attach(ScopedTo(_vmB), _vmB, "alice.vhdx", Bob));
        Assert.Equal(ErrorCode.PolicyDenied, denied.Code);
        Assert.Contains("another caller", denied.Message);
        Assert.Null(_store.Get(Disk("alice.vhdx"))!.Vm);

        // Alice, scoped to VM A, made it, so she may attach it.
        Attach(ScopedTo(_vmA), _vmA, "alice.vhdx", Alice);
        DiskOperations.Detach(ScopedTo(_vmA), _backend, _vmA, _backend.ListDisks(_vmA)[0].Id, _store);

        // Bob's file, made by an unscoped caller, can be taken by another unscoped caller once it is unattached.
        Create("bob.vhdx", Bob);
        Touch("bob.vhdx");
        Attach(Open(), _vmA, "bob.vhdx", Alice);
        Assert.Equal(_vmA, _store.Get(Disk("bob.vhdx"))!.Vm);
        Assert.Equal(Bob, _store.Get(Disk("bob.vhdx"))!.Owner);
    }

    [Fact]
    public void AVmScopedCallerThatCreatesADiskByAttachingOwnsItAndAnotherScopedCallerCannotTakeItAfterDetach()
    {
        var scopedA = ScopedTo(_vmA);
        var made = DiskOperations.Attach(scopedA, _backend, _vmA, new AttachDiskRequest(Disk("n.vhdx"), new NewDisk(1)), null, _store, Alice);
        Assert.Equal(Alice, _store.Get(Disk("n.vhdx"))!.Owner);
        DiskOperations.Detach(scopedA, _backend, _vmA, made.Id, _store);
        Touch("n.vhdx");

        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => Attach(ScopedTo(_vmB), _vmB, "n.vhdx", Bob)));
        Attach(scopedA, _vmA, "n.vhdx", Alice);
    }

    [Fact]
    public void AFileHyperwardNeverSawIsGovernedByTheExistingRulesAndRecordedWhenAttached()
    {
        Touch("stranger.vhdx");
        Assert.Null(_store.Get(Disk("stranger.vhdx")));

        // No trust and no inspector: the existing rule refuses it, ownership is not consulted and nothing is recorded.
        var untrusting = Policy.Parse("read,provision", null, null, paths: _root);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => Attach(untrusting, _vmA, "stranger.vhdx", Alice)));
        Assert.Null(_store.Get(Disk("stranger.vhdx"))?.Vm);

        Attach(ScopedTo(_vmA), _vmA, "stranger.vhdx", Alice);
        var record = _store.Get(Disk("stranger.vhdx"))!;
        Assert.Equal((_vmA, Alice), (record.Vm, record.Owner));
    }

    [Fact]
    public void ABackendFailureLeavesNoAttachedRecord()
    {
        Create("a.vhdx", Alice);
        Touch("a.vhdx");
        _backend.SetPower(_vmA, PowerAction.Start);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => Attach(Open(), _vmA, "a.vhdx", Alice)));
        Assert.Null(_store.Get(Disk("a.vhdx"))!.Vm);
        Attach(Open(), _vmB, "a.vhdx", Alice);
    }

    [Fact]
    public void ARecordThatTheBackendNoLongerShowsIsStaleAndDoesNotBlockTheFile()
    {
        Create("a.vhdx", Alice);
        Touch("a.vhdx");
        var disk = Attach(Open(), _vmA, "a.vhdx", Alice);

        // Detached outside hyperward (Hyper-V Manager, say): the store still says VM A.
        _backend.DetachDisk(_vmA, disk.Id!);
        Assert.Equal(_vmA, _store.Get(Disk("a.vhdx"))!.Vm);
        Attach(Open(), _vmB, "a.vhdx", Alice);
        Assert.Equal(_vmB, _store.Get(Disk("a.vhdx"))!.Vm);
    }

    [Fact]
    public void TwoThreadsAttachingTheSameFileAttachItOnce()
    {
        for (var round = 0; round < 20; round++)
        {
            var name = $"race{round}.vhdx";
            Create(name, Alice);
            Touch(name);
            using var go = new ManualResetEventSlim();
            var outcomes = new ErrorCode?[2];
            var threads = new[] { _vmA, _vmB }.Select((vm, i) => new Thread(() =>
            {
                go.Wait();
                try
                {
                    Attach(Open(), vm, name, Alice);
                }
                catch (HyperWardException ex)
                {
                    outcomes[i] = ex.Code;
                }
            })).ToList();
            threads.ForEach(t => t.Start());
            go.Set();
            threads.ForEach(t => t.Join());

            Assert.Equal(1, outcomes.Count(o => o is null));
            Assert.Equal(1, _backend.ListDisks(_vmA).Concat(_backend.ListDisks(_vmB)).Count(d => d.Path == Disk(name)));
            Assert.Contains(ErrorCode.PolicyDenied, outcomes.Where(o => o is not null).Select(o => o!.Value));
        }
    }

    [Fact]
    public void TwoThreadsAttachingTheSameFileToTheSameVmAttachItOnce()
    {
        Create("same.vhdx", Alice);
        Touch("same.vhdx");
        using var go = new ManualResetEventSlim();
        var failures = 0;
        var threads = Enumerable.Range(0, 2).Select(_ => new Thread(() =>
        {
            go.Wait();
            try
            {
                Attach(Open(), _vmA, "same.vhdx", Alice);
            }
            catch (HyperWardException ex) when (ex.Code == ErrorCode.InvalidState)
            {
                Interlocked.Increment(ref failures);
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        go.Set();
        threads.ForEach(t => t.Join());
        Assert.Equal(1, failures);
        Assert.Single(_backend.ListDisks(_vmA));
    }

    // ---- the durable store ----

    private string StorePath => Path.Combine(_base, "ownership.jsonl");

    [Fact]
    public void TheDurableStoreReloadsAfterARestartAndKeysAreCaseInsensitive()
    {
        using (var first = new JsonLinesDiskOwnership(StorePath))
        {
            Create("a.vhdx", Alice, first);
            Touch("a.vhdx");
            Attach(Open(), _vmA, "a.vhdx", Alice, first);
            Create("b.vhdx", Bob, first);
        }

        using var second = new JsonLinesDiskOwnership(StorePath);
        Assert.False(second.IsDamaged);
        var a = second.Get(Disk("A.VHDX"))!;
        Assert.Equal((Disk("a.vhdx"), _vmA, Alice), (a.Path, a.Vm, a.Owner));
        Assert.Equal((null, Bob), (second.Get(Disk("b.vhdx"))!.Vm, second.Get(Disk("b.vhdx"))!.Owner));

        // The restarted store still refuses the second VM.
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => Attach(Open(), _vmB, "a.vhdx", Alice, second)));
    }

    [Fact]
    public void TheDurableStoreWritesOnlyPathVmOwnerAndTimestamp()
    {
        using (var store = new JsonLinesDiskOwnership(StorePath))
        {
            Create("a.vhdx", Alice, store);
        }

        var line = Assert.Single(File.ReadAllLines(StorePath));
        using var doc = System.Text.Json.JsonDocument.Parse(line);
        Assert.Equal(["path", "vm", "owner", "at"], doc.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(Disk("a.vhdx"), doc.RootElement.GetProperty("path").GetString());
        Assert.EndsWith("Z", doc.RootElement.GetProperty("at").GetString());
    }

    [Fact]
    public void ALaterLineReplacesAnEarlierOneAndTheFileIsAppendOnly()
    {
        using (var store = new JsonLinesDiskOwnership(StorePath))
        {
            Create("a.vhdx", Alice, store);
            Touch("a.vhdx");
            var disk = Attach(Open(), _vmA, "a.vhdx", Alice, store);
            DiskOperations.Detach(Open(), _backend, _vmA, disk.Id, store);
        }

        Assert.Equal(3, File.ReadAllLines(StorePath).Length);
        using var reloaded = new JsonLinesDiskOwnership(StorePath);
        Assert.Null(reloaded.Get(Disk("a.vhdx"))!.Vm);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{\"path\":\"C:\\\\x.vhdx\",\"vm\":\"nope\",\"owner\":null,\"at\":\"2026-01-01T00:00:00Z\"}")]
    [InlineData("{\"path\":\"C:\\\\x.vhdx\",\"vm\":null,\"owner\":null}")]
    [InlineData("{\"path\":\"C:\\\\x.vhdx\",\"vm\":null,\"owner\":null,\"at\":\"2026-01-01T00:00:00Z\",\"extra\":1}")]
    [InlineData("[1,2]")]
    [InlineData("{\"path\":\"C:\\\\x.vhdx\",\"vm\":null,\"owne")]
    public void ACorruptLineMakesTheStoreRefuseDiskProvisioningButNotReads(string bad)
    {
        File.WriteAllLines(StorePath, [
            "{\"path\":\"C:\\\\ok.vhdx\",\"vm\":null,\"owner\":\"x\",\"at\":\"2026-01-01T00:00:00Z\"}",
            bad,
        ]);
        using var store = new JsonLinesDiskOwnership(StorePath);
        Assert.True(store.IsDamaged);
        Assert.Contains("line 2", store.Problems[0]);

        Assert.Throws<DiskOwnershipUnavailableException>(() => store.Get(Disk("a.vhdx")));
        Assert.Throws<DiskOwnershipUnavailableException>(() => store.Set(new DiskOwnerRecord(Disk("a.vhdx"), null, Alice, DateTime.UtcNow)));

        Touch("a.vhdx");
        var create = Assert.Throws<HyperWardException>(() => Create("new.vhdx", Alice, store));
        Assert.Equal(ErrorCode.BackendFailure, create.Code);
        Assert.Contains(StorePath, create.Message);
        Assert.False(_backend.ListDisks(_vmA).Any());
        Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => Attach(Open(), _vmA, "a.vhdx", Alice, store)));
        Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => DiskOperations.Attach(Open(), _backend, _vmA, new AttachDiskRequest(Disk("c.vhdx"), new NewDisk(1)), null, store, Alice)));
        Assert.Empty(_backend.ListDisks(_vmA));
        Assert.Empty(_backend.ListDisks(_vmB));

        // Reads and listing do not touch ownership.
        Assert.Empty(DiskOperations.List(Open(), _backend, _vmA));
    }

    [Fact]
    public void DetachIsRefusedWhileTheStoreIsDamagedAfterTheDiskIsAlreadyOnTheVm()
    {
        Create("a.vhdx", Alice);
        Touch("a.vhdx");
        var disk = Attach(Open(), _vmA, "a.vhdx", Alice);
        File.WriteAllText(StorePath, "garbage\n");
        using var damaged = new JsonLinesDiskOwnership(StorePath);
        // The disk is detached by the backend first and the record cannot be updated; the failure is reported, the
        // backend's own list settles the stale record later.
        Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => DiskOperations.Detach(Open(), _backend, _vmA, disk.Id, damaged)));
    }

    [Fact]
    public void AMissingStoreFileIsAnEmptyStoreAndAnUnwritableOneFailsClosed()
    {
        using (var empty = new JsonLinesDiskOwnership(StorePath))
        {
            Assert.False(empty.IsDamaged);
            Assert.Null(empty.Get(Disk("a.vhdx")));
        }

        // A directory where the file should be: it cannot be written, so the store refuses rather than pretending to record.
        var asDirectory = Path.Combine(_base, "dir.jsonl");
        Directory.CreateDirectory(asDirectory);
        using var broken = new JsonLinesDiskOwnership(asDirectory);
        Assert.Throws<DiskOwnershipUnavailableException>(() => broken.Set(new DiskOwnerRecord(Disk("a.vhdx"), null, Alice, DateTime.UtcNow)));
    }

    // ---- configuration ----

    [Fact]
    public void BrokerConfigReadsExportPathsAndRefusesAnOverlapWithAttachPaths()
    {
        string Json(string paths, string exports) =>
            $$"""{"callers":[{"sid":"S-1-5-21-1-2-3-1001","tiers":["read","provision"],"paths":{{System.Text.Json.JsonSerializer.Serialize(paths)}},"export_paths":{{System.Text.Json.JsonSerializer.Serialize(exports)}}}]}""";

        var config = BrokerConfig.Parse(Json(_root, _exports));
        Assert.Equal([_exports], config.PolicyFor([Alice])!.ExportPaths.Roots);

        var ex = Assert.Throws<HyperWardException>(() => BrokerConfig.Parse(Json(_root, Path.Combine(_root, "exp"))));
        Assert.Equal(ErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("inside, contains or equals", ex.Message);
        Assert.Throws<HyperWardException>(() => BrokerConfig.Parse(Json(_exports, _exports)));
        Assert.Throws<HyperWardException>(() => BrokerConfig.Parse(Json(_root, "relative")));
        Assert.Contains("HYPERWARD_POLICY_EXPORT_PATHS", Assert.Throws<HyperWardException>(() => BrokerConfig.Parse(Json(_root, "relative"))).Message);
    }

    [Fact]
    public void TheMergeOfTwoEntriesKeepsOnlyExportRootsBothHold()
    {
        var other = Path.Combine(_base, "other-exports");
        Directory.CreateDirectory(other);
        var one = Policy.Parse("read,provision", null, null, paths: _root, exportPaths: _exports);
        var two = Policy.Parse("read,provision", null, null, paths: _root, exportPaths: other);
        Assert.Empty(PolicyMerge.Intersect(one, two).ExportPaths.Roots);
        Assert.Equal([_exports], PolicyMerge.Intersect(one, one).ExportPaths.Roots);

        // An entry with no export roots makes the merged caller unable to export.
        var none = Policy.Parse("read,provision", null, null, paths: _root);
        var merged = PolicyMerge.Intersect(one, none);
        Assert.Empty(merged.ExportPaths.Roots);
        var (backend, vm) = (_backend, _vmA);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Export(merged, backend, vm, new ExportRequest(Path.Combine(_exports, "x")))));
    }
}
