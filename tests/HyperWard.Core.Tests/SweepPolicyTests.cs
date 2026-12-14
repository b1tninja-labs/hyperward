using System.Diagnostics;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Tests added by the mutation sweep (docs/mutation-sweep.md) for <see cref="Policy"/>, <see cref="PolicyMerge"/> and <see cref="PathPolicy"/>.</summary>
public sealed class SweepPolicyTests : IDisposable
{
    private static readonly Guid A = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid B = Guid.Parse("00000000-0000-0000-0000-00000000000b");

    private readonly string _base = TestTemp.NewPath("hw-sweeppol");
    private readonly string _root;
    private readonly string _outside;

    public SweepPolicyTests()
    {
        _root = Path.Combine(_base, "root");
        _outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(_base, "*", SearchOption.AllDirectories).Reverse().ToList())
            {
                if (Directory.Exists(dir) && new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    Directory.Delete(dir);
                }
            }

            TestTemp.Delete(_base);
        }
        catch (IOException)
        {
        }
    }

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    private static void Junction(string link, string target)
    {
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!.WaitForExit();
        Assert.True(Directory.Exists(link), "the test could not create a junction");
    }

    // ---- Policy ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void NarrowKeepsTheSwitchPolicy()
    {
        var policy = Policy.Parse("read,provision", null, switches: "private,internal");
        var narrowed = policy.Narrow([Tier.Read], null);
        Assert.Contains("internal", narrowed.Switches.AllowedTypes);
        Assert.Contains("private", narrowed.Switches.AllowedTypes);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData(" yes ", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("no", false)]
    [InlineData(null, false)]
    [InlineData(" ", false)]
    public void TheTrustFlagParsesEverySpelling(string? text, bool expected) =>
        Assert.Equal(expected, Policy.Parse("read", null, trustExistingDisks: text).TrustExistingDisks);

    [Fact]
    public void ABlankVmListIsNoScopeNotAnEmptyScope()
    {
        var policy = Policy.Parse("read,provision", "  ");
        Assert.Null(policy.VmScope);
        Assert.True(policy.Allows(Tier.Provision, A));
    }

    [Fact]
    public void AnEmptyScopeAllowsNoVmAndNamingNoVmIsRefusedToo()
    {
        var policy = new Policy([Tier.Read, Tier.Operate], []);
        Assert.False(policy.Allows(Tier.Operate, A));
        Assert.False(policy.Allows(Tier.Operate, null));
        Assert.True(policy.Allows(Tier.Read, A));
    }

    // ---- PolicyMerge ----------------------------------------------------------------------------------------------------

    [Fact]
    public void AScopedPolicyBeatsAnUnscopedOneInEitherOrder()
    {
        var scoped = new Policy([Tier.Read, Tier.Operate], [A]);
        var any = new Policy([Tier.Read, Tier.Operate], null);
        Assert.Equal([A], PolicyMerge.Intersect(scoped, any).VmScope!);
        Assert.Equal([A], PolicyMerge.Intersect(any, scoped).VmScope!);
        Assert.Null(PolicyMerge.Intersect(any, any).VmScope);
    }

    [Fact]
    public void EveryLimitIsTheSmallestOfTheTwoInEitherOrder()
    {
        var small = new Policy([Tier.Read], null, new PolicyLimits(1024, 2, 3, 10));
        var big = new Policy([Tier.Read], null, new PolicyLimits(8192, 8, 30, 500, true));
        foreach (var (x, y) in new[] { (small, big), (big, small) })
        {
            var merged = PolicyMerge.Intersect(x, y).Limits;
            Assert.Equal(1024, merged.MemoryMb);
            Assert.Equal(2, merged.Processors);
            Assert.Equal(3, merged.Vms);
            Assert.Equal(10, merged.DiskGb);
            Assert.False(merged.AllowFixedDisks);
        }
    }

    [Fact]
    public void FixedDisksAndTrustNeedBothPoliciesToSayYes()
    {
        var yes = new Policy([Tier.Read], null, new PolicyLimits(1, 1, 1, 1, true), trustExistingDisks: true);
        var no = new Policy([Tier.Read], null, new PolicyLimits(1, 1, 1, 1, false), trustExistingDisks: false);
        Assert.True(PolicyMerge.Intersect(yes, yes).Limits.AllowFixedDisks);
        Assert.True(PolicyMerge.Intersect(yes, yes).TrustExistingDisks);
        foreach (var merged in new[] { PolicyMerge.Intersect(yes, no), PolicyMerge.Intersect(no, yes) })
        {
            Assert.False(merged.Limits.AllowFixedDisks);
            Assert.False(merged.TrustExistingDisks);
        }
    }

    [Fact]
    public void SwitchIdsAndTypesAreIntersectedAndTypesIgnoreCase()
    {
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();
        var s3 = Guid.NewGuid();
        var a = new Policy([Tier.Read], null, switches: new SwitchPolicy(["Private", "internal"], [s1, s2]));
        var b = new Policy([Tier.Read], null, switches: new SwitchPolicy(["private"], [s2, s3]));
        var merged = PolicyMerge.Intersect(a, b).Switches;
        Assert.Equal([s2], merged.AllowedIds);
        Assert.Single(merged.AllowedTypes);
        Assert.Contains("private", merged.AllowedTypes);
    }

    // ---- PathPolicy -----------------------------------------------------------------------------------------------------

    [Fact]
    public void ContainmentIgnoresCase()
    {
        var policy = PathPolicy.Parse(_root);
        var shouting = _root.ToUpperInvariant() + @"\A.vhdx";
        Assert.Equal(shouting, policy.RequireFile(shouting, ".vhdx", "t"));
    }

    [Fact]
    public void ARootThatIsItselfAJunctionAllowsFilesUnderItAndReturnsTheRealPath()
    {
        var real = Path.Combine(_base, "real");
        Directory.CreateDirectory(real);
        var link = Path.Combine(_base, "rootlink");
        Junction(link, real);
        var resolved = PathPolicy.Parse(link).RequireFile(Path.Combine(link, "a.vhdx"), ".vhdx", "t");
        Assert.Equal(Path.Combine(real, "a.vhdx"), resolved);
    }

    [Fact]
    public void AChainOfJunctionsIsFollowedToItsEndNotItsFirstHop()
    {
        var inside = Path.Combine(_root, "inside");
        Directory.CreateDirectory(inside);
        var second = Path.Combine(_root, "second");
        Junction(second, _outside);
        var first = Path.Combine(_root, "first");
        Junction(first, second);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => PathPolicy.Parse(_root).RequireFile(Path.Combine(first, "a.vhdx"), ".vhdx", "t")));
    }

    [Fact]
    public void ALinkWhoseTargetIsNotAVhdxIsRefusedEvenThoughItsNameEndsInOne()
    {
        var plain = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plain);
        var link = Path.Combine(_root, "disk.vhdx");
        Junction(link, plain);
        var ex = Assert.Throws<HyperWardException>(() => PathPolicy.Parse(_root).RequireFile(link, ".vhdx", "t"));
        Assert.Equal(ErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("leads to a file that does not end in .vhdx", ex.Message);
    }

    // ---- Shape rules ----------------------------------------------------------------------------------------------------

    public static TheoryData<string> ReservedNames()
    {
        var names = new List<string> { "CON", "PRN", "AUX", "NUL", "COM0", "LPT0", "CONIN$", "CONOUT$", "COM\u00B9", "COM\u00B2", "COM\u00B3", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3" };
        names.AddRange(Enumerable.Range(1, 9).Select(i => "COM" + i));
        names.AddRange(Enumerable.Range(1, 9).Select(i => "LPT" + i));
        var data = new TheoryData<string>();
        foreach (var n in names)
        {
            data.Add(n);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ReservedNames))]
    public void EveryReservedDeviceNameIsRefusedAsAFileDirectoryWithOrWithoutAnExtensionInAnyCase(string name)
    {
        var policy = PathPolicy.Parse(_root);
        foreach (var candidate in new[] { $@"{_root}\{name}.vhdx", $@"{_root}\{name.ToLowerInvariant()}.vhdx", $@"{_root}\{name}.x.vhdx", $@"{_root}\{name} .vhdx", $@"{_root}\{name}\d.vhdx" })
        {
            Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => policy.RequireFile(candidate, ".vhdx", "t")));
        }

        // A name that only starts with a reserved one is an ordinary name.
        Assert.Equal($@"{_root}\{name}x.vhdx", policy.RequireFile($@"{_root}\{name}x.vhdx", ".vhdx", "t"));
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("a?b")]
    [InlineData("a|b")]
    [InlineData("a<b")]
    [InlineData("a>b")]
    [InlineData("a\"b")]
    [InlineData("a*b")]
    [InlineData("a:b")]
    [InlineData("a\u0001b")]
    [InlineData("a\tb")]
    [InlineData("a\u007fb")]
    public void EachForbiddenCharacterInAFileNameIsRefused(string name) =>
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => PathPolicy.Parse(_root).RequireFile($@"{_root}\{name}.vhdx", ".vhdx", "t")));

    [Fact]
    public void ThePathLengthCapIsTwoHundredAndFortyCharactersInclusive()
    {
        var policy = PathPolicy.Parse(_root);
        string OfLength(int total)
        {
            var stem = new string('a', total - _root.Length - 1 - ".vhdx".Length);
            var path = $@"{_root}\{stem}.vhdx";
            Assert.Equal(total, path.Length);
            return path;
        }

        Assert.Equal(OfLength(239), policy.RequireFile(OfLength(239), ".vhdx", "t"));
        Assert.Equal(OfLength(240), policy.RequireFile(OfLength(240), ".vhdx", "t"));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => policy.RequireFile(OfLength(241), ".vhdx", "t")));
    }

    [Fact]
    public void ARootInsideTheWindowsDirectoryIsRefusedNotOnlyTheDirectoryItself()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => PathPolicy.Parse(Path.Combine(windows, "System32", "vm"))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => PathPolicy.Parse(windows.ToUpperInvariant() + @"\Temp")));
        // A sibling that merely shares the prefix is fine.
        Assert.Equal(windows + "x", PathPolicy.NormalizeRoot(windows + "x"));
    }

    [Fact]
    public void IntersectingKeepsTheInnerRootWhicheverPolicyHoldsIt()
    {
        var sub = Path.Combine(_root, "sub");
        Assert.Equal([sub], PathPolicy.Parse(sub).Intersect(PathPolicy.Parse(_root)).Roots);
        Assert.Equal([sub], PathPolicy.Parse(_root).Intersect(PathPolicy.Parse(sub)).Roots);
    }

    // ---- RequireExistingFile / FileHandleInfo ---------------------------------------------------------------------------

    [Fact]
    public void AFileThatOpensOutsideTheRootsIsRefusedAndTheMessageNamesItsRealPathWithoutAPrefix()
    {
        var link = Path.Combine(_root, "swapped");
        Junction(link, _outside);
        var target = Path.Combine(_outside, "a.vhdx");
        File.WriteAllBytes(target, [0]);
        var ex = Assert.Throws<HyperWardException>(() => PathPolicy.Parse(_root).RequireExistingFile(Path.Combine(link, "a.vhdx"), "t"));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("opens to " + target + ",", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\?\", ex.Message);
    }

    [Fact]
    public void AFileSomeoneElseHoldsOpenWithoutSharingCanStillBeChecked()
    {
        var path = Path.Combine(_root, "busy.vhdx");
        using var holder = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        PathPolicy.Parse(_root).RequireExistingFile(path, "t");
    }

    [Fact]
    public void ARootThatIsAJunctionAcceptsAnExistingFileUnderItAndRefusesOneOutsideIt()
    {
        var real = Path.Combine(_base, "real2");
        Directory.CreateDirectory(real);
        var link = Path.Combine(_base, "rootlink2");
        Junction(link, real);
        var inside = Path.Combine(real, "in.vhdx");
        File.WriteAllBytes(inside, [0]);
        var outside = Path.Combine(_outside, "out.vhdx");
        File.WriteAllBytes(outside, [0]);
        var policy = PathPolicy.Parse(link);
        policy.RequireExistingFile(inside, "t");
        policy.RequireExistingFile(Path.Combine(link, "in.vhdx"), "t");
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => policy.RequireExistingFile(outside, "t")));
    }

    [Fact]
    public void ARootThatDoesNotExistContainsNoExistingFile()
    {
        var file = Path.Combine(_outside, "x.vhdx");
        File.WriteAllBytes(file, [0]);
        var policy = PathPolicy.Parse(_outside + @"\gone");
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => policy.RequireExistingFile(file, "t")));
        // The same file under a root that does exist passes, so it was the root that decided.
        PathPolicy.Parse(_outside).RequireExistingFile(file, "t");
    }

    // ---- SwitchPolicy ---------------------------------------------------------------------------------------------------

    [Fact]
    public void SwitchTypesMatchIgnoringCaseWhetherTheyComeFromAConstructorTheParserOrTheHost()
    {
        var byCtor = new SwitchPolicy(["PRIVATE"], []);
        Assert.True(byCtor.Allows(new SwitchInfo(Guid.NewGuid(), "s", "private")));
        Assert.True(byCtor.Allows(new SwitchInfo(Guid.NewGuid(), "s", "Private")));
        Assert.False(byCtor.Allows(new SwitchInfo(Guid.NewGuid(), "s", "external")));
        Assert.False(byCtor.Allows(new SwitchInfo(Guid.NewGuid(), "s", null)));
        var parsed = SwitchPolicy.Parse("PRIVATE, Internal");
        Assert.Contains("private", parsed.AllowedTypes);
        Assert.Contains("internal", parsed.AllowedTypes);
        Assert.Equal(2, parsed.AllowedTypes.Count);
        Assert.Throws<HyperWardException>(() => SwitchPolicy.Parse("private,bogus"));
        parsed.RequireType("INTERNAL", "t");
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => parsed.RequireType("external", "t")));
    }
}
