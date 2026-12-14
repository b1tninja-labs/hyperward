using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// Findings of the whole-broker review of 2026-12-04 (broker, policy core, event hub, config): each test was written to fail against
/// the code as it stood and passes with the fix.
/// </summary>
[Collection(Sweep3Serial.Name)]
public sealed class WholeBrokerReviewTests
{
    private static readonly string MySid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
    private static readonly Policy Everything = Policy.Parse("read,operate,provision,destructive,guest-exec", null);

    private static BrokerServer.Caller Me(Policy policy) => new("DOM\\me", [MySid], policy);

    private static JsonObject Parse(string reply) => JsonNode.Parse(reply)!.AsObject();

    private static ErrorCode Code(string reply)
    {
        var node = Parse(reply);
        Assert.False((bool)node["ok"]!, reply);
        return (ErrorCode)(int)node["code"]!;
    }

    // ---- config: a blank vms entry must not mean "any VM" ----

    [Theory]
    [InlineData("""[""]""")]
    [InlineData("""[" "]""")]
    [InlineData("""["00000000-0000-0000-0000-00000000000a", ""]""")]
    public void ABlankEntryInTheVmsListIsRefusedNotReadAsAnyVm(string vms)
    {
        var json = $$"""{"callers":[{"sid":"{{MySid}}","tiers":["read","operate"],"vms":{{vms}}}]}""";
        var ex = Assert.Throws<HyperWardException>(() => BrokerConfig.Parse(json));
        Assert.Equal(ErrorCode.InvalidArgument, ex.Code);
    }

    // ---- the tier is checked before anything about the request's shape, and before the VM lock ----

    public static TheoryData<string> ShapeFirstRequests
    {
        get
        {
            var vm = "00000000-0000-0000-0000-00000000000a";
            return new TheoryData<string>
            {
                $$"""{"op":"vm_power","vm":"{{vm}}","action":"nonsense"}""",
                $$"""{"op":"create_checkpoint","vm":"{{vm}}","name":"{{new string('x', 101)}}"}""",
                $$"""{"op":"apply_checkpoint","vm":"{{vm}}"}""",
                $$"""{"op":"delete_checkpoint","vm":"{{vm}}","checkpoint":"not-a-guid"}""",
                $$"""{"op":"get_thumbnail","vm":"{{vm}}","width":"wide"}""",
            };
        }
    }

    [Theory]
    [MemberData(nameof(ShapeFirstRequests))]
    public void ACallerWithoutTheTierLearnsNothingAboutTheShapeOfTheseRequests(string line)
    {
        var vm = Guid.Parse("00000000-0000-0000-0000-00000000000a");
        var server = new BrokerServer("unused", new InMemoryBackend([new VmInfo(vm, "vm", VmState.Off, 2, 512, 1)]), new BrokerConfig([]));
        var policy = line.Contains("get_thumbnail", StringComparison.Ordinal) ? new Policy([]) : Policy.ReadOnly;
        Assert.Equal(ErrorCode.PolicyDenied, Code(server.Handle(Me(policy), line)));
    }

    [Fact]
    public async Task ACallerWithoutTheTierDoesNotWaitBehindAnotherCallersLongOperationOnTheVm()
    {
        var vm = Guid.NewGuid();
        var (backend, proxy) = CountingProxy.Wrap(new InMemoryBackend([new VmInfo(vm, "vm", VmState.Off, 2, 512, 1)]));
        using var release = new ManualResetEventSlim();
        proxy.SetPowerRelease = release;
        var server = new BrokerServer("unused", backend, new BrokerConfig([]));
        var line = $$"""{"op":"vm_power","vm":"{{vm}}","action":"start"}""";

        var slow = Task.Run(() => server.Handle(Me(Everything), line));
        Assert.True(proxy.SetPowerEntered.Wait(TimeSpan.FromSeconds(10)), "the slow operation never reached the backend");
        try
        {
            var refused = Task.Run(() => server.Handle(Me(Policy.ReadOnly), line));
            var finished = await Task.WhenAny(refused, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.True(finished == refused, "a refused caller was held up by the VM lock of an operation it may not run");
            Assert.Equal(ErrorCode.PolicyDenied, Code(await refused));
        }
        finally
        {
            release.Set();
            await slow;
        }
    }

    // ---- guest_start: the caller's shape errors are InvalidArgument, not an internal error ----

    [Theory]
    [InlineData("""{"argv":[]}""")]
    [InlineData("""{"argv":["cmd.exe","a\u0000b"]}""")]
    [InlineData("""{"argv":["cmd.exe"],"pty":{"cols":-1,"rows":24}}""")]
    [InlineData("""{"argv":["cmd.exe"],"pty":{"cols":80,"rows":0}}""")]
    public void AGuestStartThatIsMalformedIsInvalidArgument(string request)
    {
        var server = new BrokerServer("unused", new InMemoryBackend([]), new BrokerConfig([]));
        var reply = server.Handle(Me(Everything), $$"""{"op":"guest_start","session":1,"request":{{request}}}""");
        Assert.Equal(ErrorCode.InvalidArgument, Code(reply));
    }

    // ---- limits arithmetic ----

    [Fact]
    public void ADiskCapAboveWhatALongHoldsInBytesIsNotWrappedIntoARefusal()
    {
        var root = TestTemp.NewPath("hw-wbr");
        Directory.CreateDirectory(root);
        try
        {
            var parent = Path.Combine(root, "base.vhdx");
            File.WriteAllBytes(parent, [0]);
            var child = Path.Combine(root, "child.vhdx");
            var inspector = new FakeVhdInspector().Add(parent, new VhdInfo(true, VhdType.Dynamic, 1L << 30, [], ""));

            // 2^34 GB is 2^64 bytes: unchecked, the cap wrapped to 0 and a 1 GB parent was refused as "larger than the limit".
            var policy = Policy.Parse("read,provision", null, $"disk_gb={1L << 34}", root, trustExistingDisks: "1");
            var made = DiskOperations.CreateVhd(policy, new InMemoryBackend([]), new CreateVhdRequest(child, 0, "differencing", parent), new InMemoryDiskOwnership(), "alice", inspector);
            Assert.Equal(child, made.Path);
        }
        finally
        {
            TestTemp.Delete(root);
        }
    }

    // ---- the event hub ----

    [Fact]
    public async Task APollThatFailsWithAnyExceptionDoesNotEndThePollLoop()
    {
        var id = Guid.NewGuid();
        var state = VmState.Off;
        var polls = 0;
        var backend = ScriptedListBackend.Create(() =>
        {
            return Interlocked.Increment(ref polls) == 2
                ? throw new TimeoutException("WMI did not answer")
                : [new VmInfo(id, "a", state, 2, 512, 0)];
        });
        using var hub = new VmEventHub(backend, TimeSpan.FromMilliseconds(20), 2, 16, _ => { });
        using var sub = hub.Subscribe("S-1-5-21-1-2-3-1001", new Policy([Tier.Read]));

        await Task.Delay(100);
        state = VmState.Running;
        for (var i = 0; i < 100 && !sub.Events.TryPeek(out _); i++)
        {
            await Task.Delay(20);
        }

        Assert.True(sub.Events.TryRead(out var ev), "the poll loop died with the first exception it did not expect");
        Assert.Equal("state", (string?)ev["change"]);
    }

    [Fact]
    public void AnEventSourceThatCannotStartForAnyReasonLeavesPollingInsteadOfRefusingTheSubscription()
    {
        var id = Guid.NewGuid();
        var source = new FakeEventSource { StartFailure = new UnauthorizedAccessException("no WMI rights") };
        var log = new List<string>();
        using var hub = new VmEventHub(ScriptedListBackend.Create(() => [new VmInfo(id, "a", VmState.Off, 2, 512, 0)]), TimeSpan.Zero, 2, 16, log.Add, source);

        using var sub = hub.Subscribe("S-1-5-21-1-2-3-1001", new Policy([Tier.Read]));

        Assert.Single(sub.Snapshot);
        Assert.Single(log, l => l.Contains("event source failed", StringComparison.Ordinal));
    }

    // ---- the third review's open items ----

    [Fact]
    public async Task AnAppendCompletesWhileALargeAuditTailReadIsInProgress()
    {
        var dir = TestTemp.NewPath("hw-wbr");
        Directory.CreateDirectory(dir);
        try
        {
            using var log = new AuditLog(Path.Combine(dir, "audit.jsonl"));
            Assert.True(log.TryAppend(new JsonObject { ["op"] = "x", ["sid"] = "S-1-5-21-1" }, out var error), error);
            using var reading = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            log.ReadFileHook = _ =>
            {
                reading.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            };

            var read = Task.Run(() => log.ReadOwn("S-1-5-21-1", 10, null));
            Assert.True(reading.Wait(TimeSpan.FromSeconds(10)), "the read never started");
            try
            {
                var append = Task.Run(() => log.TryAppend(new JsonObject { ["op"] = "y", ["sid"] = "S-1-5-21-1" }, out _));
                var finished = await Task.WhenAny(append, Task.Delay(TimeSpan.FromSeconds(10)));
                Assert.True(finished == append, "an append waited for an audit_tail read");
                Assert.True(await append);
            }
            finally
            {
                release.Set();
            }

            var page = await read;
            Assert.NotEmpty(page.Records);
            Assert.All(page.Records, r => Assert.NotNull(r["seq"]));
        }
        finally
        {
            TestTemp.Delete(dir);
        }
    }

    [Fact]
    public async Task AuditTailReadsDuringRotationsReturnEachRecordOnceAndNeverATornLine()
    {
        var dir = TestTemp.NewPath("hw-wbr");
        Directory.CreateDirectory(dir);
        try
        {
            using var log = new AuditLog(Path.Combine(dir, "audit.jsonl"), 512, 3);
            using var stop = new CancellationTokenSource();
            var writer = Task.Run(() =>
            {
                for (var i = 0; i < 400 && !stop.IsCancellationRequested; i++)
                {
                    log.TryAppend(new JsonObject { ["op"] = "x", ["sid"] = "S1" }, out _);
                }
            });
            for (var i = 0; i < 100; i++)
            {
                var page = log.ReadOwn("S1", 50, null);
                var seqs = page.Records.Select(r => (long)r["seq"]!).ToList();
                Assert.Equal(seqs.Count, seqs.Distinct().Count());
                Assert.Equal(seqs.OrderByDescending(x => x), seqs);
                Assert.Equal(0, page.CorruptLines);
            }

            stop.Cancel();
            await writer;
        }
        finally
        {
            TestTemp.Delete(dir);
        }
    }

    [Theory]
    [InlineData("a‮b")]
    [InlineData("a​b")]
    [InlineData("﻿a")]
    [InlineData(" a")]
    public void ACheckpointNameWithInvisibleFormattingCharactersIsRefused(string name)
    {
        var vm = Guid.NewGuid();
        var server = new BrokerServer("unused", new InMemoryBackend([new VmInfo(vm, "vm", VmState.Off, 2, 512, 1)]), new BrokerConfig([]));
        var line = new JsonObject { ["op"] = "create_checkpoint", ["vm"] = vm.ToString(), ["name"] = name }.ToJsonString();
        Assert.Equal(ErrorCode.InvalidArgument, Code(server.Handle(Me(Everything), line)));
    }

    [Fact]
    public void AnImportOfADefinitionWithATpmIsRefusedUnlessThePolicyAllowsTpms()
    {
        var root = TestTemp.NewPath("hw-wbr");
        Directory.CreateDirectory(root);
        try
        {
            var definition = Path.Combine(root, "def.xml");
            File.WriteAllBytes(definition, [0]);
            InMemoryBackend Backend() => new([]) { PlannedMemoryMb = 512, PlannedProcessors = 1, PlannedTpm = true };

            var refused = Backend();
            var ex = Assert.Throws<HyperWardException>(
                () => TransferOperations.Import(Policy.Parse("read,provision", null, null, root), refused, new ImportRequest(definition)));
            Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
            Assert.Empty(refused.ListVms());
            Assert.Equal(0, refused.PendingPlans);

            var allowed = Backend();
            TransferOperations.Import(Policy.Parse("read,provision", null, "allow_tpm=1", root), allowed, new ImportRequest(definition));
            Assert.Single(allowed.ListVms());
        }
        finally
        {
            TestTemp.Delete(root);
        }
    }

    [Fact]
    public void AMemberWrittenTwiceInTheConfigFileIsRefusedNotTakenLastWins()
    {
        var json = $$"""{"callers":[{"sid":"{{MySid}}","tiers":["read"],"tiers":["read","destructive"]}]}""";
        var ex = Assert.Throws<HyperWardException>(() => BrokerConfig.Parse(json));
        Assert.Equal(ErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("twice", ex.Message, StringComparison.Ordinal);
        Assert.Throws<HyperWardException>(() => BrokerConfig.Parse("""{"callers":[],"callers":[]}"""));
    }

    [Fact]
    public async Task AClientAtAnonymousImpersonationIsDroppedAndAuditedNotServed()
    {
        var pipe = "hw-anon-" + Guid.NewGuid().ToString("N");
        var audit = new List<string>();
        var config = new BrokerConfig([(MySid, Policy.Parse("read", null))]);
        var server = new BrokerServer(pipe, new InMemoryBackend([]), config, line => { lock (audit) { audit.Add(line); } });
        using var stop = new CancellationTokenSource();
        var running = Task.Run(() => server.RunAsync(stop.Token));
        try
        {
            using var client = new System.IO.Pipes.NamedPipeClientStream(
                ".", pipe, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.None, System.Security.Principal.TokenImpersonationLevel.Anonymous);
            await client.ConnectAsync(5000);
            await client.WriteAsync(System.Text.Encoding.UTF8.GetBytes("{\"op\":\"whoami\"}\n"));
            await client.FlushAsync();
            var buffer = new byte[4096];
            var read = await client.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(read == 0, "an anonymous client was answered: " + System.Text.Encoding.UTF8.GetString(buffer, 0, read));
            Assert.True(SpinWait.SpinUntil(() => { lock (audit) { return audit.Any(a => a.Contains("connection dropped", StringComparison.Ordinal)); } }, TimeSpan.FromSeconds(5)), "the drop was not audited: " + string.Join(" | ", audit));

            // And the server still serves the next client.
            using var next = new System.IO.Pipes.NamedPipeClientStream(
                ".", pipe, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.None, System.Security.Principal.TokenImpersonationLevel.Identification);
            await next.ConnectAsync(5000);
            await next.WriteAsync(System.Text.Encoding.UTF8.GetBytes("{\"op\":\"whoami\"}\n"));
            await next.FlushAsync();
            var reply = await new StreamReader(next).ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True((bool)Parse(reply!)["ok"]!, reply);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAny(running, Task.Delay(3000));
        }
    }
}
