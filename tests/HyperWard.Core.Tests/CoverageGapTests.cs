using System.Buffers.Binary;
using System.Text;
using HyperWard.Core;
using HyperWard.Guest;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Refusals, boundary values and failure paths that coverage measurement showed no test reached.</summary>
public sealed class CoverageGapTests : IDisposable
{
    private readonly string _base = TestTemp.NewPath("hw-gap");
    private readonly string _root;

    public CoverageGapTests()
    {
        _root = Path.Combine(_base, "disks");
        Directory.CreateDirectory(_root);
    }

    public void Dispose() => TestTemp.Delete(_base);

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    // ---- Frame wire format ----------------------------------------------------------------------------------------------

    private static byte[] Header(uint length, byte type = 0x13, uint channel = 7)
    {
        var bytes = new byte[9];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, length);
        bytes[4] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(5), channel);
        return bytes;
    }

    [Fact]
    public async Task AFrameRoundTripsAndAnEmptyStreamIsACleanEnd()
    {
        var wire = Frame.Encode(FrameType.Stdout, 42, Encoding.UTF8.GetBytes("abc"));
        using var stream = new MemoryStream(wire);
        var frame = await Frame.ReadAsync(stream, CancellationToken.None);
        Assert.Equal(FrameType.Stdout, frame!.Value.Type);
        Assert.Equal(42u, frame.Value.Channel);
        Assert.Equal("abc", Encoding.UTF8.GetString(frame.Value.Payload));
        Assert.Null(await Frame.ReadAsync(stream, CancellationToken.None));
    }

    [Fact]
    public async Task AnEmptyPayloadIsAValidFrame()
    {
        using var stream = new MemoryStream(Frame.Encode(FrameType.Stdin, 1, []));
        var frame = await Frame.ReadAsync(stream, CancellationToken.None);
        Assert.Empty(frame!.Value.Payload);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(4u)]
    public async Task ALengthShorterThanTheFixedPartIsRefused(uint length)
    {
        using var stream = new MemoryStream(Header(length));
        await Assert.ThrowsAsync<InvalidDataException>(() => Frame.ReadAsync(stream, CancellationToken.None));
    }

    [Fact]
    public async Task ThePayloadCapIsInclusiveAndOneOverIsRefusedBeforeAnythingIsAllocated()
    {
        // Exactly the cap decodes; one byte more is refused from the header alone (the stream holds no payload).
        var atCap = new byte[Frame.MaxPayload];
        using var ok = new MemoryStream(Frame.Encode(FrameType.Stdout, 1, atCap));
        Assert.Equal(Frame.MaxPayload, (await Frame.ReadAsync(ok, CancellationToken.None))!.Value.Payload.Length);

        using var over = new MemoryStream(Header((uint)Frame.MaxPayload + 5 + 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => Frame.ReadAsync(over, CancellationToken.None));
        using var huge = new MemoryStream(Header(uint.MaxValue));
        await Assert.ThrowsAsync<InvalidDataException>(() => Frame.ReadAsync(huge, CancellationToken.None));
    }

    [Fact]
    public void EncodingMoreThanTheCapIsRefused()
    {
        Assert.Equal(Frame.MaxPayload + 9, Frame.Encode(FrameType.Stdout, 1, new byte[Frame.MaxPayload]).Length);
        Assert.Throws<ArgumentException>(() => Frame.Encode(FrameType.Stdout, 1, new byte[Frame.MaxPayload + 1]));
    }

    [Fact]
    public async Task AStreamThatEndsInsideAHeaderOrAPayloadIsAnErrorNotACleanEnd()
    {
        using var inHeader = new MemoryStream(Header(10)[..5]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => Frame.ReadAsync(inHeader, CancellationToken.None));

        var promised = Header(5 + 10).Concat(new byte[3]).ToArray();
        using var inPayload = new MemoryStream(promised);
        await Assert.ThrowsAsync<EndOfStreamException>(() => Frame.ReadAsync(inPayload, CancellationToken.None));
    }

    // ---- GuestClient hello handling -------------------------------------------------------------------------------------

    private static byte[] HelloFrame(int version) =>
        Frame.EncodeJson(FrameType.Hello, 0, new HelloMessage("a", version, "os"), AgentJson.Default.HelloMessage);

    [Fact]
    public void AMalformedFrameBeforeHelloFailsTheConnectWithTheReason()
    {
        using var stream = new MemoryStream(Header(2));
        var ex = Assert.Throws<GuestException>(() => GuestClient.FromStream(stream, TimeSpan.FromSeconds(30)));
        Assert.Contains("Bad frame length", ex.Message);
    }

    [Fact]
    public void AnAgentThatClosesBeforeHelloFailsTheConnect()
    {
        using var stream = new MemoryStream([]);
        var ex = Assert.Throws<GuestException>(() => GuestClient.FromStream(stream, TimeSpan.FromSeconds(30)));
        Assert.Contains("closed by the agent", ex.Message);
    }

    [Fact]
    public void AHelloWhosePayloadIsJsonNullIsNotAHello()
    {
        var wire = Frame.Encode(FrameType.Hello, 0, "null"u8);
        using var stream = new MemoryStream(wire);
        Assert.Throws<GuestException>(() => GuestClient.FromStream(stream, TimeSpan.FromSeconds(30)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(-1)]
    public void AnUnsupportedProtocolVersionIsRefusedBothSidesOfTheSupportedRange(int version)
    {
        using var stream = new MemoryStream(HelloFrame(version));
        var ex = Assert.Throws<GuestException>(() => GuestClient.FromStream(stream, TimeSpan.FromSeconds(30)));
        Assert.Contains(version.ToString(), ex.Message);
    }

    [Fact]
    public void AnAgentThatNeverSaysHelloTimesOutAndTheClientIsTornDown()
    {
        using var stream = new SilentStream();
        Assert.Throws<TimeoutException>(() => GuestClient.FromStream(stream, TimeSpan.FromMilliseconds(100)));
        Assert.True(stream.Disposed.Wait(TimeSpan.FromSeconds(30)));
    }

    /// <summary>A stream that never produces a byte until it is disposed.</summary>
    private sealed class SilentStream : Stream
    {
        public ManualResetEventSlim Disposed { get; } = new();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed.Set();
            base.Dispose(disposing);
        }
    }

    // ---- Small enums and parsers ---------------------------------------------------------------------------------------

    [Fact]
    public void AnUndefinedPowerActionOrOpStatusHasNoName()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PowerActionNames.ToName((PowerAction)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => OpCatalog.StatusName((OpStatus)99));
        Assert.Equal("not_implemented", OpCatalog.StatusName(OpStatus.NotImplemented));
    }

    [Fact]
    public void EveryDefinedPowerActionNameIsListedInTheKnownText()
    {
        foreach (var action in Enum.GetValues<PowerAction>())
        {
            Assert.Contains(PowerActionNames.ToName(action), PowerActionNames.Known.Split(", "));
        }
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("TRUE", true)]
    [InlineData(" yes ", true)]
    [InlineData("0", false)]
    [InlineData("No", false)]
    [InlineData("false", false)]
    [InlineData(null, false)]
    [InlineData("  ", false)]
    public void TheTrustFlagAcceptsTheDocumentedSpellings(string? text, bool expected) =>
        Assert.Equal(expected, Policy.Parse("read", null, trustExistingDisks: text).TrustExistingDisks);

    [Theory]
    [InlineData("maybe")]
    [InlineData("2")]
    [InlineData("on")]
    public void AnythingElseForTheTrustFlagIsRefusedRatherThanReadAsOff(string text) =>
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => Policy.Parse("read", null, trustExistingDisks: text)));

    [Theory]
    [InlineData("adapter:")]
    [InlineData("adapter:%00")]
    [InlineData("nonsense")]
    [InlineData("not-a-guid-or-type")]
    public void ASwitchPolicyTokenThatIsNothingKnownIsRefused(string token) =>
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => SwitchPolicy.Parse(token)));

    [Fact]
    public void AnAdapterNameIsPercentDecodedAndTheLengthLimitIsInclusive()
    {
        var policy = SwitchPolicy.Parse("adapter:Ethernet%202," + SwitchPolicy.AdapterPrefix + new string('a', 256));
        Assert.Contains("Ethernet 2", policy.AllowedAdapters);
        Assert.Contains(new string('a', 256), policy.AllowedAdapters);
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => SwitchPolicy.Parse(SwitchPolicy.AdapterPrefix + new string('a', 257))));
    }

    // ---- Disk ownership failure paths ----------------------------------------------------------------------------------

    private sealed class FlakyStore : IDiskOwnership
    {
        private readonly InMemoryDiskOwnership _inner = new();
        public bool FailGet { get; set; }
        public bool FailSet { get; set; }

        public DiskOwnerRecord? Get(string canonicalPath) =>
            FailGet ? throw new DiskOwnershipUnavailableException("store damaged") : _inner.Get(canonicalPath);

        public void Set(DiskOwnerRecord record)
        {
            if (FailSet)
            {
                throw new DiskOwnershipUnavailableException("store damaged");
            }

            _inner.Set(record);
        }
    }

    private sealed class ScriptedBackend(InMemoryBackend inner) : ForwardingBackend(inner)
    {
        public Func<Guid, IReadOnlyList<DiskInfo>>? OnListDisks { get; set; }
        public Action? OnAttach { get; set; }

        public override IReadOnlyList<DiskInfo> ListDisks(Guid vmId) => OnListDisks is { } f ? f(vmId) : base.ListDisks(vmId);

        public override DiskInfo AttachDisk(Guid vmId, AttachDiskRequest request)
        {
            OnAttach?.Invoke();
            return base.AttachDisk(vmId, request);
        }
    }

    private Policy Open() => Policy.Parse("read,provision", null, null, paths: _root, trustExistingDisks: "1");

    private string Touch(string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, [0]);
        return path;
    }

    private static (ScriptedBackend Backend, Guid A, Guid B) TwoVms()
    {
        var inner = new InMemoryBackend([]);
        var backend = new ScriptedBackend(inner);
        return (backend, inner.CreateVm(new CreateVmRequest("a")).Id, inner.CreateVm(new CreateVmRequest("b")).Id);
    }

    [Fact]
    public void WhenTheOtherVmCannotBeInspectedTheFileIsTreatedAsStillAttachedThere()
    {
        var (backend, a, b) = TwoVms();
        var store = new FlakyStore();
        var path = Touch("x.vhdx");
        store.Set(new DiskOwnerRecord(path, a, "alice", DateTime.UtcNow));
        backend.OnListDisks = _ => throw new InvalidOperationException("WMI is down");

        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.Attach(Open(), backend, b, new AttachDiskRequest(path), null, store, "alice")));
        Assert.Equal(a, store.Get(path)!.Vm);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.RequireNotAttachedElsewhere(backend, store, path, "vm_export")));
    }

    [Fact]
    public void WhenTheOtherVmIsGoneTheRecordIsStaleAndTheFileIsFree()
    {
        var (backend, a, b) = TwoVms();
        var store = new FlakyStore();
        var path = Touch("x.vhdx");
        store.Set(new DiskOwnerRecord(path, a, "alice", DateTime.UtcNow));
        backend.OnListDisks = vm => vm == a ? throw new HyperWardException(ErrorCode.NotFound, "no such VM") : [];

        DiskOperations.RequireNotAttachedElsewhere(backend, store, path, "vm_export");
        DiskOperations.Attach(Open(), backend, b, new AttachDiskRequest(path), null, store, "alice");
        Assert.Equal(b, store.Get(path)!.Vm);
    }

    [Fact]
    public void AnUnreadableOwnershipStoreRefusesAnAttachInsteadOfGuessing()
    {
        var (backend, _, b) = TwoVms();
        var store = new FlakyStore { FailGet = true };
        var path = Touch("x.vhdx");
        Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => DiskOperations.Attach(Open(), backend, b, new AttachDiskRequest(path), null, store, "alice")));
        Assert.Empty(backend.ListDisks(b));
    }

    [Fact]
    public void AFailedBackendAttachPutsTheEarlierRecordBackAndRethrowsTheBackendError()
    {
        var (backend, a, b) = TwoVms();
        var store = new FlakyStore();
        var path = Touch("x.vhdx");
        store.Set(new DiskOwnerRecord(path, null, "alice", DateTime.UtcNow));
        backend.OnAttach = () => throw new HyperWardException(ErrorCode.BackendFailure, "boom");

        var ex = Assert.Throws<HyperWardException>(() => DiskOperations.Attach(Open(), backend, b, new AttachDiskRequest(path), null, store, "bob"));
        Assert.Equal("boom", ex.Message);
        var record = store.Get(path)!;
        Assert.Null(record.Vm);
        Assert.Equal("alice", record.Owner);
        _ = a;
    }

    [Fact]
    public void AFailedBackendAttachOfAnUnrecordedFileLeavesNoRecord()
    {
        var (backend, _, b) = TwoVms();
        var store = new FlakyStore();
        var path = Touch("x.vhdx");
        backend.OnAttach = () => throw new HyperWardException(ErrorCode.BackendFailure, "boom");

        Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => DiskOperations.Attach(Open(), backend, b, new AttachDiskRequest(path), null, store, "bob")));
        Assert.Null(store.Get(path)?.Vm);
    }

    [Fact]
    public void AStoreThatFailsWhileRollingBackDoesNotReplaceTheBackendError()
    {
        var (backend, _, b) = TwoVms();
        var store = new FlakyStore();
        var path = Touch("x.vhdx");
        backend.OnAttach = () =>
        {
            store.FailSet = true;
            throw new HyperWardException(ErrorCode.BackendFailure, "boom");
        };

        var ex = Assert.Throws<HyperWardException>(() => DiskOperations.Attach(Open(), backend, b, new AttachDiskRequest(path), null, store, "bob"));
        Assert.Equal("boom", ex.Message);
    }

    [Fact]
    public void DetachingADiskTheListDoesNotShowStillAsksTheBackendAndTouchesNoRecord()
    {
        var (backend, a, _) = TwoVms();
        var store = new FlakyStore { FailGet = true, FailSet = true };
        backend.OnListDisks = _ => [];
        var seen = new List<string>();
        var forward = new RecordingDetach(backend, seen);

        DiskOperations.Detach(Policy.Parse("read,provision", null), forward, a, "Microsoft:x\\y", store);
        Assert.Equal(["Microsoft:x\\y"], seen);
    }

    private sealed class RecordingDetach(ScriptedBackend inner, List<string> seen) : ForwardingBackend(inner.Inner)
    {
        public override IReadOnlyList<DiskInfo> ListDisks(Guid vmId) => inner.ListDisks(vmId);
        public override void DetachDisk(Guid vmId, string diskId) => seen.Add(diskId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a\nb")]
    public void ADiskIdThatIsEmptyOrHasControlCharactersIsRefusedBeforeTheBackendIsAsked(string? id)
    {
        var (backend, a, _) = TwoVms();
        backend.OnListDisks = _ => throw new InvalidOperationException("must not be reached");
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DiskOperations.Detach(Policy.Parse("read,provision", null), backend, a, id)));
    }

    [Fact]
    public void ADiskIdAtTheLengthLimitPassesTheCheckAndOneLongerDoesNot()
    {
        var (backend, a, _) = TwoVms();
        backend.OnListDisks = _ => [];
        var policy = Policy.Parse("read,provision", null);
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DiskOperations.Detach(policy, backend, a, new string('x', 301))));
        // 300 gets past validation and reaches the backend, which does not know the disk.
        Assert.NotEqual(ErrorCode.InvalidArgument, CodeOf(() => DiskOperations.Detach(policy, backend, a, new string('x', 300))));
    }

    [Fact]
    public void ImportedFilesKeepTheirOwnerOnRecordAndFallBackToTheImportingCaller()
    {
        var store = new FlakyStore();
        var vm = Guid.NewGuid();
        var known = Path.Combine(_root, "known.vhdx");
        var fresh = Path.Combine(_root, "fresh.vhdx");
        store.Set(new DiskOwnerRecord(known, null, "alice", DateTime.UtcNow));

        DiskOperations.RecordImported(store, [known, fresh], vm, "bob");

        Assert.Equal(("alice", vm), (store.Get(known)!.Owner, store.Get(known)!.Vm!.Value));
        Assert.Equal(("bob", vm), (store.Get(fresh)!.Owner, store.Get(fresh)!.Vm!.Value));
    }

    [Fact]
    public void ARecordImportedAfterTheVmExistsSwallowsAnUnavailableStore()
    {
        var store = new FlakyStore { FailGet = true, FailSet = true };
        // The VM already exists, so a store that fails now must not turn a finished import into an error.
        DiskOperations.RecordImported(store, [Path.Combine(_root, "a.vhdx")], Guid.NewGuid(), "bob");

        store.FailGet = false;
        Assert.Null(store.Get(Path.Combine(_root, "a.vhdx")));
    }

    [Fact]
    public async Task PathLocksAreTakenInOneOrderSoOppositeRequestsCannotDeadlock()
    {
        var one = Path.Combine(_root, "one.vhdx");
        var two = Path.Combine(_root, "TWO.vhdx");
        var workers = Enumerable.Range(0, 4).Select(i => Task.Factory.StartNew(() =>
        {
            for (var n = 0; n < 500; n++)
            {
                using (DiskOperations.LockPaths(i % 2 == 0 ? [one, two, one.ToUpperInvariant()] : [two, one]))
                {
                }
            }
        }, TaskCreationOptions.LongRunning)).ToArray();

        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task ReleasedPathLocksCanBeTakenByAnotherThread()
    {
        var path = Path.Combine(_root, "lock.vhdx");
        var held = DiskOperations.LockPaths([path]);
        var acquired = Task.Run(() =>
        {
            using (DiskOperations.LockPaths([path]))
            {
                return true;
            }
        });

        held.Dispose();
        Assert.True(await acquired.WaitAsync(TimeSpan.FromSeconds(30)));
    }
}
