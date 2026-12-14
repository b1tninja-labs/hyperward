using HyperWard.Broker;
using HyperWard.Core;
using HyperWard.Wmi;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// Seeded randomised tests of the operator's switch and template settings: the HYPERWARD_POLICY_SWITCHES token parser (type words, switch
/// ids, <c>adapter:NAME</c>), HYPERWARD_SECURE_BOOT_TEMPLATES, and the merge of two policies that carry adapters. Whatever text arrives, the
/// only exception is a <see cref="HyperWardException"/>, and a policy that comes out never allows more than its text said.
/// </summary>
public sealed class PolicyTokenFuzzTests
{
    private static readonly Guid[] Ids = [.. Enumerable.Range(1, 5).Select(i => new Guid(i, 7, 7, [1, 2, 3, 4, 5, 6, 7, 8]))];

    private static readonly string[] AdapterNames =
    [
        "Ethernet", "Ethernet 2", "Wi-Fi", "vEthernet (External)", "日本語 adapter", "a,b;c", "100%", "x/y?z#w", "A", "adapter:nested", "tab\there", "  lead", "trail  ",
        "bell\a", "zero\0", "zwj\u200Djoin", "bidi\u202Eover", "", " ", new string('n', 256), new string('n', 257),
    ];

    private static string Escape(string name) => Uri.EscapeDataString(name);

    private static bool Valid(string name) =>
        name.Length is >= 1 and <= 256 && name == name.Trim()
        && !name.Any(c => char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format);

    /// <summary>A token that should parse, and what it should contribute, or one that should be refused.</summary>
    private static (string Token, string? Type, Guid? Id, string? Adapter, bool Refused) Token(FuzzRng rng)
    {
        switch (rng.Next(10))
        {
            case 0:
            case 1:
            {
                var word = rng.Pick(SwitchPolicy.Types);
                var spelled = string.Concat(word.Select(c => rng.OneIn(2) ? char.ToUpperInvariant(c) : c));
                return (spelled, word, null, null, false);
            }

            case 2:
            case 3:
            {
                var id = rng.Pick(Ids);
                return (id.ToString(rng.Pick("D", "N", "B", "P")), null, id, null, false);
            }

            case 4:
            case 5:
            case 6:
            {
                var name = rng.Pick(AdapterNames);
                var prefix = rng.Pick("adapter:", "ADAPTER:", "Adapter:");
                var token = prefix + Escape(name);
                return Valid(name) ? (token, null, null, name, false) : (token, null, null, null, true);
            }

            case 7: return (rng.Pick("adapter:", "adapter", "adapters:x", "adapter:%00", "adapter:%20", "adapter:%0A"), null, null, null, true);
            case 8: return (rng.Pick("any", "all", "*", "externl", "0", "{}", "00000000-0000-0000-0000-00000000000", "private1", "ex ternal", "extérnal"), null, null, null, true);
            default: return (rng.Text("abcdef0123456789-:%{}", rng.Between(1, 40)), null, null, null, true);
        }
    }

    [Fact]
    public void TheSwitchSettingParsesToExactlyWhatItNamesOrIsRefusedWholly()
    {
        Fuzz.Run(
            "policy-switch-tokens",
            (rng, _, describe) =>
            {
                var tokens = Enumerable.Range(0, rng.Between(0, 6)).Select(_ => Token(rng)).ToList();
                var separators = new[] { ",", ";", " ", "\t", ", ", " ; ", ",,", ";;" };
                var text = string.Concat(tokens.Select((t, i) => (i == 0 ? rng.Pick("", " ", "\t") : rng.Pick(separators)) + t.Token))
                    + rng.Pick("", " ", ",", ";");
                describe(Fuzz.Show(text));

                if (tokens.Any(t => t.Refused))
                {
                    var e = Assert.Throws<HyperWardException>(() => SwitchPolicy.Parse(text));
                    Assert.Equal(ErrorCode.InvalidArgument, e.Code);
                    return;
                }

                var parsed = SwitchPolicy.Parse(text);
                if (tokens.Count == 0)
                {
                    // Nothing set is the default: private switches only, never everything. Separators with nothing between them name
                    // nothing, and a list that names nothing allows nothing.
                    Assert.Equal(string.IsNullOrWhiteSpace(text) ? ["private"] : [], parsed.AllowedTypes.Order(StringComparer.Ordinal));
                    Assert.Empty(parsed.AllowedIds);
                    Assert.Empty(parsed.AllowedAdapters);
                    return;
                }

                Assert.Equal(
                    tokens.Where(t => t.Type is not null).Select(t => t.Type!).Distinct().Order(StringComparer.Ordinal),
                    parsed.AllowedTypes.Order(StringComparer.Ordinal));
                Assert.Equal(tokens.Where(t => t.Id is not null).Select(t => t.Id!.Value).Distinct().Order(), parsed.AllowedIds.Order());
                Assert.Equal(
                    tokens.Where(t => t.Adapter is not null).Select(t => t.Adapter!).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase),
                    parsed.AllowedAdapters.Order(StringComparer.OrdinalIgnoreCase));
                Assert.All(parsed.AllowedAdapters, a => Assert.True(SwitchPolicy.IsValidAdapterName(a)));

                // An adapter only ever restricts creating an external switch: listing one allows no connection and no type.
                if (tokens.All(t => t.Adapter is not null))
                {
                    Assert.Empty(parsed.AllowedTypes);
                    foreach (var type in SwitchPolicy.Types)
                    {
                        Assert.Throws<HyperWardException>(() => parsed.RequireType(type, "x"));
                    }
                }
            });
    }

    [Fact]
    public void AnyTextAtAllGivesAPolicyThatOnlyHoldsValidAdaptersOrAHyperWardException()
    {
        Fuzz.Run(
            "policy-switch-garbage",
            (rng, _, describe) =>
            {
                var alphabet = "adapter:%20AB09-,; \t\né\u200D{}\0\\/.zZ";
                var text = rng.OneIn(6) ? null : rng.Text(alphabet, rng.Pick(0, 1, 3, 12, 60, 400));
                if (text is not null && rng.OneIn(2))
                {
                    text = "adapter:" + text;
                }

                describe(Fuzz.Show(text));
                var task = Task.Run(() =>
                {
                    try
                    {
                        return SwitchPolicy.Parse(text);
                    }
                    catch (HyperWardException e)
                    {
                        Assert.Equal(ErrorCode.InvalidArgument, e.Code);
                        return null;
                    }
                });
                Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "the parser stalled");
                if (task.Result is { } policy)
                {
                    Assert.All(policy.AllowedAdapters, a => Assert.True(Valid(a), "an adapter name that the rules refuse was kept: " + Fuzz.Show(a)));
                    Assert.All(policy.AllowedTypes, t => Assert.Contains(t, SwitchPolicy.Types));
                }
            });
    }

    [Fact]
    public void ACreatedExternalSwitchNeedsTheAdapterToBeListedAndNoOtherWordsFillInForIt()
    {
        Fuzz.Run(
            "policy-switch-external",
            (rng, _, describe) =>
            {
                var listed = rng.Pick(AdapterNames.Where(Valid).ToArray());
                var asked = rng.OneIn(3) ? rng.Pick(AdapterNames.Where(Valid).ToArray()) : listed;
                var words = string.Join(",", SwitchPolicy.Types.Where(_ => rng.OneIn(2)).Concat(["external"]));
                var withAdapter = rng.Next(3) != 0;
                var text = words + (withAdapter ? ",adapter:" + Escape(listed) : "");
                describe($"{text} asked {asked}");
                var policy = new Policy([Tier.Provision], switches: SwitchPolicy.Parse(text));
                var backend = new InMemoryBackend([]);
                try
                {
                    NetworkOperations.CreateSwitch(policy, backend, new CreateSwitchRequest("sw", "external", asked));
                    Assert.True(withAdapter && string.Equals(asked, listed, StringComparison.OrdinalIgnoreCase), "an external switch was made on an adapter that was not listed");
                }
                catch (HyperWardException e)
                {
                    // The in-memory host has no such physical adapter, so a policy that passes ends in NotFound; one that does not, in PolicyDenied.
                    var listedAndAsked = withAdapter && string.Equals(asked, listed, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal(listedAndAsked ? ErrorCode.NotFound : ErrorCode.PolicyDenied, e.Code);
                }
            });
    }

    // ---- HYPERWARD_SECURE_BOOT_TEMPLATES -------------------------------------------------------------------------------------------

    [Fact]
    public void TheTemplateSettingParsesToExactlyWhatItPinsOrIsRefusedWholly()
    {
        var words = ProvisionRules.SecureBootTemplates;
        Fuzz.Run(
            "policy-template-map",
            (rng, _, describe) =>
            {
                var entries = new List<(string Text, string? Word, Guid? Id, bool Bad)>();
                for (var i = rng.Between(0, 4); i > 0; i--)
                {
                    var id = rng.NextGuid();
                    switch (rng.Next(9))
                    {
                        case 0:
                        case 1:
                        case 2:
                            entries.Add(($"{rng.Pick(words.ToArray())}{rng.Pick("=", " = ", "=")}{id.ToString(rng.Pick("D", "B", "N", "P"))}", null, id, false));
                            break;
                        case 3: entries.Add(($"{rng.Pick("windows", "Microsoft-Windows", "MICROSOFT-WINDOWS", "")}={id}", null, null, true)); break;
                        case 4: entries.Add(($"{words[0]}={rng.Pick("", "nope", Guid.Empty.ToString(), id.ToString()[..20], "{" + id)}", null, null, true)); break;
                        case 5: entries.Add((words[1], null, null, true)); break;
                        case 6: entries.Add(($"={id}", null, null, true)); break;
                        case 7: entries.Add(($"{words[0]}={id}={id}", null, null, true)); break;
                        default: entries.Add(("x" + rng.Text("ab=;, -9", rng.Between(0, 10)), null, null, true)); break;
                    }
                }

                var text = string.Join(rng.Pick(";", ",", "; ", " ; "), entries.Select(e => e.Text));
                // The same word twice is refused too.
                var named = entries.Where(e => !e.Bad).Select(e => e.Text.Split('=')[0].Trim()).ToList();
                var repeated = named.Count != named.Distinct().Count();
                describe(Fuzz.Show(text));
                if (entries.Any(e => e.Bad) || repeated)
                {
                    var e = Assert.Throws<HyperWardException>(() => SecureBootTemplateMap.Parse(text));
                    Assert.Equal(ErrorCode.InvalidArgument, e.Code);
                    return;
                }

                var parsed = SecureBootTemplateMap.Parse(text);
                Assert.Equal(entries.Count, parsed.Count);
                foreach (var entry in entries)
                {
                    var word = entry.Text.Split('=')[0].Trim();
                    Assert.Equal(entry.Id, parsed[word]);
                }

                Assert.All(parsed, p => Assert.NotEqual(Guid.Empty, p.Value));
                Assert.All(parsed.Keys, k => Assert.Contains(k, words));

                // Through the map: a pinned word gives its id, an unpinned one NotImplemented, and WordOf only names a pinned word.
                var map = new SecureBootTemplateMap(text);
                foreach (var word in words)
                {
                    if (parsed.TryGetValue(word, out var id))
                    {
                        Assert.Equal(id, map.IdOf(word));
                        Assert.Equal(parsed.Where(p => p.Value == id).Select(p => p.Key).First(), map.WordOf(id.ToString()));
                    }
                    else
                    {
                        Assert.Equal(ErrorCode.NotImplemented, Assert.Throws<HyperWardException>(() => map.IdOf(word)).Code);
                    }
                }
            });
    }

    [Fact]
    public void AMalformedTemplateSettingBreaksNothingUntilATemplateIsAskedFor()
    {
        Fuzz.Run(
            "policy-template-lazy",
            (rng, _, describe) =>
            {
                var text = rng.Text("microsoft-windows=ab09-{};,\n ", rng.Between(0, 80));
                describe(Fuzz.Show(text));
                var map = new SecureBootTemplateMap(text);

                // Naming a word for a VM that is being listed never throws, whatever the setting says.
                Assert.Null(map.WordOf(rng.Pick(null, "", "x", Guid.Empty.ToString(), Guid.NewGuid().ToString(), "{" + Guid.NewGuid() + "}x")));
                var e = Record.Exception(() => map.IdOf(rng.Pick(ProvisionRules.SecureBootTemplates.ToArray())));
                if (e is not null)
                {
                    Assert.IsType<HyperWardException>(e);
                    Assert.Contains(((HyperWardException)e).Code, new[] { ErrorCode.InvalidArgument, ErrorCode.NotImplemented });
                }
            });
    }

    // ---- PolicyMerge with adapters ---------------------------------------------------------------------------------------------------

    private static SwitchPolicy RandomSwitches(FuzzRng rng)
    {
        var pool = AdapterNames.Where(Valid).Append("ethernet").Append("WI-FI").ToArray();
        return new SwitchPolicy(
            SwitchPolicy.Types.Where(_ => rng.OneIn(2)),
            Ids.Where(_ => rng.OneIn(3)),
            pool.Where(_ => rng.OneIn(3)));
    }

    [Fact]
    public void MergingPoliciesWithAdaptersNeverAllowsAnAdapterTypeOrSwitchEitherSideRefuses()
    {
        var probes = AdapterNames.Where(Valid).Append("ethernet").Append("WI-FI").Append("never listed").ToArray();
        Fuzz.Run(
            "policy-merge-adapters",
            (rng, _, describe) =>
            {
                var a = new Policy([Tier.Read, Tier.Provision], null, null, null, RandomSwitches(rng));
                var b = new Policy([Tier.Read, Tier.Provision], null, null, null, RandomSwitches(rng));
                describe($"a: {Show(a.Switches)}  b: {Show(b.Switches)}");
                var merged = PolicyMerge.Intersect(a, b).Switches;
                var flipped = PolicyMerge.Intersect(b, a).Switches;

                foreach (var adapter in probes)
                {
                    var both = Passes(() => a.Switches.RequireAdapter(adapter, "x")) && Passes(() => b.Switches.RequireAdapter(adapter, "x"));
                    Assert.Equal(both, Passes(() => merged.RequireAdapter(adapter, "x")));
                    Assert.Equal(both, Passes(() => flipped.RequireAdapter(adapter, "x")));
                }

                foreach (var type in SwitchPolicy.Types)
                {
                    var both = Passes(() => a.Switches.RequireType(type, "x")) && Passes(() => b.Switches.RequireType(type, "x"));
                    Assert.Equal(both, Passes(() => merged.RequireType(type, "x")));
                }

                foreach (var id in Ids)
                {
                    foreach (var type in new string?[] { null, "private", "internal", "external" })
                    {
                        var sw = new SwitchInfo(id, "s", type);
                        if (merged.Allows(sw))
                        {
                            Assert.True(a.Switches.Allows(sw) && b.Switches.Allows(sw), $"merged allows switch {id} ({type}) that one side refuses");
                        }
                    }
                }

                Assert.True(merged.AllowedAdapters.SetEquals(flipped.AllowedAdapters), "the order of the two policies changed the adapters");
                Assert.True(merged.AllowedTypes.SetEquals(flipped.AllowedTypes));
                Assert.True(merged.AllowedIds.SetEquals(flipped.AllowedIds));

                // Merging with itself changes nothing.
                var self = PolicyMerge.Intersect(a, a).Switches;
                Assert.True(self.AllowedAdapters.SetEquals(a.Switches.AllowedAdapters));
            });
    }

    private static string Show(SwitchPolicy s) =>
        $"types[{string.Join(",", s.AllowedTypes)}] ids[{s.AllowedIds.Count}] adapters[{string.Join("|", s.AllowedAdapters)}]";

    private static bool Passes(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (HyperWardException)
        {
            return false;
        }
    }
}
