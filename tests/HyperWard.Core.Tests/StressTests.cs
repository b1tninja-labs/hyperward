using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;
using Xunit.Abstractions;

namespace HyperWard.Core.Tests;

/// <summary>
/// A stress and soak test of the broker over a real named pipe with the in-memory backend (docs/stress.md). Many clients
/// at once do mixed reads, operations and provisioning, subscribers come and go without saying goodbye, garbage and oversize
/// frames arrive, clients stall mid-frame, approvals are asked for and given, and the per-caller caps are driven to their limits.
/// Afterwards: every request had exactly one reply (or a clean disconnect), the audit file holds one outcome record per handled
/// request, nothing leaked (handles, threads, managed memory), no task failed unobserved, and no cap was exceeded.
/// HYPERWARD_STRESS_SECONDS sets how long the load runs (default 3); nothing asserted depends on how fast it ran.
/// </summary>
[Collection(Sweep3Serial.Name)]
public sealed class StressTests(ITestOutputHelper output) : IDisposable
{
    public const string SecondsVariable = "HYPERWARD_STRESS_SECONDS";

    private const int Clients = 64;
    private const int VmCap = 12;
    private const int SubscriptionCap = 2;
    private const int ApprovalCap = 5;
    private static readonly string MySid = WindowsIdentity.GetCurrent().User!.Value;

    private readonly string _dir = TestTemp.NewPath("hw-stress");

    public void Dispose()
    {
        try
        {
            TestTemp.Delete(_dir);
        }
        catch (IOException)
        {
        }
    }

    private static double LoadSeconds()
    {
        var text = Environment.GetEnvironmentVariable(SecondsVariable);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s is > 0 and <= 3600 ? s : 3;
    }

    // ---- A client over the real pipe: one request line out, one reply line in ----------------------------------------------

    private sealed class Conn : IDisposable
    {
        private readonly NamedPipeClientStream _pipe;
        private readonly StreamReader _reader;

        private Conn(NamedPipeClientStream pipe)
        {
            _pipe = pipe;
            _reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        }

        public static async Task<Conn> OpenAsync(string pipeName)
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(30_000).ConfigureAwait(false);
            return new Conn(pipe);
        }

        public Task WriteAsync(string text) => _pipe.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask();

        /// <summary>The next line, or null at the end of the stream. Throws OperationCanceledException when nothing arrives in <paramref name="wait"/>.</summary>
        public async Task<string?> ReadLineAsync(TimeSpan wait)
        {
            using var cancel = new CancellationTokenSource(wait);
            return await _reader.ReadLineAsync(cancel.Token).ConfigureAwait(false);
        }

        public void Dispose() => _pipe.Dispose();
    }

    // ---- What the clients observed --------------------------------------------------------------------------------------

    private sealed class Tally
    {
        public long Sent, Replied, Unreplied, Abandoned, OversizeDisconnects, SubscribesOk, SubscribesDenied, ApprovalsGranted, ApprovalsHeld, VmCapDenied, Cycles;
        public readonly ConcurrentBag<string> Failures = [];
        public readonly ConcurrentDictionary<string, int> ByOutcome = new();
        public int LiveSubscriptions, MaxLiveSubscriptions, MaxVmCount;
        public readonly ConcurrentBag<string> ServerLines = [];
        public long ServerLineCount;

        public void Fail(string what)
        {
            if (Failures.Count < 50)
            {
                Failures.Add(what);
            }
        }
    }

    private static readonly TimeSpan ReplyWait = TimeSpan.FromSeconds(30);

    /// <summary>Sends one request line and returns its reply, counting both. Null means the connection ended with no reply.</summary>
    private static async Task<JsonObject?> CallAsync(Conn conn, Tally tally, string line, string label)
    {
        Interlocked.Increment(ref tally.Sent);
        string? reply;
        try
        {
            await conn.WriteAsync(line + "\n").ConfigureAwait(false);
            reply = await conn.ReadLineAsync(ReplyWait).ConfigureAwait(false);
        }
        catch (IOException)
        {
            reply = null;
        }
        catch (OperationCanceledException)
        {
            tally.Fail($"{label}: no reply within {ReplyWait.TotalSeconds}s");
            Interlocked.Increment(ref tally.Unreplied);
            return null;
        }

        if (reply is null)
        {
            Interlocked.Increment(ref tally.Unreplied);
            return null;
        }

        Interlocked.Increment(ref tally.Replied);
        JsonObject? parsed;
        try
        {
            parsed = JsonNode.Parse(reply) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            parsed = null;
        }

        if (parsed?["ok"] is not JsonValue ok || !ok.TryGetValue<bool>(out var success))
        {
            tally.Fail($"{label}: reply is not a broker reply: {Clip(reply)}");
            return null;
        }

        var code = success ? 0 : (int?)parsed["code"] ?? -1;
        if (!success && (code < 1 || parsed["error"] is not JsonValue))
        {
            tally.Fail($"{label}: failure reply without a code and a message: {Clip(reply)}");
        }

        if (code == (int)ErrorCode.Internal)
        {
            tally.Fail($"{label}: the broker answered with an internal error: {Clip(reply)}");
        }

        tally.ByOutcome.AddOrUpdate($"{label}:{code}", 1, (_, n) => n + 1);
        return parsed;
    }

    private static string Clip(string text) => text.Length <= 200 ? text : text[..200] + "...";

    private static int CodeOf(JsonObject reply) => (bool)reply["ok"]! ? 0 : (int)reply["code"]!;

    private static string Req(string op, Action<JsonObject>? fill = null)
    {
        var o = new JsonObject { ["op"] = op };
        fill?.Invoke(o);
        return o.ToJsonString();
    }

    // ---- The workers --------------------------------------------------------------------------------------------------

    private sealed record Rig(string Pipe, InMemoryBackend Backend, IReadOnlyList<Guid> Seed, Tally Tally);

    private static async Task Guard(Tally tally, string name, Func<Task> body)
    {
        try
        {
            await body().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            tally.Fail($"{name} crashed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static bool Over(Stopwatch clock, double seconds) => clock.Elapsed.TotalSeconds >= seconds;

    /// <summary>Reads, operations, provisioning and checkpoints on one long-lived connection, with the odd reconnect.</summary>
    private static async Task MixedAsync(Rig rig, int index, Stopwatch clock, double seconds)
    {
        var tally = rig.Tally;
        var random = new Random(1000 + index);
        var conn = await Conn.OpenAsync(rig.Pipe).ConfigureAwait(false);
        try
        {
            var n = 0;
            while (!Over(clock, seconds))
            {
                var seed = rig.Seed[random.Next(rig.Seed.Count)];
                var label = "?";
                string line;
                switch (random.Next(14))
                {
                    case 0 or 1:
                        label = "list_vms";
                        line = Req("list_vms");
                        break;
                    case 2:
                        label = "whoami";
                        line = Req("whoami");
                        break;
                    case 3:
                        label = "capabilities";
                        line = Req("capabilities");
                        break;
                    case 4:
                        label = "get_vm_settings";
                        line = Req(label, o => o["vm"] = seed.ToString());
                        break;
                    case 5:
                        label = "list_checkpoints";
                        line = Req(label, o => o["vm"] = seed.ToString());
                        break;
                    case 6 or 7:
                        label = "vm_power";
                        var action = random.Next(2) == 0 ? "start" : "turn_off";
                        line = Req(label, o => { o["vm"] = seed.ToString(); o["action"] = action; });
                        break;
                    case 8:
                        label = "audit_tail";
                        line = Req(label, o => o["limit"] = 3);
                        break;
                    case 9 or 10:
                        label = "create_vm";
                        var name = $"w{index}-{n++}";
                        line = Req(label, o => o["request"] = new JsonObject { ["name"] = name });
                        break;
                    case 11:
                        // A checkpoint made and deleted again, so the backend's checkpoint list does not grow without end.
                        var made = await CallAsync(conn, tally, Req("create_checkpoint", o => { o["vm"] = seed.ToString(); o["name"] = "c" + n++; }), "create_checkpoint").ConfigureAwait(false);
                        if (made is null)
                        {
                            return;
                        }

                        if ((bool)made["ok"]! && made["result"]?["id"]?.GetValue<string>() is { } checkpoint)
                        {
                            Interlocked.Increment(ref tally.Cycles);
                            if (await CallAsync(conn, tally, Req("delete_checkpoint", o => { o["vm"] = seed.ToString(); o["checkpoint"] = checkpoint; }), "delete_checkpoint").ConfigureAwait(false) is null)
                            {
                                return;
                            }
                        }

                        continue;
                    case 12:
                        // The reply to an unknown id must name that id: a reply that went to the wrong request would not.
                        var probe = Guid.NewGuid();
                        var reply = await CallAsync(conn, tally, Req("get_vm_settings", o => o["vm"] = probe.ToString()), "probe").ConfigureAwait(false);
                        if (reply is null)
                        {
                            return;
                        }

                        if (CodeOf(reply) != (int)ErrorCode.NotFound || !reply["error"]!.GetValue<string>().Contains(probe.ToString(), StringComparison.OrdinalIgnoreCase))
                        {
                            tally.Fail($"probe {probe}: the reply is not the answer to this request: {Clip(reply.ToJsonString())}");
                        }

                        continue;
                    default:
                        label = "unknown_op";
                        line = Req("no_such_op_" + random.Next(1000));
                        break;
                }

                var result = await CallAsync(conn, tally, line, label).ConfigureAwait(false);
                if (result is null)
                {
                    tally.Fail($"mixed {index}: the connection ended with no reply to {label}");
                    return;
                }

                if (label == "create_vm" && CodeOf(result) == (int)ErrorCode.PolicyDenied)
                {
                    Interlocked.Increment(ref tally.VmCapDenied);
                }

                if (random.Next(40) == 0)
                {
                    conn.Dispose();
                    conn = await Conn.OpenAsync(rig.Pipe).ConfigureAwait(false);
                }
            }

            await ExpectNothingElseAsync(conn, tally, $"mixed {index}").ConfigureAwait(false);
        }
        finally
        {
            conn.Dispose();
        }
    }

    /// <summary>After a reply, a connection with nothing more asked of it stays silent: a second reply to one request would show here.</summary>
    private static async Task ExpectNothingElseAsync(Conn conn, Tally tally, string who)
    {
        var done = await CallAsync(conn, tally, Req("whoami"), "whoami").ConfigureAwait(false);
        if (done is null)
        {
            tally.Fail($"{who}: no reply to the closing request");
            return;
        }

        try
        {
            var extra = await conn.ReadLineAsync(TimeSpan.FromMilliseconds(60)).ConfigureAwait(false);
            tally.Fail($"{who}: an unrequested line arrived: {(extra is null ? "end of stream" : Clip(extra))}");
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Subscribes, reads a few events and leaves without a word, or says something it should not, or never reads the reply.</summary>
    private static async Task SubscriberAsync(Rig rig, int index, Stopwatch clock, double seconds)
    {
        var tally = rig.Tally;
        var random = new Random(2000 + index);
        while (!Over(clock, seconds))
        {
            using var conn = await Conn.OpenAsync(rig.Pipe).ConfigureAwait(false);
            var reply = await CallAsync(conn, tally, Req("subscribe"), "subscribe").ConfigureAwait(false);
            if (reply is null)
            {
                tally.Fail($"subscriber {index}: no reply to subscribe");
                return;
            }

            if (!(bool)reply["ok"]!)
            {
                if (CodeOf(reply) == (int)ErrorCode.PolicyDenied)
                {
                    Interlocked.Increment(ref tally.SubscribesDenied);
                }
                else
                {
                    tally.Fail($"subscriber {index}: subscribe refused with {CodeOf(reply)}");
                }

                await Task.Delay(random.Next(1, 8)).ConfigureAwait(false);
                continue;
            }

            Interlocked.Increment(ref tally.SubscribesOk);
            var live = Interlocked.Increment(ref tally.LiveSubscriptions);
            InterlockedMax(ref tally.MaxLiveSubscriptions, live);
            try
            {
                var events = random.Next(0, 4);
                for (var i = 0; i < events; i++)
                {
                    try
                    {
                        var ev = await conn.ReadLineAsync(TimeSpan.FromMilliseconds(120)).ConfigureAwait(false);
                        if (ev is null)
                        {
                            break;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }

                if (random.Next(4) == 0)
                {
                    // A request on a subscription is refused with a closing line; the server then ends it.
                    await conn.WriteAsync("{\"op\":\"whoami\"}\n").ConfigureAwait(false);
                }
            }
            catch (IOException)
            {
            }
            finally
            {
                // The slot is the server's to release; a client that counts itself out first can only under-count, never over.
                Interlocked.Decrement(ref tally.LiveSubscriptions);
            }
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    /// <summary>Lines that are not requests, and lines that are far too long.</summary>
    private static async Task HostileAsync(Rig rig, int index, Stopwatch clock, double seconds)
    {
        var tally = rig.Tally;
        var random = new Random(3000 + index);
        string[] garbage =
        [
            "}{", "[1,2,3]", "null", "42", "\"op\"", "{\"op\":123}", "{\"op\":null}", "{\"op\":\"whoami\",\"op\":\"whoami\"}", "{}",
            "{\"op\":\"list_vms\"", "\u0000\u0001\u0002", "{\"op\":\"vm_power\",\"vm\":\"not-a-guid\",\"action\":\"start\"}",
            "{\"op\":\"create_vm\",\"request\":\"x\"}", "{\"op\":\"delete_vm\",\"vm\":\"" + new string('9', 500) + "\"}", "😀 not json",
            "{\"op\":\"" + new string('x', 5000) + "\"}", string.Concat(Enumerable.Repeat("[", 400)),
        ];
        var conn = await Conn.OpenAsync(rig.Pipe).ConfigureAwait(false);
        try
        {
            while (!Over(clock, seconds))
            {
                if (random.Next(12) == 0)
                {
                    // Over the line limit with the newline not yet seen: the broker ends the connection and answers nothing.
                    Interlocked.Increment(ref tally.Sent);
                    var ended = false;
                    try
                    {
                        await conn.WriteAsync(new string('a', BrokerServer.MaxRequestChars + 1 + random.Next(2000)) + "\n").ConfigureAwait(false);
                        var line = await conn.ReadLineAsync(ReplyWait).ConfigureAwait(false);
                        ended = line is null;
                        if (line is not null)
                        {
                            tally.Fail($"hostile {index}: an oversize line was answered: {Clip(line)}");
                            Interlocked.Increment(ref tally.Replied);
                        }
                    }
                    catch (IOException)
                    {
                        ended = true;
                    }
                    catch (OperationCanceledException)
                    {
                        tally.Fail($"hostile {index}: an oversize line neither ended the connection nor got a reply");
                    }

                    if (ended)
                    {
                        Interlocked.Increment(ref tally.OversizeDisconnects);
                        Interlocked.Increment(ref tally.Unreplied);
                    }

                    conn.Dispose();
                    conn = await Conn.OpenAsync(rig.Pipe).ConfigureAwait(false);
                    continue;
                }

                var reply = await CallAsync(conn, tally, garbage[random.Next(garbage.Length)], "garbage").ConfigureAwait(false);
                if (reply is null)
                {
                    tally.Fail($"hostile {index}: no reply to a garbage line");
                    return;
                }

                if ((bool)reply["ok"]!)
                {
                    tally.Fail($"hostile {index}: a garbage line succeeded: {Clip(reply.ToJsonString())}");
                }
            }
        }
        finally
        {
            conn.Dispose();
        }
    }

    /// <summary>Sends a request in two halves with a pause between them, or sends the first half and vanishes.</summary>
    private static async Task StallerAsync(Rig rig, int index, Stopwatch clock, double seconds)
    {
        var tally = rig.Tally;
        var random = new Random(4000 + index);
        while (!Over(clock, seconds))
        {
            using var conn = await Conn.OpenAsync(rig.Pipe).ConfigureAwait(false);
            var full = Req("list_vms");
            await conn.WriteAsync(full[..(full.Length / 2)]).ConfigureAwait(false);
            if (index == 0)
            {
                // The first stalls for the whole run, holding a connection with half a frame on it.
                while (!Over(clock, seconds))
                {
                    await Task.Delay(50).ConfigureAwait(false);
                }

                // The broker answers what it was given when the stream ends, and the writer is gone: no reply is possible.
                Interlocked.Increment(ref tally.Abandoned);
                return;
            }

            await Task.Delay(random.Next(20, 200)).ConfigureAwait(false);
            if (random.Next(3) == 0)
            {
                Interlocked.Increment(ref tally.Abandoned);
                continue;
            }

            Interlocked.Increment(ref tally.Sent);
            await conn.WriteAsync(full[(full.Length / 2)..] + "\n").ConfigureAwait(false);
            var line = await conn.ReadLineAsync(ReplyWait).ConfigureAwait(false);
            if (line is null)
            {
                tally.Fail($"staller {index}: a request finished after a pause got no reply");
                Interlocked.Increment(ref tally.Unreplied);
                continue;
            }

            Interlocked.Increment(ref tally.Replied);
            if (JsonNode.Parse(line)?["ok"]?.GetValue<bool>() != true)
            {
                tally.Fail($"staller {index}: list_vms after a pause failed: {Clip(line)}");
            }
        }
    }

    /// <summary>Asks for the deletion of a VM, has the operator approve it on the admin pipe, and repeats the request.</summary>
    private static async Task ApproverAsync(Rig rig, int index, Stopwatch clock, double seconds)
    {
        var tally = rig.Tally;
        using var conn = await Conn.OpenAsync(rig.Pipe).ConfigureAwait(false);
        using var admin = await Conn.OpenAsync(rig.Pipe + BrokerServer.AdminPipeSuffix).ConfigureAwait(false);
        var made = 0;
        while (!Over(clock, seconds))
        {
            var list = await CallAsync(conn, tally, Req("list_vms"), "list_vms").ConfigureAwait(false);
            var target = (list?["result"] as JsonArray)?.FirstOrDefault(v => v?["name"]?.GetValue<string>() is { } name && !name.StartsWith("seed-", StringComparison.Ordinal));
            if (target is null)
            {
                await CallAsync(conn, tally, Req("create_vm", o => o["request"] = new JsonObject { ["name"] = $"a{index}-{made++}" }), "create_vm").ConfigureAwait(false);
                continue;
            }

            var deletion = Req("delete_vm", o => { o["vm"] = target["id"]!.GetValue<string>(); o["name"] = target["name"]!.GetValue<string>(); });
            var held = await CallAsync(conn, tally, deletion, "delete_vm").ConfigureAwait(false);
            if (held is null)
            {
                tally.Fail($"approver {index}: no reply to delete_vm");
                return;
            }

            if (CodeOf(held) != (int)ErrorCode.ApprovalRequired)
            {
                continue;
            }

            Interlocked.Increment(ref tally.ApprovalsHeld);
            var id = held["approval_id"]?.GetValue<string>();
            if (id is null)
            {
                tally.Fail($"approver {index}: a held request carries no approval id");
                continue;
            }

            var pending = await AdminAsync(admin, Req("pending")).ConfigureAwait(false);
            if (pending?["result"] is JsonArray all && all.Count > ApprovalCap)
            {
                tally.Fail($"approver {index}: {all.Count} approvals are pending for one caller, over its cap of {ApprovalCap}");
            }

            var decision = await AdminAsync(admin, Req("approve", o => o["id"] = id)).ConfigureAwait(false);
            if (decision is not null && (bool)decision["ok"]!)
            {
                Interlocked.Increment(ref tally.ApprovalsGranted);
            }

            var done = await CallAsync(conn, tally, deletion, "delete_vm").ConfigureAwait(false);
            if (done is null)
            {
                tally.Fail($"approver {index}: no reply to the repeated delete_vm");
                return;
            }
        }
    }

    private static async Task<JsonObject?> AdminAsync(Conn admin, string line)
    {
        await admin.WriteAsync(line + "\n").ConfigureAwait(false);
        var reply = await admin.ReadLineAsync(ReplyWait).ConfigureAwait(false);
        return reply is null ? null : JsonNode.Parse(reply) as JsonObject;
    }

    private static async Task RunLoadAsync(Rig rig, double seconds)
    {
        var clock = Stopwatch.StartNew();
        var tally = rig.Tally;
        var workers = new List<Task>();
        for (var i = 0; i < Clients; i++)
        {
            var index = i;
            Func<Task> body = i switch
            {
                < 2 => () => ApproverAsync(rig, index, clock, seconds),
                < 8 => () => SubscriberAsync(rig, index, clock, seconds),
                < 12 => () => HostileAsync(rig, index, clock, seconds),
                < 16 => () => StallerAsync(rig, index - 12, clock, seconds),
                _ => () => MixedAsync(rig, index, clock, seconds),
            };
            workers.Add(Task.Run(() => Guard(tally, $"worker {index}", body)));
        }

        var sampler = Task.Run(async () =>
        {
            while (!Over(clock, seconds))
            {
                InterlockedMax(ref tally.MaxVmCount, rig.Backend.ListVms().Count);
                await Task.Delay(2).ConfigureAwait(false);
            }
        });
        await Task.WhenAll(workers.Append(sampler)).ConfigureAwait(false);
    }

    /// <summary>Whether the load has reached every behaviour the test goes on to assert it reached.</summary>
    private static bool Exercised(Tally t) =>
        t.VmCapDenied > 0 && t.SubscribesOk > 0 && t.SubscribesDenied > 0 && t.ApprovalsHeld > 0 && t.ApprovalsGranted > 0
        && t.OversizeDisconnects > 0 && t.Abandoned > 0;

    // ---- Measuring ---------------------------------------------------------------------------------------------------

    private readonly record struct Footprint(int Handles, int Threads, long ManagedBytes);

    private static Footprint Measure()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        using var process = Process.GetCurrentProcess();
        return new Footprint(process.HandleCount, process.Threads.Count, GC.GetTotalMemory(true));
    }

    private static async Task SettleAsync(Func<long> activity)
    {
        // The broker has finished with the load when its audit file stops growing for a while.
        var last = -1L;
        var quiet = 0;
        for (var i = 0; i < 400 && quiet < 6; i++)
        {
            await Task.Delay(100).ConfigureAwait(false);
            var now = activity();
            quiet = now == last ? quiet + 1 : 0;
            last = now;
        }
    }

    private static List<JsonObject> ReadAudit(string path) =>
        [.. File.ReadAllLines(path).Where(l => l.Length > 0).Select(l => (JsonObject)JsonNode.Parse(l)!)];

    // ---- The test ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ManyClientsDoingEverythingAtOnceLeaveTheBrokerExactAndLeakFree()
    {
        Directory.CreateDirectory(_dir);
        var seconds = LoadSeconds();
        var unobserved = new ConcurrentBag<string>();
        void OnUnobserved(object? s, UnobservedTaskExceptionEventArgs e) => unobserved.Add(e.Exception.ToString());
        TaskScheduler.UnobservedTaskException += OnUnobserved;

        var tally = new Tally();
        var seed = Enumerable.Range(1, 3).Select(i => Guid.NewGuid()).ToList();
        // The seed VMs are never deleted; the spares are what the approvers delete, so approval has something to act on however the creators fare against the cap.
        var spares = Enumerable.Range(0, 6).Select(i => new VmInfo(Guid.NewGuid(), "spare-" + i, VmState.Off, 2, 0, 0));
        var backend = new InMemoryBackend(seed.Select((id, i) => new VmInfo(id, "seed-" + i, VmState.Off, 2, 0, 0)).Concat(spares));
        var pipe = "hw-stress-" + Guid.NewGuid().ToString("N");
        var auditPath = Path.Combine(_dir, "audit.jsonl");
        var config = new BrokerConfig([(MySid, Policy.Parse("read,operate,provision,destructive", null, $"vms={VmCap}"))])
        {
            MaxSubscriptionsPerCaller = SubscriptionCap,
            ApprovalMaxPending = ApprovalCap,
            ApprovalEntries = [(MySid, new HashSet<string> { "delete_vm" })],
            BadRequestsPerMinute = 100_000_000,
            EventPollInterval = TimeSpan.FromMilliseconds(50),
        };

        var log = new AuditLog(auditPath, maxBytes: 4L * 1024 * 1024 * 1024, minFreeBytes: 0);
        var server = new BrokerServer(pipe, backend, config, line =>
        {
            Interlocked.Increment(ref tally.ServerLineCount);
            if (line.Contains("internal error") || line.Contains("AUDIT FILE WRITE FAILED"))
            {
                tally.ServerLines.Add(line);
            }
        }, auditLog: log);
        using var stop = new CancellationTokenSource();
        var running = Task.Run(() => server.RunAsync(stop.Token));
        var rig = new Rig(pipe, backend, seed, tally);

        try
        {
            // A warm-up round brings the thread pool, the JIT and the broker's own caches to where the run leaves them. The main round
            // is the measured load; a tail round of the same kind then shows whether anything keeps growing once the pool has settled.
            var (warm, main, tail) = (Math.Max(0.75, seconds / 4), Math.Max(1.5, seconds / 2), Math.Max(0.75, seconds / 4));
            await RunLoadAsync(rig, warm);
            await SettleAsync(() => new FileInfo(auditPath).Length);
            var before = Measure();

            await RunLoadAsync(rig, main);
            await SettleAsync(() => new FileInfo(auditPath).Length);
            var mid = Measure();

            await RunLoadAsync(rig, tail);

            // The rounds end by the clock, so on a busy machine they can end before a rarer event (an oversize line, an approval
            // granted) has happened even once. Load on, in rounds long enough to get further each time, until all of them have.
            for (var more = seconds; !Exercised(tally) && more <= 16 * seconds; more *= 2)
            {
                await RunLoadAsync(rig, more);
            }

            // Deterministic checks of the caps, after the load: they do not depend on how the load interleaved.
            await CheckApprovalCapAsync(rig);
            await SettleAsync(() => new FileInfo(auditPath).Length);
            await CheckSubscriptionSlotsAreFreeAsync(rig);

            await SettleAsync(() => new FileInfo(auditPath).Length);
            var after = Measure();

            output.WriteLine($"load {seconds:0.#}s: sent {tally.Sent}, replied {tally.Replied}, unreplied {tally.Unreplied} (oversize disconnects {tally.OversizeDisconnects}, abandoned half-frames {tally.Abandoned})");
            output.WriteLine($"subscribes ok {tally.SubscribesOk}, denied {tally.SubscribesDenied}, most live at once {tally.MaxLiveSubscriptions}; approvals held {tally.ApprovalsHeld}, granted {tally.ApprovalsGranted}; vm cap denials {tally.VmCapDenied}, most VMs {tally.MaxVmCount}");
            output.WriteLine($"handles {before.Handles} -> {mid.Handles} -> {after.Handles}, threads {before.Threads} -> {mid.Threads} -> {after.Threads}, managed {before.ManagedBytes / 1024} -> {mid.ManagedBytes / 1024} -> {after.ManagedBytes / 1024} KiB (after warm-up, after main round, after tail round)");

            Assert.Empty(tally.Failures);
            Assert.Empty(tally.ServerLines);

            // Caps.
            Assert.True(tally.MaxVmCount <= VmCap, $"the VM cap is {VmCap} and {tally.MaxVmCount} VMs existed at once");
            Assert.True(backend.ListVms().Count <= VmCap);
            Assert.True(tally.VmCapDenied > 0, "the VM cap was never reached, so it was not exercised");
            Assert.True(tally.MaxLiveSubscriptions <= SubscriptionCap, $"{tally.MaxLiveSubscriptions} subscriptions were open at once, the cap is {SubscriptionCap}");
            Assert.True(tally.SubscribesOk > 0 && tally.SubscribesDenied > 0, "subscription churn and the subscription cap were both expected to be hit");
            Assert.True(tally.ApprovalsHeld > 0 && tally.ApprovalsGranted > 0, "no approval flow completed");

            // Every request had exactly one reply, or ended its connection; none was left waiting.
            Assert.Equal(tally.Sent, tally.Replied + tally.Unreplied);
            Assert.True(tally.OversizeDisconnects > 0 && tally.Abandoned > 0);

            // Leaks. The thread pool grows to meet the load and keeps its threads for a while (each costs a few handles), so the
            // whole-run bound is generous; what a per-request leak cannot hide behind is the tail round, which must add next to nothing.
            Assert.InRange(after.Threads - before.Threads, int.MinValue, 160);
            Assert.InRange(after.Handles - before.Handles, int.MinValue, 100 + 6 * Math.Max(0, after.Threads - before.Threads));
            Assert.InRange(after.ManagedBytes - before.ManagedBytes, long.MinValue, 64L * 1024 * 1024);
            Assert.InRange(after.Handles - mid.Handles, int.MinValue, 24 + 6 * Math.Max(0, after.Threads - mid.Threads));
            Assert.InRange(after.Threads - mid.Threads, int.MinValue, 24);
            Assert.InRange(after.ManagedBytes - mid.ManagedBytes, long.MinValue, 16L * 1024 * 1024);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAny(running, Task.Delay(5000));
            log.Dispose();
        }

        // Audit accounting, from the file itself.
        var records = ReadAudit(auditPath);
        var outcomes = records.Count(r => (string?)r["phase"] == "outcome");
        var ended = records.Count(r => (string?)r["phase"] == "ended");
        output.WriteLine($"audit: {records.Count} records, {outcomes} outcome records for {tally.Replied} answered requests, {ended} subscription ends");
        Assert.True(outcomes >= tally.Replied, $"{tally.Replied} requests were answered and the audit file has {outcomes} outcome records");
        Assert.True(outcomes <= tally.Replied + tally.Abandoned, $"{outcomes} outcome records for {tally.Replied} answered requests and at most {tally.Abandoned} half-frames");
        Assert.Equal(tally.SubscribesOk, ended);
        var seqs = records.Select(r => (long)r["seq"]!).ToList();
        Assert.Equal(Enumerable.Range(1, seqs.Count).Select(i => (long)i), seqs);
        var outcomeIds = records.Where(r => (string?)r["phase"] == "outcome").Select(r => (string)r["rid"]!).ToList();
        Assert.Equal(outcomeIds.Count, outcomeIds.Distinct().Count());
        var started = records.Where(r => (string?)r["phase"] == "started").Select(r => (string)r["rid"]!);
        Assert.Empty(started.Except(outcomeIds));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Task.Delay(50);
        TaskScheduler.UnobservedTaskException -= OnUnobserved;
        Assert.True(unobserved.IsEmpty, "unobserved task exceptions: " + string.Join(Environment.NewLine, unobserved));
    }

    /// <summary>Asks for more distinct deletions than a caller may have waiting: the extras are refused, none is lost.</summary>
    private static async Task CheckApprovalCapAsync(Rig rig)
    {
        using var conn = await Conn.OpenAsync(rig.Pipe);
        using var admin = await Conn.OpenAsync(rig.Pipe + BrokerServer.AdminPipeSuffix);
        var held = 0;
        var denied = 0;
        for (var i = 0; i < ApprovalCap + 3; i++)
        {
            var reply = await CallAsync(conn, rig.Tally, Req("delete_vm", o => { o["vm"] = Guid.NewGuid().ToString(); o["name"] = "x"; }), "cap_delete");
            Assert.NotNull(reply);
            switch (CodeOf(reply))
            {
                case (int)ErrorCode.ApprovalRequired:
                    held++;
                    break;
                case (int)ErrorCode.PolicyDenied:
                    denied++;
                    break;
                default:
                    Assert.Fail($"unexpected reply {reply.ToJsonString()}");
                    break;
            }
        }

        Assert.True(denied >= 3 && held <= ApprovalCap, $"held {held}, denied {denied}");
        var pending = (JsonArray)(await AdminAsync(admin, Req("pending")))!["result"]!;
        Assert.True(pending.Count <= ApprovalCap, $"{pending.Count} approvals pending");
    }

    /// <summary>After the churn, every subscription slot is free again: the cap is reachable exactly and not exceeded.</summary>
    private static async Task CheckSubscriptionSlotsAreFreeAsync(Rig rig)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var open = new List<Conn>();
            try
            {
                var granted = 0;
                for (var i = 0; i < SubscriptionCap + 1; i++)
                {
                    var conn = await Conn.OpenAsync(rig.Pipe);
                    open.Add(conn);
                    var reply = await CallAsync(conn, rig.Tally, Req("subscribe"), "slot_check");
                    Assert.NotNull(reply);
                    if ((bool)reply["ok"]!)
                    {
                        granted++;
                    }
                    else
                    {
                        Assert.Equal((int)ErrorCode.PolicyDenied, CodeOf(reply));
                    }
                }

                if (granted == SubscriptionCap)
                {
                    rig.Tally.SubscribesOk += granted;
                    return;
                }

                Assert.True(granted < SubscriptionCap, $"{granted} subscriptions were granted, the cap is {SubscriptionCap}");
            }
            finally
            {
                foreach (var conn in open)
                {
                    conn.Dispose();
                }
            }

            // A slot still held by a connection the broker is yet to notice closing: give it a moment.
            await Task.Delay(100);
        }

        Assert.Fail("subscription slots stayed taken after every client had gone");
    }
}
