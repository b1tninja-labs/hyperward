using System.Text;
using HyperWard.Guest;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Skipped unless HYPERWARD_LINUX_AGENT_VMID (the VM id; for WSL2, from <c>hcsdiag list</c>) is set.</summary>
public sealed class LinuxAgentFactAttribute : FactAttribute
{
    public LinuxAgentFactAttribute()
    {
        if (string.IsNullOrEmpty(LinuxAgentE2ETests.VmIdText))
        {
            Skip = "Set HYPERWARD_LINUX_AGENT_VMID (and HYPERWARD_LINUX_AGENT_PORT, default 5000) to run against a Linux agent; scripts/test-linux-agent-wsl.ps1 does it for WSL2.";
        }
    }
}

/// <summary>
/// The real GuestClient over AF_HYPERV against agent-linux/hyperward-agent listening on AF_VSOCK in a Linux guest, using the
/// version 2 argv Start. No mocks.
/// </summary>
public sealed class LinuxAgentE2ETests
{
    internal static readonly string? VmIdText = Environment.GetEnvironmentVariable("HYPERWARD_LINUX_AGENT_VMID");

    private static GuestClient Connect()
    {
        var port = uint.Parse(Environment.GetEnvironmentVariable("HYPERWARD_LINUX_AGENT_PORT") ?? "5000");
        var service = new Guid($"{port:x8}-facb-11e6-bd58-64006a7986d3");
        return GuestClient.ConnectHyperV(Guid.Parse(VmIdText!), TimeSpan.FromSeconds(10), service);
    }

    private sealed record Result(string Stdout, string Stderr, int? ExitCode);

    private static Result Run(GuestClient client, IReadOnlyList<string> argv, byte[]? stdin = null, string? cwd = null)
    {
        var ch = client.Start(argv, cwd);
        if (stdin is not null)
        {
            ch.Write(stdin);
            ch.CloseStdin();
        }

        var so = new MemoryStream();
        var se = new MemoryStream();
        while (ch.Read(TimeSpan.FromSeconds(10)) is { } ev)
        {
            switch (ev.Kind)
            {
                case GuestEventKind.Stdout:
                    so.Write(ev.Data);
                    break;
                case GuestEventKind.Stderr:
                    se.Write(ev.Data);
                    break;
                case GuestEventKind.Exit:
                    return new(Encoding.UTF8.GetString(so.ToArray()), Encoding.UTF8.GetString(se.ToArray()), ev.ExitCode);
                case GuestEventKind.Error:
                    throw new GuestException(ev.Message ?? "error");
            }
        }

        throw new TimeoutException("no Exit event");
    }

    [LinuxAgentFact]
    public void HelloAnnouncesVersion2OnLinux()
    {
        using var client = Connect();
        Assert.Equal(2, client.Hello.Version);
        Assert.StartsWith("Linux", client.Hello.Os);
    }

    [LinuxAgentFact]
    public void ArgvReachesTheProgramVerbatimWithNoShell()
    {
        using var client = Connect();
        string[] argv = ["echo", "a b", "$(id)", "`id`", "it's \"q\"", "héllo", "*", ";", ""];
        var r = Run(client, argv);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("a b $(id) `id` it's \"q\" héllo * ; \n", r.Stdout);
    }

    [LinuxAgentFact]
    public void ExitCodeStderrAndStdinRoundTrip()
    {
        using var client = Connect();
        var r = Run(client, ["sh", "-c", "echo out; echo err >&2; exit 7"]);
        Assert.Equal(7, r.ExitCode);
        Assert.Equal("out\n", r.Stdout);
        Assert.Equal("err\n", r.Stderr);

        var payload = Encoding.UTF8.GetBytes(new string('x', 300_000));
        var cat = Run(client, ["cat"], payload);
        Assert.Equal(0, cat.ExitCode);
        Assert.Equal(300_000, cat.Stdout.Length);
    }

    [LinuxAgentFact]
    public void CwdAndKillWork()
    {
        using var client = Connect();
        Assert.Equal("/tmp\n", Run(client, ["pwd"], cwd: "/tmp").Stdout);

        var ch = client.Start(["sleep", "60"]);
        ch.Kill();
        GuestEvent? last = null;
        while (ch.Read(TimeSpan.FromSeconds(10)) is { } ev)
        {
            last = ev;
        }

        Assert.Equal(GuestEventKind.Exit, last?.Kind);
        Assert.Equal(137, last?.ExitCode);
    }

    [LinuxAgentFact]
    public void PtyEchoesInputReportsTheSizeAndFollowsAResize()
    {
        using var client = Connect();
        var ch = client.Start(["sh", "-c", "stty size; read x; stty size; echo got:$x"], pty: new PtySize(100, 30));
        var output = new StringBuilder();
        int? exit = null;
        var resized = false;
        while (ch.Read(TimeSpan.FromSeconds(10)) is { } ev)
        {
            Assert.NotEqual(GuestEventKind.Stderr, ev.Kind);
            if (ev.Kind == GuestEventKind.Stdout)
            {
                output.Append(Encoding.UTF8.GetString(ev.Data));
                if (!resized && output.ToString().Contains("30 100\r\n"))
                {
                    // Only after the first size was reported: resize, then answer the read.
                    resized = true;
                    ch.Resize(132, 43);
                    ch.Write("abc\n"u8);
                }
            }
            else if (ev.Kind == GuestEventKind.Exit)
            {
                exit = ev.ExitCode;
            }
        }

        Assert.Equal(0, exit);
        var text = output.ToString();
        Assert.Contains("30 100\r\n", text);
        Assert.Contains("43 132\r\n", text);
        Assert.Contains("abc\r\n", text); // the tty's echo
        Assert.Contains("got:abc\r\n", text);
    }
}
