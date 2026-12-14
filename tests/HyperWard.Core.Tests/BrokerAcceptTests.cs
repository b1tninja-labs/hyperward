using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>The broker keeps accepting whatever the callers that connect to it do.</summary>
public sealed class BrokerAcceptTests
{
    private static readonly string MySid = WindowsIdentity.GetCurrent().User!.Value;

    [Theory]
    [InlineData("", "{\"op\":\"list_vms\"}")]
    [InlineData(BrokerServer.AdminPipeSuffix, "{\"op\":\"pending\"}")]
    public async Task ClientsThatLeaveAtOnceNeitherStopTheBrokerNorLeaveThePipeNameEmpty(string suffix, string request)
    {
        var baseName = "hw-accept-" + Guid.NewGuid().ToString("N");
        var pipeName = baseName + suffix;
        var config = new BrokerConfig([(MySid, Policy.Parse("read,destructive", null))]) { ApprovalEntries = [(MySid, new HashSet<string> { "delete_vm" })] };
        using var log = new AuditLog(TestTemp.NewPath("hw-accept") + ".jsonl"); // approval needs one
        var server = new BrokerServer(baseName, new InMemoryBackend([]), config, _ => { }, auditLog: log);
        using var stop = new CancellationTokenSource();
        var running = Task.Run(() => server.RunAsync(stop.Token));
        try
        {
            using (await OpenAsync(pipeName))
            {
            }

            // Connect and leave, many times over. No timing is asserted: a probe like this can reach the broker before it has begun to
            // wait on the instance, which raises an error in the accept loop, and it can be served to its end before the next instance
            // exists, which leaves the name with no instance at all.
            for (var i = 0; i < 2000; i++)
            {
                try
                {
                    // No wait for an instance: a name with none at all is what is being looked for.
                    using var probe = new FileStream(@"\\.\pipe\" + pipeName, FileMode.Open, FileAccess.ReadWrite);
                }
                catch (IOException ex) when (ex is not FileNotFoundException)
                {
                    // Every instance is busy this instant, which is normal.
                }

                Assert.False(running.IsCompleted, "the accept loop ended: " + running.Exception?.GetBaseException().Message);
            }

            using var client = await OpenAsync(pipeName);
            await client.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"));
            using var reader = new StreamReader(client, new UTF8Encoding(false), leaveOpen: true);
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Assert.Contains("\"ok\":true", await reader.ReadLineAsync(wait.Token));
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(30)));
        }
    }

    private static async Task<NamedPipeClientStream> OpenAsync(string pipeName)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(30_000);
        return pipe;
    }
}
