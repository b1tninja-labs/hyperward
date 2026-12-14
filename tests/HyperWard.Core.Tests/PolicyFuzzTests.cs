using System.Globalization;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// Seeded property tests of <see cref="Policy"/> parsing, <see cref="PolicyMerge"/> (the intersection the broker applies to a caller
/// that matches several config entries) and <see cref="Policy.Narrow"/>: nothing here may ever grant more than what it was made from.
/// </summary>
public sealed class PolicyFuzzTests
{
    private static readonly Guid[] Vms = [.. Enumerable.Range(1, 6).Select(i => new Guid(i, 0, 0, [0, 0, 0, 0, 0, 0, 0, 1]))];
    private static readonly Guid Stranger = Guid.Parse("ffffffff-0000-0000-0000-000000000001");
    private static readonly Guid[] SwitchIds = [.. Enumerable.Range(1, 4).Select(i => new Guid(100 + i, 0, 0, [0, 0, 0, 0, 0, 0, 0, 2]))];
    private static readonly string[] Roots = [@"C:\vm", @"C:\vm\a", @"C:\vm\a\b", @"C:\vm2", @"D:\x", @"D:\x\y", @"c:\VM", @"C:\other", @"C:\vm\A\c"];
    private static readonly Tier[] AllTiers = [Tier.Read, Tier.Operate, Tier.Provision, Tier.GuestExec, Tier.Destructive];

    private static IEnumerable<T> Subset<T>(FuzzRng rng, IReadOnlyList<T> pool)
    {
        var chance = rng.Between(0, 4);
        return pool.Where(_ => rng.Next(4) < chance).ToList();
    }

    private static Policy RandomPolicy(FuzzRng rng)
    {
        var tiers = Subset(rng, AllTiers);
        var scope = rng.OneIn(3) ? null : Subset(rng, Vms);
        var limits = new PolicyLimits(rng.Pick(64L, 512, 2048, 8192, 65536), rng.Pick(1, 2, 4, 16), rng.Pick(1, 5, 20, 100), rng.Pick(1L, 16, 128, 1024), rng.OneIn(2));
        var paths = new PathPolicy(Subset(rng, Roots));
        var switches = new SwitchPolicy(Subset(rng, SwitchPolicy.Types), Subset(rng, SwitchIds));
        return new Policy(tiers, scope, limits, paths, switches, rng.OneIn(2));
    }

    /// <summary>Everything a policy grants, in a form that compares: tiers, the VM scope, caps, roots (case-folded) and switches.</summary>
    private static string Snapshot(Policy p) =>
        string.Join(
            "|",
            "tiers=" + string.Join(",", p.Granted.OrderBy(t => t)),
            "vms=" + (p.VmScope is null ? "any" : string.Join(",", p.VmScope.OrderBy(g => g))),
            $"limits={p.Limits.MemoryMb}/{p.Limits.Processors}/{p.Limits.Vms}/{p.Limits.DiskGb}/{p.Limits.AllowFixedDisks}",
            "roots=" + string.Join(",", p.Paths.Roots.Select(r => r.ToLowerInvariant()).Distinct().OrderBy(r => r, StringComparer.Ordinal)),
            "types=" + string.Join(",", p.Switches.AllowedTypes.Select(t => t.ToLowerInvariant()).OrderBy(t => t, StringComparer.Ordinal)),
            "ids=" + string.Join(",", p.Switches.AllowedIds.OrderBy(g => g)),
            "trust=" + p.TrustExistingDisks);

    private static bool Under(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<Guid?> VmProbes => [.. Vms.Select(v => (Guid?)v), Stranger, null];

    private static IEnumerable<SwitchInfo> SwitchProbes()
    {
        foreach (var id in SwitchIds.Append(Stranger))
        {
            foreach (var type in new string?[] { null, "private", "internal", "external", "PRIVATE" })
            {
                yield return new SwitchInfo(id, "s", type);
            }
        }
    }

    /// <summary>Asserts that <paramref name="narrower"/> grants nothing that <paramref name="wider"/> does not.</summary>
    private static void AssertNeverGrantsMoreThan(Policy narrower, Policy wider, string why)
    {
        Assert.True(narrower.Granted.IsSubsetOf(wider.Granted), why + ": tiers " + Snapshot(narrower) + " vs " + Snapshot(wider));
        foreach (var tier in AllTiers)
        {
            foreach (var vm in VmProbes)
            {
                Assert.False(narrower.Allows(tier, vm) && !wider.Allows(tier, vm), $"{why}: allows {tier} on {vm} where the wider one does not");
            }
        }

        if (wider.VmScope is { } wideScope)
        {
            Assert.True(narrower.VmScope is { } s && s.IsSubsetOf(wideScope), why + ": the VM scope grew");
        }

        Assert.True(narrower.Limits.MemoryMb <= wider.Limits.MemoryMb && narrower.Limits.Processors <= wider.Limits.Processors
            && narrower.Limits.Vms <= wider.Limits.Vms && narrower.Limits.DiskGb <= wider.Limits.DiskGb, why + ": a cap grew");
        Assert.False(narrower.Limits.AllowFixedDisks && !wider.Limits.AllowFixedDisks, why + ": fixed disks became allowed");
        Assert.False(narrower.TrustExistingDisks && !wider.TrustExistingDisks, why + ": trust became allowed");
        foreach (var root in narrower.Paths.Roots)
        {
            Assert.True(wider.Paths.Roots.Any(w => Under(root, w)), why + ": the root " + root + " is not inside any root of the wider policy");
        }

        foreach (var sw in SwitchProbes())
        {
            Assert.False(narrower.Switches.Allows(sw) && !wider.Switches.Allows(sw), $"{why}: allows switch {sw.Id} ({sw.Type}) where the wider one does not");
        }

        foreach (var type in SwitchPolicy.Types)
        {
            Assert.False(narrower.Switches.AllowedTypes.Contains(type) && !wider.Switches.AllowedTypes.Contains(type), why + ": creating a " + type + " switch became allowed");
        }
    }

    [Fact]
    public void Merge_NeverGrantsMoreThanEitherEntry_AndIsCommutative_Idempotent_AndAssociative()
    {
        Fuzz.Run("policy.merge", (rng, _, describe) =>
        {
            var a = RandomPolicy(rng);
            var b = RandomPolicy(rng);
            var c = RandomPolicy(rng);
            describe($"A={Snapshot(a)}\nB={Snapshot(b)}\nC={Snapshot(c)}");

            var ab = PolicyMerge.Intersect(a, b);
            AssertNeverGrantsMoreThan(ab, a, "merge vs A");
            AssertNeverGrantsMoreThan(ab, b, "merge vs B");
            Assert.True(ab.Granted.SetEquals(a.Granted.Intersect(b.Granted)), "tiers are not exactly the common ones");

            Assert.Equal(Snapshot(ab), Snapshot(PolicyMerge.Intersect(b, a)));
            Assert.Equal(Snapshot(a), Snapshot(PolicyMerge.Intersect(a, a)));
            Assert.Equal(Snapshot(ab), Snapshot(PolicyMerge.Intersect(ab, a)));
            Assert.Equal(Snapshot(PolicyMerge.Intersect(ab, c)), Snapshot(PolicyMerge.Intersect(a, PolicyMerge.Intersect(b, c))));
        });
    }

    [Fact]
    public void ABrokerConfigGivesACallerTheIntersectionOfEveryEntryItMatches_InAnyOrder()
    {
        Fuzz.Run("policy.config", (rng, _, describe) =>
        {
            var entries = Enumerable.Range(0, rng.Between(1, 4)).Select(i => ($"S-1-5-21-{i}", RandomPolicy(rng))).ToList();
            describe(string.Join("\n", entries.Select(e => e.Item1 + " " + Snapshot(e.Item2))));
            var sids = entries.Select(e => e.Item1).ToList();
            var forward = new BrokerConfig(entries).PolicyFor(sids, out var matched);
            var shuffled = entries.OrderBy(_ => rng.Next(1000)).ToList();
            var backward = new BrokerConfig(shuffled).PolicyFor(sids.OrderBy(_ => rng.Next(1000)).ToList());
            Assert.Equal(entries.Count, matched);
            Assert.Equal(Snapshot(forward!), Snapshot(backward!));
            foreach (var (_, policy) in entries)
            {
                AssertNeverGrantsMoreThan(forward!, policy, "caller's policy vs an entry");
            }

            // A caller that matches only some entries is granted no more than those, and a stranger nothing.
            var some = sids.Where(_ => rng.OneIn(2)).ToList();
            var partial = new BrokerConfig(entries).PolicyFor(some, out var m);
            Assert.Equal(some.Count, m);
            Assert.Equal(some.Count == 0, partial is null);
        });
    }

    [Fact]
    public void Narrow_NeverWidens_WhateverIsAsked_AndKeepsEverythingElse()
    {
        Fuzz.Run("policy.narrow", (rng, _, describe) =>
        {
            var a = RandomPolicy(rng);
            var keepTiers = rng.OneIn(4) ? null : AllTiers.Where(_ => rng.OneIn(2)).ToList();
            var keepVms = rng.OneIn(3) ? null : Vms.Append(Stranger).Where(_ => rng.OneIn(2)).ToList();
            describe($"{Snapshot(a)}\nkeepTiers={(keepTiers is null ? "null" : string.Join(",", keepTiers))} keepVms={(keepVms is null ? "null" : string.Join(",", keepVms))}");

            var n = a.Narrow(keepTiers, keepVms);
            AssertNeverGrantsMoreThan(n, a, "narrowed");
            Assert.Same(a.Paths, n.Paths);
            Assert.Same(a.Switches, n.Switches);
            Assert.Equal(a.Limits, n.Limits);
            Assert.Equal(a.TrustExistingDisks, n.TrustExistingDisks);
            if (keepTiers is not null)
            {
                Assert.True(n.Granted.IsSubsetOf(keepTiers), "kept a tier that was not asked for");
            }

            if (keepVms is not null)
            {
                Assert.True(n.VmScope is { } s && s.IsSubsetOf(keepVms), "kept a VM that was not asked for");
            }

            // Asking for everything changes nothing, and narrowing twice is the same as once.
            Assert.Equal(Snapshot(a), Snapshot(a.Narrow(null, null)));
            Assert.Equal(Snapshot(n), Snapshot(n.Narrow(keepTiers, keepVms)));
            // A chain of narrowings stays inside the start.
            var chain = n.Narrow(AllTiers.Where(_ => rng.OneIn(2)), Vms.Where(_ => rng.OneIn(2)));
            AssertNeverGrantsMoreThan(chain, a, "chain");
            AssertNeverGrantsMoreThan(chain, n, "chain vs its parent");
        });
    }

    // ---- Parsing --------------------------------------------------------------------------------------------------------------

    private static string Sep(FuzzRng rng) => rng.Pick(",", ";", " ", "\t", ", ", " ; ", ",,", "  ");

    private static string Junk(FuzzRng rng) => rng.Next(14) switch
    {
        0 => "",
        1 => " ",
        2 => "\u0000",
        3 => "read\u0000",
        4 => "READ",
        5 => "Guest Exec",
        6 => "guest_exec",
        7 => "guest\u2010exec",
        8 => "re\u0430d",
        9 => "\u212A",
        10 => "\ud800",
        11 => new string('x', rng.Pick(100, 70_000)),
        12 => "read=1",
        _ => rng.Text("abcdefghijklmnopqrstuvwxyz-_ ,;=0123456789{}()\u202e\u200b", rng.Between(1, 20)),
    };

    private static string TierText(FuzzRng rng)
    {
        var tokens = Enumerable.Range(0, rng.Between(0, 5)).Select(_ => rng.OneIn(3)
            ? Junk(rng)
            : rng.Pick("read", "Operate", "PROVISION", "guest-exec", "GuestExec", "guest_exec", "Guest Exec", "destructive", "DESTRUCTIVE"));
        return string.Join(Sep(rng), tokens);
    }

    private static string VmText(FuzzRng rng)
    {
        var tokens = Enumerable.Range(0, rng.Between(0, 4)).Select(_ => rng.Next(6) switch
        {
            0 => Junk(rng),
            1 => "{" + rng.NextGuid() + "}",
            2 => rng.NextGuid().ToString("N"),
            3 => rng.NextGuid().ToString("D").ToUpperInvariant(),
            4 => "(" + rng.NextGuid() + ")",
            _ => rng.NextGuid().ToString(),
        });
        return string.Join(Sep(rng), tokens);
    }

    private static string LimitText(FuzzRng rng)
    {
        var parts = Enumerable.Range(0, rng.Between(0, 4)).Select(_ => rng.Next(6) switch
        {
            0 => Junk(rng),
            1 => rng.Pick("memory_mb", "processors", "vms", "disk_gb", "MEMORY_MB", "Disk_GB") + "=" + rng.Pick("0", "-1", "99999999999999999999", "1e3", "+5", " 7 ", "1,000", "\u0661"),
            2 => rng.Pick("memory_mb", "vms", "disk_gb", "cpu", "memory") + "=" + rng.Between(1, 100000),
            3 => rng.Pick("memory_mb", "processors", "vms", "disk_gb") + "=9223372036854775807",
            4 => rng.Pick("memory_mb", "processors") + "=",
            _ => rng.Pick("memory_mb", "processors", "vms", "disk_gb") + "=" + rng.Between(1, 5000),
        });
        return string.Join(rng.Pick(",", ";", ", ", " ; "), parts);
    }

    private static string SwitchText(FuzzRng rng)
    {
        var tokens = Enumerable.Range(0, rng.Between(0, 4)).Select(_ => rng.Next(5) switch
        {
            0 => Junk(rng),
            1 => rng.Pick("private", "INTERNAL", "External", "all", "any", "*", "default"),
            2 => rng.NextGuid().ToString(),
            3 => rng.Pick("private", "internal", "external"),
            _ => rng.Pick("\u0131nternal", "priv\u00e1te", "external\u0000"),
        });
        return string.Join(Sep(rng), tokens);
    }

    private static string PathText(FuzzRng rng)
    {
        var parts = Enumerable.Range(0, rng.Between(0, 3)).Select(_ => rng.Next(5) switch
        {
            0 => Junk(rng),
            1 => rng.Pick(@"C:\", @"C:\Windows", @"C:\Windows\x", "relative", @"\\server\share", @"C:\vm\..\x", @"C:\vm\", @"D:\a b\c", "C:", @"C:\con"),
            _ => rng.Pick(@"C:\vm", @"D:\data\vhd", @"C:\Users\Public\vms", @"C:\a\b"),
        });
        return string.Join(rng.Pick(";", "; ", ";;", " ; "), parts);
    }

    private static string? Maybe(FuzzRng rng, Func<FuzzRng, string> make) => rng.Next(6) == 0 ? null : make(rng);

    private static HashSet<Tier>? ExpectedTiers(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [Tier.Read];
        }

        var set = new HashSet<Tier>();
        foreach (var raw in text.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var key = raw.Replace("-", "").Replace("_", "").Replace(" ", "").ToLowerInvariant();
            switch (key)
            {
                case "read": set.Add(Tier.Read); break;
                case "operate": set.Add(Tier.Operate); break;
                case "provision": set.Add(Tier.Provision); break;
                case "guestexec": set.Add(Tier.GuestExec); break;
                case "destructive": set.Add(Tier.Destructive); break;
                default: return null;
            }
        }

        return set;
    }

    [Fact]
    public void Parse_OfRandomText_ThrowsOnlyHyperWardException_AndEverythingAcceptedMatchesAnIndependentReading()
    {
        int accepted = 0, refused = 0;
        Fuzz.Run("policy.parse", (rng, _, describe) =>
        {
            string? tiers = Maybe(rng, TierText), vms = Maybe(rng, VmText), limits = Maybe(rng, LimitText), paths = Maybe(rng, PathText), switches = Maybe(rng, SwitchText);
            string? trust = rng.Next(5) switch { 0 => null, 1 => "1", 2 => "0", 3 => rng.Pick("true", "YES", "no", "FALSE", " 1 "), _ => Junk(rng) };
            describe($"tiers={Fuzz.Show(tiers, 80)} vms={Fuzz.Show(vms, 120)} limits={Fuzz.Show(limits, 120)} paths={Fuzz.Show(paths, 120)} switches={Fuzz.Show(switches, 120)} trust={Fuzz.Show(trust, 20)}");

            Policy? policy = null;
            var thrown = Record.Exception(() => policy = Policy.Parse(tiers, vms, limits, paths, switches, trust));
            if (thrown is not null)
            {
                var hw = Assert.IsType<HyperWardException>(thrown);
                Assert.Equal(ErrorCode.InvalidArgument, hw.Code);
                refused++;
                return;
            }

            accepted++;
            var p = policy!;

            // Tiers: exactly what the text names; never a tier it does not.
            var expectedTiers = ExpectedTiers(tiers);
            Assert.NotNull(expectedTiers);
            Assert.True(p.Granted.SetEquals(expectedTiers!), "tiers differ from an independent reading");

            // VMs: unset means any; set means exactly the ids that parse, and an empty list means none (never any).
            if (string.IsNullOrWhiteSpace(vms))
            {
                Assert.Null(p.VmScope);
            }
            else
            {
                var expected = vms.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Guid.Parse).ToHashSet();
                Assert.NotNull(p.VmScope);
                Assert.True(p.VmScope!.SetEquals(expected));
            }

            // Limits: positive, and each named limit is the last one named.
            Assert.True(p.Limits.MemoryMb >= 1 && p.Limits.Processors >= 1 && p.Limits.Vms >= 1 && p.Limits.DiskGb >= 1);
            if (!string.IsNullOrWhiteSpace(limits))
            {
                var expected = PolicyLimits.Default;
                foreach (var part in limits.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var pair = part.Split('=', 2, StringSplitOptions.TrimEntries);
                    var value = long.Parse(pair[1], NumberStyles.Integer, CultureInfo.CurrentCulture);
                    var capped = (int)Math.Min(value, int.MaxValue);
                    expected = pair[0].ToLowerInvariant() switch
                    {
                        "memory_mb" => expected with { MemoryMb = value },
                        "processors" => expected with { Processors = capped },
                        "vms" => expected with { Vms = capped },
                        _ => expected with { DiskGb = value, AllowFixedDisks = true },
                    };
                }

                Assert.Equal(expected, p.Limits);
            }
            else
            {
                Assert.Equal(PolicyLimits.Default, p.Limits);
            }

            // Fixed disks are allowed only when a disk_gb cap was named on purpose.
            Assert.Equal(!string.IsNullOrWhiteSpace(limits) && limits.Contains("disk_gb", StringComparison.OrdinalIgnoreCase) && p.Limits.AllowFixedDisks, p.Limits.AllowFixedDisks);
            if (p.Limits.AllowFixedDisks)
            {
                Assert.Contains("disk_gb", limits!, StringComparison.OrdinalIgnoreCase);
            }

            // Paths: every root is a normalised absolute drive path that is not a whole drive.
            foreach (var root in p.Paths.Roots)
            {
                Assert.True(Path.IsPathFullyQualified(root) && root.Length > 3 && !root.EndsWith('\\') && char.IsAsciiLetter(root[0]) && root[1] == ':' && root[2] == '\\', "bad root " + root);
            }

            if (string.IsNullOrWhiteSpace(paths))
            {
                Assert.Empty(p.Paths.Roots);
            }

            // Switches: unset means private only, never more; set means exactly the words and ids named.
            if (string.IsNullOrWhiteSpace(switches))
            {
                Assert.Equal(["private"], p.Switches.AllowedTypes.ToArray());
                Assert.Empty(p.Switches.AllowedIds);
            }
            else
            {
                var tokens = switches.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                Assert.True(p.Switches.AllowedTypes.All(t => SwitchPolicy.Types.Contains(t)), "a type word that is not one of the three");
                Assert.True(p.Switches.AllowedIds.SetEquals(tokens.Where(t => Guid.TryParse(t, out var ignored)).Select(Guid.Parse)));
            }

            // The flag: only the documented words turn it on.
            if (p.TrustExistingDisks)
            {
                Assert.Contains(trust!.Trim().ToLowerInvariant(), new[] { "1", "true", "yes" });
            }
        });
        Assert.True(accepted >= Fuzz.Iterations / 20 && refused >= Fuzz.Iterations / 20, $"accepted {accepted}, refused {refused}: the generator is lopsided");
    }

    [Fact]
    public void ParsedPolicies_MergeAndNarrowWithoutGrantingMore()
    {
        Fuzz.Run("policy.parsemerge", (rng, _, describe) =>
        {
            Policy Make()
            {
                for (var tries = 0; tries < 200; tries++)
                {
                    var text = new[] { Maybe(rng, TierText), Maybe(rng, VmText), Maybe(rng, LimitText), null, Maybe(rng, SwitchText) };
                    try
                    {
                        return Policy.Parse(text[0], text[1], text[2], null, text[4]);
                    }
                    catch (HyperWardException)
                    {
                    }
                }

                return Policy.ReadOnly;
            }

            var a = Make();
            var b = Make();
            describe($"A={Snapshot(a)}\nB={Snapshot(b)}");
            var m = PolicyMerge.Intersect(a, b);
            AssertNeverGrantsMoreThan(m, a, "parsed merge vs A");
            AssertNeverGrantsMoreThan(m, b, "parsed merge vs B");
            Assert.Equal(Snapshot(m), Snapshot(PolicyMerge.Intersect(b, a)));
            AssertNeverGrantsMoreThan(a.Narrow(null, [Vms[0]]), a, "parsed narrow");
        });
    }

    [Fact]
    public void LimitsParse_ThrowsOnlyHyperWardException()
    {
        Fuzz.Run("policy.limits", (rng, _, describe) =>
        {
            var text = rng.OneIn(3) ? Junk(rng) : LimitText(rng);
            describe(Fuzz.Show(text));
            var thrown = Record.Exception(() => PolicyLimits.Parse(text));
            Assert.True(thrown is null || thrown is HyperWardException, "unexpected " + thrown?.GetType().Name);
        });
    }

    [Fact]
    public void SwitchParse_ThrowsOnlyHyperWardException()
    {
        Fuzz.Run("policy.switches", (rng, _, describe) =>
        {
            var text = rng.OneIn(3) ? Junk(rng) : SwitchText(rng);
            describe(Fuzz.Show(text));
            var thrown = Record.Exception(() => SwitchPolicy.Parse(text));
            Assert.True(thrown is null || thrown is HyperWardException, "unexpected " + thrown?.GetType().Name);
        });
    }
}
