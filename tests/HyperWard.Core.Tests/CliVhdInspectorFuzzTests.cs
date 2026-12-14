using System.Reflection;
using System.Text;
using System.Text.Json;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// Seeded mutations of a valid <c>vhdkit-cli inspect</c> answer, fed to the inspector's output parser directly (the same code the
/// process path runs, without a process per case). The parser must accept a line only when an independent restatement of the
/// documented checks accepts it, and must refuse everything else as a <see cref="VhdFormatException"/> and nothing else.
/// </summary>
public sealed class CliVhdInspectorFuzzTests
{
    private const string Id = "11111111-2222-3333-4444-555555555555";
    private const string Dw = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string Fw = "99999999-8888-7777-6666-555555555555";
    private const long MaxFileBytes = 16L * 1024 * 1024;
    private const long MaxVirtualSize = 64L * 1024 * 1024 * 1024 * 1024;

    private static readonly CliVhdInspector Inspector = new(
        Path.Combine(AppContext.BaseDirectory, "hw-vhdstub.exe"),
        new CliVhdInspectorOptions { RequireProtectedLocation = false, MaxFileBytes = MaxFileBytes });

    private static readonly MethodInfo ParseMethod = typeof(CliVhdInspector)
        .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
        .Single(m => m.Name == "Parse" && m.GetParameters() is [{ ParameterType: var t }] && t == typeof(byte[]));

    private static VhdInfo CallParse(byte[] output)
    {
        try
        {
            return (VhdInfo)ParseMethod.Invoke(Inspector, [output])!;
        }
        catch (TargetInvocationException ex)
        {
            throw ex.InnerException!;
        }
    }

    // ---- The valid line and its mutations ------------------------------------------------------------------------------------

    private static List<KeyValuePair<string, string>> Valid(FuzzRng rng)
    {
        var type = rng.Pick("fixed", "dynamic", "differencing", "undetermined");
        var parents = type == "differencing" || (type == "undetermined" && rng.OneIn(2))
            ? "[" + string.Join(",", Enumerable.Range(0, rng.Between(1, 3)).Select(i => $"\"C:\\\\disks\\\\p{i}.vhdx\"")) + "]"
            : "[]";
        return
        [
            new("ok", "true"),
            new("disk_type", $"\"{type}\""),
            new("virtual_size", rng.Pick("1", "1073741824", "68719476736", MaxVirtualSize.ToString())),
            new("block_size", rng.Pick("1", "512", "33554432", "268435456")),
            new("logical_sector_size", rng.Pick("512", "4096")),
            new("physical_sector_size", rng.Pick("512", "4096")),
            new("virtual_disk_id", $"\"{Id}\""),
            new("data_write_guid", $"\"{Dw}\""),
            new("file_write_guid", $"\"{Fw}\""),
            new("log_pending", "false"),
            new("parent_paths", parents),
            new("parent_entries", rng.Pick("[]", "[{\"key\":\"parent_linkage\",\"value\":\"x\"}]", "[{\"key\":\"a\",\"value\":\"\"},{\"key\":\"b\",\"value\":\"c\"}]")),
            new("parent_linkage", rng.OneIn(2) ? "null" : $"\"{Id}\""),
            new("parent_linkage2", rng.OneIn(2) ? "null" : $"\"{Dw}\""),
            new("bytes_read", rng.Pick("0", "4096", MaxFileBytes.ToString())),
        ];
    }

    private static string Weird(FuzzRng rng) => rng.Next(36) switch
    {
        0 => "null",
        1 => "true",
        2 => "false",
        3 => "0",
        4 => "-1",
        5 => "1",
        6 => "3",
        7 => "511",
        8 => "513",
        9 => "4097",
        10 => "9223372036854775807",
        11 => "9223372036854775808",
        12 => "1.5",
        13 => "1e3",
        14 => "1e999",
        15 => "\"\"",
        16 => "\"fixed\"",
        17 => "\"" + new string('x', rng.Pick(31, 32, 33, 4096, 4097, 70_000)) + "\"",
        18 => "\"" + Guid.NewGuid() + "\"",
        19 => "\"{" + Id + "}\"",
        20 => "\"" + Id.Replace("-", "") + "\"",
        21 => "\"" + Id.ToUpperInvariant() + "\"",
        22 => "\"" + Id + " \"",
        23 => "[]",
        24 => "{}",
        25 => "[\"a\"]",
        26 => "[\"a\\u0000b\"]",
        27 => "[\"a\\u0085b\"]",
        28 => "[\"a\\u202eb\"]",
        29 => "[\"\"]",
        30 => "[" + string.Join(",", Enumerable.Repeat("\"p\"", rng.Pick(15, 16, 17, 100))) + "]",
        31 => "[" + string.Join(",", Enumerable.Repeat("{\"key\":\"k\",\"value\":\"v\"}", rng.Pick(63, 64, 65))) + "]",
        32 => "[{\"key\":\"k\"}]",
        33 => "[{\"key\":1,\"value\":\"v\"}]",
        34 => "[[[[[[[[[[1]]]]]]]]]]",
        _ => "\"a\\ud800\"",
    };

    private static string Write(List<KeyValuePair<string, string>> members) =>
        "{" + string.Join(",", members.Select(m => "\"" + m.Key + "\":" + m.Value)) + "}";

    private static void Mutate(FuzzRng rng, List<KeyValuePair<string, string>> m)
    {
        var at = rng.Next(m.Count);
        switch (rng.Next(6))
        {
            case 0:
            case 1:
                m[at] = new(m[at].Key, Weird(rng));
                break;
            case 2:
                m.RemoveAt(at);
                break;
            case 3:
                m.Insert(rng.Next(m.Count + 1), new(m[at].Key, Weird(rng)));
                break;
            case 4:
                m.Add(new(rng.Pick("extra", "OK", "Disk_Type", "kind"), Weird(rng)));
                break;
            default:
                m[at] = new(m[at].Key, m[at].Value + rng.Pick(" ", "0", "\"", ",", "x", "\u0000"));
                break;
        }
    }

    private static byte[] Damage(FuzzRng rng, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var at = bytes.Length == 0 ? 0 : rng.Next(bytes.Length);
        var list = bytes.ToList();
        switch (rng.Next(12))
        {
            case 0: list.Insert(at, 0xFF); break;
            case 1: list.Insert(at, (byte)'\n'); break;
            case 2: list.Insert(at, (byte)'\r'); break;
            case 3: if (list.Count > 0) { list.RemoveAt(at); } break;
            case 4: list = list.Take(at).ToList(); break;
            case 5: list.AddRange("\n\n"u8.ToArray()); break;
            case 6: list.AddRange("\r\n"u8.ToArray()); break;
            case 7: list.InsertRange(0, "\uFEFF"u8.ToArray()); break;
            case 8: list.AddRange(" "u8.ToArray()); break;
            case 9: list.Insert(at, 0xC3); break;
            case 10: list.AddRange("{}"u8.ToArray()); break;
            default: break;
        }

        // Plain newline termination, as the CLI prints it, most of the time.
        if (rng.Next(3) != 0 && !(list.Count > 0 && list[^1] == '\n'))
        {
            list.Add((byte)'\n');
        }

        return [.. list];
    }

    // ---- The oracle: the documented checks, written again --------------------------------------------------------------------

    /// <summary>Why the line must be refused, or null if every documented check passes.</summary>
    private static string? Refusal(byte[] output)
    {
        try
        {
            return RefusalCore(output);
        }
        catch (InvalidOperationException)
        {
            return "a string holds a lone surrogate";
        }
    }

    private static string? RefusalCore(byte[] output)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(output);
        }
        catch (DecoderFallbackException)
        {
            return "not UTF-8";
        }

        if (text.EndsWith("\r\n", StringComparison.Ordinal))
        {
            text = text[..^2];
        }
        else if (text.EndsWith('\n'))
        {
            text = text[..^1];
        }

        if (text.Length == 0)
        {
            return "empty";
        }

        if (text.IndexOfAny(['\n', '\r']) >= 0)
        {
            return "more than one line";
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 8, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, AllowDuplicateProperties = false });
        }
        catch (JsonException)
        {
            return "not JSON";
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return "not an object";
            }

            JsonElement Get(string name) => root.TryGetProperty(name, out var v) ? v : default;

            if (Get("ok").ValueKind != JsonValueKind.True)
            {
                return "ok is not true";
            }

            long? Int(string name, long min, long max) =>
                Get(name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out var n) && n >= min && n <= max ? n : null;

            bool IsGuid(string name, bool nullable) =>
                Get(name) is var v && ((nullable && v.ValueKind == JsonValueKind.Null)
                    || (v.ValueKind == JsonValueKind.String && v.GetString()!.Length == 36 && Guid.TryParseExact(v.GetString(), "D", out _)));

            if (Get("disk_type") is not { ValueKind: JsonValueKind.String } t || t.GetString()!.Length > 32)
            {
                return "disk_type";
            }

            if (Int("virtual_size", 1, MaxVirtualSize) is null)
            {
                return "virtual_size";
            }

            if (Int("block_size", 1, 256L * 1024 * 1024) is not { } block || (block & (block - 1)) != 0)
            {
                return "block_size";
            }

            if (Int("logical_sector_size", 1, 4096) is not (512 or 4096) || Int("physical_sector_size", 1, 4096) is not (512 or 4096))
            {
                return "sector size";
            }

            if (!IsGuid("virtual_disk_id", false) || !IsGuid("data_write_guid", false) || !IsGuid("file_write_guid", false))
            {
                return "guid";
            }

            if (Get("log_pending").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return "log_pending";
            }

            if (Int("bytes_read", 0, MaxFileBytes) is null)
            {
                return "bytes_read";
            }

            if (Get("parent_paths") is not { ValueKind: JsonValueKind.Array } paths || paths.GetArrayLength() > 16)
            {
                return "parent_paths";
            }

            foreach (var p in paths.EnumerateArray())
            {
                if (p.ValueKind != JsonValueKind.String)
                {
                    return "parent_paths item";
                }

                var s = p.GetString()!;
                if (s.Length is 0 or > 4096 || s.Any(c => c < ' ' || c == '\u007f' || (c >= '\u0080' && c <= '\u009f')))
                {
                    return "parent_paths string";
                }
            }

            if (Get("parent_entries") is not { ValueKind: JsonValueKind.Array } entries || entries.GetArrayLength() > 64)
            {
                return "parent_entries";
            }

            foreach (var e in entries.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object)
                {
                    return "parent_entries item";
                }

                foreach (var key in new[] { "key", "value" })
                {
                    if (!e.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.String || v.GetString()!.Length > 4096)
                    {
                        return "parent_entries entry";
                    }
                }
            }

            if (!IsGuid("parent_linkage", true) || !IsGuid("parent_linkage2", true))
            {
                return "parent_linkage";
            }

            if (Get("log_pending").ValueKind == JsonValueKind.True)
            {
                return "unreplayed log";
            }

            var type = t.GetString();
            if (type is not ("fixed" or "dynamic" or "differencing" or "undetermined"))
            {
                return "unknown disk_type";
            }

            if (type == "differencing" && paths.GetArrayLength() == 0)
            {
                return "differencing without a parent";
            }

            return null;
        }
    }

    [Fact]
    public void AValidLineIsAccepted_AndEveryMutationIsAcceptedExactlyWhenTheDocumentedChecksPass()
    {
        int accepted = 0, refused = 0;
        Fuzz.Run("vhd.parse", (rng, _, describe) =>
        {
            var members = Valid(rng);
            for (var n = rng.Between(0, 3); n > 0; n--)
            {
                Mutate(rng, members);
            }

            var output = rng.OneIn(4) ? Damage(rng, Write(members)) : Encoding.UTF8.GetBytes(Write(members) + "\n");
            describe(Fuzz.Show(Encoding.UTF8.GetString(output), 500));

            var expected = Refusal(output);
            VhdInfo? info = null;
            var thrown = Record.Exception(() => info = CallParse(output));
            if (expected is not null)
            {
                refused++;
                Assert.True(thrown is VhdFormatException, $"the documented checks refuse this ({expected}) but the parser {(thrown is null ? "accepted it" : "threw " + thrown.GetType().Name + ": " + thrown.Message)}");
                return;
            }

            accepted++;
            Assert.True(thrown is null, "the documented checks accept this but the parser refused it: " + thrown?.Message);
            Assert.True(info!.Valid);
            Assert.True(info.VirtualSizeBytes is >= 1 and <= MaxVirtualSize);
            Assert.True(info.ParentPaths.Count <= 16 && info.ParentPaths.All(p => p.Length is > 0 and <= 4096 && !p.Any(char.IsControl)));
            Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", info.Identity);
            Assert.True(info.Type != VhdType.Differencing || info.ParentPaths.Count > 0, "a differencing disk with no parent was accepted");
        });
        Assert.True(accepted >= Fuzz.Iterations / 8 && refused >= Fuzz.Iterations / 8, $"accepted {accepted}, refused {refused}: the generator is lopsided");
    }

    [Fact]
    public void RandomBytes_AreRefusedAsAFormatErrorAndNothingElse()
    {
        Fuzz.Run("vhd.bytes", (rng, _, describe) =>
        {
            var bytes = new byte[rng.Between(0, 400)];
            for (var i = 0; i < bytes.Length; i++)
            {
                bytes[i] = rng.OneIn(3) ? (byte)rng.Next(256) : (byte)"{}[]\":,0123456789truefalsnl \n"[rng.Next(28)];
            }

            describe(Convert.ToHexString(bytes));
            var thrown = Record.Exception(() => CallParse(bytes));
            Assert.IsType<VhdFormatException>(thrown);
        });
    }

    [Theory]
    [InlineData("disk_type", "\"a\\ud800\"")]
    [InlineData("parent_paths", "[\"\\udc00\"]")]
    [InlineData("virtual_disk_id", "\"\\ud800\"")]
    [InlineData("parent_entries", "[{\"key\":\"\\ud800\",\"value\":\"v\"}]")]
    public void AnEscapedLoneSurrogateIsARefusalOfTheAnswer_NotAnInvalidOperationException(string field, string value)
    {
        var members = Valid(new FuzzRng(1));
        var at = members.FindIndex(m => m.Key == field);
        members[at] = new(field, value);
        Assert.IsType<VhdFormatException>(Record.Exception(() => CallParse(Encoding.UTF8.GetBytes(Write(members) + "\n"))));
    }
}
