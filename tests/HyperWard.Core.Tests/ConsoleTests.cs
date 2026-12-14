using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Core;
using HyperWard.Wmi;
using NativeCim;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Console keyboard and mouse input: tiers, bounds, secrecy of what is sent, the broker operations and the WMI pieces that need no host.</summary>
public sealed class ConsoleTests
{
    private const string Secret = "hunter2-S3cret!";

    private static readonly VmInfo Running = new(Guid.NewGuid(), "run", VmState.Running, 2, 1024, 5);
    private static readonly VmInfo Off = new(Guid.NewGuid(), "off", VmState.Off, 2, 0, 0);

    private static InMemoryBackend Backend() => new([Running, Off]);

    private static Policy Exec() => Policy.Parse("guest-exec", null);

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    /// <summary>Every input operation, for a VM.</summary>
    private static List<(string Op, Action<Policy, IHyperVBackend, Guid> Call)> Inputs() =>
    [
        ("type_text", (p, b, vm) => ConsoleOperations.TypeText(p, b, vm, "a")),
        ("press_keys", (p, b, vm) => ConsoleOperations.PressKeys(p, b, vm, ["a"])),
        ("press_ctrl_alt_del", ConsoleOperations.PressCtrlAltDel),
        ("type_scancodes", (p, b, vm) => ConsoleOperations.TypeScancodes(p, b, vm, [30])),
        ("move_mouse", (p, b, vm) => ConsoleOperations.MoveMouse(p, b, vm, 0, 0)),
        ("click_mouse", (p, b, vm) => ConsoleOperations.ClickMouse(p, b, vm, 1)),
        ("scroll_mouse", (p, b, vm) => ConsoleOperations.ScrollMouse(p, b, vm, 1)),
    ];

    [Fact]
    public void EveryInputNeedsGuestExecOnTheVmAndNoOtherTierStandsIn()
    {
        var backend = Backend();
        var everythingElse = Policy.Parse("read,operate,provision,destructive", null);
        var scopedElsewhere = new Policy([Tier.GuestExec], [Guid.NewGuid()]);
        foreach (var (op, call) in Inputs())
        {
            Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => call(everythingElse, backend, Running.Id)));
            Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => call(scopedElsewhere, backend, Running.Id)));
            var info = OpCatalog.Find(op)!;
            Assert.Equal((Tier.GuestExec, true, OpStatus.Written), (info.Tier, info.NamesVm, info.Status));
        }

        Assert.Empty(backend.ConsoleEvents);
        foreach (var (_, call) in Inputs())
        {
            call(Exec(), backend, Running.Id);
        }

        Assert.Equal(Inputs().Count, backend.ConsoleEvents.Count);
    }

    [Fact]
    public void AVmThatIsNotRunningTakesNoInput()
    {
        var backend = Backend();
        foreach (var (_, call) in Inputs())
        {
            Assert.Equal(ErrorCode.InvalidState, CodeOf(() => call(Exec(), backend, Off.Id)));
            Assert.Equal(ErrorCode.NotFound, CodeOf(() => call(Exec(), backend, Guid.NewGuid())));
        }

        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => ConsoleOperations.GetScreenSize(Policy.ReadOnly, backend, Off.Id)));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ConsoleOperations.GetScreenSize(Exec(), backend, Running.Id)));
    }

    [Fact]
    public void TextIsBoundedAndWellFormed()
    {
        var backend = Backend();
        Assert.Equal(512, ConsoleOperations.TypeText(Exec(), backend, Running.Id, new string('a', 512)));
        Assert.Equal(2, ConsoleOperations.TypeText(Exec(), backend, Running.Id, "\U0001F600"));
        foreach (var bad in new[] { null, "", new string('a', 513), "a\0b", "a\ud800", "\udc00a" })
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConsoleOperations.TypeText(Exec(), backend, Running.Id, bad)));
        }

        Assert.Equal(2, backend.ConsoleEvents.Count);
    }

    [Fact]
    public void ChordsAndScanCodesAreBounded()
    {
        var backend = Backend();
        Assert.Equal(8, ConsoleOperations.PressKeys(Exec(), backend, Running.Id, [.. Enumerable.Repeat("a", 8)]));
        foreach (var bad in new IReadOnlyList<string?>?[] { null, [], [.. Enumerable.Repeat("a", 9)], ["ctrl", null], ["ctrl", "nope"] })
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConsoleOperations.PressKeys(Exec(), backend, Running.Id, bad)));
        }

        Assert.Equal(256, ConsoleOperations.TypeScancodes(Exec(), backend, Running.Id, [.. Enumerable.Repeat(255, 256)]));
        foreach (var bad in new IReadOnlyList<int>?[] { null, [], [.. Enumerable.Repeat(0, 257)], [-1], [256] })
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConsoleOperations.TypeScancodes(Exec(), backend, Running.Id, bad)));
        }

        Assert.Equal(2, backend.ConsoleEvents.Count);
    }

    [Theory]
    [InlineData("ctrl", 0x11)]
    [InlineData("ALT", 0x12)]
    [InlineData("shift", 0x10)]
    [InlineData("win", 0x5B)]
    [InlineData("enter", 0x0D)]
    [InlineData("a", 0x41)]
    [InlineData("Z", 0x5A)]
    [InlineData("5", 0x35)]
    [InlineData("f1", 0x70)]
    [InlineData("F12", 0x7B)]
    [InlineData("f24", 0x87)]
    [InlineData("0xbe", 0xBE)]
    [InlineData("f25", null)]
    [InlineData("f0", null)]
    [InlineData("0x00", null)]
    [InlineData("0xff", null)]
    [InlineData("ab", null)]
    [InlineData("é", null)]
    [InlineData("", null)]
    public void KeyNamesMapToVirtualKeyCodes(string name, int? code) => Assert.Equal(code, ConsoleOperations.KeyCode(name));

    [Fact]
    public void ThePointerStaysOnTheScreenAndTheReplyGivesItsSize()
    {
        var backend = Backend();
        backend.Screen = new ScreenResolution(800, 600);
        Assert.Equal(new ScreenSize(Running.Id, 800, 600), ConsoleOperations.MoveMouse(Exec(), backend, Running.Id, 799, 599));
        foreach (var (x, y) in new[] { (800, 0), (0, 600), (-1, 0), (0, -1), (int.MaxValue, int.MinValue) })
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConsoleOperations.MoveMouse(Exec(), backend, Running.Id, x, y)));
        }

        Assert.Equal([799, 599], Assert.Single(backend.ConsoleEvents).Values);
        backend.Screen = new ScreenResolution(0, 0);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => ConsoleOperations.MoveMouse(Exec(), backend, Running.Id, 0, 0)));
    }

    [Fact]
    public void ButtonsAndScrollAreBounded()
    {
        var backend = Backend();
        foreach (var bad in new[] { 0, 6, -1 })
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConsoleOperations.ClickMouse(Exec(), backend, Running.Id, bad)));
        }

        foreach (var bad in new[] { 0, 101, -101, int.MinValue })
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConsoleOperations.ScrollMouse(Exec(), backend, Running.Id, bad)));
        }

        ConsoleOperations.ClickMouse(Exec(), backend, Running.Id, 5);
        ConsoleOperations.ScrollMouse(Exec(), backend, Running.Id, -100);
        Assert.Equal(2, backend.ConsoleEvents.Count);
    }

    [Theory]
    [InlineData(ErrorCode.BackendFailure)]
    [InlineData(ErrorCode.InvalidArgument)]
    [InlineData(ErrorCode.NotFound)]
    [InlineData(ErrorCode.InvalidState)]
    [InlineData(null)]
    public void WhatABackendSaysWhileSendingIsNotPassedOn(ErrorCode? code)
    {
        var backend = new Echoing(Backend(), code);
        var ex = Assert.Throws<HyperWardException>(() => ConsoleOperations.TypeText(Exec(), backend, Running.Id, Secret));
        Assert.Equal(code ?? ErrorCode.BackendFailure, ex.Code);
        Assert.DoesNotContain(Secret, ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ARecordedInputPrintsALengthAndNotWhatWasSent()
    {
        var backend = Backend();
        ConsoleOperations.TypeText(Exec(), backend, Running.Id, Secret);
        var input = Assert.Single(backend.ConsoleEvents);
        Assert.Equal(Secret, input.Text);
        Assert.Equal($"text (length {Secret.Length})", input.ToString());
    }

    // ---- the broker ----------------------------------------------------------------------------------------------------

    private static BrokerServer.Caller Me(string tiers = "read,guest-exec") => new("DOM\\me", ["S-1-5-32-545"], Policy.Parse(tiers, null));

    private static string Text(string text) =>
        new JsonObject { ["op"] = "type_text", ["vm"] = Running.Id.ToString(), ["text"] = text }.ToJsonString();

    [Fact]
    public void TheBrokerRecordsALengthAndNeverWhatWasSent()
    {
        var dir = TestTemp.NewPath("hw-console");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "audit.jsonl");
            using var log = new AuditLog(path);
            var backend = Backend();
            var lines = new List<string>();
            var server = new BrokerServer("unused", backend, new BrokerConfig([]), lines.Add, auditLog: log);
            var vm = Running.Id;
            var replies = new List<string>
            {
                server.Handle(Me(), Text(Secret)),
                server.Handle(Me(), $"{{\"op\":\"press_keys\",\"vm\":\"{vm}\",\"keys\":[\"ctrl\",\"{Secret}\"]}}"),
                server.Handle(Me(), $"{{\"op\":\"press_keys\",\"vm\":\"{vm}\",\"keys\":[\"q\",\"z\"]}}"),
                server.Handle(Me(), $"{{\"op\":\"type_scancodes\",\"vm\":\"{vm}\",\"scancodes\":[201,202,203]}}"),
                server.Handle(Me("read"), Text(Secret)),
                server.Handle(Me(), Text(new string('x', 600) + Secret)),
                server.Handle(Me(), $"{{\"op\":\"type_text\",\"vm\":\"{vm}\",\"text\":[\"{Secret}\"]}}"),
                server.Handle(Me(), $"{{\"op\":\"type_text\",\"vm\":\"{Off.Id}\",\"text\":\"{Secret}\"}}"),
            };

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var audit = new StreamReader(stream).ReadToEnd();
            foreach (var written in replies.Append(audit).Concat(lines))
            {
                Assert.DoesNotContain(Secret, written, StringComparison.Ordinal);
                Assert.DoesNotContain("201,202", written, StringComparison.Ordinal);
            }

            var records = audit.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToList();
            var typed = records.Where(r => (string?)r["op"] == "type_text").Take(2).ToList();
            Assert.Equal(["started", "outcome"], typed.Select(r => (string)r["phase"]!));
            Assert.All(typed, r => Assert.Equal(Secret.Length, (int)r["length"]!));
            Assert.Equal(2, (int)records.Last(r => (string?)r["op"] == "press_keys")["length"]!);
            Assert.Equal(3, (int)records.Last(r => (string?)r["op"] == "type_scancodes")["length"]!);
            Assert.Equal(["text", "keys", "scancodes"], backend.ConsoleEvents.Select(e => e.Kind));
        }
        finally
        {
            TestTemp.Delete(dir);
        }
    }

    [Theory]
    [InlineData("move_mouse", "\"x\":1")]
    [InlineData("move_mouse", "\"x\":1,\"y\":\"2\"")]
    [InlineData("move_mouse", "\"x\":1,\"y\":99999999999")]
    [InlineData("click_mouse", "\"button\":\"left\"")]
    [InlineData("scroll_mouse", "\"delta\":1.5")]
    [InlineData("press_keys", "\"keys\":\"enter\"")]
    [InlineData("press_keys", "\"keys\":[1]")]
    [InlineData("type_scancodes", "\"scancodes\":[null]")]
    [InlineData("type_text", "\"text\":null")]
    public void TheBrokerRefusesAMisshapenRequest(string op, string fields)
    {
        var backend = Backend();
        var server = new BrokerServer("unused", backend, new BrokerConfig([]));
        var reply = JsonNode.Parse(server.Handle(Me(), $"{{\"op\":\"{op}\",\"vm\":\"{Running.Id}\",{fields}}}"))!;
        Assert.Equal((int)ErrorCode.InvalidArgument, (int)reply["code"]!);
        Assert.Empty(backend.ConsoleEvents);
    }

    [Fact]
    public void ARefusedCallerLearnsNothingAboutTheFields()
    {
        var server = new BrokerServer("unused", Backend(), new BrokerConfig([]));
        foreach (var op in new[] { "type_text", "press_keys", "press_ctrl_alt_del", "type_scancodes", "move_mouse", "click_mouse", "scroll_mouse" })
        {
            var reply = JsonNode.Parse(server.Handle(Me("read"), $"{{\"op\":\"{op}\",\"vm\":\"{Running.Id}\"}}"))!;
            Assert.Equal((int)ErrorCode.PolicyDenied, (int)reply["code"]!);
        }
    }

    // ---- the WMI pieces that need no Hyper-V ---------------------------------------------------------------------------

    [Fact]
    public void AChordIsReleasedInReverseEvenWhenAPressOrAReleaseFails()
    {
        var log = new List<string>();
        WmiBackend.SendChord([1, 2, 3], k => log.Add($"+{k}"), k => log.Add($"-{k}"));
        Assert.Equal(["+1", "+2", "+3", "-3", "-2", "-1"], log);

        log.Clear();
        var failed = Assert.Throws<InvalidOperationException>(() => WmiBackend.SendChord(
            [1, 2, 3],
            k => { log.Add($"+{k}"); if (k == 2) { throw new InvalidOperationException("press"); } },
            k => { log.Add($"-{k}"); if (k == 2) { throw new InvalidOperationException("release"); } }));
        Assert.Equal("press", failed.Message);
        Assert.Equal(["+1", "+2", "-2", "-1"], log);
    }

    /// <summary>CimSharp has no sint32 method, so the backend adds the element itself. Local MI only: nothing is invoked.</summary>
    [Fact]
    public void ASint32ParameterIsAddedToAParameterSet()
    {
        using var app = MiApplication.Initialize("hyperward-test");
        using var parameters = app.NewParameterSet();
        WmiBackend.AddSInt32(parameters, "scrollPositionDelta", -5);
        Assert.Equal(-5, Assert.IsType<int>(parameters.Snapshot()["scrollPositionDelta"]));
    }

    private sealed class Echoing(InMemoryBackend inner, ErrorCode? code) : ForwardingBackend(inner)
    {
        public override void TypeText(Guid vmId, string text) =>
            throw (code is { } c ? new HyperWardException(c, $"provider says: {text}") : new InvalidOperationException(text));
    }
}
