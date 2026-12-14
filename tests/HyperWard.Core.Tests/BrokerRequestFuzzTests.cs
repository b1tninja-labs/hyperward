using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// Seeded randomised tests of the broker's request handling for the operations added with the GUI: <c>expect_state</c> on the state-changing
/// operations, <c>subscribe</c> and <c>get_thumbnail</c>. The requests are text (so a repeated member, a number no type holds or
/// a lone surrogate can be written). The invariants: <c>Handle</c> always returns one reply that parses, never <see cref="ErrorCode.Internal"/>
/// (which is what an exception that is not a <see cref="HyperWardException"/> turns into), within a deadline; and nothing succeeds that the
/// caller's policy or the request's own precondition would have refused.
/// </summary>
public sealed class BrokerRequestFuzzTests : IDisposable
{
    private static readonly string MySid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
    private static readonly Guid VmA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid VmB = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid VmC = Guid.Parse("00000000-0000-0000-0000-00000000000c");
    private static readonly Guid[] AllVms = [VmA, VmB, VmC];

    private readonly List<IDisposable> _cleanup = [];

    public void Dispose()
    {
        foreach (var c in _cleanup)
        {
            c.Dispose();
        }
    }

    private static readonly string[] ExpectNames = ["Running", "Off", "Saved", "Paused", "Transitioning"];

    private static BrokerServer.Caller Me(Policy p) => new("DOM\\me", [MySid], p);

    private (BrokerServer Server, InMemoryBackend Backend) Rig()
    {
        var backend = new InMemoryBackend(
        [
            new VmInfo(VmA, "alpha", VmState.Running, 2, 512, 3),
            new VmInfo(VmB, "beta", VmState.Off, 2, 0, 0),
            new VmInfo(VmC, "gamma", VmState.Saved, 2, 0, 0),
        ]);
        var server = new BrokerServer("unused", backend, new BrokerConfig([]) { EventPollInterval = TimeSpan.Zero });
        _cleanup.Add(server.Events);
        return (server, backend);
    }

    /// <summary>The three policies every request runs under: read only, operate on one VM, everything but guest-exec.</summary>
    private static Policy[] Policies { get; } =
    [
        Policy.Parse("read", null),
        Policy.Parse("read,operate", VmA.ToString()),
        Policy.Parse("read,operate,provision,destructive", null),
    ];

    private static string Snapshot(InMemoryBackend backend) =>
        string.Join("|", backend.ListVms().OrderBy(v => v.Id).Select(v => $"{v.Id:N}:{v.Name}:{v.State}"));

    /// <summary>Runs one request with a deadline: a hang is a failure that names the request, not a hung test run.</summary>
    private static string Handle(BrokerServer server, BrokerServer.Caller caller, string line, BrokerServer.StreamSlot? slot = null)
    {
        var task = Task.Run(() => server.Handle(caller, line, slot));
        Assert.True(task.Wait(TimeSpan.FromSeconds(20)), "Handle did not return within 20 seconds");
        return task.Result;
    }

    private static JsonObject ParseReply(string reply)
    {
        var node = JsonNode.Parse(reply);
        var obj = Assert.IsType<JsonObject>(node);
        Assert.True(obj["ok"] is JsonValue, "reply has no ok: " + Fuzz.Show(reply));
        return obj;
    }

    private static ErrorCode CodeOf(JsonObject reply) => (ErrorCode)(int)reply["code"]!;

    // ---- request text ------------------------------------------------------------------------------------------------------------

    /// <summary>A JSON value as raw text, from the shapes a request member is wrong in: types, sizes, nesting and encodings.</summary>
    private static string Value(FuzzRng rng, int depth = 0)
    {
        switch (rng.Next(depth > 3 ? 14 : 20))
        {
            case 0: return "null";
            case 1: return "true";
            case 2: return "false";
            case 3: return rng.Pick("0", "-1", "1", "1.5", "-0", "1e999", "1E2", "100.0", "2147483648", "-2147483649", "123456789012345678901234567890");
            case 4: return "\"\"";
            case 5: return "\"" + rng.Text("abcXYZ019 _-", rng.Between(1, 30)) + "\"";
            case 6: return rng.Pick("\"\\ud800\"", "\"\\udc00x\"", "\"\\u0000\"", "\"a\\nb\"", "\"\\u202e\"", "\"日本語\"", "\"\\/\"", "\"\\uD83D\\uDE00\"");
            case 7: return "\"" + new string(rng.Pick('a', 'é', '日'), rng.Pick(300, 5000, 70_000)) + "\"";
            case 8: return rng.Pick(ExpectNames.Select(n => "\"" + n + "\"").ToArray());
            case 9: return "\"" + rng.Pick(ExpectNames).ToLowerInvariant() + "\"";
            case 10: return "\"" + Guid.NewGuid() + "\"";
            case 11: return "[]";
            case 12: return "{}";
            case 13: return "\"" + rng.Pick(ExpectNames) + " \"";
            case 14: return "[" + string.Join(",", Enumerable.Range(0, rng.Between(0, 3)).Select(_ => Value(rng, depth + 1))) + "]";
            case 15: return "{" + string.Join(",", Enumerable.Range(0, rng.Between(0, 3)).Select(i => $"\"k{i}\":" + Value(rng, depth + 1))) + "}";
            case 16: return string.Concat(Enumerable.Repeat("[", rng.Pick(30, 63, 64, 65, 200))) + string.Concat(Enumerable.Repeat("]", rng.Pick(30, 63, 64, 65, 200)));
            case 17: return "{\"state\":" + Value(rng, depth + 1) + "}";
            case 18: return rng.Pick("nul", "tru", "01", "+1", "NaN", "Infinity", "'x'", "\"unterminated", "{,}", "[1,]", "1 2");
            default: return "\"" + string.Concat(Enumerable.Range(0, rng.Between(1, 6)).Select(_ => rng.Pick("\\u0001", "\\t", "\\\\", "\\\"", "q"))) + "\"";
        }
    }

    private static string Key(string k) => "\"" + k + "\"";

    /// <summary>Members of a request in a random order, now and then with one repeated or an unknown one added.</summary>
    private static string Compose(FuzzRng rng, List<(string Key, string Raw)> members)
    {
        if (rng.OneIn(8))
        {
            members.Add((rng.Pick("junk", "x", "width ", "Expect_State", "EXPECT_STATE"), Value(rng)));
        }

        if (rng.OneIn(10) && members.Count > 0)
        {
            var again = members[rng.Next(members.Count)];
            members.Add((again.Key, Value(rng)));
        }

        for (var i = members.Count - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (members[i], members[j]) = (members[j], members[i]);
        }

        return "{" + string.Join(",", members.Select(m => Key(m.Key) + ":" + m.Raw)) + "}";
    }

    /// <summary>Usually <paramref name="plain"/>; otherwise some random value, and <paramref name="isPlain"/> says which.</summary>
    private static string PlainOrOdd(FuzzRng rng, string plain, out bool isPlain)
    {
        isPlain = rng.Next(3) != 0;
        return isPlain ? plain : Value(rng);
    }

    // ---- expect_state ------------------------------------------------------------------------------------------------------------

    [Fact]
    public void RequestsWithExpectStateNeverCrashAndNeverRunWhenTheGuardOrThePolicyRefuses()
    {
        var statefulOps = OpCatalog.All.Where(o => o.ExpectState).Select(o => o.Op).ToArray();
        var otherOps = OpCatalog.All.Where(o => !o.ExpectState && o.Op is not "subscribe" and not "audit_tail").Select(o => o.Op).ToArray();
        Fuzz.Run(
            "broker-expect-state",
            (rng, _, describe) =>
            {
                var (server, backend) = Rig();
                var policy = rng.Pick(Policies);
                var caller = Me(policy);

                var stateful = rng.Next(4) != 0;
                var op = stateful ? rng.Pick(statefulOps) : rng.Pick(otherOps);
                var vmId = rng.Pick(AllVms);
                var vmRaw = PlainOrOdd(rng, Key(vmId.ToString()), out var vmPlain);
                var actual = backend.ListVms().Single(v => v.Id == vmId).State;

                var members = new List<(string, string)> { ("op", Key(op)), ("vm", vmRaw) };
                string? expectRaw = null;
                if (rng.Next(5) != 0)
                {
                    expectRaw = rng.OneIn(2) ? Key(rng.Pick(ExpectNames)) : Value(rng);
                    members.Add(("expect_state", expectRaw));
                }

                members.Add(("action", Key(rng.Pick("start", "stop", "turn_off", "pause", "save", "reset", "nope"))));
                members.Add(("checkpoint", Key(Guid.NewGuid().ToString())));
                members.Add(("name", Key("n")));
                members.Add(("confirm_name", Key(rng.Pick("alpha", "beta", "gamma", "x"))));
                var line = Compose(rng, members);
                describe(line);

                var before = Snapshot(backend);
                var reply = ParseReply(Handle(server, caller, line));
                var ok = (bool)reply["ok"]!;
                if (!ok)
                {
                    Assert.NotEqual(ErrorCode.Internal, CodeOf(reply));
                }

                var after = Snapshot(backend);
                var wellFormedExpect = expectRaw is not null && ExpectNames.Contains(expectRaw.Trim('"')) && expectRaw.StartsWith('"') && expectRaw.EndsWith('"');
                var matchingExpect = wellFormedExpect && expectRaw!.Trim('"') == actual.ToString();

                if (!stateful && expectRaw is not null && line.Contains("\"expect_state\"", StringComparison.Ordinal))
                {
                    // An operation the table does not mark must refuse the member rather than ignore it.
                    Assert.False(ok, "an operation that takes no expect_state ran with one");
                }

                if (stateful && ok && expectRaw is not null && line.Contains("\"expect_state\"", StringComparison.Ordinal) && IsOnlyMember(line, "expect_state"))
                {
                    Assert.True(matchingExpect, $"ran with expect_state {expectRaw} while the VM was {actual}");
                }

                if (ok && stateful)
                {
                    // Whatever ran needed the tier, on this VM.
                    Assert.True(vmPlain, "a state-changing operation ran for a vm member that is not a VM id");
                    Assert.True(policy.Allows(OpCatalog.Find(op)!.Tier!.Value, vmId), "ran for a caller with no grant on the VM");
                }

                if (ReferenceEquals(policy, Policies[0]))
                {
                    Assert.Equal(before, after);
                }

                if (ReferenceEquals(policy, Policies[1]))
                {
                    // Scoped to VM A: the others are never touched.
                    Assert.Equal(StateOf(before, VmB), StateOf(after, VmB));
                    Assert.Equal(StateOf(before, VmC), StateOf(after, VmC));
                }

                if (!ok && CodeOf(reply) == ErrorCode.InvalidState && ((string)reply["error"]!).Contains("expect_state", StringComparison.Ordinal))
                {
                    Assert.Equal(before, after);
                }
            });
    }

    private static bool IsOnlyMember(string line, string key)
    {
        // The member appears exactly once, spelled exactly: a repeated or differently-cased one makes the request a refused one.
        var node = TryParse(line);
        return node is not null && Regex.Matches(line, "\"" + key + "\"\\s*:").Count == 1;
    }

    private static JsonObject? TryParse(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static string StateOf(string snapshot, Guid vm) =>
        snapshot.Split('|').Single(s => s.StartsWith(vm.ToString("N"), StringComparison.Ordinal));

    [Fact]
    public void AnExpectStateThatMatchesIsNeverRefusedForThatAndOneThatDoesNotNeverRuns()
    {
        Fuzz.Run(
            "broker-expect-state-match",
            (rng, _, describe) =>
            {
                var (server, backend) = Rig();
                var vm = rng.Pick(AllVms);
                var actual = backend.ListVms().Single(v => v.Id == vm).State;
                var want = rng.Pick(ExpectNames);
                var action = actual switch { VmState.Running => "turn_off", _ => "start" };
                var line = $$"""{"op":"vm_power","vm":"{{vm}}","action":"{{action}}","expect_state":"{{want}}"}""";
                describe(line);
                var before = Snapshot(backend);
                var reply = ParseReply(Handle(server, Me(Policies[2]), line));
                if (want != actual.ToString())
                {
                    Assert.False((bool)reply["ok"]!);
                    Assert.Equal(ErrorCode.InvalidState, CodeOf(reply));
                    Assert.Equal(before, Snapshot(backend));
                }
                else
                {
                    Assert.True((bool)reply["ok"]!, reply.ToJsonString());
                    Assert.NotEqual(before, Snapshot(backend));
                }
            });
    }

    // ---- subscribe ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public void SubscribeRequestsOpenOnlyForACallerThatMayReadAndOnlyWithNothingElseInThem()
    {
        Fuzz.Run(
            "broker-subscribe",
            (rng, _, describe) =>
            {
                var (server, _) = Rig();
                var policy = rng.Pick(Policies.Append(Policy.Parse("operate", null)).ToArray());
                var extras = new List<(string, string)> { ("op", Key("subscribe")) };
                var count = rng.Pick(0, 0, 0, 1, 2);
                for (var i = 0; i < count; i++)
                {
                    extras.Add((rng.Pick("vm", "expect_state", "since", "queue", "x"), Value(rng)));
                }

                var line = Compose(rng, extras);
                describe(line);
                var useSlot = rng.Next(6) != 0;
                var slot = useSlot ? new BrokerServer.StreamSlot() : null;
                var reply = ParseReply(Handle(server, Me(policy), line, slot));
                try
                {
                    if ((bool)reply["ok"]!)
                    {
                        Assert.NotNull(slot?.Subscription);
                        Assert.True(policy.Allows(Tier.Read, null), "a caller without read was subscribed");
                        var parsed = TryParse(line)!;
                        Assert.Single(parsed);
                        foreach (var vm in reply["result"]!["vms"]!.AsArray())
                        {
                            Assert.True(policy.Allows(Tier.Read, Guid.Parse((string)vm!["id"]!)), "the snapshot names a VM outside the caller's scope");
                        }
                    }
                    else
                    {
                        Assert.NotEqual(ErrorCode.Internal, CodeOf(reply));
                        Assert.Null(slot?.Subscription);
                        if (!policy.Allows(Tier.Read, null))
                        {
                            // The request's shape (an expect_state it may not carry) is read before the tier, so either refusal is right.
                            Assert.Contains(CodeOf(reply), new[] { ErrorCode.PolicyDenied, ErrorCode.InvalidArgument });
                        }
                    }
                }
                finally
                {
                    slot?.Subscription?.Dispose();
                }
            });
    }

    [Fact]
    public async Task ALineSentAfterSubscribeEndsItAndTheBrokerKeepsServing()
    {
        var backend = new InMemoryBackend([new VmInfo(VmA, "alpha", VmState.Off, 2, 0, 0)]);
        var pipe = "hw-subfuzz-" + Guid.NewGuid().ToString("N");
        var server = new BrokerServer(pipe, backend, new BrokerConfig([(MySid, Policy.Parse("read,operate", null))]) { EventPollInterval = TimeSpan.FromMilliseconds(10) });
        _cleanup.Add(server.Events);
        using var stop = new CancellationTokenSource();
        var running = Task.Run(() => server.RunAsync(stop.Token));
        try
        {
            Fuzz.Run(
                "broker-subscribe-interleave",
                (rng, i, describe) =>
                {
                    using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.None, System.Security.Principal.TokenImpersonationLevel.Identification);
                    client.Connect(5000);
                    var junk = Junk(rng, describe);
                    var subscribe = Encoding.UTF8.GetBytes("{\"op\":\"subscribe\"}\n");
                    client.Write(subscribe);
                    client.Flush();
                    var reader = new LineReader(client);
                    var first = reader.ReadLine(TimeSpan.FromSeconds(10));
                    Assert.NotNull(first);
                    Assert.True((bool)JsonNode.Parse(first)!["ok"]!, first);

                    // Events keep flowing while the junk arrives.
                    backend.SetPower(VmA, i % 2 == 0 ? PowerAction.Start : PowerAction.TurnOff);
                    try
                    {
                        client.Write(junk);
                        client.Flush();
                    }
                    catch (IOException)
                    {
                        // The broker already ended it.
                    }

                    if (!junk.Contains((byte)0x0A))
                    {
                        // Nothing that ends a line was sent, so the broker waits for the rest. Hanging up ends the subscription.
                        client.Dispose();
                        Assert.True(SpinWait.SpinUntil(() => server.Events.Count == 0, TimeSpan.FromSeconds(10)), "hanging up did not end the subscription");
                        return;
                    }

                    // Everything until the end is an event, the closing line or the refusal; then EOF, within the deadline.
                    var seenEnd = false;
                    for (var n = 0; n < 50 && !seenEnd; n++)
                    {
                        var line = reader.ReadLine(TimeSpan.FromSeconds(10), tolerateReset: true);
                        if (line is null)
                        {
                            seenEnd = true;
                            break;
                        }

                        var obj = JsonNode.Parse(line)!.AsObject();
                        if (obj.ContainsKey("ok"))
                        {
                            Assert.False((bool)obj["ok"]!, "a request on a subscription connection was served: " + line);
                        }
                        else
                        {
                            Assert.Contains((string)obj["event"]!, new[] { "vm", "closed" });
                        }
                    }

                    if (!seenEnd)
                    {
                        // A client that has said something is cut off; one more read must end it.
                        Assert.Null(reader.ReadLine(TimeSpan.FromSeconds(10), tolerateReset: true));
                    }

                    Assert.True(SpinWait.SpinUntil(() => server.Events.Count == 0, TimeSpan.FromSeconds(10)), "the subscription was not torn down");
                },
                count: Math.Min(Fuzz.Iterations, 40));

            // The broker is still there and still answers an ordinary client.
            using var after = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.None, System.Security.Principal.TokenImpersonationLevel.Identification);
            after.Connect(5000);
            after.Write(Encoding.UTF8.GetBytes("{\"op\":\"list_vms\"}\n"));
            Assert.True((bool)JsonNode.Parse(new LineReader(after).ReadLine(TimeSpan.FromSeconds(10))!)!.AsObject()["ok"]!);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAny(running, Task.Delay(5000));
        }
    }

    /// <summary>What a client might send on a connection that subscribed: requests, garbage, bytes that are not UTF-8, no newline, a flood.</summary>
    private static byte[] Junk(FuzzRng rng, Action<string> describe)
    {
        var kind = rng.Next(9);
        describe("junk kind " + kind);
        switch (kind)
        {
            case 0: return Encoding.UTF8.GetBytes("{\"op\":\"list_vms\"}\n");
            case 1: return Encoding.UTF8.GetBytes("{\"op\":\"subscribe\"}\n{\"op\":\"subscribe\"}\n");
            case 2: return [0xFF, 0xFE, 0xC3, 0x28, 0x0A];
            case 3: return Encoding.UTF8.GetBytes("{\"op\":\"vm_power\"");
            case 4: return [];
            case 5: return Encoding.UTF8.GetBytes(new string('x', 70_000) + "\n");
            case 6: return Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("{\"op\":\"whoami\"}\n", 200)));
            case 7: return Encoding.UTF8.GetBytes("\n\n\r\n");
            default: return Encoding.UTF8.GetBytes(Value(rng) + "\n");
        }
    }

    /// <summary>Reads lines off a stream with a deadline each.</summary>
    private sealed class LineReader(Stream stream)
    {
        private readonly List<byte> _pending = [];

        public string? ReadLine(TimeSpan deadline, bool tolerateReset = false)
        {
            var end = DateTime.UtcNow + deadline;
            var one = new byte[1];
            while (true)
            {
                var left = end - DateTime.UtcNow;
                Assert.True(left > TimeSpan.Zero, "no line within the deadline");
                int n;
                try
                {
                    var read = stream.ReadAsync(one, 0, 1);
                    Assert.True(read.Wait(left), "no line within the deadline");
                    n = read.Result;
                }
                catch (AggregateException e) when (tolerateReset && e.InnerException is IOException)
                {
                    return null;
                }

                if (n == 0)
                {
                    return null;
                }

                if (one[0] == (byte)'\n')
                {
                    var text = Encoding.UTF8.GetString([.. _pending]);
                    _pending.Clear();
                    return text;
                }

                _pending.Add(one[0]);
            }
        }
    }

    // ---- get_thumbnail -----------------------------------------------------------------------------------------------------------

    private static readonly Regex PlainInteger = new("^-?[0-9]+$");

    private static bool InRange(string raw, int max) =>
        PlainInteger.IsMatch(raw) && long.TryParse(raw, out var n) && n >= 1 && n <= max;

    [Fact]
    public void ThumbnailRequestsGiveAPictureOnlyWithinTheLimitsAndTheCallersScope()
    {
        var sizes = new[]
        {
            "1", "2", "16", "239", "240", "320", "479", "480", "481", "639", "640", "641", "0", "-1", "-640", "2147483647", "2147483648", "-2147483648", "4294967296",
            "1.0", "1.5", "320.0", "3.2e2", "1e0", "\"320\"", "true", "null", "[]", "{}", "9223372036854775808", "\"\"", "[320]",
        };
        Fuzz.Run(
            "broker-thumbnail",
            (rng, _, describe) =>
            {
                var (server, _) = Rig();
                var policy = rng.Pick(Policies.Append(Policy.Parse("operate", null)).ToArray());
                var vm = rng.Pick(AllVms);
                var members = new List<(string, string)> { ("op", Key("get_thumbnail")), ("vm", Key(vm.ToString())) };
                string? width = null, height = null;
                if (rng.Next(5) != 0)
                {
                    width = rng.OneIn(5) ? Value(rng) : rng.Pick(sizes);
                    members.Add(("width", width));
                }

                if (rng.Next(5) != 0)
                {
                    height = rng.OneIn(5) ? Value(rng) : rng.Pick(sizes);
                    members.Add(("height", height));
                }

                var line = Compose(rng, members);
                describe(line);
                var parsed = TryParse(line);
                var reply = ParseReply(Handle(server, Me(policy), line));
                var ok = (bool)reply["ok"]!;
                if (!ok)
                {
                    Assert.NotEqual(ErrorCode.Internal, CodeOf(reply));
                    return;
                }

                Assert.NotNull(parsed);
                Assert.True(policy.Allows(Tier.Read, vm), "a thumbnail was returned to a caller with no read grant on the VM");
                var result = reply["result"]!;
                var w = (int)result["width"]!;
                var h = (int)result["height"]!;
                Assert.InRange(w, 1, ThumbnailOperations.MaxWidth);
                Assert.InRange(h, 1, ThumbnailOperations.MaxHeight);
                Assert.Equal("png", (string)result["format"]!);
                var png = Convert.FromBase64String((string)result["data"]!);
                Assert.True(png.Length <= ThumbnailOperations.MaxPngBytes);
                var decoded = PngDecoder.Decode(png);
                Assert.Equal((w, h), (decoded.Width, decoded.Height));

                // What was asked for is what came back, when it was asked for as a whole number.
                if (width is not null && PlainInteger.IsMatch(width) && IsOnlyMember(line, "width"))
                {
                    Assert.True(InRange(width, ThumbnailOperations.MaxWidth));
                    Assert.Equal(int.Parse(width), w);
                }

                if (height is not null && PlainInteger.IsMatch(height) && IsOnlyMember(line, "height"))
                {
                    Assert.True(InRange(height, ThumbnailOperations.MaxHeight));
                    Assert.Equal(int.Parse(height), h);
                }
            });
    }

    [Fact]
    public void AThumbnailAskedForAtTheLimitsIsGivenAndOneStepBeyondIsRefused()
    {
        var (server, _) = Rig();
        var caller = Me(Policies[0]);
        foreach (var (w, h, expectOk) in new (long, long, bool)[]
        {
            (640, 480, true), (1, 1, true), (641, 480, false), (640, 481, false), (0, 1, false), (1, 0, false), (-1, 1, false), (1, -1, false),
            (int.MaxValue, 1, false), ((long)int.MaxValue + 1, 1, false), (1, int.MinValue, false),
        })
        {
            var reply = ParseReply(Handle(server, caller, $$"""{"op":"get_thumbnail","vm":"{{VmA}}","width":{{w}},"height":{{h}}}"""));
            Assert.Equal(expectOk, (bool)reply["ok"]!);
            if (!expectOk)
            {
                Assert.Equal(ErrorCode.InvalidArgument, CodeOf(reply));
            }
        }
    }
}
