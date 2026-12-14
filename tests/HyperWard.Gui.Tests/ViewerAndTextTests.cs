using System.Net;
using System.Text.RegularExpressions;
using HyperWard.Broker.Client;
using HyperWard.Core;
using HyperWard.Core.Tests;
using HyperWard.Gui.ViewModels;
using Xunit;
using static HyperWard.Gui.Tests.TestBroker;

namespace HyperWard.Gui.Tests;

public sealed class ViewerAndTextTests
{
    [Theory]
    [InlineData("192.0.2.10")]
    [InlineData("127.0.0.1")]
    [InlineData("2001:db8::10")]
    public void AnIpAddressIsAccepted(string text) => Assert.True(GuestAddress.TryParse(text, out _));

    [Theory]
    [InlineData("")]
    [InlineData("example.test")]
    [InlineData("cafe")]
    [InlineData("1")]
    [InlineData("127.1")]
    [InlineData("010.0.0.1")]
    [InlineData("0x7f.0.0.1")]
    [InlineData("192.0.2.10 --insecure-trust-any")]
    [InlineData("--insecure-trust-any")]
    [InlineData("192.0.2.10:3389")]
    [InlineData("192.0.2.10\n")]
    [InlineData("[2001:db8::10]")]
    [InlineData("fe80::1%3")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("255.255.255.255")]
    [InlineData("224.0.0.1")]
    [InlineData("ff02::1")]
    public void AnythingElseIsRefused(string text) => Assert.False(GuestAddress.TryParse(text, out _));

    [Fact]
    public void TheViewerGetsTheAddressAsItsOwnArgumentAndNoAccount()
    {
        Environment.SetEnvironmentVariable("RDP_PASSWORD", "not-a-real-secret");
        try
        {
            var start = RdpViewer.StartInfo(@"C:\tools\rdpwin.exe", IPAddress.Parse("192.0.2.10"));
            Assert.False(start.UseShellExecute);
            Assert.Equal("", start.Arguments);
            Assert.Equal(["--host", "192.0.2.10"], start.ArgumentList);
            Assert.False(start.Environment.ContainsKey("RDP_PASSWORD"));
            Assert.False(start.Environment.ContainsKey("RDP_USER"));
            Assert.Equal(["--host", "[2001:db8::10]:3389"], RdpViewer.StartInfo(@"C:\tools\rdpwin.exe", IPAddress.Parse("2001:db8::10")).ArgumentList);
        }
        finally
        {
            Environment.SetEnvironmentVariable("RDP_PASSWORD", null);
        }
    }

    [Fact]
    public void TheViewerIsFoundOnlyWhereItIsConfiguredOrBesideTheProgram()
    {
        var dir = TestTemp.Create("viewer");
        var exe = Path.Combine(dir, "rdpwin.exe");
        string? None(string name) => null;

        Assert.Null(RdpViewer.Find(null, None, dir));
        File.WriteAllText(exe, "");
        Assert.Equal(exe, RdpViewer.Find(null, None, dir));
        Assert.Equal(exe, RdpViewer.Find(exe, None, TestTemp.Root));
        Assert.Equal(exe, RdpViewer.Find(null, n => n == RdpViewer.PathVariable ? exe : null, TestTemp.Root));

        // A configured path that does not qualify is not replaced by the one beside the program.
        Assert.Null(RdpViewer.Find("rdpwin.exe", None, dir));
        Assert.Null(RdpViewer.Find(Path.Combine(dir, "missing.exe"), None, dir));
        Assert.Null(RdpViewer.Find(@"\\server\share\rdpwin.exe", None, dir));
        TestTemp.Delete(dir);
    }

    [Fact]
    public void ConnectStartsTheViewerForARunningVmOnly() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker(Vm("web", VmState.Running), Vm("off"));
        broker.Start("\"read\"");
        await using var none = new Gui(broker);
        await none.ConnectAsync();
        none.Select("web");
        Assert.StartsWith("No RDP viewer found.", none.Vms.Connect.Reason);

        await using var gui = new Gui(broker, @"C:\tools\rdpwin.exe");
        await gui.ConnectAsync();
        gui.Select("off");
        Assert.Equal("The VM must be running.", gui.Vms.Connect.Reason);
        gui.Select("web");

        gui.Prompts.Address = "not an address";
        await gui.Vms.Connect.RunAsync();
        Assert.Empty(gui.Starter.Started);

        gui.Prompts.Address = "192.0.2.10";
        await gui.Vms.Connect.RunAsync();
        Assert.Equal(["--host", "192.0.2.10"], Assert.Single(gui.Starter.Started).ArgumentList);
    });

    [Fact]
    public void ConnectOffersTheGuestReportedAddressesAndChoosesNone() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var broker = new TestBroker(web);
        var first = broker.Backend.AddNic(web.Id, new AddNicRequest("a"));
        var second = broker.Backend.AddNic(web.Id, new AddNicRequest("b"));
        broker.Backend.ReportGuestAddresses(web.Id, first.Id, "10.0.0.5", "--insecure-trust-any", "127.0.0.1", "2001:db8::5");
        broker.Backend.ReportGuestAddresses(web.Id, second.Id, "10.0.0.5", "10.0.0.6");
        broker.Backend.SetPower(web.Id, PowerAction.Start);
        broker.Start("\"read\"");
        await using var gui = new Gui(broker, @"C:\tools\rdpwin.exe");
        await gui.ConnectAsync();
        gui.Select("web");

        // Cancelled: offering addresses starts nothing, and none is filled in.
        await gui.Vms.Connect.RunAsync();
        Assert.Equal(["10.0.0.5", "2001:db8::5", "10.0.0.6"], gui.Prompts.Connects[0].Reported);
        Assert.Contains("guest-reported", gui.Prompts.Connects[0].ReportedNote);
        Assert.Equal("", gui.Prompts.OpenedWith[0]);
        Assert.Empty(gui.Starter.Started);

        gui.Prompts.Address = "2001:db8::5";
        await gui.Vms.Connect.RunAsync();
        Assert.Equal(["--host", "[2001:db8::5]:3389"], gui.Starter.Started[0].ArgumentList);

        // An address the guest did not report can still be typed.
        gui.Prompts.Address = "192.0.2.77";
        await gui.Vms.Connect.RunAsync();
        Assert.Equal(["--host", "192.0.2.77"], gui.Starter.Started[1].ArgumentList);
    });

    [Fact]
    public void ConnectFallsBackToTypingWhenNothingIsReported() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker(Vm("web", VmState.Running));
        broker.Start("\"read\"");
        await using var gui = new Gui(broker, @"C:\tools\rdpwin.exe");
        await gui.ConnectAsync();
        gui.Select("web");

        gui.Prompts.Address = "192.0.2.77";
        await gui.Vms.Connect.RunAsync();
        Assert.Empty(Assert.Single(gui.Prompts.Connects).Reported);
        Assert.Equal("No guest-reported address is available. Type one.", gui.Prompts.Connects[0].ReportedNote);
        Assert.Single(gui.Starter.Started);
    });

    [Fact]
    public void ConnectDoesNotAskForAddressesTheTiersDoNotAllow() => UiThread.Run(async () =>
    {
        var web = Vm("web");
        await using var broker = new TestBroker(web);
        var nic = broker.Backend.AddNic(web.Id, new AddNicRequest("a"));
        broker.Backend.ReportGuestAddresses(web.Id, nic.Id, "10.0.0.5");
        broker.Backend.SetPower(web.Id, PowerAction.Start);
        broker.Start("\"read\"");
        await using var gui = new Gui(broker, @"C:\tools\rdpwin.exe");
        await gui.ConnectAsync();
        gui.Select("web");

        // The broker would answer this connection, so an empty list shows that it was not asked.
        using var client = await BrokerClient.ConnectAsync(new BrokerClientOptions(broker.Pipe));
        var who = await client.WhoAmIAsync();
        gui.Vms.Update(new BrokerContext(client, who with { Tiers = [] }, await client.CapabilitiesAsync()));

        await gui.Vms.Connect.RunAsync();
        Assert.Empty(Assert.Single(gui.Prompts.Connects).Reported);
    });

    [Theory]
    [InlineData("plain name_1", "plain name_1")]
    [InlineData("Ünï 名前 \U0001F600", "Ünï 名前 \U0001F600")]
    [InlineData("a\r\nb\tc", @"a\u000d\u000ab\u0009c")]
    [InlineData("a\u200bb\u00a0c\u3164", @"a\u200bb\u00a0c\u3164")]
    [InlineData("tag\U000E0041", @"tag\U000e0041")]
    public void TextFromOutsideIsEscapedLikeTheMcpServerDoes(string raw, string shown) => Assert.Equal(shown, DisplayText.Clean(raw));

    [Fact]
    public void ALoneSurrogateIsEscapedAndALongTextIsCut()
    {
        Assert.Equal(@"x\ud800", DisplayText.Clean("x\ud800"));
        Assert.Equal("aaa...[truncated, 2 more characters]", DisplayText.Clean("aaaaa", 3));
    }

    [Fact]
    public void TheCommandLineTakesAPipeAndAViewer()
    {
        var options = GuiOptions.Parse(["--pipe", "p", "--viewer", @"C:\v.exe"], out _)!;
        Assert.Equal(("p", @"C:\v.exe"), (options.PipeName, options.ViewerPath));
        Assert.Null(GuiOptions.Parse(["--password", "x"], out var error));
        Assert.Equal(GuiOptions.Usage, error);
    }

    [Fact]
    public void TheGuiIsOptionalAndReachesHyperVOnlyThroughTheBroker()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "hyperward.slnx")))
        {
            root = root.Parent;
        }

        static string[] References(string project) =>
            [.. Regex.Matches(File.ReadAllText(project), "<(?:ProjectReference|PackageReference) Include=\"([^\"]+)\"").Select(m => Path.GetFileName(m.Groups[1].Value))];

        var source = Path.Combine(root.FullName, "src");
        foreach (var project in Directory.EnumerateFiles(source, "*.csproj", SearchOption.AllDirectories))
        {
            var references = References(project);
            switch (Path.GetFileNameWithoutExtension(project))
            {
                case "HyperWard.Gui":
                    Assert.Equal(["HyperWard.Gui.ViewModels.csproj"], references);
                    Assert.Contains("<UseWPF>true</UseWPF>", File.ReadAllText(project));
                    Assert.DoesNotContain("PublishAot", File.ReadAllText(project));
                    break;
                case "HyperWard.Gui.ViewModels":
                    Assert.Equal(["HyperWard.Broker.Client.csproj"], references);
                    break;
                default:
                    Assert.DoesNotContain(references, r => r.StartsWith("HyperWard.Gui", StringComparison.Ordinal));
                    break;
            }
        }
    }
}
