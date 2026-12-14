using System.Security.Principal;
using HyperWard.Broker;
using HyperWard.Broker.Client;
using HyperWard.Core;
using HyperWard.Core.Tests;
using HyperWard.Gui.ViewModels;
using Xunit;
using static HyperWard.Gui.Tests.TestBroker;

namespace HyperWard.Gui.Tests;

/// <summary>Screen 3.9, the audit table, against an in-process broker with the in-memory backend.</summary>
public sealed class AuditTests
{
    [Fact]
    public void EntriesNameTheVmAndSayDenied() => UiThread.Run(async () =>
    {
        var web = Vm("web\u202e");
        await using var broker = new TestBroker(web);
        broker.Start("\"read\"");
        await using var gui = new Gui(broker);
        var audit = gui.Main.PolicyAndAudit.Audit;
        Assert.Equal("Not connected to the broker.", audit.Refresh.Reason);
        await gui.ConnectAsync();
        Assert.True(gui.Main.PolicyAndAudit.IsBuilt);

        // Nothing has been read, so nothing is known about older entries.
        Assert.Equal("Read the entries with Refresh first.", audit.LoadOlder.Reason);

        using var client = await BrokerClient.ConnectAsync(new BrokerClientOptions(broker.Pipe));
        await Assert.ThrowsAsync<BrokerException>(() => client.VmPowerAsync(web.Id, PowerAction.Start));
        await audit.Refresh.RunAsync();

        // A change is recorded twice: "started" before it runs, then the outcome.
        var row = Assert.Single(audit.Rows, r => r.Operation == "vm_power" && r.Outcome != "started");
        Assert.Equal($@"web\u202e ({web.Id.ToString("N")[..8]})", row.VirtualMachine);
        Assert.Equal("Denied: not allowed (POLICY_DENIED)", row.Outcome);
        Assert.Contains("Denied", row.AccessibleName);
        Assert.Contains(audit.Rows, r => r.Operation == "list_vms" && r.Outcome == "Done (OK)");
        Assert.Equal("", audit.Warning);
        Assert.False(audit.LoadOlder.IsEnabled);
        Assert.Equal("There are no older entries.", audit.LoadOlder.Reason);
    });

    [Fact]
    public void OlderPagesAreAppendedWithoutRepeatsAndRefreshStartsOver() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker(Vm("web"));
        broker.Start("\"read\"");
        await using var gui = new Gui(broker);
        await gui.ConnectAsync();
        using var client = await BrokerClient.ConnectAsync(new BrokerClientOptions(broker.Pipe));
        for (var i = 0; i < AuditViewModel.PageSize + 10; i++)
        {
            await client.ListVmsAsync();
        }

        var audit = gui.Main.PolicyAndAudit.Audit;
        await audit.Refresh.RunAsync();
        Assert.Equal(AuditViewModel.PageSize, audit.Rows.Count);
        Assert.Contains("older ones not loaded", audit.Status);

        await audit.LoadOlder.RunAsync();
        Assert.True(audit.Rows.Count > AuditViewModel.PageSize);
        var seqs = audit.Rows.Select(r => r.Seq).ToList();
        Assert.Equal(seqs.Distinct().OrderDescending(), seqs);
        Assert.False(audit.LoadOlder.IsEnabled);

        await audit.Refresh.RunAsync();
        Assert.Equal(AuditViewModel.PageSize, audit.Rows.Count);
        Assert.True(audit.LoadOlder.IsEnabled);
    });

    [Theory]
    [InlineData(false, "The broker keeps no audit file. This session's requests are in the activity pane.", "")]
    [InlineData(true, "", "Unreadable lines skipped in the audit file: 1.")]
    public void NoAuditFileAndCorruptLinesAreSaid(bool keep, string status, string warning) => UiThread.Run(async () =>
    {
        var dir = TestTemp.Create("hw-gui-audit");
        var path = Path.Combine(dir, "audit.jsonl");
        File.WriteAllText(path, "not a record\n");
        using var log = keep ? new AuditLog(path) : null;
        using var stop = new CancellationTokenSource();
        await using var broker = new TestBroker();
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        var server = new BrokerServer(broker.Pipe, broker.Backend, BrokerConfig.Parse($$"""{"callers":[{"sid":"{{sid}}","tiers":["read"]}]}"""), auditLog: log);
        var running = Task.Run(() => server.RunAsync(stop.Token));
        try
        {
            await using var gui = new Gui(broker);
            await gui.ConnectAsync();
            var audit = gui.Main.PolicyAndAudit.Audit;
            await audit.Refresh.RunAsync();

            Assert.Equal(warning, audit.Warning);
            Assert.Equal(keep, audit.Rows.Count > 0);
            if (!keep)
            {
                Assert.Equal(status, audit.Status);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAny(running, Task.Delay(5000));
            log?.Dispose();
            TestTemp.Delete(dir);
        }
    });

    [Fact]
    public void ACallerWithoutReadIsToldWhy() => UiThread.Run(async () =>
    {
        await using var broker = new TestBroker(Vm("web"));
        broker.Start("\"operate\"");
        await using var gui = new Gui(broker);
        gui.Main.Start();
        await UiThread.Until(() => gui.Vms.Status == "Needs tier read.", "the reason");
        var audit = gui.Main.PolicyAndAudit.Audit;

        Assert.Equal("Needs tier read.", audit.Refresh.Reason);
        Assert.Equal("Needs tier read.", audit.Status);
        await audit.Refresh.RunAsync();
        Assert.Empty(audit.Rows);
    });

    [Fact]
    public void ARecordsTextIsCleanedAndARecordWithoutACodeShowsItsPhase()
    {
        var made = Guid.NewGuid();
        var record = new AuditRecord("bad\u202etime", 1, "started", "r", "op\n", null, null, made.ToString(), new Dictionary<string, string> { ["disk"] = "d\u200b" });
        var row = new AuditRow(record, id => id == made ? "new" : null);

        Assert.Equal((@"bad\u202etime", @"op\u000a", "started", ""), (row.Time, row.Operation, row.Outcome, row.VirtualMachine));
        Assert.Equal($@"disk d\u200b, result new ({made.ToString("N")[..8]})", row.Ids);
        Assert.Equal("Error (code 42)", new AuditRow(record with { Code = 42 }, _ => null).Outcome);
    }
}
