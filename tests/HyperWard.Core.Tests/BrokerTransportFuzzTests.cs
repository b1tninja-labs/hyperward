using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using HyperWard.Broker.Client;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// Seeded randomised tests of the broker client's frame reader and reply handling, against a scripted fake broker on a real pipe: replies
/// split at every byte boundary or at random places, cut off without a newline, oversized, not UTF-8, not JSON, not an object, with the
/// fields of the wrong type. The invariants: a call returns the reply's result or throws <see cref="BrokerException"/>, nothing else, always
/// within a deadline; and only a reply that says <c>ok</c> in plain <c>true</c> is ever taken for a success.
/// </summary>
public sealed class BrokerTransportFuzzTests : IAsyncLifetime
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _servers = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAll(_servers.Select(s => Task.WhenAny(s, Task.Delay(3000))));
        _stop.Dispose();
    }

    private delegate Task<bool> Reply(Stream pipe, CancellationToken cancel);

    /// <summary>A pipe server that, for every request line it reads, runs the next scripted reply. The reply says whether to keep the connection.</summary>
    private sealed class FakeBroker
    {
        public required string Pipe { get; init; }

        public ConcurrentQueue<Reply> Script { get; } = new();
    }

    private FakeBroker StartFake()
    {
        var fake = new FakeBroker { Pipe = "hw-tfuzz-" + Guid.NewGuid().ToString("N") };
        _servers.Add(Task.Run(async () =>
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var pipe = new NamedPipeServerStream(fake.Pipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await pipe.WaitForConnectionAsync(_stop.Token);
                    _ = Task.Run(async () =>
                    {
                        await using (pipe)
                        {
                            try
                            {
                                while (await ReadRequestAsync(pipe) && fake.Script.TryDequeue(out var reply))
                                {
                                    if (!await reply(pipe, _stop.Token))
                                    {
                                        return;
                                    }
                                }
                            }
                            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
                            {
                            }
                        }
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
        }));
        return fake;
    }

    private static async Task<bool> ReadRequestAsync(Stream pipe)
    {
        var one = new byte[1];
        var any = false;
        while (true)
        {
            if (await pipe.ReadAsync(one) == 0)
            {
                return false;
            }

            any = true;
            if (one[0] == (byte)'\n')
            {
                return any;
            }
        }
    }

    /// <summary>Writes the bytes in the given pieces, flushing between them so the client sees separate reads where the pipe lets it.</summary>
    private static Reply Pieces(byte[] bytes, int[] cuts, bool keepOpen = true, int delayMs = 0) => async (pipe, cancel) =>
    {
        var from = 0;
        foreach (var cut in cuts.Where(c => c > 0 && c < bytes.Length).Distinct().Order().Append(bytes.Length))
        {
            await pipe.WriteAsync(bytes.AsMemory(from, cut - from), cancel);
            await pipe.FlushAsync(cancel);
            from = cut;
            if (from < bytes.Length)
            {
                if (delayMs > 0)
                {
                    await Task.Delay(delayMs, cancel);
                }
                else
                {
                    await Task.Yield();
                }
            }
        }

        return keepOpen;
    };

    private static T Block<T>(Task<T> task)
    {
        Assert.True(task.Wait(Deadline), "the call did not finish within the deadline");
        return task.Result;
    }

    /// <summary>One request through a transport. Anything but a result or a <see cref="BrokerException"/> fails the test.</summary>
    private static (JsonNode? Result, BrokerException? Error) Call(BrokerTransport transport, string op = "x")
    {
        using var cts = new CancellationTokenSource(Deadline);
        try
        {
            return (Block(transport.SendAsync(new JsonObject { ["op"] = op }, cts.Token)), null);
        }
        catch (AggregateException e) when (e.InnerException is BrokerException b)
        {
            return (null, b);
        }
        catch (BrokerException b)
        {
            return (null, b);
        }
    }

    // ---- boundaries --------------------------------------------------------------------------------------------------------------

    private static readonly byte[] GoodReply = Encoding.UTF8.GetBytes("{\"ok\":true,\"result\":{\"s\":\"héllo ✓ \U0001F600 日本\",\"n\":[1,2,3],\"nested\":{\"a\":null}}}\n");

    [Fact]
    public void AReplySplitAtEveryByteBoundaryIsReadWholeAndOneCutShortIsDisconnected()
    {
        var fake = StartFake();
        using var transport = new BrokerTransport(fake.Pipe, TimeSpan.FromSeconds(5));
        var expected = JsonNode.Parse(GoodReply.AsSpan(0, GoodReply.Length - 1))!["result"]!.ToJsonString();

        // One connection serves them all, so the buffer's bookkeeping is exercised from every starting state.
        for (var cut = 1; cut < GoodReply.Length; cut++)
        {
            fake.Script.Enqueue(Pieces(GoodReply, [cut], delayMs: 1));
            var (result, error) = Call(transport);
            Assert.True(error is null, $"cut at {cut}: {error?.Message}");
            Assert.Equal(expected, result!.ToJsonString());
        }

        // The same reply with its end missing: a newline never comes, the broker hangs up.
        for (var length = 0; length < GoodReply.Length - 1; length += Math.Max(1, length / 7 + 1))
        {
            fake.Script.Enqueue(Pieces(GoodReply[..length], [length / 2], keepOpen: false));
            var (result, error) = Call(transport);
            Assert.Null(result);
            Assert.Equal(ErrorCode.Disconnected, error!.Code);
        }

    }

    [Fact]
    public void ManyRepliesBackToBackOnOneConnectionKeepTheirBoundaries()
    {
        var fake = StartFake();
        using var transport = new BrokerTransport(fake.Pipe, TimeSpan.FromSeconds(5));
        Fuzz.Run(
            "transport-boundaries",
            (rng, i, describe) =>
            {
                var payload = new string(rng.Pick('a', 'é', '日'), rng.Pick(0, 1, 100, 4000, 9000)) + (rng.OneIn(4) ? "\\n\\u0000" : "");
                var reply = Encoding.UTF8.GetBytes($"{{\"ok\":true,\"result\":{{\"i\":{i},\"p\":\"{payload}\"}}}}\n");
                var cuts = Enumerable.Range(0, rng.Between(0, 4)).Select(_ => rng.Next(reply.Length)).ToArray();
                describe($"{reply.Length} bytes cut at {string.Join(",", cuts)}");
                fake.Script.Enqueue(Pieces(reply, cuts));
                var (result, error) = Call(transport);
                Assert.True(error is null, error?.Message);
                Assert.Equal(i, (int)result!["i"]!);
                Assert.Equal(payload.Replace("\\n", "\n").Replace("\\u0000", "\0"), (string)result["p"]!);
            },
            count: Math.Min(Fuzz.Iterations, 400));
    }

    // ---- hostile replies ---------------------------------------------------------------------------------------------------------

    /// <summary>A reply a hostile or broken broker might send, and whether a call may succeed on it.</summary>
    private static (byte[] Bytes, bool MaySucceed, string Name) Hostile(FuzzRng rng)
    {
        static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
        var nl = Utf8("\n");
        byte[] Line(string s) => [.. Utf8(s), .. nl];
        switch (rng.Next(22))
        {
            case 0: return (Line("{\"ok\":true,\"result\":{\"v\":" + rng.Between(0, 99) + "}}"), true, "valid");
            case 1: return (Line("{\"ok\":false,\"code\":" + rng.Pick(1, 3, 9, 11, 99, 0, -1, 12345) + ",\"error\":\"" + rng.Text("abc d", 20) + "\"}"), false, "error reply");
            case 2: return (Line("{\"ok\":false,\"code\":11,\"error\":\"held\",\"approval_id\":" + rng.Pick("\"abc\"", "5", "null", "[]") + ",\"summary\":" + rng.Pick("\"s\"", "7", "{}") + "}"), false, "approval reply");
            case 3: return (Line(rng.Pick("[]", "null", "\"text\"", "5", "true", "[{\"ok\":true}]")), false, "not an object");
            case 4: return (Line(rng.Pick("", "   ", "\t")), false, "empty line");
            case 5: return ([.. Utf8("{\"ok\":true,\"result\":\""), 0xFF, 0xFE, 0xC3, 0x28, .. Utf8("\"}"), .. nl], true, "invalid utf-8 inside a string");
            case 6: return ([.. Utf8("{\"ok\":"), 0xFF, .. Utf8(" true}"), .. nl], false, "invalid utf-8 outside a string");
            case 7: return (Line(rng.Pick("{\"ok\":true,\"result\":", "{\"ok\":", "{", "{\"ok\":true,\"result\":{\"a\":[1,2", "{\"ok\":tru}")), false, "truncated json");
            case 8: return (Line("{\"ok\":false,\"ok\":true,\"result\":1}"), false, "ok repeated, first false");
            case 9: return (Line("{\"ok\":true,\"ok\":false,\"code\":3,\"error\":\"x\"}"), false, "ok repeated, first true");
            case 10: return (Line("{\"ok\":true,\"result\":1,\"result\":2}"), false, "result repeated");
            case 11: return (Line(string.Concat(Enumerable.Repeat("[", rng.Pick(30, 70, 500))) + string.Concat(Enumerable.Repeat("]", rng.Pick(30, 70, 500)))), false, "deep nesting");
            case 12: return (Line("{\"ok\":true,\"result\":" + string.Concat(Enumerable.Repeat("[", rng.Pick(10, 60, 70, 500))) + string.Concat(Enumerable.Repeat("]", rng.Pick(10, 60, 70, 500))) + "}"), true, "deep result");
            case 13: return (Line("{\"ok\":" + rng.Pick("\"true\"", "1", "null", "[true]", "{\"v\":true}", "\"\"", "0") + ",\"result\":5}"), false, "ok of the wrong type");
            case 14: return (Line("{\"result\":5}"), false, "no ok");
            case 15: return (Line("{\"ok\":false,\"code\":" + rng.Pick("\"x\"", "1e99", "null", "2147483648", "1.5", "[]", "{}", "true", "-1e999") + ",\"error\":" + rng.Pick("5", "null", "[\"a\"]", "\"m\"") + "}"), false, "error with odd fields");
            case 16: return (Line("{\"ok\":true}"), true, "ok with no result");
            case 17: return ([0xEF, 0xBB, 0xBF, .. Line("{\"ok\":true,\"result\":1}")], true, "byte order mark");
            case 18: return (Utf8("{\"ok\":true,\"result\":1}\r\n"), true, "crlf");
            case 19: return (Line("{\"ok\":true,\"result\":\"" + new string('x', rng.Pick(5000, 70_000, 2_000_000)) + "\"}"), true, "large");
            case 20: return (Line("{\"ok\":true,\"result\":1}\0"), false, "nul after the object");
            default: return (Line("{\"ok\":true,\"result\":1} {\"ok\":true,\"result\":2}"), false, "two objects on a line");
        }
    }

    [Fact]
    public void AHostileReplyIsAResultOrABrokerExceptionAndOnlyPlainTrueIsASuccess()
    {
        var fake = StartFake();
        using var transport = new BrokerTransport(fake.Pipe, TimeSpan.FromSeconds(5));
        Fuzz.Run(
            "transport-hostile",
            (rng, _, describe) =>
            {
                var (bytes, maySucceed, name) = Hostile(rng);
                var cuts = Enumerable.Range(0, rng.Between(0, 3)).Select(_ => rng.Next(bytes.Length)).ToArray();
                describe($"{name}, {bytes.Length} bytes, cut at {string.Join(",", cuts)}");
                fake.Script.Enqueue(Pieces(bytes, cuts));
                var (result, error) = Call(transport);
                if (error is not null)
                {
                    Assert.NotNull(error.Message);
                    return;
                }

                Assert.True(maySucceed, $"'{name}' was taken for a success");
            },
            count: Math.Min(Fuzz.Iterations, 500));
    }

    /// <summary>
    /// Regression, found by the hostile-reply fuzz: a reply that repeated a member made <see cref="JsonNode"/> throw
    /// <see cref="ArgumentException"/> from the first code that read it (not a <see cref="BrokerException"/>), after the call had
    /// returned, with its connection neither pooled nor closed.
    /// </summary>
    [Theory]
    [InlineData("{\"ok\":true,\"ok\":false,\"code\":3,\"error\":\"x\"}")]
    [InlineData("{\"ok\":true,\"result\":1,\"result\":2}")]
    [InlineData("{\"ok\":true,\"result\":{\"a\":1,\"a\":2}}")]
    [InlineData("{\"ok\":true,\"result\":[{\"b\":{\"c\":1,\"c\":1}}]}")]
    public void ARepeatedMemberInAReplyIsABrokerExceptionAndTheConnectionIsClosedNotHeld(string reply)
    {
        var fake = StartFake();
        using var transport = new BrokerTransport(fake.Pipe, TimeSpan.FromSeconds(5));
        fake.Script.Enqueue(Pieces(Encoding.UTF8.GetBytes(reply + "\n"), []));
        var (result, error) = Call(transport);
        Assert.Null(result);
        Assert.Equal(ErrorCode.Internal, error!.Code);
        Assert.Equal(0, transport.IdleCount);

        fake.Script.Enqueue(Pieces(GoodReply, []));
        Assert.Null(Call(transport).Error);
    }

    [Fact]
    public void ATypedCallOnAHostileResultIsAResultOrABrokerExceptionToo()
    {
        var fake = StartFake();
        using var client = new BrokerClient(new BrokerTransport(fake.Pipe, TimeSpan.FromSeconds(5)));
        string[] results =
        [
            "null", "5", "\"x\"", "[]", "{}", "{\"vm_id\":\"nope\",\"width\":1,\"height\":1,\"format\":\"png\",\"data\":\"AA==\"}",
            "{\"vm_id\":\"00000000-0000-0000-0000-000000000001\",\"width\":\"w\",\"height\":1,\"format\":\"png\",\"data\":\"AA==\"}",
            "{\"vm_id\":\"00000000-0000-0000-0000-000000000001\",\"width\":99999999999,\"height\":1,\"format\":\"png\",\"data\":\"AA==\"}",
            "{\"vm_id\":\"00000000-0000-0000-0000-000000000001\",\"width\":1,\"height\":1,\"format\":null,\"data\":null}",
            "{\"vm_id\":\"00000000-0000-0000-0000-000000000001\",\"width\":1,\"height\":1,\"format\":\"png\",\"data\":\"AA==\"}",
            "{\"vm_id\":\"00000000-0000-0000-0000-000000000001\",\"width\":1,\"width\":2,\"height\":1,\"format\":\"png\",\"data\":\"AA==\"}",
            "{\"vm_id\":[1],\"width\":1.5,\"height\":-1,\"format\":5,\"data\":{}}",
        ];
        Fuzz.Run(
            "transport-typed",
            (rng, _, describe) =>
            {
                var result = rng.Pick(results);
                describe(result);
                fake.Script.Enqueue(Pieces(Encoding.UTF8.GetBytes($"{{\"ok\":true,\"result\":{result}}}\n"), [rng.Next(40)]));
                try
                {
                    var info = Block(client.GetThumbnailAsync(Guid.NewGuid(), 1, 1));
                    Assert.NotNull(info);
                }
                catch (AggregateException e) when (e.InnerException is BrokerException)
                {
                }
                catch (BrokerException)
                {
                }
            },
            count: Math.Min(Fuzz.Iterations, 200));
    }

    [Fact]
    public void AReplyThatNeverEndsIsRefusedAtTheLimitAndNotHeldInMemoryWithoutBound()
    {
        var fake = StartFake();
        using var transport = new BrokerTransport(fake.Pipe, TimeSpan.FromSeconds(5));
        fake.Script.Enqueue(async (pipe, cancel) =>
        {
            var chunk = new byte[1024 * 1024];
            Array.Fill(chunk, (byte)'x');
            try
            {
                // Just over the limit, with no newline: the client must give up rather than read for ever.
                for (var sent = 0; sent <= BrokerTransport.MaxReplyBytes + 2 * chunk.Length; sent += chunk.Length)
                {
                    await pipe.WriteAsync(chunk, cancel);
                }

                await pipe.FlushAsync(cancel);
                await Task.Delay(Deadline, cancel);
            }
            catch (IOException)
            {
            }

            return false;
        });
        var (result, error) = Call(transport);
        Assert.Null(result);
        Assert.Equal(ErrorCode.Disconnected, error!.Code);
        Assert.Contains("too long", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, transport.IdleCount);

        // The transport is still usable afterwards: a later call opens a new connection.
        fake.Script.Enqueue(Pieces(GoodReply, []));
        Assert.Null(Call(transport).Error);
    }

    // ---- lines pushed after subscribe ----------------------------------------------------------------------------------------------

    [Fact]
    public void PushedLinesAreReadWholeOrRefusedWithABrokerExceptionAndEndOfStreamIsNull()
    {
        Fuzz.Run(
            "transport-events",
            (rng, _, describe) =>
            {
                var fake = StartFake();
                using var transport = new BrokerTransport(fake.Pipe, TimeSpan.FromSeconds(5));
                var events = new List<(byte[] Bytes, string Kind)>();
                for (var i = rng.Between(0, 4); i > 0; i--)
                {
                    var (bytes, _, name) = Hostile(rng);
                    events.Add(rng.OneIn(2)
                        ? (Encoding.UTF8.GetBytes($"{{\"event\":\"vm\",\"seq\":{i},\"vm\":\"x\",\"change\":\"state\"}}\n"), "event")
                        : (bytes, name));
                }

                describe(string.Join(" | ", events.Select(e => e.Kind)));
                var all = events.SelectMany(e => e.Bytes).ToArray();
                var cuts = Enumerable.Range(0, rng.Between(0, 4)).Select(_ => rng.Next(Math.Max(1, all.Length))).ToArray();
                var subscribeReply = Encoding.UTF8.GetBytes("{\"ok\":true,\"result\":{\"poll_ms\":0,\"queue\":8,\"vms\":[]}}\n");
                fake.Script.Enqueue(Pieces([.. subscribeReply, .. all], cuts.Append(subscribeReply.Length).ToArray(), keepOpen: false));

                var (result, error) = Call(transport, "subscribe");
                Assert.True(error is null, error?.Message);
                Assert.NotNull(result);

                // Lines until the broker hangs up: each is an object or a BrokerException, then null, never anything else and never a hang.
                for (var n = 0; n < events.Count + 2; n++)
                {
                    using var cts = new CancellationTokenSource(Deadline);
                    try
                    {
                        var line = Block(transport.ReadEventAsync(cts.Token));
                        if (line is null)
                        {
                            return;
                        }
                    }
                    catch (AggregateException e) when (e.InnerException is BrokerException)
                    {
                    }
                    catch (BrokerException)
                    {
                    }
                }

                // Past the last line, the stream is at its end (null) or the reader reports an error; once more must not hang.
                using var last = new CancellationTokenSource(Deadline);
                try
                {
                    Block(transport.ReadEventAsync(last.Token));
                }
                catch (AggregateException e) when (e.InnerException is BrokerException)
                {
                }
                catch (BrokerException)
                {
                }
            },
            count: Math.Min(Fuzz.Iterations, 120));
    }
}
