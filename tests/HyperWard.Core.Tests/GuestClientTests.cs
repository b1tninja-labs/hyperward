using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using HyperWard.Agent;
using HyperWard.Guest;
using Xunit;

namespace HyperWard.Core.Tests;

public class CommandLineTests
{
    // Produced by Python's subprocess.list2cmdline, which the agent was first tested against.
    private const string Reference = """
        [["a"], "a"]
        [["a b"], "\"a b\""]
        [[""], "\"\""]
        [["q\"uote"], "q\\\"uote"]
        [["back\\slash"], "back\\slash"]
        [["trail\\"], "trail\\"]
        [["trail space\\"], "\"trail space\\\\\""]
        [["a\\\"b"], "a\\\\\\\"b"]
        [["tab\there"], "\"tab\there\""]
        [["x", "", "y"], "x \"\" y"]
        [["\\\\\""], "\\\\\\\\\\\""]
        [["C:\\Program Files\\x\\"], "\"C:\\Program Files\\x\\\\\""]
        """;

    public static TheoryData<string[], string> Cases()
    {
        var data = new TheoryData<string[], string>();
        foreach (var line in Reference.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var doc = JsonDocument.Parse(line);
            var args = doc.RootElement[0].EnumerateArray().Select(e => e.GetString()!).ToArray();
            data.Add(args, doc.RootElement[1].GetString()!);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Join_MatchesPythonList2cmdline(string[] args, string expected) =>
        Assert.Equal(expected, CommandLine.Join(args));
}

/// <summary>The client against the agent's real Session, in-process over loopback TCP.</summary>
public sealed class GuestClientTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Task _server;
    private readonly GuestClient _client;
    private TcpClient? _serverSide;

    public GuestClientTests()
    {
        _listener.Start();
        _server = Task.Run(async () =>
        {
            _serverSide = await _listener.AcceptTcpClientAsync();
            await new Session(_serverSide.GetStream(), _ => { }).RunAsync();
        });
        var tcp = new TcpClient();
        tcp.Connect((IPEndPoint)_listener.LocalEndpoint);
        _client = GuestClient.FromStream(tcp.GetStream(), Timeout);
    }

    public void Dispose()
    {
        _client.Dispose();
        _server.Wait(Timeout);
        _serverSide?.Dispose();
        _listener.Stop();
    }

    private static (string Out, string Err, int Exit) Collect(GuestChannel channel)
    {
        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        while (channel.Read(Timeout) is { } ev)
        {
            switch (ev.Kind)
            {
                case GuestEventKind.Stdout:
                    stdout.Write(ev.Data);
                    break;
                case GuestEventKind.Stderr:
                    stderr.Write(ev.Data);
                    break;
                case GuestEventKind.Exit:
                    return (Encoding.UTF8.GetString(stdout.ToArray()), Encoding.UTF8.GetString(stderr.ToArray()), ev.ExitCode!.Value);
                case GuestEventKind.Error:
                    throw new GuestException(ev.Message!);
            }
        }

        throw new TimeoutException("no exit");
    }

    private static string ReadUntil(GuestChannel channel, string marker)
    {
        var seen = new StringBuilder();
        while (!seen.ToString().Contains(marker))
        {
            var ev = channel.Read(Timeout) ?? throw new TimeoutException($"no {marker}");
            Assert.Equal(GuestEventKind.Stdout, ev.Kind);
            seen.Append(Encoding.UTF8.GetString(ev.Data));
        }

        return seen.ToString();
    }

    [Fact]
    public void Hello_IdentifiesTheAgent()
    {
        Assert.Equal("hyperward-agent", _client.Hello.Agent);
        Assert.Equal(1, _client.Hello.Version);
    }

    [Fact]
    public void Pipes_KeepStreamsAndExitCodeSeparate()
    {
        var channel = _client.Start(["cmd.exe", "/c", "echo out & echo err 1>&2 & exit /b 3"]);
        Assert.True(channel.Pid > 0);
        var (stdout, stderr, exit) = Collect(channel);
        Assert.Equal(("out", "err", 3), (stdout.Trim(), stderr.Trim(), exit));
    }

    [Fact]
    public void Stdin_ReachesTheProcess()
    {
        var channel = _client.Start(["findstr.exe", "x"]);
        channel.Write("axb\r\nnope\r\nxx\r\n"u8);
        channel.CloseStdin();
        Assert.Equal(["axb", "xx"], Collect(channel).Out.Split((char[])['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void Pty_DrivesAConsoleProgram()
    {
        var channel = _client.Start(["choice.exe", "/c", "yn", "/m", "go"], pty: new PtySize(80, 25));
        ReadUntil(channel, "[Y,N]?");
        channel.Write("n"u8);
        Assert.Equal(2, Collect(channel).Exit);
    }

    [Fact]
    public void Kill_EndsTheProcessWithAnExitEvent()
    {
        var channel = _client.Start(["cmd.exe", "/c", "ping -n 60 127.0.0.1 >nul"]);
        channel.Kill();
        Assert.NotEqual(0, Collect(channel).Exit);
        Assert.True(channel.IsFinished);
    }

    [Fact]
    public void BadProgram_ThrowsAndTheConnectionSurvives()
    {
        Assert.Throws<GuestAgentException>(() => _client.Start(["no-such-program-hw.exe"]));
        Assert.Equal("still", Collect(_client.Start(["cmd.exe", "/c", "echo still"])).Out.Trim());
    }

    [Fact]
    public void ConcurrentChannels_AreIndependent()
    {
        var channels = Enumerable.Range(0, 4)
            .Select(i => _client.Start(["cmd.exe", "/c", $"ping -n 2 127.0.0.1 >nul & echo {i}"]))
            .ToList();
        Assert.Equal(["0", "1", "2", "3"], channels.Select(c => Collect(c).Out.Trim()));
    }

    [Fact]
    public void Dispose_KillsGuestProcessesAndFailsOpenChannels()
    {
        var channel = _client.Start(["cmd.exe", "/c", "ping -n 60 127.0.0.1 >nul"]);
        var pid = channel.Pid;
        _client.Dispose();

        var last = channel.Read(Timeout);
        Assert.Equal(GuestEventKind.Error, last?.Kind);
        Assert.Throws<GuestException>(() => _client.Start(["cmd.exe", "/c", "echo"]));

        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline && IsRunning(pid))
        {
            Thread.Sleep(100);
        }

        Assert.False(IsRunning(pid), $"pid {pid} still running after the host disconnected");
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
