using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Broker.Client;
using HyperWard.Core;
using HyperWard.Wmi;
using NativeCim;
using Xunit;
using static HyperWard.Core.Tests.WmiStorageLogicTests;

namespace HyperWard.Core.Tests;

/// <summary>Ninth mutation sweep: the rules of the DVD drive operations and of the in-memory drives (docs/mutation-sweep.md).</summary>
public sealed class Sweep9DvdTests : IDisposable
{
    private static readonly Guid Gen1 = Guid.Parse("99999999-0000-0000-0000-000000000001");
    private static readonly Guid Gen2 = Guid.Parse("99999999-0000-0000-0000-000000000002");
    private static readonly Guid Other = Guid.Parse("99999999-0000-0000-0000-000000000003");

    private readonly string _root = TestTemp.NewPath("hw-sweep9-dvd");
    private readonly InMemoryBackend _backend = new(
    [
        new VmInfo(Gen1, "one", VmState.Off, 1, 0, 0),
        new VmInfo(Gen2, "two", VmState.Off, 2, 0, 0),
        new VmInfo(Other, "three", VmState.Off, 2, 0, 0),
    ]);

    private readonly Policy _policy;

    public Sweep9DvdTests()
    {
        Directory.CreateDirectory(_root);
        _policy = new Policy([Tier.Read, Tier.Provision], paths: PathPolicy.Parse(_root));
    }

    public void Dispose()
    {
        try
        {
            TestTemp.Delete(_root);
        }
        catch (IOException)
        {
        }
    }

    private static HyperWardException Refusal(Action act) => Assert.Throws<HyperWardException>(act);

    private static ErrorCode CodeOf(Action act) => Refusal(act).Code;

    private string Iso(string name = "a.iso")
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, [0]);
        return path;
    }

    private DvdDriveInfo Add(Guid vm, string? controller = null, int? location = null) =>
        DvdOperations.Add(_policy, _backend, vm, new AddDvdDriveRequest(controller, location));

    private sealed class Throwing(Exception error) : IIsoInspector
    {
        public void Inspect(string canonicalPath) => throw error;
    }

    [Fact]
    public void TheTierIsRefusedBeforeTheRequestIsLookedAt()
    {
        var read = new Policy([Tier.Read]);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DvdOperations.Add(read, _backend, Gen2, new AddDvdDriveRequest("sata"))));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DvdOperations.Insert(read, _backend, Gen2, null, new InsertIsoRequest("relative"))));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DvdOperations.Eject(read, _backend, Gen2, null)));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DvdOperations.Remove(read, _backend, Gen2, null)));
    }

    [Fact]
    public void TheIdeLimitWithNoControllerNamedIsOnlyForGeneration1AndOnlyAboveOne()
    {
        Assert.Equal(5, Add(Gen2, location: 5).Location);
        Assert.Equal(("ide", 1), (Add(Gen1, location: 1).Controller, 1));
        Assert.Equal(5, Add(Gen1, "scsi", 5).Location);
        var refused = Refusal(() => Add(Gen1, location: 2));
        Assert.Equal(ErrorCode.InvalidArgument, refused.Code);
        Assert.Contains("generation 1", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, -1)]
    [InlineData("ide", 2)]
    [InlineData("scsi", 64)]
    public void ASlotOutsideTheControllerIsInvalid(string? controller, int location) =>
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => Add(Gen1, controller, location)));

    [Fact]
    public void TheLastSlotOfAScsiControllerCanBeNamed() => Assert.Equal(63, Add(Gen2, "scsi", 63).Location);

    [Fact]
    public void ADriveIdIsAtMost300CharactersAndNotBlankAndHoldsNoControlCharacter()
    {
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => DvdOperations.Eject(_policy, _backend, Gen2, new string('x', 300))));
        foreach (var bad in new[] { new string('x', 301), "   ", "a\tb" })
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DvdOperations.Eject(_policy, _backend, Gen2, bad)));
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DvdOperations.Remove(_policy, _backend, Gen2, bad)));
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => DvdOperations.Insert(_policy, _backend, Gen2, bad, new InsertIsoRequest(Iso()))));
        }
    }

    [Fact]
    public void WhatTheInspectorThrowsDecidesTheCodeAndItsReasonIsGiven()
    {
        var drive = Add(Gen2).Id;
        var iso = Iso();
        HyperWardException Insert(Exception error) => Refusal(() => DvdOperations.Insert(_policy, _backend, Gen2, drive, new InsertIsoRequest(iso), new Throwing(error)));

        var format = Insert(new IsoFormatException("no volume here"));
        Assert.Equal(ErrorCode.InvalidArgument, format.Code);
        Assert.Contains("no volume here", format.Message, StringComparison.Ordinal);

        foreach (var error in new Exception[] { new InvalidOperationException("reader broke"), new HyperWardException(ErrorCode.Timeout, "reader broke") })
        {
            var other = Insert(error);
            Assert.Equal(ErrorCode.BackendFailure, other.Code);
            Assert.Contains("could not be inspected", other.Message, StringComparison.Ordinal);
            Assert.Contains("reader broke", other.Message, StringComparison.Ordinal);
        }

        Assert.Null(Assert.Single(_backend.ListDvdDrives(Gen2)).IsoPath);
    }

    [Fact]
    public void ADriveBelongsToItsVm()
    {
        var mine = Add(Gen2);
        var theirs = Add(Other);

        // Each VM has its own slots, and lists only its own drives.
        Assert.Equal((0, 0), (mine.Location, theirs.Location));
        Assert.Equal(mine.Id, Assert.Single(_backend.ListDvdDrives(Gen2)).Id);
        Assert.Equal(theirs.Id, Assert.Single(_backend.ListDvdDrives(Other)).Id);
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => _backend.InsertDvd(Gen2, theirs.Id, Iso())));
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => _backend.EjectDvd(Gen2, theirs.Id)));
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => _backend.RemoveDvdDrive(Gen2, theirs.Id)));
        Assert.Single(_backend.ListDvdDrives(Other));
    }

    [Fact]
    public void AnUnknownVmHasNoDriveListRatherThanAnEmptyOne() =>
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => _backend.ListDvdDrives(Guid.NewGuid())));

    [Fact]
    public void IdeAndScsiHaveTheirOwnSlotsAndTheirOwnIds()
    {
        var ide = Add(Gen1, "ide");
        var scsi = Add(Gen1, "scsi");
        Assert.Equal((0, 0), (ide.Location, scsi.Location));
        Assert.NotEqual(ide.Id, scsi.Id);
        _backend.RemoveDvdDrive(Gen1, scsi.Id);
        Assert.Equal("ide", Assert.Single(_backend.ListDvdDrives(Gen1)).Controller);
    }

    [Fact]
    public void ADvdDriveAvoidsTheSlotOfADisk()
    {
        _backend.AttachDisk(Gen2, new AttachDiskRequest(Path.Combine(_root, "d.vhdx"), new NewDisk(1)));
        Assert.Equal(1, Add(Gen2).Location);
    }

    [Fact]
    public void ADiskOnAnotherControllerDoesNotTakeADvdSlot()
    {
        _backend.AttachDisk(Gen1, new AttachDiskRequest(Path.Combine(_root, "s.vhdx"), new NewDisk(1), "scsi"));
        Assert.Equal(0, Add(Gen1, "ide").Location);
    }

    [Fact]
    public void AFullControllerIsSaidToBeFullAndATakenSlotIsNamed()
    {
        Add(Gen1);
        Add(Gen1);
        var full = Refusal(() => Add(Gen1));
        Assert.Equal(ErrorCode.InvalidState, full.Code);
        Assert.Equal("Every slot on the VM's ide controllers is taken.", full.Message);
        Assert.Equal("Slot 0 on ide is taken.", Refusal(() => Add(Gen1, "ide", 0)).Message);
    }

    [Fact]
    public void AScsiControllerHolds64Drives()
    {
        for (var i = 0; i < 64; i++)
        {
            Assert.Equal(i, Add(Gen2).Location);
        }

        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => Add(Gen2)));
    }

    [Fact]
    public void AnOccupiedDriveTakesNoOtherImage()
    {
        var drive = Add(Gen2).Id;
        _backend.InsertDvd(Gen2, drive, @"C:\a.iso");
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => _backend.InsertDvd(Gen2, drive, @"C:\b.iso")));
        Assert.Equal(@"C:\a.iso", Assert.Single(_backend.ListDvdDrives(Gen2)).IsoPath);
    }

    [Fact]
    public void APausedVmIsAsMuchNotOffAsARunningOne()
    {
        var drive = Add(Gen2).Id;
        var full = Add(Gen2).Id;
        _backend.InsertDvd(Gen2, full, @"C:\a.iso");
        _backend.SetPower(Gen2, PowerAction.Start);
        _backend.SetPower(Gen2, PowerAction.Pause);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => Add(Gen2)));
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => _backend.InsertDvd(Gen2, drive, @"C:\a.iso")));
        var refused = Refusal(() => _backend.EjectDvd(Gen2, full));
        Assert.Equal(ErrorCode.InvalidState, refused.Code);
        Assert.Equal("A DVD is ejected only from a VM that is Off, and this one is Paused.", refused.Message);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => _backend.RemoveDvdDrive(Gen2, drive)));
    }
}

/// <summary>Ninth mutation sweep: the isokit inspector's settings, arguments and reading of the answer.</summary>
public sealed class Sweep9IsoInspectorTests : IDisposable
{
    private static readonly string Stub = Path.Combine(AppContext.BaseDirectory, "hw-vhdstub.exe");
    private static readonly string Protected = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private readonly string _root = TestTemp.NewPath("hw-sweep9-iso");

    public Sweep9IsoInspectorTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            TestTemp.Delete(_root);
        }
        catch (IOException)
        {
        }
    }

    // The default timeout is long: these tests are about the answer, and a child can be slow to start on a loaded machine.
    private static CliIsoInspector Inspector(TimeSpan? timeout = null) =>
        new(Stub, new CliIsoInspectorOptions { RequireProtectedLocation = false, Timeout = timeout ?? TimeSpan.FromSeconds(60) });

    private string Image(string mode, string payload = "", string extension = ".iso")
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + extension);
        File.WriteAllBytes(path, [0]);
        File.WriteAllText(path + ".stub", mode + "\n" + payload);
        return path;
    }

    private static HyperWardException Refusal(Action act) => Assert.Throws<HyperWardException>(act);

    [Fact]
    public void TheDefaultLimitsAreTenSeconds64KiBAnd256MiBInAProtectedPlace()
    {
        var options = new CliIsoInspectorOptions();
        Assert.Equal(
            (TimeSpan.FromSeconds(10), 64 * 1024, 256L * 1024 * 1024, true),
            (options.Timeout, options.MaxOutputBytes, options.MaxProcessMemoryBytes, options.RequireProtectedLocation));
    }

    [Theory]
    [InlineData(100, true)]
    [InlineData(99, false)]
    [InlineData(300_000, true)]
    [InlineData(300_001, false)]
    public void TheTimeoutIsBetween100MillisecondsAndFiveMinutes(int milliseconds, bool accepted)
    {
        var error = Record.Exception(() => Inspector(TimeSpan.FromMilliseconds(milliseconds)));
        Assert.Equal(accepted, error is null);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(" ", true)]
    [InlineData("100", true)]
    [InlineData("99", false)]
    [InlineData("+500", false)]
    [InlineData(" 500", false)]
    public void TheTimeoutSettingIsAWholeNumberThatIsUsed(string? setting, bool usable)
    {
        var inspector = CliIsoInspector.FromSettings(Protected, setting);
        Assert.Equal(usable, inspector is CliIsoInspector);
    }

    [Fact]
    public void ThePathSettingIsTrimmed() => Assert.IsType<CliIsoInspector>(CliIsoInspector.FromSettings("  " + Protected + "  "));

    [Fact]
    public void AnUnusableSettingSaysWhy()
    {
        var error = Refusal(() => CliIsoInspector.FromSettings(@"relative\isokit.exe").Inspect(Image("json")));
        Assert.StartsWith("The configured ISO inspector is unusable: ", error.Message, StringComparison.Ordinal);
        Assert.Contains("absolute", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void APathThatIsNotAbsoluteOrHoldsAControlCharacterNeverReachesTheProgram()
    {
        var inspector = Inspector();
        Assert.Throws<IsoFormatException>(() => inspector.Inspect("relative.iso"));
        Assert.Throws<IsoFormatException>(() => inspector.Inspect(""));
        Assert.Throws<IsoFormatException>(() => inspector.Inspect(Path.Combine(_root, "a\nb.iso")));

        // DEL is a legal file name character, so only the check keeps this one from the program.
        Assert.Throws<IsoFormatException>(() => inspector.Inspect(Image("json", "volume space: 1 blocks", "\u007f.iso")));
    }

    [Theory]
    [InlineData("json", "volume space: 1 blocks")]
    [InlineData("crlf", "volume space:   200 blocks")]
    [InlineData("nonl", "volume id: x\nvolume space: 7 blocks")]
    public void ALineDescribingTheVolumeSpaceIsAnAcceptance(string mode, string payload) => Inspector().Inspect(Image(mode, payload));

    [Theory]
    [InlineData("volume id: volume space: 1 blocks")]
    [InlineData("volume space: 1 blocks and more")]
    [InlineData("volume space:  blocks")]
    [InlineData("VOLUME SPACE: 1 BLOCKS")]
    public void AnythingElseThatExitsZeroIsNotAnAcceptance(string payload) =>
        Assert.Equal(ErrorCode.BackendFailure, Refusal(() => Inspector().Inspect(Image("json", payload))).Code);

    [Fact]
    public void AFailureNamesTheExitCode() =>
        Assert.Contains("exit code 7", Refusal(() => Inspector().Inspect(Image("exit:7"))).Message, StringComparison.Ordinal);

    [Fact]
    public void OutputBeyondTheLimitStopsTheProgram() =>
        Assert.Contains("exceeded its limit", Refusal(() => Inspector().Inspect(Image("flood"))).Message, StringComparison.Ordinal);

    [Fact]
    public void AnAnswerJustOverTheOutputLimitIsNotReadEvenWhenItDescribesAVolume() =>
        Assert.Contains(
            "exceeded its limit",
            Refusal(() => Inspector().Inspect(Image("json", new string('a', 70_000) + "\nvolume space: 1 blocks"))).Message,
            StringComparison.Ordinal);

    [Fact]
    public void TheProgramRunsInAScratchDirectoryOfItsOwnKind()
    {
        var seen = Path.Combine(_root, "seen.txt");
        Inspector().Inspect(Image("probe", seen + "\nvolume space: 1 blocks"));
        Assert.Contains("hw-isokit-", File.ReadAllText(seen), StringComparison.Ordinal);
    }

    [Fact]
    public void TheProgramMayNotStartAnother()
    {
        var pidFile = Path.Combine(_root, "child.pid");
        var error = Refusal(() => Inspector().Inspect(Image("leak", pidFile + "\nvolume space: 1 blocks")));

        // The second process is refused by the job, so the stand-in fails; it does not leave a child holding its output.
        Assert.Equal(ErrorCode.BackendFailure, error.Code);
        Assert.DoesNotContain("output open", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(pidFile));
    }
}

/// <summary>The environment variables are the process's, so the tests that set them run alone.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class Sweep9EnvironmentCollection
{
    public const string Name = "sweep9-environment";
}

[Collection(Sweep9EnvironmentCollection.Name)]
public sealed class Sweep9IsoSettingsTests
{
    private static readonly string Protected = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static void With(string? exe, string? timeout, Action act)
    {
        var (oldExe, oldTimeout) = (
            Environment.GetEnvironmentVariable(CliIsoInspectorOptions.ExeVariable), Environment.GetEnvironmentVariable(CliIsoInspectorOptions.TimeoutVariable));
        try
        {
            Environment.SetEnvironmentVariable(CliIsoInspectorOptions.ExeVariable, exe);
            Environment.SetEnvironmentVariable(CliIsoInspectorOptions.TimeoutVariable, timeout);
            act();
        }
        finally
        {
            Environment.SetEnvironmentVariable(CliIsoInspectorOptions.ExeVariable, oldExe);
            Environment.SetEnvironmentVariable(CliIsoInspectorOptions.TimeoutVariable, oldTimeout);
        }
    }

    private static BrokerConfig Config(string members) =>
        BrokerConfig.Parse($$"""{{{members}}"callers":[{"sid":"S-1-5-18","tiers":["read"]}]}""");

    private static string Member(string name, string value) => $"\"{name}\":\"{value.Replace("\\", "\\\\")}\",";

    [Fact]
    public void TheEnvironmentNamesTheInspectorAndItsTimeout()
    {
        With(null, null, () => Assert.IsType<NoIsoInspector>(CliIsoInspector.FromEnvironment()));
        With(Protected, null, () => Assert.IsType<CliIsoInspector>(CliIsoInspector.FromEnvironment()));
        With(Protected, "99", () => Assert.IsNotType<CliIsoInspector>(CliIsoInspector.FromEnvironment()));
    }

    [Fact]
    public void AConfigWithoutOrWithABlankPathTakesTheEnvironment()
    {
        With(Protected, null, () =>
        {
            Assert.IsType<CliIsoInspector>(Config("").CreateIsoInspector());
            Assert.IsType<CliIsoInspector>(Config(Member("isokit_cli", "  ")).CreateIsoInspector());
        });
    }

    [Fact]
    public void TheConfigTimeoutComesBeforeTheEnvironmentsAndTheEnvironmentsFillsIn()
    {
        var path = Member("isokit_cli", Protected);
        With(null, "99", () =>
        {
            Assert.IsNotType<CliIsoInspector>(Config(path).CreateIsoInspector());
            Assert.IsType<CliIsoInspector>(Config(path + "\"isokit_cli_timeout_ms\":500,").CreateIsoInspector());
        });
        With(null, null, () => Assert.IsNotType<CliIsoInspector>(Config(path + "\"isokit_cli_timeout_ms\":99,").CreateIsoInspector()));
    }
}

/// <summary>Ninth mutation sweep: the broker's DVD operations and the typed client's preconditions.</summary>
public sealed class Sweep9BrokerTests : IDisposable
{
    private static readonly string MySid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
    private static readonly Guid Vm = Guid.Parse("99999999-0000-0000-0000-00000000000a");

    private readonly string _dir = TestTemp.NewPath("hw-sweep9-broker");
    private readonly InMemoryBackend _backend = new([new VmInfo(Vm, "vm", VmState.Off, 2, 512, 1)]);

    public Sweep9BrokerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            TestTemp.Delete(_dir);
        }
        catch (IOException)
        {
        }
    }

    public static TheoryData<string> DvdChanges => new() { "add_vm_dvd_drive", "insert_vm_dvd", "eject_vm_dvd", "remove_vm_dvd_drive" };

    private Policy Provision => new([Tier.Read, Tier.Provision], paths: PathPolicy.Parse(_dir));

    private static BrokerServer.Caller Caller(Policy policy) => new("DOM\\agent", [MySid, "S-1-5-32-545"], policy);

    private BrokerServer Server(AuditLog? log = null) => new("unused", _backend, new BrokerConfig([]), auditLog: log);

    private static JsonObject Parse(string reply) => (JsonObject)JsonNode.Parse(reply)!;

    private static List<JsonObject> Records(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!).ToList();
    }

    [Theory]
    [MemberData(nameof(DvdChanges))]
    public void ARefusedCallerLearnsNothingAboutTheShapeOfADvdRequest(string op)
    {
        var reply = Parse(Server().Handle(Caller(Policy.ReadOnly), $$"""{"op":"{{op}}","vm":"{{Vm}}","drive":5,"expect_state":"Running"}"""));
        Assert.Equal((int)ErrorCode.PolicyDenied, (int)reply["code"]!);
    }

    [Theory]
    [MemberData(nameof(DvdChanges))]
    public void TheExpectedStateIsCheckedBeforeTheRestOfADvdRequest(string op)
    {
        var reply = Parse(Server().Handle(Caller(Provision), $$"""{"op":"{{op}}","vm":"{{Vm}}","drive":"d","expect_state":"Running"}"""));
        Assert.Equal((int)ErrorCode.InvalidState, (int)reply["code"]!);
    }

    [Theory]
    [InlineData("add_vm_dvd_drive", "the DVD drive to add")]
    [InlineData("insert_vm_dvd", "the ISO to insert")]
    public void ADvdRequestWithoutItsBodyIsRefusedAndSaysWhatIsMissing(string op, string what)
    {
        var reply = Parse(Server().Handle(Caller(Provision), $$"""{"op":"{{op}}","vm":"{{Vm}}","drive":"d"}"""));
        Assert.Equal((int)ErrorCode.InvalidArgument, (int)reply["code"]!);
        Assert.Contains(what, (string)reply["error"]!, StringComparison.Ordinal);
        Assert.Empty(_backend.ListDvdDrives(Vm));
    }

    [Theory]
    [MemberData(nameof(DvdChanges))]
    public void ADvdChangeIsWrittenDownBeforeItRunsWithItsOpAndDrive(string op)
    {
        var path = Path.Combine(_dir, op + ".jsonl");
        using var log = new AuditLog(path);
        Server(log).Handle(Caller(Provision), $$"""{"op":"{{op}}","vm":"{{Vm}}","drive":"Microsoft:drive-7","request":{} }""");
        var records = Records(path);
        Assert.Equal("started", (string)records[0]["phase"]!);
        Assert.Equal(op, (string)records[0]["op"]!);
        Assert.Contains("Microsoft:drive-7", records[0].ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheDriveListIsAKnownReadOp()
    {
        var path = Path.Combine(_dir, "list.jsonl");
        using var log = new AuditLog(path);
        Server(log).Handle(Caller(Provision), $$"""{"op":"list_vm_dvd_drives","vm":"{{Vm}}"}""");
        var record = Assert.Single(Records(path));
        Assert.Equal(("outcome", "list_vm_dvd_drives"), ((string)record["phase"]!, (string)record["op"]!));
    }

    [Fact]
    public void RemovingADriveAnswersWithTheVmAndTheDrive()
    {
        var drive = _backend.AddDvdDrive(Vm, new AddDvdDriveRequest());
        var request = new JsonObject { ["op"] = "remove_vm_dvd_drive", ["vm"] = Vm.ToString(), ["drive"] = drive.Id };
        var result = Parse(Server().Handle(Caller(Provision), request.ToJsonString()))["result"]!;
        Assert.Equal((Vm.ToString(), drive.Id), ((string)result["vm"]!, (string)result["drive"]!));
    }

    [Theory]
    [MemberData(nameof(DvdChanges))]
    public void EachDvdChangeCanBeHeldForAnOperatorAndTheSummaryNamesTheVm(string op)
    {
        using var log = new AuditLog(Path.Combine(_dir, op + ".approval.jsonl"));
        var config = BrokerConfig.Parse($$"""{"callers":[{"sid":"{{MySid}}","tiers":["read","provision"],"approval":["{{op}}"]}]}""");
        var server = new BrokerServer("unused", _backend, config, auditLog: log);
        var reply = Parse(server.Handle(Caller(Provision), $$"""{"op":"{{op}}","vm":"{{Vm}}","drive":"d","request":{"path":"C:\\a.iso"} }"""));
        Assert.Equal((int)ErrorCode.ApprovalRequired, (int)reply["code"]!);
        Assert.Contains(Vm.ToString(), (string)reply["summary"]!, StringComparison.Ordinal);
        Assert.Empty(_backend.ListDvdDrives(Vm));
    }

    private async Task WithClient(Func<BrokerClient, Task> act, IVhdInspector? vhd = null)
    {
        var pipe = "hw-sweep9-" + Guid.NewGuid().ToString("N");
        var config = new BrokerConfig([(MySid, new Policy([Tier.Read, Tier.Operate, Tier.Provision, Tier.Destructive], paths: PathPolicy.Parse(_dir)))]);
        using var stop = new CancellationTokenSource();
        var server = new BrokerServer(pipe, _backend, config, vhdInspector: vhd);
        var running = Task.Run(() => server.RunAsync(stop.Token));
        try
        {
            using var client = BrokerClient.Connect(pipe);
            await act(client);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAny(running, Task.Delay(2000));
        }
    }

    private static async Task Refused(Func<Task> call) =>
        Assert.Equal(ErrorCode.InvalidState, (await Assert.ThrowsAsync<BrokerException>(call)).Code);

    private sealed class AnyVhd : IVhdInspector
    {
        public VhdInfo Inspect(string canonicalPath) => throw new InvalidOperationException();
    }

    [Fact]
    public Task ABrokerWithAVhdInspectorOnlyDoesNotClaimAnIsoInspector() =>
        WithClient(
            async client =>
            {
                var who = await client.WhoAmIAsync();
                Assert.True(who.VhdInspector);
                Assert.False(who.IsoInspector);
            },
            new AnyVhd());

    [Fact]
    public Task EveryDvdChangeOfTheClientCarriesItsExpectedState() =>
        WithClient(async client =>
        {
            var iso = Path.Combine(_dir, "a.iso");
            File.WriteAllBytes(iso, [0]);
            await Refused(() => client.AddVmDvdDriveAsync(Vm, new AddDvdDriveRequest(), VmState.Running));
            var drive = await client.AddVmDvdDriveAsync(Vm, new AddDvdDriveRequest(), VmState.Off);
            await Refused(() => client.InsertVmDvdAsync(Vm, drive.Id, new InsertIsoRequest(iso), VmState.Running));
            await client.InsertVmDvdAsync(Vm, drive.Id, new InsertIsoRequest(iso));
            await Refused(() => client.EjectVmDvdAsync(Vm, drive.Id, VmState.Running));
            await Refused(() => client.RemoveVmDvdDriveAsync(Vm, drive.Id, VmState.Running));
            Assert.Equal(iso, Assert.Single(await client.ListVmDvdDrivesAsync(Vm)).IsoPath);
        });

    [Fact]
    public Task TheOtherClientChangesCarryTheirExpectedStateToo() =>
        WithClient(async client =>
        {
            var nic = await client.AddVmNicAsync(Vm, new AddNicRequest(), VmState.Off);
            await Refused(() => client.ConnectVmNicAsync(Vm, nic.Id, null, VmState.Running));
            await Refused(() => client.RemoveVmNicAsync(Vm, nic.Id, VmState.Running));
            await Refused(() => client.AddVmNicAsync(Vm, new AddNicRequest(), VmState.Running));
            await Refused(() => client.AttachVmDiskAsync(Vm, new AttachDiskRequest(Path.Combine(_dir, "d.vhdx"), new NewDisk(1)), VmState.Running));
            var disk = await client.AttachVmDiskAsync(Vm, new AttachDiskRequest(Path.Combine(_dir, "d.vhdx"), new NewDisk(1)), VmState.Off);
            await Refused(() => client.DetachVmDiskAsync(Vm, disk.Id!, VmState.Running));
            await Refused(() => client.VmPowerAsync(Vm, PowerAction.Start, VmState.Running));
            await Refused(() => client.ModifyVmAsync(Vm, new VmPatch(Processors: 2), VmState.Running));
            await Refused(() => client.ExportVmAsync(Vm, new ExportRequest(Path.Combine(_dir, "out")), VmState.Running));
            await Refused(() => client.DeleteVmAsync(Vm, "vm", VmState.Running));

            var switchId = _backend.CreateSwitch(new CreateSwitchRequest("lan", "private")).Id;
            await client.ConnectVmNicAsync(Vm, nic.Id, switchId, VmState.Off);
            Assert.Equal(switchId, Assert.Single(await client.ListVmNicsAsync(Vm)).SwitchId);
            await client.ConnectVmNicAsync(Vm, nic.Id, null, VmState.Off);
            Assert.Null(Assert.Single(await client.ListVmNicsAsync(Vm)).SwitchId);
            await client.DetachVmDiskAsync(Vm, disk.Id!, VmState.Off);
            await client.RemoveVmNicAsync(Vm, nic.Id, VmState.Off);
            Assert.Empty(await client.ListVmDisksAsync(Vm));
            Assert.Empty(await client.ListVmNicsAsync(Vm));
        });

    [Fact]
    public Task CancellingAnAwaitedEventReadEndsTheRead() =>
        WithClient(async client =>
        {
            await client.SubscribeAsync();
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var read = client.ReadEventAsync(cancel.Token);
            var first = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(read, first);
            await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                // A first state report may arrive before the cancellation; the reads after it end with it.
                await read;
                while (await client.ReadEventAsync(cancel.Token) is not null)
                {
                }
            });
        });
}

/// <summary>Ninth mutation sweep: the host-free decisions of the WMI backend added since the eighth sweep.</summary>
public sealed class Sweep9WmiTests
{
    private static readonly Guid VmId = Guid.Parse("99999999-0000-0000-0000-00000000000b");

    private static CimInstance Dvd(string? id, string? controller, string slot, string subType = StorageLogic.DvdDriveSubType) =>
        Row(
            "Msvm_ResourceAllocationSettingData",
            ("InstanceID", id),
            ("ResourceType", (ushort)16),
            ("ResourceSubType", subType),
            ("Parent", controller is null ? null : PathOf("Msvm_ResourceAllocationSettingData", controller)),
            ("AddressOnParent", slot));

    private static CimInstance Media(string driveId, string? path, string subType = StorageLogic.DvdMediaSubType) =>
        Row(
            "Msvm_StorageAllocationSettingData",
            ("InstanceID", "media-" + driveId),
            ("ResourceType", (ushort)31),
            ("ResourceSubType", subType),
            ("Parent", PathOf("Msvm_ResourceAllocationSettingData", driveId)),
            ("HostResource", new string?[] { path }));

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    [Fact]
    public void TheSubTypesOfADvdDriveAndItsImageAreMatchedInAnyCase()
    {
        var settings = new[]
        {
            Dvd("d0", "c0", "0", StorageLogic.DvdDriveSubType.ToUpperInvariant()), Media("d0", @"C:\a.iso", StorageLogic.DvdMediaSubType.ToUpperInvariant()),
        };
        Assert.Equal(@"C:\a.iso", Assert.Single(StorageLogic.MapDvdDrives(settings, [Controller("c0", 6)], VmId)).IsoPath);
    }

    [Fact]
    public void ADriveListHoldsNoDiskDrivesAndNoDriveWithoutAnIdAndSaysWhereEachOneIs()
    {
        var settings = new[] { Drive("hd", "c0", "0"), Dvd(null, "c0", "1"), Dvd("d2", "c0", "2"), Dvd("d3", "gone", "3") };
        var drives = StorageLogic.MapDvdDrives(settings, [Controller("c0", 5)], VmId);
        Assert.Equal([("d2", "ide", 2), ("d3", null, 3)], drives.Select(d => (d.Id, d.Controller, d.Location!.Value)));
    }

    [Fact]
    public void OnlyAnImageSettingWithAPathFillsADrive()
    {
        var settings = new[] { Dvd("d0", "c0", "0"), Media("d0", @"C:\x.vhdx", StorageLogic.DiskSubType), Dvd("d1", "c0", "1"), Media("d1", "") };
        Assert.All(StorageLogic.MapDvdDrives(settings, [Controller("c0", 6)], VmId), d => Assert.Null(d.IsoPath));
        Assert.Null(StorageLogic.PlanDvd(VmState.Off, VmId, "d0", settings, [Controller("c0", 6)], "x").Media);
    }

    [Fact]
    public void ADriveIsFoundByItsIdInAnyCase()
    {
        var settings = new[] { Dvd("Microsoft:ABC", "c0", "0") };
        Assert.Equal("Microsoft:ABC", StorageLogic.PlanDvd(VmState.Off, VmId, "microsoft:abc", settings, [Controller("c0", 6)], "x").Info.Id);
    }

    [Fact]
    public void ADiskFindsItsDriveInEitherList()
    {
        var disk = Disk("disk", "drive", [@"C:\a.vhdx"]);
        var controller = Controller("c0", 6);
        var drive = Drive("drive", "c0", "3");
        foreach (var (storage, resources) in new[] { (new[] { disk }, new[] { controller, drive }), (new[] { disk, drive }, new[] { controller }) })
        {
            var listed = Assert.Single(StorageLogic.MapDisks(storage, resources, VmId));
            Assert.Equal(("scsi", 3), (listed.Controller, listed.Location!.Value));
            Assert.Same(drive, StorageLogic.PlanDetach(VmState.Off, VmId, "disk", storage, resources).Drive);
        }
    }

    [Fact]
    public void WhatSitsOnAControllerIncludesDvdDrivesInEitherList()
    {
        var controller = Controller("c0", 6);
        var dvd = Dvd("d0", "c0", "0");
        var media = Media("d0", @"C:\a.iso");
        Assert.Equal([media, dvd], StorageLogic.ContentsOf(controller, [controller, dvd], [media]));
        Assert.Equal([media, dvd], StorageLogic.ContentsOf(controller, [controller], [media, dvd]));
    }

    [Fact]
    public void ATakenSlotIsSeenWhicheverListHoldsTheDrive()
    {
        var controller = Controller("c0", 6);
        foreach (var drive in new[] { Drive("hd", "c0", "0"), Dvd("d0", "c0", "0") })
        {
            Assert.Equal(1, StorageLogic.PlanAddDvd(VmState.Off, 2, new AddDvdDriveRequest(), [drive], [controller]).Location);
            Assert.Equal(1, StorageLogic.PlanAddDvd(VmState.Off, 2, new AddDvdDriveRequest(), [], [controller, drive]).Location);
        }
    }

    [Fact]
    public void ADvdDriveGoesOnIdeOnGeneration1AndOnTheSlotAsked()
    {
        CimInstance[] controllers = [Controller("i0", 5), Controller("s0", 6)];
        var byDefault = StorageLogic.PlanAddDvd(VmState.Off, 1, new AddDvdDriveRequest(), [], controllers);
        Assert.Equal(("ide", 0), (byDefault.Kind, byDefault.Location));
        var asked = StorageLogic.PlanAddDvd(VmState.Off, 2, new AddDvdDriveRequest("scsi", 9), [], controllers);
        Assert.Equal(("scsi", 9), (asked.Kind, asked.Location));
        var refused = Assert.Throws<HyperWardException>(() => StorageLogic.PlanAddDvd(VmState.Off, 2, new AddDvdDriveRequest("sata"), [], controllers));
        Assert.Equal((ErrorCode.InvalidArgument, "The controller is \"scsi\" or \"ide\"."), (refused.Code, refused.Message));
    }

    // ---- Adapter connections ----

    private static readonly Guid Sw = Guid.Parse("99999999-1111-2222-3333-444444444444");
    private const string PortId = "Microsoft:vm\\port";

    private static readonly CimInstance Port = Row("Msvm_SyntheticEthernetPortSettingData", ("InstanceID", PortId), ("ElementName", "net"), ("Address", null));

    private static CimInstance Connection(ushort? state) =>
        Row(
            "Msvm_EthernetPortAllocationSettingData",
            ("InstanceID", "connection"),
            ("Parent", PathOf("Msvm_SyntheticEthernetPortSettingData", PortId)),
            ("EnabledState", state),
            ("HostResource", new string?[] { $"\\\\HOST\\root\\virtualization\\v2:Msvm_VirtualEthernetSwitch.Name=\"{Sw}\"" }));

    [Fact]
    public void AnEnabledOrUnstatedConnectionIsOnItsSwitch()
    {
        Assert.Equal(Sw, NetworkLogic.ConnectedSwitchOf(Connection(null)));
        Assert.Equal(Sw, NetworkLogic.ConnectedSwitchOf(Connection(5)));
        Assert.Equal(Sw, NetworkLogic.MapNic(Port, PortId, VmId, [Connection(2)]).SwitchId);
    }

    [Fact]
    public void ADisabledConnectionIsNoConnectionToTheListTheConnectAndTheReadBack()
    {
        CimInstance[] disabled = [Connection(3)];
        Assert.Null(NetworkLogic.MapNic(Port, PortId, VmId, disabled).SwitchId);
        Assert.False(NetworkLogic.PlanConnect(VmState.Off, VmId, PortId, Sw, [Port], disabled, _ => true).NoChange);
        Assert.True(NetworkLogic.PlanConnect(VmState.Off, VmId, PortId, null, [Port], disabled, _ => true).NoChange);
        Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => NetworkLogic.RequireConnectedTo(disabled, PortId, Sw)));
        NetworkLogic.RequireConnectedTo([Connection(2)], PortId, Sw);
    }

    [Fact]
    public void TheGuestConfigurationQueryEscapesAQuoteInAnId() =>
        Assert.StartsWith(
            "ASSOCIATORS OF {Msvm_SyntheticEthernetPortSettingData.InstanceID=\"a\\\"b\\\\c\"}",
            NetworkLogic.GuestConfigurationQuery(Port, "a\"b\\c"),
            StringComparison.Ordinal);

    // ---- Switch type, thumbnail, differencing disk, key protector command ----

    [Fact]
    public void ASwitchPortIsFoundByItsIdInAnyCaseAndOneOfUnknownKindLeavesTheTypeUnknown()
    {
        var host = "\\\\.\\root\\virtualization\\v2:Msvm_ComputerSystem.Name=\"x\"";
        CimInstance Own(string? path) =>
            Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", $"microsoft:{Sw.ToString().ToUpperInvariant()}\\{Guid.NewGuid()}"), ("HostResource", new string?[] { path }));
        Assert.Equal("internal", SwitchLogic.TypeOf(Sw, [Own(host)], [Sw]));
        Assert.Null(SwitchLogic.TypeOf(Sw, [Own(host), Own(null)], [Sw]));
    }

    [Fact]
    public void AThumbnailIsOnlyStrippedWhenItIsExactlyFourBytesLongerThanTheImage()
    {
        byte[] shorter = [0, 0, 0, 6, 1, 2];
        byte[] longer = [0, 0, 0, 10, 1, 2, 3, 4, 5, 6];
        Assert.Same(shorter, WmiBackend.PixelsOf(shorter, 2, 1));
        Assert.Same(longer, WmiBackend.PixelsOf(longer, 2, 1));
    }

    [Fact]
    public void ADifferencingDiskIsMadeWithA32MiBBlockSize() =>
        Assert.Contains(
            "<PROPERTY NAME=\"BlockSize\" TYPE=\"uint32\"><VALUE>33554432</VALUE></PROPERTY>",
            WmiBackend.DifferencingXml(@"C:\c.vhdx", @"C:\p.vhdx"),
            StringComparison.Ordinal);

    [Fact]
    public void TheKeyProtectorCommandNamesTheVmAndStopsOnAnError() =>
        Assert.Equal("$ErrorActionPreference = 'Stop'; Set-VMKeyProtector -VMName 'my vm' -NewLocalKeyProtector", TpmKeyProtector.KeyProtectorCommand("my vm"));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a\"b")]
    [InlineData("a'b")]
    [InlineData("a\nb")]
    [InlineData("a\rb")]
    [InlineData("a\0b")]
    public void AVmNameThatCannotBeQuotedMakesNoCommand(string name) =>
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => TpmKeyProtector.KeyProtectorCommand(name)));
}

/// <summary>Ninth mutation sweep: definition file extensions and the guest-reported addresses.</summary>
public sealed class Sweep9CoreTests : IDisposable
{
    private readonly string _root = TestTemp.NewPath("hw-sweep9-core");

    public Sweep9CoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            TestTemp.Delete(_root);
        }
        catch (IOException)
        {
        }
    }

    private VmInfo Import(string name)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, "<x/>");
        var backend = new InMemoryBackend([]) { PlannedMemoryMb = 512, PlannedProcessors = 1 };
        return TransferOperations.Import(new Policy([Tier.Provision], paths: PathPolicy.Parse(_root)), backend, new ImportRequest(path));
    }

    [Theory]
    [InlineData("a.vmcx")]
    [InlineData("b.VMCX")]
    [InlineData("c.xml")]
    [InlineData("d.XML")]
    [InlineData("e.exp")]
    public void TheThreeDefinitionExtensionsAreTakenInAnyCase(string name) => Assert.NotNull(Import(name));

    [Theory]
    [InlineData("a.vmrs")]
    [InlineData("avmcx")]
    public void AnyOtherNameIsRefusedAndTheRefusalListsTheThree(string name)
    {
        var refused = Assert.Throws<HyperWardException>(() => Import(name));
        Assert.Equal(ErrorCode.InvalidArgument, refused.Code);
        Assert.Equal("A definition file ends in .vmcx, .xml or .exp.", refused.Message);
    }

    [Fact]
    public void SixteenAddressesAreKeptAndTheFirst256ReportsAreLookedAt()
    {
        var many = Enumerable.Range(1, 30).Select(i => $"10.0.0.{i}").ToList();
        Assert.Equal(many.Take(16), GuestAddresses.Filter(many));
        var junk = Enumerable.Repeat("junk", 255).ToList();
        Assert.Equal(["10.0.0.1"], GuestAddresses.Filter([.. junk, "10.0.0.1"]));
        Assert.Empty(GuestAddresses.Filter([.. junk, "junk", "10.0.0.1"]));
    }

    [Fact]
    public void AReportOfMoreThan64CharactersIsNotRead()
    {
        var zoned = "fe80::1%" + new string('7', 56);
        Assert.Equal(64, zoned.Length);
        Assert.Equal(["fe80::1"], GuestAddresses.Filter([zoned]));
        Assert.Empty(GuestAddresses.Filter([zoned + "7"]));
    }

    [Theory]
    [InlineData("10.1.2.3", "10.1.2.3")]
    [InlineData("223.255.255.254", "223.255.255.254")]
    [InlineData("2001:DB8::1", "2001:db8::1")]
    [InlineData("::ffff:10.0.0.1", "10.0.0.1")]
    [InlineData("fe80::1%12", "fe80::1")]
    public void AUsableAddressComesOutInCanonicalForm(string reported, string kept) => Assert.Equal([kept], GuestAddresses.Filter([reported]));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("1")]
    [InlineData("10.1")]
    [InlineData("0x7f.0.0.2")]
    [InlineData("10.0.0.1%3")]
    [InlineData("[2001:db8::1]")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("0.1.2.3")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("ff02::1")]
    public void AnUnusableOrOddlyWrittenAddressIsDropped(string? reported) => Assert.Empty(GuestAddresses.Filter([reported]));

    [Fact]
    public void ARepeatedAddressIsKeptOnce() => Assert.Equal(["2001:db8::1"], GuestAddresses.Filter(["2001:db8::1", "2001:DB8:0::1"]));

    [Fact]
    public void AnAdapterWithNoAddressListHasAnEmptyOne() =>
        Assert.Empty((new NicInfo("n", Guid.Empty, "net", null, null) with { IpAddresses = null! }).IpAddresses);

    [Fact]
    public void TheCoreFiltersWhateverTheBackendListsAndOnlyARunningVmIsAsked()
    {
        var vm = Guid.NewGuid();
        var backend = new InMemoryBackend([new VmInfo(vm, "vm", VmState.Off, 2, 512, 1)]);
        var nic = backend.AddNic(vm, new AddNicRequest());
        var policy = new Policy([Tier.Read]);
        backend.ReportGuestAddresses(vm, nic.Id, "junk", "10.0.0.9");
        Assert.Empty(Assert.Single(NetworkOperations.ListNics(policy, backend, vm)).IpAddresses);
        backend.SetPower(vm, PowerAction.Start);
        Assert.Equal(["10.0.0.9"], Assert.Single(NetworkOperations.ListNics(policy, backend, vm)).IpAddresses);
        backend.SetPower(vm, PowerAction.Pause);
        Assert.Empty(Assert.Single(NetworkOperations.ListNics(policy, backend, vm)).IpAddresses);
        Assert.Equal(ErrorCode.NotFound, Assert.Throws<HyperWardException>(() => backend.ReportGuestAddresses(vm, "no-such", "10.0.0.9")).Code);
    }

    [Fact]
    public void ARunningVmsUnconnectedAdapterReportsNothingByItself()
    {
        var vm = Guid.NewGuid();
        var backend = new InMemoryBackend([new VmInfo(vm, "vm", VmState.Off, 2, 512, 1)]);
        backend.AddNic(vm, new AddNicRequest());
        backend.SetPower(vm, PowerAction.Start);
        Assert.Empty(Assert.Single(backend.ListNics(vm)).IpAddresses);
    }
}
