using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// Seeded randomised tests of <see cref="ApprovalSummary"/>, the text an operator reads before approving a request. It is built from the
/// caller's own words, so the invariants are about an operator never being misled: only a <see cref="HyperWardException"/> comes out,
/// the text can be shown on one line (no control, bidi, separator or unassigned character), a secret never appears, and a value is
/// shown whole or the request is refused, never cut.
/// </summary>
public sealed class ApprovalSummaryFuzzTests
{
    private static readonly string[] SecretKeys = ["password", "Secret", "api_token", "credentials", "key", "SSH_KEY", "data", "metadata", "TOKEN"];
    private static readonly string[] PlainKeys = ["name", "path", "size_gb", "kind", "action", "switch", "request", "disk", "nic", "directory", "reason"];

    private static int _leaf;

    /// <summary>Text from the awkward end of Unicode: bidi controls, zero-width characters, line separators, quotes, lone surrogates, astral characters.</summary>
    private static string Awkward(FuzzRng rng, int length)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < length; i++)
        {
            sb.Append(rng.Next(14) switch
            {
                0 => char.ConvertFromUtf32(0x202E),
                1 => char.ConvertFromUtf32(0x200B),
                2 => char.ConvertFromUtf32(0x2028),
                3 => char.ConvertFromUtf32(10),
                4 => char.ConvertFromUtf32(0),
                5 => "'",
                6 => "\\",
                7 => ((char)0xD800).ToString(),
                8 => char.ConvertFromUtf32(0x1F600),
                9 => char.ConvertFromUtf32(0xE000),
                10 => char.ConvertFromUtf32(0xE9),
                11 => char.ConvertFromUtf32(0x378),
                12 => char.ConvertFromUtf32(13) + char.ConvertFromUtf32(9),
                _ => rng.Pick("a", "B", "7", " ", "-"),
            });
        }

        return sb.ToString();
    }

    /// <summary>A random value. Every string in it opens with a marker that is recorded as one to show (plain) or one to hide (inside a secret-named member).</summary>
    private static JsonNode? Node(FuzzRng rng, int depth, List<string> plain, List<string> hidden, bool secretContext)
    {
        switch (rng.Next(depth > 3 ? 6 : 9))
        {
            case 0: return JsonValue.Create(rng.Between(-5, 1_000_000));
            case 1: return JsonValue.Create(rng.OneIn(2));
            case 2: return JsonNode.Parse(rng.Pick("1e999", "-0", "123456789012345678901234567890", "1.5"));
            case 3: return null;
            case 4:
            case 5:
            {
                var marker = (secretContext ? "H" : "P") + Interlocked.Increment(ref _leaf) + "|";
                (secretContext ? hidden : plain).Add(marker);
                return JsonValue.Create(marker + Awkward(rng, rng.Pick(0, 1, 3, 20)) + (rng.OneIn(12) ? new string('z', rng.Pick(100, 300, 5000)) : ""));
            }

            case 6:
            {
                var array = new JsonArray();
                for (var i = rng.Between(0, 3); i > 0; i--)
                {
                    array.Add(Node(rng, depth + 1, plain, hidden, secretContext));
                }

                return array;
            }

            default:
            {
                var obj = new JsonObject();
                for (var i = rng.Between(0, 3); i > 0; i--)
                {
                    var secret = rng.OneIn(4);
                    obj[(secret ? rng.Pick(SecretKeys) : rng.Pick(PlainKeys)) + "_" + i] = Node(rng, depth + 1, plain, hidden, secretContext || secret);
                }

                return obj;
            }
        }
    }

    private static bool Dangerous(Rune r) => Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
        or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned or UnicodeCategory.Surrogate;

    [Fact]
    public void ASummaryIsEitherRefusedOrShowsEveryPlainValueWholeWithNoSecretAndNothingThatHidesText()
    {
        Fuzz.Run(
            "approval-summary",
            (rng, _, describe) =>
            {
                var plain = new List<string>();
                var hidden = new List<string>();
                var op = rng.Pick("vm_power", "delete_vm", "export_vm", "create_vhd", "attach_vm_disk");
                var request = new JsonObject { ["op"] = op };
                if (rng.Next(4) != 0)
                {
                    request["vm"] = rng.OneIn(5) ? JsonValue.Create(rng.Between(0, 9)) : Guid.NewGuid().ToString();
                }

                for (var i = rng.Between(0, 5); i > 0; i--)
                {
                    var secret = rng.OneIn(4);
                    var key = (secret ? rng.Pick(SecretKeys) : rng.Pick(PlainKeys) + (rng.OneIn(5) ? Awkward(rng, 2) : "")) + "_" + i;
                    request[key] = Node(rng, 0, plain, hidden, secret);
                }

                var vmName = rng.Pick(null, "alpha", Awkward(rng, 3), new string('n', 500));
                describe(Fuzz.Show(request.ToJsonString(), 500));

                string text;
                try
                {
                    text = ApprovalSummary.Build(op, request, vmName);
                }
                catch (HyperWardException e)
                {
                    Assert.Equal(ErrorCode.InvalidArgument, e.Code);
                    return;
                }

                Assert.True(text.Length <= 2000, "a summary longer than an operator can be asked to read was returned");
                Assert.StartsWith(op, text, StringComparison.Ordinal);
                foreach (var rune in text.EnumerateRunes())
                {
                    Assert.False(Dangerous(rune), $"the summary holds U+{rune.Value:X4}, which can hide or fake text: {Fuzz.Show(text)}");
                }

                // Nothing a secret-named member held is shown.
                foreach (var marker in hidden)
                {
                    Assert.DoesNotContain(marker, text, StringComparison.Ordinal);
                }

                // A plain value is never dropped or cut: its marker, which opens the value, is in the text.
                foreach (var marker in plain)
                {
                    Assert.Contains(marker, text, StringComparison.Ordinal);
                }

                // A value too long to show whole is a refusal, not a cut: only the VM's name (the backend's word, not the caller's) is cut.
                if (vmName?.Length != 500)
                {
                    Assert.DoesNotContain("...", text, StringComparison.Ordinal);
                }
            });
    }

    [Fact]
    public void CleanEscapesEverythingThatCouldHideTextAndNeverThrows()
    {
        Fuzz.Run(
            "approval-clean",
            (rng, _, describe) =>
            {
                var text = Awkward(rng, rng.Pick(0, 1, 5, 50, 400));
                var limit = rng.Pick(1, 5, 40, 100, 260);
                describe($"limit {limit}: {Fuzz.Show(text)}");
                var clean = ApprovalSummary.Clean(text, limit);
                foreach (var rune in clean.EnumerateRunes())
                {
                    Assert.False(Dangerous(rune));
                }

                Assert.DoesNotContain("'", clean, StringComparison.Ordinal);

                // An escape is at most ten characters and the cut happens once the limit is reached, so the length is bounded.
                Assert.True(clean.Length <= limit + 10 + 3);
            });
    }
}
