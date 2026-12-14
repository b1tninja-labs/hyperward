using System.Text.Json;
using HyperWard.Guest;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>The host picks the Start shape from the agent's Hello: argv for version 2, the quoted string for version 1.</summary>
public sealed class GuestProtocolVersionTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    [Fact]
    public void AVersion1AgentGetsTheQuotedArgsStringAndNoArgvMember()
    {
        var stream = new FakeAgentStream(helloVersion: 1);
        using var client = GuestClient.FromStream(stream, Wait);
        client.Start(["cmd.exe", "/c", "echo hi there"]);

        var json = Assert.Single(stream.StartPayloads);
        Assert.DoesNotContain("argv", json);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("cmd.exe", doc.RootElement.GetProperty("file").GetString());
        Assert.Equal("/c \"echo hi there\"", doc.RootElement.GetProperty("args").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("cwd").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("pty").ValueKind);
    }

    [Fact]
    public void AVersion2AgentGetsTheArgvListUnquotedAndNullArgs()
    {
        var stream = new FakeAgentStream(helloVersion: 2);
        using var client = GuestClient.FromStream(stream, Wait);
        Assert.Equal(2, client.Hello.Version);
        client.Start(["/bin/echo", "a b", "$(id)", "\"q\"", ""], cwd: "/tmp");

        using var doc = JsonDocument.Parse(Assert.Single(stream.StartPayloads));
        var root = doc.RootElement;
        Assert.Equal("/bin/echo", root.GetProperty("file").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("args").ValueKind);
        Assert.Equal("/tmp", root.GetProperty("cwd").GetString());
        Assert.Equal(["/bin/echo", "a b", "$(id)", "\"q\"", ""], root.GetProperty("argv").EnumerateArray().Select(e => e.GetString()!).ToArray());
    }

    [Fact]
    public void AVersion2StartWithPtyKeepsThePtyAndArgv()
    {
        var stream = new FakeAgentStream(helloVersion: 2);
        using var client = GuestClient.FromStream(stream, Wait);
        client.Start(["sh"], pty: new PtySize(80, 24));

        using var doc = JsonDocument.Parse(Assert.Single(stream.StartPayloads));
        Assert.Equal(80, doc.RootElement.GetProperty("pty").GetProperty("cols").GetInt16());
        Assert.Single(doc.RootElement.GetProperty("argv").EnumerateArray());
    }

    [Fact]
    public void AVersion2StartRefusesNulInAnArgumentWithoutSendingAnything()
    {
        var stream = new FakeAgentStream(helloVersion: 2);
        using var client = GuestClient.FromStream(stream, Wait);
        Assert.Throws<ArgumentException>(() => client.Start(["echo", "a\0b"]));
        Assert.Empty(stream.StartPayloads);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(-1)]
    public void AnUnknownVersionIsStillRefused(int version)
    {
        var stream = new FakeAgentStream(helloVersion: version);
        var ex = Assert.Throws<GuestException>(() => GuestClient.FromStream(stream, Wait));
        Assert.Contains("not supported", ex.Message);
    }

    [Fact]
    public void AnEmptyArgvIsStillRefusedForBothVersions()
    {
        foreach (var version in new[] { 1, 2 })
        {
            using var client = GuestClient.FromStream(new FakeAgentStream(helloVersion: version), Wait);
            Assert.Throws<ArgumentException>(() => client.Start([]));
        }
    }
}
