using System.Security.Principal;
using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Core;
using HyperWard.Guest;
using HyperWard.Wmi;
using NativeCim;
using Xunit;
using static HyperWard.Core.Tests.WmiStorageLogicTests;

namespace HyperWard.Core.Tests;

/// <summary>Seventh mutation sweep (docs/mutation-sweep.md): the broker's tier-before-lock and shape checks, the config's blank and duplicate members, the audit tail's lock-free read, the disk cap's saturation, the import's TPM flag.</summary>
[Collection(Sweep3Serial.Name)]
public sealed class Sweep7BrokerTests
{
    private static readonly string MySid = WindowsIdentity.GetCurrent().User!.Value;
    private static readonly Policy Everything = Policy.Parse("read,operate,provision,destructive,guest-exec", null);
    private static readonly Guid Vm = Guid.Parse("00000000-0000-0000-0000-00000000000a");

    private static BrokerServer.Caller Me(Policy policy) => new("DOM\\me", [MySid], policy);

    private static JsonObject Parse(string reply) => JsonNode.Parse(reply)!.AsObject();

    private static BrokerServer NewServer() => new("unused", new InMemoryBackend([new VmInfo(Vm, "vm", VmState.Off, 2, 512, 1)]), new BrokerConfig([]));

    [Fact]
    public void WhoamiNamesTheAccountTheBrokerRunsAs()
    {
        var reply = Parse(NewServer().Handle(Me(Everything), """{"op":"whoami"}"""));
        Assert.True((bool)reply["ok"]!, reply.ToJsonString());
        Assert.Equal(WindowsIdentity.GetCurrent().Name, (string?)reply["result"]!["server"]);
        Assert.NotEqual(MySid, (string?)reply["result"]!["server"]);
    }

    [Fact]
    public void ABlankVmsEntryIsRefusedWithAMessageThatSaysSo()
    {
        var json = $$"""{"callers":[{"sid":"{{MySid}}","tiers":["read"],"vms":[" "]}]}""";
        var ex = Assert.Throws<HyperWardException>(() => BrokerConfig.Parse(json));
        Assert.Contains("blank entry", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AVmsListWithOneRealEntryAndOneBlankIsRefusedNotNarrowed()
    {
        var json = $$"""{"callers":[{"sid":"{{MySid}}","tiers":["read"],"vms":["{{Vm}}","\t"]}]}""";
        Assert.Throws<HyperWardException>(() => BrokerConfig.Parse(json));
        var fine = $$"""{"callers":[{"sid":"{{MySid}}","tiers":["read"],"vms":["{{Vm}}"]}]}""";
        BrokerConfig.Parse(fine);
    }

    [Fact]
    public void ARefusedCheckpointNameSaysItIsACheckpointName()
    {
        var line = new JsonObject { ["op"] = "create_checkpoint", ["vm"] = Vm.ToString(), ["name"] = " padded" }.ToJsonString();
        var reply = Parse(NewServer().Handle(Me(Everything), line));
        Assert.Equal((int)ErrorCode.InvalidArgument, (int)reply["code"]!);
        Assert.Contains("checkpoint name", (string)reply["error"]!, StringComparison.Ordinal);
    }

    [Fact]
    public void ACheckpointNameOfExactlyOneHundredCharactersIsAccepted()
    {
        var line = new JsonObject { ["op"] = "create_checkpoint", ["vm"] = Vm.ToString(), ["name"] = new string('x', 100) }.ToJsonString();
        Assert.True((bool)Parse(NewServer().Handle(Me(Everything), line))["ok"]!);
    }

    [Fact]
    public void AGuestStartWhoseProgramNameCarriesANulIsInvalidArgument()
    {
        var reply = NewServer().Handle(Me(Everything), "{\"op\":\"guest_start\",\"session\":1,\"request\":{\"argv\":[\"cm\\u0000d.exe\"]}}");
        var node = Parse(reply);
        Assert.Equal((int)ErrorCode.InvalidArgument, (int)node["code"]!);
    }

    [Theory]
    [InlineData(0, 24)]
    [InlineData(80, 0)]
    [InlineData(-1, -1)]
    public void ATerminalSizeWithAZeroOrNegativeSideIsInvalidArgumentAndNamedAsSuch(int cols, int rows)
    {
        var request = "{\"op\":\"guest_start\",\"session\":1,\"request\":{\"argv\":[\"cmd.exe\"],\"pty\":{\"cols\":" + cols + ",\"rows\":" + rows + "}}}";
        var node = Parse(NewServer().Handle(Me(Everything), request));
        Assert.Equal((int)ErrorCode.InvalidArgument, (int)node["code"]!);
        Assert.Contains("terminal size", (string)node["error"]!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 24)]
    [InlineData(80, 1)]
    public void ATerminalSizeOfOneIsAValidSizeAndPassesTheShapeCheck(int cols, int rows)
    {
        // Past the shape check the request reaches the session table, which has no session 1: any other answer than the size refusal.
        var request = "{\"op\":\"guest_start\",\"session\":1,\"request\":{\"argv\":[\"cmd.exe\"],\"pty\":{\"cols\":" + cols + ",\"rows\":" + rows + "}}}";
        var node = Parse(NewServer().Handle(Me(Everything), request));
        Assert.False((bool)node["ok"]!);
        Assert.DoesNotContain("terminal size", (string)node["error"]!, StringComparison.Ordinal);
    }

    [Fact]
    public void AnImportRefusedForATpmNamesVmImportAsTheOperation()
    {
        var root = TestTemp.NewPath("hw-s7");
        Directory.CreateDirectory(root);
        try
        {
            var definition = Path.Combine(root, "def.xml");
            File.WriteAllBytes(definition, [0]);
            var backend = new InMemoryBackend([]) { PlannedMemoryMb = 512, PlannedProcessors = 1, PlannedTpm = true };
            var ex = Assert.Throws<HyperWardException>(
                () => TransferOperations.Import(Policy.Parse("read,provision", null, null, root), backend, new ImportRequest(definition)));
            Assert.Contains("vm_import", ex.Message, StringComparison.Ordinal);
            Assert.Contains("allow_tpm", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            TestTemp.Delete(root);
        }
    }

    // ---- the differencing size cap saturates exactly where a long runs out ----

    private static void WithParentOfSize(long bytes, long diskGb, bool expectRefused)
    {
        var root = TestTemp.NewPath("hw-s7");
        Directory.CreateDirectory(root);
        try
        {
            var parent = Path.Combine(root, "base.vhdx");
            File.WriteAllBytes(parent, [0]);
            var child = Path.Combine(root, "child.vhdx");
            var inspector = new FakeVhdInspector().Add(parent, new VhdInfo(true, VhdType.Dynamic, bytes, [], ""));
            var policy = Policy.Parse("read,provision", null, $"disk_gb={diskGb}", root, trustExistingDisks: "1");
            Action make = () => DiskOperations.CreateVhd(policy, new InMemoryBackend([]), new CreateVhdRequest(child, 0, "differencing", parent), new InMemoryDiskOwnership(), "alice", inspector);
            if (expectRefused)
            {
                Assert.Equal(ErrorCode.PolicyDenied, Assert.Throws<HyperWardException>(make).Code);
            }
            else
            {
                make();
            }
        }
        finally
        {
            TestTemp.Delete(root);
        }
    }

    [Fact]
    public void ACapOfTheLargestWholeNumberOfGigabytesALongHoldsStillRefusesAParentAboveIt() =>
        WithParentOfSize(long.MaxValue, long.MaxValue / (1024L * 1024 * 1024), expectRefused: true);

    [Fact]
    public void ACapOfAQuarterOfTheLongRangeIsNotTreatedAsNoCap() =>
        WithParentOfSize((1L << 62) + 1, 1L << 32, expectRefused: true);

    [Fact]
    public void ACapOfAQuarterOfTheLongRangeAcceptsAParentExactlyAtIt() =>
        WithParentOfSize(1L << 62, 1L << 32, expectRefused: false);

    [Fact]
    public void ACapAboveTheLongRangeAcceptsTheLargestParent() =>
        WithParentOfSize(long.MaxValue, long.MaxValue / (1024L * 1024 * 1024) + 1, expectRefused: false);
}

/// <summary>The audit tail's lock-free read: counted attempts, one retry for an overlapping rotation, no record twice.</summary>
public sealed class Sweep7AuditTests : IDisposable
{
    private const string Sid = "S-1-5-21-7";
    private readonly string _dir = TestTemp.NewPath("hw-s7a");

    public Sweep7AuditTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => TestTemp.Delete(_dir);

    private string FilePath => Path.Combine(_dir, "audit.jsonl");

    private static JsonObject Rec(string sid) => new() { ["op"] = "x", ["sid"] = sid };

    /// <summary>Appends filler (another SID's) until the current file is rotated away.</summary>
    private static void ForceRotation(AuditLog log)
    {
        var length = new FileInfo(log.Path).Length;
        for (var i = 0; i < 200; i++)
        {
            Assert.True(log.TryAppend(Rec("S-other"), out var error), error);
            var now = new FileInfo(log.Path).Length;
            if (now < length)
            {
                return;
            }

            length = now;
        }

        Assert.Fail("the log never rotated");
    }

    private AuditLog Seeded(int keep = 4)
    {
        var log = new AuditLog(FilePath, 256, keep);
        for (var i = 0; i < 6; i++)
        {
            Assert.True(log.TryAppend(Rec(Sid), out var error), error);
        }

        Assert.True(File.Exists(FilePath + ".1"), "the setup did not rotate");
        return log;
    }

    [Fact]
    public void AReadWithNoRotationReadsEachFileOnceEvenAfterEarlierRotations()
    {
        using var log = Seeded();
        var calls = new List<string>();
        log.ReadFileHook = calls.Add;
        var page = log.ReadOwn(Sid, 100, null);
        Assert.NotEmpty(page.Records);
        // The current file and each numbered name up to the keep count, whether or not it exists.
        Assert.Equal(5, calls.Count);
        Assert.Single(calls, c => c == log.Path);
    }

    [Fact]
    public void ARotationDuringTheReadMakesItReadAgainExactlyOnceAndTheSecondResultIsReturnedWhateverHappened()
    {
        using var log = Seeded();
        var attempts = 0;
        log.ReadFileHook = file =>
        {
            if (file == log.Path)
            {
                attempts++;
                ForceRotation(log);
            }
        };

        var page = log.ReadOwn(Sid, 100, null);

        Assert.Equal(2, attempts);
        Assert.NotNull(page);
    }

    [Fact]
    public void ARotationInsideOneReadThatEndsBeforeTheNextReadDoesNotMakeThatOneRepeat()
    {
        using var log = Seeded();
        ForceRotation(log);
        var attempts = 0;
        log.ReadFileHook = file =>
        {
            if (file == log.Path)
            {
                attempts++;
            }
        };

        log.ReadOwn(Sid, 100, null);
        log.ReadOwn(Sid, 100, null);

        Assert.Equal(2, attempts);
    }

    [Fact]
    public void AFileThatMovedUnderTheReadIsNotCountedUnderTwoNames()
    {
        using var log = Seeded(6);
        var before = log.ReadOwn(Sid, 100, null).Records.Select(r => (long)r["seq"]!).ToHashSet();
        Assert.NotEmpty(before);
        log.ReadFileHook = file =>
        {
            if (file.EndsWith(".1", StringComparison.Ordinal))
            {
                ForceRotation(log);
            }
        };

        var page = log.ReadOwn(Sid, 100, null);
        var seqs = page.Records.Select(r => (long)r["seq"]!).ToList();

        Assert.NotEmpty(seqs);
        Assert.Equal(seqs.Count, seqs.Distinct().Count());
        Assert.Equal(seqs.OrderByDescending(s => s), seqs);
    }
}

/// <summary>The import's TPM flag, read from the planned system's security setting row.</summary>
public sealed class Sweep7ImportTpmTests
{
    private const string PlanId = "6f9c1a52-7d1e-4b6a-9a3f-0c2d8e4b1a77";

    private static CimInstance Memory() => Row("Msvm_MemorySettingData", ("InstanceID", "m"), ("VirtualQuantity", 512UL));

    private static CimInstance Cpu() => Row("Msvm_ProcessorSettingData", ("InstanceID", "p"), ("VirtualQuantity", 1UL));

    private static bool HasTpm(params (string Name, object? Value)[] security) =>
        ImportLogic.Interpret(PlanId, "vm", [Memory(), Cpu(), Row("Msvm_SecuritySettingData", [("InstanceID", "s"), .. security])], []).HasTpm;

    [Fact]
    public void ADefinitionWithNoSecurityRowHasNoTpm() =>
        Assert.False(ImportLogic.Interpret(PlanId, "vm", [Memory(), Cpu()], []).HasTpm);

    [Fact]
    public void TpmEnabledTrueIsATpmWithoutAKeyProtector() => Assert.True(HasTpm(("TpmEnabled", true)));

    [Fact]
    public void TpmEnabledFalseWithNoProtectorIsNoTpm()
    {
        Assert.False(HasTpm(("TpmEnabled", false)));
        Assert.False(HasTpm(("TpmEnabled", false), ("KeyProtector", Array.Empty<byte>())));
        Assert.False(HasTpm(("TpmEnabled", false), ("KeyProtector", null)));
    }

    [Fact]
    public void AKeyProtectorAloneIsATpmEvenOneByteLongAndWhateverTpmEnabledSays()
    {
        Assert.True(HasTpm(("TpmEnabled", false), ("KeyProtector", new byte[] { 7 })));
        Assert.True(HasTpm(("TpmEnabled", false), ("KeyProtector", new byte[] { 1, 2, 3 })));
    }

    [Fact]
    public void ATpmEnabledValueThatIsNotABooleanIsReadAsATpmBecauseDoubtRefuses()
    {
        Assert.True(HasTpm());
        Assert.True(HasTpm(("TpmEnabled", null)));
        Assert.True(HasTpm(("TpmEnabled", "yes")));
    }

    [Fact]
    public void ASecurityRowIsNotReadAsAHostResourceRow()
    {
        // A security row has no HostResource; reading it as a device row must not add a path or a switch.
        var plan = ImportLogic.Interpret(PlanId, "vm", [Memory(), Cpu(), Row("Msvm_SecuritySettingData", ("InstanceID", "s"), ("TpmEnabled", true), ("HostResource", new[] { @"C:\vm\x.vhdx" }))], []);
        Assert.Empty(plan.StoragePaths);
        Assert.Empty(plan.SwitchIds!);
    }

    [Fact]
    public void ATpmInEitherTheDefinitionOrASnapshotIsATpmWhicheverRowComesLast()
    {
        CimInstance Security(bool tpm) => Row("Msvm_SecuritySettingData", ("InstanceID", "s" + tpm), ("TpmEnabled", tpm));
        Assert.True(ImportLogic.Interpret(PlanId, "vm", [Memory(), Cpu(), Security(true)], [Security(false)]).HasTpm);
        Assert.True(ImportLogic.Interpret(PlanId, "vm", [Memory(), Cpu(), Security(false)], [Security(true)]).HasTpm);
        Assert.False(ImportLogic.Interpret(PlanId, "vm", [Memory(), Cpu(), Security(false)], [Security(false)]).HasTpm);
    }
}

/// <summary>The read-back after a connection was added to a port: which rows it counts and what it says when it refuses.</summary>
public sealed class Sweep7NetworkReadBackTests
{
    private static readonly Guid Sw = Guid.Parse("aaaaaaaa-1111-2222-3333-bbbbbbbbbbbb");
    private static readonly Guid Other = Guid.Parse("cccccccc-1111-2222-3333-dddddddddddd");
    private const string PortA = @"Microsoft:6f9c1a52-7d1e-4b6a-9a3f-0c2d8e4b1a77\11111111-1111-1111-1111-111111111111";
    private const string PortB = @"Microsoft:6f9c1a52-7d1e-4b6a-9a3f-0c2d8e4b1a77\22222222-2222-2222-2222-222222222222";

    private static CimInstance Connection(string port, Guid sw) => new(
        "Msvm_EthernetPortAllocationSettingData",
        new Dictionary<string, object?>
        {
            ["InstanceID"] = "c-" + port,
            ["Parent"] = @"\\.\root\virtualization\v2:Msvm_SyntheticEthernetPortSettingData.InstanceID=""" + port.Replace(@"\", @"\\") + @"""",
            ["HostResource"] = new string?[] { $@"\\.\root\virtualization\v2:Msvm_VirtualEthernetSwitch.CreationClassName=""Msvm_VirtualEthernetSwitch"",Name=""{sw:D}""" },
        });

    [Fact]
    public void AnotherPortsConnectionIsNotCountedAgainstThisPort()
    {
        NetworkLogic.RequireConnectedTo([Connection(PortA, Sw), Connection(PortB, Other)], PortA, Sw);
        NetworkLogic.RequireConnectedTo([Connection(PortB, Other), Connection(PortA, Sw)], PortA, Sw);
        var ex = Assert.Throws<HyperWardException>(() => NetworkLogic.RequireConnectedTo([Connection(PortB, Sw)], PortA, Sw));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
    }

    [Fact]
    public void TheRefusalSaysHowManySettingsItFoundAndWhichSwitchTheyNameInTheDashedForm()
    {
        var wrong = Assert.Throws<HyperWardException>(() => NetworkLogic.RequireConnectedTo([Connection(PortA, Other)], PortA, Sw));
        Assert.Contains("found 1 connection setting(s)", wrong.Message, StringComparison.Ordinal);
        Assert.Contains(Other.ToString("D"), wrong.Message, StringComparison.Ordinal);
        Assert.Contains(Sw.ToString("D"), wrong.Message, StringComparison.Ordinal);

        var none = Assert.Throws<HyperWardException>(() => NetworkLogic.RequireConnectedTo([], PortA, Sw));
        Assert.Contains("found 0 connection setting(s)", none.Message, StringComparison.Ordinal);
        Assert.Contains("not readable", none.Message, StringComparison.Ordinal);

        var two = Assert.Throws<HyperWardException>(() => NetworkLogic.RequireConnectedTo([Connection(PortA, Sw), Connection(PortA, Sw)], PortA, Sw));
        Assert.Contains("found 2 connection setting(s)", two.Message, StringComparison.Ordinal);
    }
}

/// <summary>The guest client reports no reason while it is open.</summary>
public sealed class Sweep7ClientTests
{
    [Fact]
    public void AClientThatIsOpenHasNoClosedReason()
    {
        var stream = new FakeAgentStream();
        using var client = GuestClient.FromStream(stream, TimeSpan.FromSeconds(30));
        Assert.False(client.IsClosed);
        Assert.Null(client.ClosedReason);
    }
}
