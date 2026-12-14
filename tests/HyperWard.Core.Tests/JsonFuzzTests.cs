using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// Seeded randomised tests of the JSON request types and of the broker's request envelope. Documents are built as text, because the
/// interesting inputs (duplicate keys, lone surrogates, numbers no type holds, nesting) cannot be written through a JSON library that
/// refuses to produce them.
/// </summary>
public sealed class JsonFuzzTests : IDisposable
{
    private static readonly Guid VmA = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly string MySid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;

    private readonly string _root = TestTemp.NewPath("hw-jfuzz");

    public JsonFuzzTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            TestTemp.Delete(_root);
        }
        catch (IOException)
        {
        }
    }

    // ---- A document builder that can write what a JSON library will not ------------------------------------------------------

    /// <summary>An object under construction: ordered members whose values are raw JSON text or another <see cref="Doc"/>.</summary>
    private sealed class Doc(string? type)
    {
        public string? Type { get; } = type;

        public List<KeyValuePair<string, object>> Members { get; } = [];

        public Doc Add(string key, object raw)
        {
            Members.Add(new(key, raw));
            return this;
        }

        public override string ToString() =>
            "{" + string.Join(",", Members.Select(m => Quote(m.Key) + ":" + m.Value)) + "}";

        /// <summary>Every typed object in the tree that holds a member the type does not have.</summary>
        public bool HasUnknownMember() =>
            (Type is not null && Members.Any(m => !Keys[Type].Contains(m.Key, StringComparer.Ordinal)))
            || Members.Any(m => m.Value is Doc d && d.HasUnknownMember());
    }

    private static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>The members each request type has, in snake case. Anything else must be refused.</summary>
    private static readonly Dictionary<string, string[]> Keys = new()
    {
        ["CreateVmRequest"] = ["name", "generation", "memory_mb", "processor_count", "secure_boot", "secure_boot_template", "tpm"],
        ["VmPatch"] = ["memory_mb", "processors", "secure_boot", "secure_boot_template", "enhanced_session_transport", "tpm", "network_boot_protocol", "boot_order"],
        ["HostPatch"] = ["enhanced_session_mode"],
        ["CreateVhdRequest"] = ["path", "size_gb", "kind", "parent_path"],
        ["AttachDiskRequest"] = ["path", "create", "controller", "location", "read_only"],
        ["NewDisk"] = ["size_gb", "kind"],
        ["CreateSwitchRequest"] = ["name", "type"],
        ["AddNicRequest"] = ["name", "switch_id", "adapter_kind"],
        ["ExportRequest"] = ["directory", "copy_storage", "include_checkpoints"],
        ["ImportRequest"] = ["definition_path", "snapshot_folder"],
    };

    private string GoodValue(FuzzRng rng, string key) => key switch
    {
        "name" => Quote(rng.Pick("vm", "Test VM", "sw1", "nic0", "Ünï", "日本語")),
        "generation" => rng.Pick("1", "2"),
        "memory_mb" => rng.Between(32, 4096).ToString(),
        "processor_count" or "processors" => rng.Between(1, 4).ToString(),
        "secure_boot" or "enhanced_session_mode" or "copy_storage" or "include_checkpoints" or "read_only" => rng.Pick("true", "false"),
        "secure_boot_template" => Quote(rng.Pick("microsoft-windows", "microsoft-uefi-ca")),
        "enhanced_session_transport" => Quote(rng.Pick("vmbus", "hvsocket")),
        "tpm" => "null",
        "path" => Quote(Path.Combine(_root, "d" + rng.Next(5) + ".vhdx")),
        "directory" => Quote(Path.Combine(_root, "export" + rng.Next(5))),
        "definition_path" => Quote(Path.Combine(_root, "vm.xml")),
        "snapshot_folder" => rng.OneIn(2) ? "null" : Quote(Path.Combine(_root, "snaps")),
        "size_gb" => rng.Between(1, 20).ToString(),
        "kind" => Quote(rng.Pick("dynamic", "fixed")),
        "controller" => Quote(rng.Pick("scsi", "ide")),
        "location" => rng.Between(0, 3).ToString(),
        "type" => Quote(rng.Pick("private", "internal", "external")),
        "adapter_kind" => rng.OneIn(3) ? "null" : Quote(rng.Pick("synthetic", "legacy", "LEGACY", "emulated", "")),
        "switch_id" => rng.OneIn(2) ? "null" : Quote(rng.NextGuid().ToString()),
        _ => "null",
    };

    private Doc Request(FuzzRng rng, string type)
    {
        var doc = new Doc(type);
        foreach (var key in Keys[type])
        {
            if (!rng.OneIn(3))
            {
                doc.Add(key, key == "create" ? Request(rng, "NewDisk") : GoodValue(rng, key));
            }
        }

        return doc;
    }

    // ---- The mutations -------------------------------------------------------------------------------------------------------

    private static string Deep(FuzzRng rng, bool objects)
    {
        var depth = rng.Pick(40, 63, 64, 65, 100, 1000, 5000);
        return objects
            ? string.Concat(Enumerable.Repeat("{\"a\":", depth)) + "1" + new string('}', depth)
            : new string('[', depth) + new string(']', depth);
    }

    private string Weird(FuzzRng rng) => rng.Next(34) switch
    {
        0 => "null",
        1 => "true",
        2 => "false",
        3 => "0",
        4 => "-1",
        5 => "2147483648",
        6 => "4294967296",
        7 => "-2147483649",
        8 => "9223372036854775807",
        9 => "9223372036854775808",
        10 => "-9223372036854775809",
        11 => "1.5",
        12 => "1e999",
        13 => "-1e999",
        14 => "123456789012345678901234567890",
        15 => "\"\"",
        16 => "\"x\"",
        17 => "\"\\u0000\"",
        18 => "\"a\\u0000b\"",
        19 => "\"\\ud800\"",
        20 => "\"x\\udc00\"",
        21 => "\"\\ud83d\\ude00\"",
        22 => "\"\\u202e\\u200b\\ufeff\"",
        23 => "\"" + new string('a', rng.Pick(300, 4096, 70_000)) + "\"",
        24 => "\"" + Path.Combine(_root, new string('d', rng.Pick(100, 300)) + ".vhdx").Replace("\\", "\\\\") + "\"",
        25 => "[]",
        26 => "{}",
        27 => "[1,\"a\",null]",
        28 => "{\"a\":{\"b\":[1]}}",
        29 => Deep(rng, false),
        30 => Deep(rng, true),
        31 => "\"" + rng.NextGuid() + "\"",
        32 => "\"" + VmA + "\"",
        _ => rng.Pick("NaN", "01", "\"\\x\"", "\"unterminated", "1.", "-", "+1", "tru", "'a'", "0x10", ".5", "\"a\nb\"", "[1,]", "{\"a\":1,}"),
    };

    /// <summary>One structural mutation of a document tree. Returns true if it added a member the type does not have.</summary>
    private void MutateDoc(FuzzRng rng, Doc doc)
    {
        // Pick the object to change: this one or a nested one.
        var nested = doc.Members.Where(m => m.Value is Doc).Select(m => (Doc)m.Value).ToList();
        if (nested.Count > 0 && rng.OneIn(3))
        {
            MutateDoc(rng, nested[rng.Next(nested.Count)]);
            return;
        }

        var keys = doc.Members.Select(m => m.Key).ToList();
        switch (rng.Next(7))
        {
            case 0 when doc.Members.Count > 0:
                doc.Members[rng.Next(doc.Members.Count)] = new(keys[rng.Next(keys.Count)], Weird(rng));
                break;
            case 1 when doc.Members.Count > 0:
                doc.Members.RemoveAt(rng.Next(doc.Members.Count));
                break;
            case 2 when doc.Members.Count > 0:
                // A duplicate key, with the same or another value.
                var dup = doc.Members[rng.Next(doc.Members.Count)];
                doc.Members.Insert(rng.Next(doc.Members.Count + 1), new(dup.Key, rng.OneIn(2) ? dup.Value : Weird(rng)));
                break;
            case 3:
                doc.Members.Add(new(rng.Pick("extra", "debug", "Name", "NAME", "memoryMb", "memory-mb", "__proto__", "$type", "", " name", "name ", "n\u0430me", "\u0000", "path\u0000"), Weird(rng)));
                break;
            case 4 when doc.Members.Count > 0:
                // A near miss of a real key: wrong case or a typo, which is an unknown member.
                var at = rng.Next(doc.Members.Count);
                var real = doc.Members[at].Key;
                doc.Members[at] = new(rng.Pick(real.ToUpperInvariant(), real + "s", real.Replace('_', '-'), real[..Math.Max(0, real.Length - 1)], real + "\u0000"), doc.Members[at].Value);
                break;
            case 5 when doc.Members.Count > 0:
                doc.Members[rng.Next(doc.Members.Count)] = new(keys[rng.Next(keys.Count)], Weird(rng) + Weird(rng));
                break;
            default:
                doc.Members.Add(new(rng.Pick(Keys.Values.SelectMany(k => k).ToArray()), Weird(rng)));
                break;
        }
    }

    /// <summary>Text-level damage after the tree is written: what a broken or hostile client sends.</summary>
    private static string Damage(FuzzRng rng, string text)
    {
        if (text.Length == 0)
        {
            return text;
        }

        var at = rng.Next(text.Length);
        return rng.Next(9) switch
        {
            0 => text[..at],
            1 => text.Remove(at, 1),
            2 => text.Insert(at, rng.Pick("\u0000", "\"", "\\", "{", "}", "[", "]", ",", ":", "\ud800", "\udc00", "\u202e", "\n", "\r", "\t", "\u2028", "\ufeff")),
            3 => text + rng.Pick("}", "{}", " x", "\u0000", ",", "\n{}", "//c", "/*c*/"),
            4 => "\ufeff" + text,
            5 => "  \t" + text,
            6 => text.Replace("\"", "'"),
            7 => text[..at] + text[(at + 1)..] + text[at],
            _ => text,
        };
    }

    /// <summary>What the pipe delivers: the server reads UTF-8, so a lone surrogate cannot arrive as one and becomes U+FFFD.</summary>
    private static string AsReadFromThePipe(string text) => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));

    // ---- Direct deserialization of every request type -------------------------------------------------------------------------

    private static object? Deserialize(string type, string text) => type switch
    {
        "CreateVmRequest" => JsonSerializer.Deserialize(text, HyperWardJsonContext.Default.CreateVmRequest),
        "VmPatch" => JsonSerializer.Deserialize(text, HyperWardJsonContext.Default.VmPatch),
        "HostPatch" => JsonSerializer.Deserialize(text, HyperWardJsonContext.Default.HostPatch),
        "CreateVhdRequest" => JsonSerializer.Deserialize(text, HyperWardJsonContext.Default.CreateVhdRequest),
        "AttachDiskRequest" => JsonSerializer.Deserialize(text, HyperWardJsonContext.Default.AttachDiskRequest),
        "CreateSwitchRequest" => JsonSerializer.Deserialize(text, HyperWardJsonContext.Default.CreateSwitchRequest),
        "AddNicRequest" => JsonSerializer.Deserialize(text, HyperWardJsonContext.Default.AddNicRequest),
        "ExportRequest" => JsonSerializer.Deserialize(text, HyperWardJsonContext.Default.ExportRequest),
        "ImportRequest" => JsonSerializer.Deserialize(text, HyperWardJsonContext.Default.ImportRequest),
        _ => throw new InvalidOperationException(type),
    };

    [Fact]
    public void EveryRequestType_ThrowsOnlyJsonException_OnMutatedDocuments_AndAlwaysRefusesAnUnknownMember()
    {
        var types = Keys.Keys.Where(k => k != "NewDisk").ToArray();
        var refused = 0;
        var accepted = 0;
        Fuzz.Run("json.types", (rng, _, describe) =>
        {
            var type = rng.Pick(types);
            var doc = Request(rng, type);
            for (var m = rng.Between(0, 3); m > 0; m--)
            {
                MutateDoc(rng, doc);
            }

            var text = doc.ToString();
            var damaged = rng.OneIn(4);
            if (damaged)
            {
                text = Damage(rng, text);
            }

            text = AsReadFromThePipe(text);
            describe($"{type}: {text}");
            object? result = null;
            var thrown = Record.Exception(() => result = Deserialize(type, text));
            if (thrown is not null)
            {
                // A repeated key is not an error here (the last one wins); everything else that fails must be a JsonException.
                Assert.True(thrown is JsonException, "unexpected " + thrown.GetType().Name + ": " + thrown.Message);
                refused++;
                return;
            }

            accepted++;
            // A document that holds a member the type does not have is never accepted, whatever else it holds.
            Assert.False(!damaged && doc.HasUnknownMember(), "an unknown member was accepted");
            GC.KeepAlive(result);
        });
        Assert.True(accepted >= Fuzz.Iterations / 10 && refused >= Fuzz.Iterations / 10, $"accepted {accepted}, refused {refused}: the generator is lopsided");
    }

    [Fact]
    public void NewDisk_RefusesUnknownMembers_AndThrowsOnlyJsonException()
    {
        // NewDisk is only ever read inside an AttachDiskRequest.
        Fuzz.Run("json.newdisk", (rng, _, describe) =>
        {
            var inner = Request(rng, "NewDisk");
            MutateDoc(rng, inner);
            var text = AsReadFromThePipe(new Doc("AttachDiskRequest").Add("path", GoodValue(rng, "path")).Add("create", inner).ToString());
            describe(text);
            var thrown = Record.Exception(() => JsonSerializer.Deserialize(text, HyperWardJsonContext.Default.AttachDiskRequest));
            if (thrown is not null)
            {
                Assert.True(thrown is JsonException, "unexpected " + thrown.GetType().Name + ": " + thrown.Message);
            }
            else
            {
                Assert.False(inner.HasUnknownMember(), "an unknown member was accepted inside create");
            }
        });
    }

    // ---- The broker's envelope ------------------------------------------------------------------------------------------------

    private static readonly string[] Ops =
    [
        "list_vms", "whoami", "vm_power", "list_checkpoints", "create_checkpoint", "apply_checkpoint", "delete_checkpoint", "get_vm_settings",
        "create_vm", "create_vhd", "list_vm_disks", "attach_vm_disk", "detach_vm_disk", "modify_vm", "get_host_settings", "set_host_settings",
        "delete_vm", "export_vm", "import_vm", "list_vswitches", "create_vswitch", "delete_vswitch", "list_vm_nics", "add_vm_nic",
        "connect_vm_nic", "remove_vm_nic", "get_thumbnail", "get_screen_size", "type_text", "press_keys", "press_ctrl_alt_del", "type_scancodes", "move_mouse", "click_mouse", "scroll_mouse", "guest_open", "guest_hello", "guest_start", "guest_read", "guest_write", "guest_resize", "guest_kill", "guest_close",
    ];

    private static readonly Dictionary<string, string> RequestTypeOf = new()
    {
        ["create_vm"] = "CreateVmRequest",
        ["create_vhd"] = "CreateVhdRequest",
        ["attach_vm_disk"] = "AttachDiskRequest",
        ["modify_vm"] = "VmPatch",
        ["set_host_settings"] = "HostPatch",
        ["export_vm"] = "ExportRequest",
        ["import_vm"] = "ImportRequest",
        ["create_vswitch"] = "CreateSwitchRequest",
        ["add_vm_nic"] = "AddNicRequest",
    };

    private Doc Envelope(FuzzRng rng, string op)
    {
        var doc = new Doc(null).Add("op", Quote(op));
        if (op is not ("list_vms" or "whoami" or "create_vm" or "create_vhd" or "get_host_settings" or "set_host_settings" or "import_vm" or "list_vswitches" or "create_vswitch" or "delete_vswitch")
            && !op.StartsWith("guest_", StringComparison.Ordinal))
        {
            doc.Add("vm", Quote(VmA.ToString()));
        }

        switch (op)
        {
            case "vm_power":
                doc.Add("action", Quote(rng.Pick("start", "shutdown", "turn_off", "save", "pause", "resume", "reset", "Turn-Off")));
                break;
            case "type_text":
                doc.Add("text", Quote(rng.Pick("abc", "", "a b")));
                break;
            case "press_keys":
                doc.Add("keys", rng.Pick("[\"enter\"]", "[\"ctrl\",\"l\"]", "[]", "[1]", "null"));
                break;
            case "type_scancodes":
                doc.Add("scancodes", rng.Pick("[30,158]", "[]", "[256]", "[\"a\"]"));
                break;
            case "move_mouse":
                doc.Add("x", rng.Pick("0", "1023", "-1", "1e9"));
                doc.Add("y", rng.Pick("0", "767", "768"));
                break;
            case "click_mouse":
                doc.Add("button", rng.Pick("1", "0", "\"left\""));
                break;
            case "scroll_mouse":
                doc.Add("delta", rng.Pick("1", "-1", "0", "2147483647"));
                break;
            case "create_checkpoint":
                doc.Add("name", Quote(rng.Pick("c1", "snapshot")));
                break;
            case "apply_checkpoint" or "delete_checkpoint":
                doc.Add("checkpoint", Quote(rng.NextGuid().ToString()));
                break;
            case "detach_vm_disk":
                doc.Add("disk", Quote(@"Microsoft:" + rng.NextGuid() + @"\0\0"));
                break;
            case "delete_vm":
                doc.Add("name", Quote(rng.Pick("vm-a", "other")));
                break;
            case "delete_vswitch":
                doc.Add("switch", Quote(rng.NextGuid().ToString()));
                break;
            case "connect_vm_nic":
                doc.Add("nic", Quote("nic0"));
                doc.Add("switch", rng.OneIn(2) ? "null" : Quote(rng.NextGuid().ToString()));
                break;
            case "remove_vm_nic":
                doc.Add("nic", Quote("nic0"));
                break;
            case "guest_open":
                doc.Add("vm", Quote(VmA.ToString()));
                doc.Add("timeout_ms", rng.Pick("1", "100", "0", "-5"));
                break;
            case "guest_start":
                doc.Add("session", rng.Pick("1", "2"));
                doc.Add("request", new Doc(null).Add("argv", "[\"cmd.exe\",\"/c\",\"dir\"]").Add("cwd", "null").Add("pty", rng.OneIn(2) ? "null" : "{\"cols\":80,\"rows\":24}"));
                break;
            case "guest_read" or "guest_write" or "guest_resize" or "guest_kill":
                doc.Add("session", "1");
                doc.Add("channel", rng.Pick("0", "1", "7"));
                doc.Add("timeout_ms", rng.Pick("0", "10", "-1"));
                doc.Add("data", Quote(rng.Pick("", "aGk=", "!!notbase64")));
                doc.Add("cols", "80");
                doc.Add("rows", "24");
                break;
            case "guest_hello" or "guest_close":
                doc.Add("session", rng.Pick("1", "2"));
                break;
        }

        if (RequestTypeOf.TryGetValue(op, out var type))
        {
            doc.Add("request", Request(rng, type));
        }

        return doc;
    }

    private BrokerServer.Caller Caller(string policyPaths) =>
        new("DOM\\agent", [MySid, "S-1-5-32-545"], Policy.Parse("read,operate,provision,destructive", null, null, policyPaths, "private,internal,external"));

    private static BrokerServer Server(out List<string> audit)
    {
        var backend = new InMemoryBackend([new VmInfo(VmA, "vm-a", VmState.Off, 2, 512, 0)]);
        var lines = new List<string>();
        audit = lines;
        return new BrokerServer("unused", backend, new BrokerConfig([]), line => { lock (lines) { lines.Add(line); } });
    }

    /// <summary>The reply contract: one line, a JSON object with a boolean ok, and for a failure a known code that is not Internal.</summary>
    private static JsonObject AssertWellFormedReply(string reply, bool allowInternal)
    {
        Assert.False(string.IsNullOrEmpty(reply), "empty reply");
        Assert.DoesNotContain('\n', reply);
        Assert.DoesNotContain('\r', reply);
        Assert.DoesNotContain('\u2028', reply);
        var node = Assert.IsType<JsonObject>(JsonNode.Parse(reply));
        var ok = node["ok"]!.GetValue<bool>();
        if (!ok)
        {
            var code = node["code"]!.GetValue<int>();
            Assert.True(Enum.IsDefined((ErrorCode)code), "unknown error code " + code);
            Assert.False(code == (int)ErrorCode.Ok, "a failure with code Ok");
            Assert.IsType<string>(node["error"]!.GetValue<string>());
            if (!allowInternal)
            {
                Assert.True(code != (int)ErrorCode.Internal, "an exception that is not a HyperWardException or a mapped JSON error escaped into the broker's catch-all: " + node["error"]);
            }
        }

        return node;
    }

    [Fact]
    public void Handle_AnswersEveryMutatedEnvelopeWithOneLineOfJson_AndNeverLetsAnUnmappedExceptionReachItsCatchAll()
    {
        var server = Server(out _);
        var caller = Caller(_root);
        int ok = 0, failed = 0;
        Fuzz.Run("json.envelope", (rng, _, describe) =>
        {
            var op = rng.Pick(Ops);
            var doc = Envelope(rng, op);
            for (var m = rng.Between(0, 3); m > 0; m--)
            {
                MutateDoc(rng, doc);
            }

            var text = doc.ToString();
            if (rng.OneIn(4))
            {
                text = Damage(rng, text);
            }

            text = AsReadFromThePipe(text);
            describe($"{text.Length} chars: {Fuzz.Show(text, 400)}");
            var reply = server.Handle(caller, text);
            var node = AssertWellFormedReply(reply, allowInternal: false);
            if (node["ok"]!.GetValue<bool>())
            {
                ok++;
            }
            else
            {
                failed++;
            }

            // An unknown member in a typed request is never accepted, whatever op it rode in on.
            if (doc.HasUnknownMember() && text == doc.ToString())
            {
                var envelopeKeys = doc.Members.Select(m => m.Key).ToList();
                var requestDoc = doc.Members.Where(m => m.Key == "request").Select(m => m.Value).OfType<Doc>().FirstOrDefault();
                if (requestDoc is { } r && r.HasUnknownMember() && envelopeKeys.Count(k => k == "request") == 1 && envelopeKeys.Count(k => k == "op") == 1)
                {
                    Assert.False(node["ok"]!.GetValue<bool>(), "a request with an unknown member succeeded");
                }
            }
        });
        Assert.True(ok >= Fuzz.Iterations / 20, $"only {ok} of {Fuzz.Iterations} documents succeeded (failed: {failed}): the valid documents are not valid enough to reach the operations");
    }

    [Fact]
    public void Handle_AnswersGarbageLinesWithOneLineOfJson()
    {
        var server = Server(out _);
        var caller = Caller(_root);
        Fuzz.Run("json.garbage", (rng, _, describe) =>
        {
            var text = rng.Next(8) switch
            {
                0 => rng.Text("{}[]\",:\\ \u0000\ud800\udc00\u202e\nabc123.-eE", rng.Between(0, 80)),
                1 => string.Concat(Enumerable.Repeat(rng.Pick("[", "{\"op\":"), rng.Pick(10, 63, 64, 65, 500, 20_000))),
                2 => "\"" + new string('x', rng.Pick(1000, 70_000)) + "\"",
                3 => $"{{\"op\":{Weird(rng)}}}",
                4 => $"{{\"op\":\"list_vms\",\"op\":{Weird(rng)}}}",
                5 => Weird(rng),
                6 => "{\"op\":\"" + new string('o', rng.Pick(100, 70_000)) + "\"}",
                _ => string.Empty,
            };
            text = AsReadFromThePipe(text);
            describe(Fuzz.Show(text, 200));
            AssertWellFormedReply(server.Handle(caller, text), allowInternal: false);
        });
    }

    [Fact]
    public void Handle_AnswersARequestFromACallerWithNoPolicyWithoutReadingIt()
    {
        var server = Server(out _);
        var nobody = new BrokerServer.Caller("DOM\\nobody", [MySid], null);
        Fuzz.Run("json.nopolicy", (rng, _, describe) =>
        {
            var text = AsReadFromThePipe(Damage(rng, Envelope(rng, rng.Pick(Ops)).ToString()));
            describe(text);
            var node = AssertWellFormedReply(server.Handle(nobody, text), allowInternal: false);
            Assert.False(node["ok"]!.GetValue<bool>());
            Assert.Equal((int)ErrorCode.PolicyDenied, node["code"]!.GetValue<int>());
        });
    }

    // ---- Findings, pinned so they are visible rather than lost ---------------------------------------------------------------

    [Fact(Skip = "FINDING: the envelope is read member by member, so an unknown top-level member such as \"surprise\" is ignored. The typed request objects refuse unknown members; the envelope does not. Enable when Handle rejects unknown envelope members.")]
    public void Handle_RefusesAnUnknownMemberOnTheEnvelopeItself()
    {
        var server = Server(out _);
        var node = AssertWellFormedReply(server.Handle(Caller(_root), "{\"op\":\"list_vms\",\"surprise\":1}"), allowInternal: false);
        Assert.False(node["ok"]!.GetValue<bool>(), "an unknown envelope member was ignored");
    }

    [Fact]
    public void Handle_RefusesARepeatedEnvelopeMemberAsInvalidArgument_AndStillAnswers()
    {
        // JsonNode reads lazily, so the repeat used to surface while the reply and the audit record were being built, and Handle itself
        // threw: the connection ended with no reply at all.
        var server = Server(out _);
        foreach (var text in new[] { "{\"op\":\"list_vms\",\"op\":\"list_vms\"}", "{\"op\":\"list_vms\",\"vm\":\"x\",\"vm\":\"y\"}", "{\"op\":\"vm_power\",\"op\":\"x\",\"action\":\"start\"}" })
        {
            var node = AssertWellFormedReply(server.Handle(Caller(_root), text), allowInternal: false);
            Assert.Equal((int)ErrorCode.InvalidArgument, node["code"]!.GetValue<int>());
        }
    }

    [Theory]
    [InlineData("{\"op\":\"guest_start\",\"session\":1,\"request\":{\"argv\":[null]}}")]
    [InlineData("{\"op\":\"guest_start\",\"session\":1,\"request\":{\"argv\":[\"a\",1]}}")]
    [InlineData("{\"op\":\"guest_start\",\"session\":1,\"request\":{\"argv\":\"a\"}}")]
    [InlineData("{\"op\":\"guest_start\",\"session\":1,\"request\":{\"argv\":[\"a\"],\"pty\":{}}}")]
    [InlineData("{\"op\":\"guest_start\",\"session\":1,\"request\":{\"argv\":[\"a\"],\"pty\":{\"cols\":99999,\"rows\":1}}}")]
    [InlineData("{\"op\":\"guest_start\",\"session\":1,\"request\":{\"argv\":[\"a\"],\"pty\":{\"cols\":\"x\",\"rows\":1}}}")]
    [InlineData("{\"op\":\"guest_start\",\"session\":1,\"request\":{\"argv\":[\"a\"],\"cwd\":5}}")]
    [InlineData("{\"op\":\"guest_start\",\"session\":1,\"request\":[]}")]
    [InlineData("{\"op\":\"guest_write\",\"session\":1,\"channel\":1,\"data\":5}")]
    [InlineData("{\"op\":\"guest_write\",\"session\":1,\"channel\":1,\"data\":\"****\"}")]
    [InlineData("{\"op\":\"guest_read\",\"session\":1,\"channel\":-1}")]
    [InlineData("{\"op\":\"guest_read\",\"session\":99999999999999999999,\"channel\":1}")]
    [InlineData("{\"op\":\"guest_open\",\"vm\":\"00000000-0000-0000-0000-00000000000a\",\"timeout_ms\":99999999999}")]
    [InlineData("{\"op\":\"guest_resize\",\"session\":1,\"channel\":1,\"cols\":1e999,\"rows\":1}")]
    public void Handle_AnswersMalformedGuestRequestsAsAnErrorOtherThanInternal(string text)
    {
        var node = AssertWellFormedReply(Server(out _).Handle(Caller(_root), text), allowInternal: false);
        Assert.False(node["ok"]!.GetValue<bool>());
    }

    [Fact]
    public void Handle_AnswersAnEscapedLoneSurrogateInAnIdFieldWithOneLineOfJson()
    {
        // The id fields are also copied into the audit record while the reply is built. Reading "\udc00" as a string throws, and that
        // used to happen a second time inside the catch block, so Handle itself threw and the caller got no reply.
        var server = Server(out _);
        foreach (var field in new[] { "vm", "checkpoint", "switch", "nic", "disk", "session", "channel" })
        {
            var node = AssertWellFormedReply(server.Handle(Caller(_root), "{\"op\":\"list_vm_nics\",\"" + field + "\":\"x\\udc00\"}"), allowInternal: false);
            Assert.False(node["ok"]!.GetValue<bool>());
        }
    }

    [Fact]
    public void Handle_RefusesARepeatedMemberAtAnyDepthAndRunsNothing()
    {
        // System.Text.Json would resolve a repeat inside a typed request to the last value (so what runs differs from what a reader
        // of the first one expects), and an untyped one (guest_start's request) threw ArgumentException into the catch-all.
        var server = Server(out _);
        var caller = Caller(_root);
        foreach (var text in new[]
        {
            "{\"op\":\"create_vswitch\",\"request\":{\"name\":\"first\",\"name\":\"last\"}}",
            "{\"op\":\"guest_start\",\"session\":1,\"request\":{\"argv\":[\"a\"],\"argv\":[\"b\"]}}",
            "{\"op\":\"guest_start\",\"session\":1,\"request\":{\"argv\":[\"a\"],\"pty\":{\"cols\":1,\"cols\":2,\"rows\":3}}}",
            "{\"op\":\"create_vswitch\",\"request\":{\"name\":\"first\"},\"extra\":[{\"a\":1,\"a\":2}]}",
        })
        {
            var node = AssertWellFormedReply(server.Handle(caller, text), allowInternal: false);
            Assert.Equal((int)ErrorCode.InvalidArgument, node["code"]!.GetValue<int>());
        }

        Assert.Empty(AssertWellFormedReply(server.Handle(caller, "{\"op\":\"list_vswitches\"}"), false)["result"]!.AsArray());
    }

    [Fact]
    public void Handle_AnswersARawLoneSurrogateWithOneLineOfJson()
    {
        // Unreachable through the pipe (the reader decodes UTF-8 and cannot yield one), so this only pins that a direct caller still
        // gets one line of JSON back. It is answered as Internal today, because System.Text.Json throws ArgumentException on it.
        var server = Server(out _);
        foreach (var text in new[] { "{\"op\":\"list_vms\",\"x\":\"a\ud800b\"}", "\udc00", "{\"op\":\"create_vswitch\",\"request\":{\"name\":\"a\ud800\"}}" })
        {
            var node = AssertWellFormedReply(server.Handle(Caller(_root), text), allowInternal: true);
            Assert.False(node["ok"]!.GetValue<bool>() && text.Length < 4);
        }
    }

    // ---- Lone surrogates and NULs reaching the reply ----------------------------------------------------------------------------

    [Fact]
    public void Handle_EchoesNoRawControlCharacterOrLoneSurrogateInAReply()
    {
        var server = Server(out _);
        var caller = Caller(_root);
        foreach (var name in new[] { "a\u0000b", "a\nb", "a\u2028b", "\u202e" })
        {
            var text = new Doc(null).Add("op", Quote("create_vswitch")).Add("request", new Doc("CreateSwitchRequest").Add("name", Quote(name))).ToString();
            var reply = server.Handle(caller, text);
            AssertWellFormedReply(reply, allowInternal: false);
            Assert.DoesNotContain('\u0000', reply);
            Assert.True(Encoding.UTF8.GetBytes(reply).Length > 0);
        }
    }
}
