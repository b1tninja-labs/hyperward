using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Broker.Client;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// A broker that is only a named pipe: it counts the connections it accepted and saw closed, and answers each request line with
/// bytes the test chooses, so the client transport can be held to what it does with them.
/// </summary>
internal sealed class FakeBroker : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<string, Task<byte[]>> _answer;
    private readonly Task _accept;
    private int _accepted;
    private int _closed;
    private int _requests;

    public FakeBroker(Func<string, Task<byte[]>> answer)
    {
        _answer = answer;
        _accept = Task.Run(AcceptAsync);
    }

    public string Pipe { get; } = "hw-s3-" + Guid.NewGuid().ToString("N");

    public int Accepted => Volatile.Read(ref _accepted);

    public int Closed => Volatile.Read(ref _closed);

    public int Requests => Volatile.Read(ref _requests);

    public static byte[] Line(string json) => Encoding.UTF8.GetBytes(json + "\n");

    public static byte[] Ok(string result = "{}") => Line("{\"ok\":true,\"result\":" + result + "}");

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAny(_accept, Task.Delay(2000));
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var server = new NamedPipeServerStream(Pipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(_stop.Token);
                Interlocked.Increment(ref _accepted);
                _ = Task.Run(() => ServeAsync(server));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ServeAsync(NamedPipeServerStream server)
    {
        try
        {
            using var reader = new StreamReader(server, Encoding.UTF8);
            while (await reader.ReadLineAsync(_stop.Token) is { } line)
            {
                Interlocked.Increment(ref _requests);
                var bytes = await _answer(line);
                await server.WriteAsync(bytes, _stop.Token);
                await server.FlushAsync(_stop.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            Interlocked.Increment(ref _closed);
            server.Dispose();
        }
    }
}

/// <summary>Third mutation sweep (docs/mutation-sweep.md): the client transport's pool, idle age, pinned connection and error mapping.</summary>
[Collection(Sweep3Serial.Name)]
public sealed class Sweep3TransportTests
{
    private static readonly JsonObject Whoami = new() { ["op"] = "whoami" };

    private static async Task<bool> Eventually(Func<bool> condition, int seconds = 10)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                return false;
            }

            await Task.Delay(10);
        }

        return true;
    }

    [Fact]
    public async Task AtMostFourIdleConnectionsAreKeptAndTheRestAreClosed()
    {
        var gate = new TaskCompletionSource();
        await using var broker = new FakeBroker(async _ =>
        {
            await gate.Task;
            return FakeBroker.Ok();
        });
        using var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10));
        var calls = Enumerable.Range(0, 6).Select(_ => transport.SendAsync(Whoami, default)).ToArray();
        Assert.True(await Eventually(() => broker.Requests == 6), "six requests did not arrive");
        gate.SetResult();
        await Task.WhenAll(calls);
        Assert.Equal(4, BrokerTransport.MaxIdle);
        Assert.Equal(4, transport.IdleCount);
        Assert.True(await Eventually(() => broker.Closed == 2), "the two surplus connections were not closed");
    }

    [Fact]
    public async Task AnIdleConnectionIsReusedUpToExactlyTheMaximumAgeAndNotPastIt()
    {
        long now = 1_000_000;
        await using var broker = new FakeBroker(_ => Task.FromResult(FakeBroker.Ok()));
        using var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10), () => Interlocked.Read(ref now));
        Assert.Equal(TimeSpan.FromSeconds(240), BrokerTransport.MaxIdleAge);

        await transport.SendAsync(Whoami, default);
        Assert.Equal(1, broker.Accepted);

        Interlocked.Add(ref now, 1000);
        await transport.SendAsync(Whoami, default);
        Assert.Equal(1, broker.Accepted); // a second old is not stale

        Interlocked.Add(ref now, 240_000);
        await transport.SendAsync(Whoami, default);
        Assert.Equal(1, broker.Accepted); // exactly the maximum age is still used

        Interlocked.Add(ref now, 240_001);
        await transport.SendAsync(Whoami, default);
        Assert.Equal(2, broker.Accepted);
        Assert.True(await Eventually(() => broker.Closed == 1), "the stale connection was not closed");
        Assert.Equal(1, transport.IdleCount);
    }

    [Fact]
    public async Task EveryStaleConnectionIsDroppedAtOnceNotJustTheFirst()
    {
        long now = 5_000_000;
        var gate = new TaskCompletionSource();
        var hold = true;
        await using var broker = new FakeBroker(async _ =>
        {
            if (Volatile.Read(ref hold))
            {
                await gate.Task;
            }

            return FakeBroker.Ok();
        });
        using var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10), () => Interlocked.Read(ref now));
        var two = new[] { transport.SendAsync(Whoami, default), transport.SendAsync(Whoami, default) };
        Assert.True(await Eventually(() => broker.Requests == 2));
        Volatile.Write(ref hold, false);
        gate.SetResult();
        await Task.WhenAll(two);
        Assert.Equal(2, transport.IdleCount);

        Interlocked.Add(ref now, 400_000);
        await transport.SendAsync(Whoami, default);
        Assert.Equal(3, broker.Accepted);
        Assert.True(await Eventually(() => broker.Closed == 2), "both stale connections must be closed");
        Assert.Equal(1, transport.IdleCount);
    }

    [Fact]
    public async Task ACallThatFinishesAfterDisposeLeavesNothingInThePool()
    {
        var gate = new TaskCompletionSource();
        await using var broker = new FakeBroker(async _ =>
        {
            await gate.Task;
            return FakeBroker.Ok();
        });
        var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10));
        var call = transport.SendAsync(Whoami, default);
        Assert.True(await Eventually(() => broker.Requests == 1));
        transport.Dispose();
        gate.SetResult();
        await call;
        Assert.Equal(0, transport.IdleCount);
        Assert.True(await Eventually(() => broker.Closed == 1), "the connection was pooled after dispose");
        await Assert.ThrowsAsync<ObjectDisposedException>(() => transport.SendAsync(Whoami, default));
    }

    [Fact]
    public async Task ASecondSubscribeClosesTheConnectionTheFirstPinnedAndDisposeClosesTheLast()
    {
        await using var broker = new FakeBroker(_ => Task.FromResult(FakeBroker.Ok()));
        var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10));
        var subscribe = new JsonObject { ["op"] = "subscribe" };
        await transport.SendAsync(subscribe, default);
        await transport.SendAsync(subscribe, default);
        Assert.Equal(2, broker.Accepted);
        Assert.True(await Eventually(() => broker.Closed == 1), "the first pinned connection was left open");
        Assert.Equal(0, transport.IdleCount);
        transport.Dispose();
        Assert.True(await Eventually(() => broker.Closed == 2), "the last pinned connection was left open");
        var raw = Assert.ThrowsAsync<BrokerException>(() => transport.SendRawAsync("{}", default));
        Assert.Equal(ErrorCode.InvalidState, (await raw).Code);
    }

    [Fact]
    public async Task ARefusedSubscribeIsAnOrdinaryErrorAndPinsNothing()
    {
        await using var broker = new FakeBroker(_ => Task.FromResult(FakeBroker.Line("{\"ok\":false,\"code\":2,\"error\":\"no\"}")));
        using var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<BrokerException>(() => transport.SendAsync(new JsonObject { ["op"] = "subscribe" }, default));
        Assert.Equal(1, transport.IdleCount);
        Assert.Equal(ErrorCode.InvalidState, (await Assert.ThrowsAsync<BrokerException>(() => transport.ReadEventAsync(default))).Code);
    }

    [Fact]
    public async Task AReplyWithNoCodeIsInternalAndOneWithNoMessageSaysSo()
    {
        await using var broker = new FakeBroker(_ => Task.FromResult(FakeBroker.Line("{\"ok\":false}")));
        using var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10));
        var ex = await Assert.ThrowsAsync<BrokerException>(() => transport.SendAsync(Whoami, default));
        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.Equal("Broker error.", ex.Message);
        Assert.Null(ex.ApprovalId);
        Assert.Null(ex.ApprovalSummary);
    }

    [Fact]
    public async Task AnApprovalRefusalCarriesTheIdAndSummaryInTheRightFields()
    {
        await using var broker = new FakeBroker(_ => Task.FromResult(FakeBroker.Line("{\"ok\":false,\"code\":11,\"error\":\"held\",\"approval_id\":\"abc\",\"summary\":\"the summary\"}")));
        using var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10));
        var ex = await Assert.ThrowsAsync<BrokerException>(() => transport.SendAsync(Whoami, default));
        Assert.True(ex.IsApprovalRequired);
        Assert.Equal(("abc", "the summary"), (ex.ApprovalId, ex.ApprovalSummary));
        Assert.Equal("held", ex.Message);
    }

    [Theory]
    [InlineData("this is not json")]
    [InlineData("[1,2]")]
    public async Task AReplyThatIsNotAnObjectIsInternalAndItsConnectionIsClosed(string reply)
    {
        await using var broker = new FakeBroker(_ => Task.FromResult(FakeBroker.Line(reply)));
        using var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10));
        var ex = await Assert.ThrowsAsync<BrokerException>(() => transport.SendAsync(Whoami, default));
        Assert.Equal(ErrorCode.Internal, ex.Code);
        Assert.Equal(0, transport.IdleCount);
        Assert.True(await Eventually(() => broker.Closed == 1), "the failed connection was left open");
    }

    [Fact]
    public async Task TheWarmUpConnectionIsKeptForTheFirstCall()
    {
        await using var broker = new FakeBroker(_ => Task.FromResult(FakeBroker.Ok()));
        using var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10));
        await transport.WarmUpAsync(default);
        Assert.Equal(1, transport.IdleCount);
        await transport.SendAsync(Whoami, default);
        Assert.Equal(1, broker.Accepted);
    }

    [Fact]
    public async Task APipeThatRefusesThisAccountIsAccessDeniedAndNotDisconnected()
    {
        var name = "hw-s3-deny-" + Guid.NewGuid().ToString("N");
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(me, PipeAccessRights.FullControl, System.Security.AccessControl.AccessControlType.Deny));
        using var server = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
        using var transport = new BrokerTransport(name, TimeSpan.FromSeconds(5));
        var ex = await Assert.ThrowsAsync<BrokerException>(() => transport.SendAsync(Whoami, default));
        Assert.Equal(ErrorCode.AccessDenied, ex.Code);
        Assert.IsType<UnauthorizedAccessException>(ex.Cause);
    }

    [Fact]
    public async Task APooledConnectionThatWasClosedUnderTheTransportIsReportedAsDisconnected()
    {
        await using var broker = new FakeBroker(_ => Task.FromResult(FakeBroker.Ok()));
        using var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(10));
        await transport.WarmUpAsync(default);
        var idle = (System.Collections.IEnumerable)typeof(BrokerTransport).GetField("_idle", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(transport)!;
        foreach (var entry in idle)
        {
            ((IDisposable)entry.GetType().GetField("Item1")!.GetValue(entry)!).Dispose();
        }

        var ex = await Assert.ThrowsAsync<BrokerException>(() => transport.SendAsync(Whoami, default));
        Assert.Equal(ErrorCode.Disconnected, ex.Code);
        Assert.IsType<ObjectDisposedException>(ex.Cause);
    }

    [Fact]
    public async Task AReplyOfExactlyTheMaximumLengthIsRead()
    {
        // 64 MiB of line before the newline: the boundary of the cap, which is a reply too long only when it is longer.
        const string head = "{\"ok\":true,\"result\":\"";
        const string tail = "\"}";
        const int sixtyFourMiB = 64 * 1024 * 1024;
        Assert.Equal(sixtyFourMiB, BrokerTransport.MaxReplyBytes);
        var padding = sixtyFourMiB - head.Length - tail.Length;
        var bytes = new byte[sixtyFourMiB + 1];
        Encoding.ASCII.GetBytes(head, bytes);
        Array.Fill(bytes, (byte)'x', head.Length, padding);
        Encoding.ASCII.GetBytes(tail, bytes.AsSpan(head.Length + padding));
        bytes[^1] = (byte)'\n';
        await using var broker = new FakeBroker(_ => Task.FromResult(bytes));
        using var transport = new BrokerTransport(broker.Pipe, TimeSpan.FromSeconds(60));
        var result = await transport.SendAsync(Whoami, default);
        Assert.Equal(padding, ((string)result!).Length);
    }
}

/// <summary>Third mutation sweep: the approval summary an operator reads, and the table of operations that can be held.</summary>
public sealed class Sweep3ApprovalTests
{
    private static string Build(JsonObject request, string? vmName = null) => ApprovalSummary.Build("create_vhd", request, vmName);

    private static JsonObject Request(string key, string value) => new() { ["op"] = "create_vhd", [key] = value };

    [Theory]
    [InlineData(260, true)]
    [InlineData(261, false)]
    public void AValueOfTwoHundredAndSixtyCharactersIsShownWholeAndOneMoreIsRefusedNotCut(int length, bool shown)
    {
        var value = new string('v', length);
        if (shown)
        {
            Assert.Contains("'" + value + "'", Build(Request("path", value)), StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => Build(Request("path", value))).Code);
        }
    }

    [Theory]
    [InlineData(60, true)]
    [InlineData(61, false)]
    public void AKeyOfSixtyCharactersIsShownWholeAndOneMoreIsRefused(int length, bool shown)
    {
        var key = new string('k', length);
        if (shown)
        {
            Assert.Contains(key + "='v'", Build(Request(key, "v")), StringComparison.Ordinal);
        }
        else
        {
            Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => Build(Request(key, "v"))).Code);
        }
    }

    [Fact]
    public void ANestedKeyOfSixtyOneCharactersIsRefusedToo()
    {
        var request = new JsonObject { ["op"] = "create_vhd", ["request"] = new JsonObject { [new string('k', 61)] = "v" } };
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => Build(request)).Code);
    }

    [Fact]
    public void TheWholeSummaryIsAtMostTwoThousandCharactersAndOneMoreIsRefused()
    {
        JsonObject WithLast(int last)
        {
            var request = new JsonObject { ["op"] = "create_vhd" };
            for (var i = 0; i < 7; i++)
            {
                request["k" + i] = new string('x', 250);
            }

            request["last"] = new string('y', last);
            return request;
        }

        var fill = 2000 - Build(WithLast(0)).Length;
        Assert.InRange(fill, 1, 260);
        Assert.Equal(2000, Build(WithLast(fill)).Length);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => Build(WithLast(fill + 1))).Code);
    }

    [Fact]
    public void AVmIdIsCutAtFortyCharactersAndAVmNameAtOneHundredButOnlyTheKeyAndValueAreRefusedWhenCut()
    {
        var request = new JsonObject { ["op"] = "vm_power", ["vm"] = new string('i', 50), ["action"] = "start" };
        var text = ApprovalSummary.Build("vm_power", request, new string('n', 100));
        Assert.StartsWith("vm_power on VM " + new string('i', 40) + "... named '" + new string('n', 100) + "': ", text, StringComparison.Ordinal);
        var longer = ApprovalSummary.Build("vm_power", request, new string('n', 101));
        Assert.Contains("named '" + new string('n', 100) + "...'", longer, StringComparison.Ordinal);
        Assert.Contains("(not found)", ApprovalSummary.Build("vm_power", request, null), StringComparison.Ordinal);
        Assert.DoesNotContain("named ''", ApprovalSummary.Build("vm_power", request, null), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("password")]
    [InlineData("db_Secret")]
    [InlineData("apiToken")]
    [InlineData("Credentials")]
    [InlineData("ssh_key")]
    [InlineData("user_data")]
    [InlineData("PASSWORD")]
    [InlineData("TOKEN")]
    public void AKeyThatSuggestsASecretIsNeverShownAtTheTopOrInsideAnObject(string key)
    {
        var request = new JsonObject
        {
            ["op"] = "create_vhd",
            [key] = "hunter2",
            ["request"] = new JsonObject { [key] = "hunter3", ["size_gb"] = "5" },
        };
        var text = Build(request);
        Assert.DoesNotContain("hunter", text, StringComparison.Ordinal);
        Assert.DoesNotContain(key, text, StringComparison.Ordinal);
        Assert.Contains("size_gb='5'", text, StringComparison.Ordinal);
    }

    [Fact]
    public void QuotesBackslashesControlFormatSeparatorAndPrivateUseCharactersAreEscapedVisibly()
    {
        var value = "a'b\\c" + char.ConvertFromUtf32(0x2028) + "d" + char.ConvertFromUtf32(0xE000) + "e" + char.ConvertFromUtf32(7) + "f" + char.ConvertFromUtf32(0x200B) + "g" + char.ConvertFromUtf32(0xE0041) + char.ConvertFromUtf32(0xF0000) + "h" + char.ConvertFromUtf32(0x2029) + "i";
        var expected = "a\\u0027b\\u005Cc\\u2028d\\uE000e\\u0007f\\u200Bg\\U000E0041\\U000F0000h\\u2029i";
        Assert.Equal(expected, ApprovalSummary.Clean(value, 260));
        Assert.Contains("'" + expected + "'", Build(Request("path", value)), StringComparison.Ordinal);
    }

    [Fact]
    public void AnArrayIsShownElementByElementAndANumberAsItIs()
    {
        var request = new JsonObject { ["op"] = "create_vhd", ["disks"] = new JsonArray("a", "b'c"), ["size_gb"] = 5, ["flag"] = true, ["none"] = null };
        var text = Build(request);
        Assert.Contains("disks=['a', 'b\\u0027c']", text, StringComparison.Ordinal);
        Assert.Contains("size_gb=5", text, StringComparison.Ordinal);
        Assert.Contains("flag=true", text, StringComparison.Ordinal);
        Assert.Contains("none=null", text, StringComparison.Ordinal);
    }

    [Fact]
    public void CleanCutsAfterTheLimitAndNotBefore()
    {
        Assert.Equal("abc", ApprovalSummary.Clean("abc", 3));
        Assert.Equal("abc...", ApprovalSummary.Clean("abcd", 3));
    }

    [Fact]
    public void TheTableOfOperationsThatCanBeHeldIsPinnedRowForRow()
    {
        var expected = new (string Op, Tier Tier, bool NamesVm)[]
        {
            ("vm_power", Tier.Operate, true), ("create_checkpoint", Tier.Operate, true), ("apply_checkpoint", Tier.Operate, true),
            ("delete_checkpoint", Tier.Destructive, true), ("delete_vm", Tier.Destructive, true), ("delete_vswitch", Tier.Destructive, false),
            ("create_vm", Tier.Provision, false), ("create_vhd", Tier.Provision, false), ("attach_vm_disk", Tier.Provision, true),
            ("detach_vm_disk", Tier.Provision, true), ("modify_vm", Tier.Provision, true), ("set_host_settings", Tier.Provision, false),
            ("export_vm", Tier.Provision, true), ("import_vm", Tier.Provision, false), ("create_vswitch", Tier.Provision, false),
            ("add_vm_nic", Tier.Provision, true), ("connect_vm_nic", Tier.Provision, true), ("remove_vm_nic", Tier.Provision, true),
            ("add_vm_dvd_drive", Tier.Provision, true), ("insert_vm_dvd", Tier.Provision, true), ("eject_vm_dvd", Tier.Provision, true),
            ("remove_vm_dvd_drive", Tier.Provision, true),
        };
        Assert.Equal(expected.Select(e => e.Op).Order(StringComparer.Ordinal), ApprovalOps.All);
        foreach (var (op, tier, namesVm) in expected)
        {
            Assert.True(ApprovalOps.TryGet(op, out var spec), op);
            Assert.Equal((tier, namesVm), (spec.Tier, spec.NamesVm));
        }

        Assert.False(ApprovalOps.TryGet("VM_POWER", out _));
        Assert.False(ApprovalOps.TryGet("list_vms", out _));
    }

    [Fact]
    public void ATierTokenExpandsToItsOperationsAndAnOperationTokenToItselfAfterTrimmingButNeverWithADifferentCase()
    {
        Assert.Equal(["delete_checkpoint", "delete_vm", "delete_vswitch"], ApprovalOps.Expand(" destructive ").Order(StringComparer.Ordinal));
        Assert.Equal(["delete_vm"], ApprovalOps.Expand("  delete_vm\t"));
        Assert.Equal(["vm_power", "create_checkpoint", "apply_checkpoint"], ApprovalOps.Expand("operate").ToArray());
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => ApprovalOps.Expand("DELETE_VM")).Code);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => ApprovalOps.Expand("read")).Code);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => ApprovalOps.Expand("guest-exec")).Code);
    }
}

/// <summary>Third mutation sweep: the service's start and stop discipline.</summary>
[Collection(Sweep3Serial.Name)]
public sealed class Sweep3ServiceTests
{
    [Fact]
    public async Task ARunThatThrowsCancellationOnItsOwnIsAFailureNotAQuietStop()
    {
        var reported = new TaskCompletionSource<Exception?>();
        var lifetime = new ServiceLifetime(_ => throw new OperationCanceledException("not ours"), reported.SetResult, TimeSpan.FromSeconds(10));
        lifetime.Start();
        var failure = await reported.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsType<OperationCanceledException>(failure);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void TheServiceExitCodeIsNonZeroOnlyWhenTheRunFailed(bool failed, int expected)
    {
        var server = new BrokerServer("unused", new InMemoryBackend([]), new BrokerConfig([]));
        using var service = new BrokerService(server);
        var ended = typeof(BrokerService).GetMethod("Ended", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        try
        {
            ended.Invoke(service, [failed ? new IOException("pipe name is taken") : null]);
        }
        catch (System.Reflection.TargetInvocationException)
        {
            // Stop() has no Service Control Manager behind it here; the exit code was set before it.
        }

        Assert.Equal(expected, service.ExitCode);
        Assert.Equal("hyperward-broker", BrokerService.Name);
    }

    [Fact]
    public async Task StopDoesNotWaitForTheTaskItIsRunningOnAndAWaitIsBoundedByTheStopWait()
    {
        // A run that ends by itself calls onEnded, which stops the service from that very task: Stop must see it as finished.
        ServiceLifetime? lifetime = null;
        var stopped = new TaskCompletionSource<bool>();
        lifetime = new ServiceLifetime(_ => Task.CompletedTask, _ => stopped.SetResult(lifetime!.Stop()), TimeSpan.FromSeconds(30));
        lifetime.Start();
        Assert.True(await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        // A run that does not end in time is reported as not finished, after about the stop wait and not at once.
        var hung = new TaskCompletionSource();
        var slow = new ServiceLifetime(async _ => await hung.Task, _ => { }, TimeSpan.FromMilliseconds(400));
        slow.Start();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(slow.Stop());
        Assert.True(watch.ElapsedMilliseconds >= 300, watch.ElapsedMilliseconds + " ms");
        hung.SetResult();
    }
}
