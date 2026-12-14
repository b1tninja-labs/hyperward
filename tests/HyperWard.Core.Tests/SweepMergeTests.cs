using System.Text;
using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// Tests added by the second pass of the mutation sweep (docs/mutation-sweep.md, "After the merges"): checks in the code that
/// arrived after the first sweep (disk ownership, export roots, the hardened audit log, the chain-walk budget, the op tables)
/// that no test pinned.
/// </summary>
public sealed class SweepMergeTests : IDisposable
{
    private readonly string _base = TestTemp.NewPath("hw-sweepmerge");
    private readonly List<string> _warnings = [];
    private DateTimeOffset _now = new(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);

    public SweepMergeTests() => Directory.CreateDirectory(_base);

    public void Dispose()
    {
        try
        {
            TestTemp.Delete(_base);
        }
        catch (IOException)
        {
        }
    }

    private string P(string name) => Path.Combine(_base, name);

    // ---- the chain-walk budget, in numbers --------------------------------------------------------------------------------

    [Fact]
    public void TheWalkBudgetIsThirtyTwoInspectionsSixteenLevelsAndSixtySeconds()
    {
        Assert.Equal(32, DiskOperations.MaxInspections);
        Assert.Equal(16, DiskOperations.MaxChainDepth);
        Assert.Equal(TimeSpan.FromSeconds(60), DiskOperations.MaxWalkTime);
    }

    [Theory]
    [InlineData(31, true)]
    [InlineData(32, false)]
    public void AHeaderNamingThirtyOneParentsUsesTheWholeBudgetAndThirtyTwoExceedsIt(int parents, bool allowed)
    {
        var root = P("root");
        Directory.CreateDirectory(root);
        var policy = Policy.Parse("read,provision", null, null, root, trustExistingDisks: "1");
        var fake = new FakeVhdInspector();
        var names = Enumerable.Range(0, parents).Select(i => $"t{i}.vhdx").ToArray();
        var top = Path.Combine(root, "a0.vhdx");
        File.WriteAllBytes(top, [0]);
        fake.Add(top, new VhdInfo(true, VhdType.Differencing, 1 << 30, names, ""));
        foreach (var name in names)
        {
            var path = Path.Combine(root, name);
            File.WriteAllBytes(path, [0]);
            fake.Add(path, new VhdInfo(true, VhdType.Dynamic, 1 << 30, [], ""));
        }

        if (allowed)
        {
            DiskOperations.CheckExistingDisk(policy, fake, top, "vm_disk_attach");
            Assert.Equal(32, fake.Inspected.Count);
        }
        else
        {
            var ex = Assert.Throws<HyperWardException>(() => DiskOperations.CheckExistingDisk(policy, fake, top, "vm_disk_attach"));
            Assert.Contains("budget of 32 disk inspections", ex.Message);
            Assert.Equal(32, fake.Inspected.Count);
        }
    }

    // ---- disk ownership ---------------------------------------------------------------------------------------------------

    [Fact]
    public void AnOwnerIdIsComparedWithoutRegardToCase()
    {
        var root = P("attach");
        Directory.CreateDirectory(root);
        var backend = new InMemoryBackend([]);
        var vm = backend.CreateVm(new CreateVmRequest("a")).Id;
        var store = new InMemoryDiskOwnership();
        var scoped = Policy.Parse("read,provision", vm.ToString(), null, paths: root, trustExistingDisks: "1");
        var unscoped = Policy.Parse("read,provision", null, null, paths: root, trustExistingDisks: "1");
        var disk = Path.Combine(root, "o.vhdx");
        DiskOperations.CreateVhd(unscoped, backend, new CreateVhdRequest(disk, 1), store, "S-1-5-21-1-2-3-ABCD");
        File.WriteAllBytes(disk, [0]);

        // The same account spelled with other case is the same owner (a SID's text has no case that matters).
        DiskOperations.Attach(scoped, backend, vm, new AttachDiskRequest(disk), null, store, "s-1-5-21-1-2-3-abcd");
        Assert.Equal(vm, store.Get(disk)!.Vm);
    }

    private string StorePath() => P("owners-" + Guid.NewGuid().ToString("N")[..6] + ".jsonl");

    [Fact]
    public void AtMostTwentyProblemsOfADamagedStoreAreListed()
    {
        var path = StorePath();
        File.WriteAllLines(path, Enumerable.Range(0, 30).Select(i => "not json " + i));
        using var store = new JsonLinesDiskOwnership(path);
        Assert.True(store.IsDamaged);
        Assert.Equal(20, store.Problems.Count);
        Assert.StartsWith("line 1:", store.Problems[0]);
        Assert.StartsWith("line 20:", store.Problems[19]);
    }

    [Fact]
    public void ALineWithoutATimestampOrWithoutAPathDamagesTheStore()
    {
        foreach (var line in new[] { """{"path":"C:\\x.vhdx","vm":null,"owner":"o"}""", """{"vm":null,"owner":"o","at":"2026-01-02T03:04:05.000Z"}""", """{"path":"","vm":null,"owner":"o","at":"2026-01-02T03:04:05.000Z"}""" })
        {
            var path = StorePath();
            File.WriteAllText(path, line + "\n");
            using var store = new JsonLinesDiskOwnership(path);
            Assert.True(store.IsDamaged, line);
            Assert.Contains("missing", store.Problems[0]);
        }
    }

    [Fact]
    public void ARecordWithNeitherAVmNorAnOwnerOnDiskIsForgottenNotAnEmptyOwner()
    {
        var path = StorePath();
        File.WriteAllText(path, """{"path":"C:\\x.vhdx","vm":null,"owner":null,"at":"2026-01-02T03:04:05.000Z"}""" + "\n");
        using var store = new JsonLinesDiskOwnership(path);
        Assert.False(store.IsDamaged);
        Assert.Null(store.Get(@"C:\x.vhdx"));
    }

    [Fact]
    public void TheOpenStoreCannotBeWrittenToByAnotherHandleButCanBeRead()
    {
        var path = StorePath();
        using var store = new JsonLinesDiskOwnership(path);
        store.Set(new DiskOwnerRecord(@"C:\x.vhdx", null, "o", DateTime.UtcNow));
        Assert.Throws<IOException>(() => new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
        using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Assert.True(reader.Length > 0);
    }

    [Fact]
    public void ATimestampIsWrittenInUtcWhateverTheKindOfTheDateTime()
    {
        var path = StorePath();
        var local = new DateTime(2026, 7, 8, 9, 10, 11, 123, DateTimeKind.Local);
        using (var store = new JsonLinesDiskOwnership(path))
        {
            store.Set(new DiskOwnerRecord(@"C:\x.vhdx", null, "o", local));
        }

        var at = (string)JsonNode.Parse(File.ReadAllLines(path)[0])!["at"]!;
        Assert.Equal(local.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture), at);
    }

    // ---- export roots -----------------------------------------------------------------------------------------------------

    private static void Junction(string link, string target) => Fuzz.Cmd($"mklink /J \"{link}\" \"{target}\"");

    [Fact]
    public void AnAttachRootThatIsALinkIntoAnExportRootOverlapsItAndAnExportRootThatIsALinkIntoAnAttachRootToo()
    {
        var exp = P("exp");
        var attach = P("attach");
        Directory.CreateDirectory(Path.Combine(exp, "inner"));
        Directory.CreateDirectory(Path.Combine(attach, "inner"));
        var attachLink = P("attach-link");
        var exportLink = P("export-link");
        Junction(attachLink, Path.Combine(exp, "inner"));
        Junction(exportLink, Path.Combine(attach, "inner"));
        try
        {
            Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => Policy.Parse("read,provision", null, null, paths: attachLink, exportPaths: exp)).Code);
            Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => Policy.Parse("read,provision", null, null, paths: attach, exportPaths: exportLink)).Code);
        }
        finally
        {
            Directory.Delete(attachLink);
            Directory.Delete(exportLink);
        }
    }

    [Fact]
    public void APolicyBuiltWithoutExportRootsNamesTheExportSettingWhenExportIsRefused()
    {
        var backend = new InMemoryBackend([]);
        var vm = backend.CreateVm(new CreateVmRequest("v")).Id;
        var policy = new Policy([Tier.Read, Tier.Provision], null, null, PathPolicy.Parse(P("root")));
        Directory.CreateDirectory(P("root"));
        var ex = Assert.Throws<HyperWardException>(() => TransferOperations.Export(policy, backend, vm, new ExportRequest(Path.Combine(P("root"), "x"))));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("HYPERWARD_POLICY_EXPORT_PATHS", ex.Message);
        Assert.DoesNotContain("HYPERWARD_POLICY_PATHS", ex.Message);
    }

    // ---- the audit log: rotation ------------------------------------------------------------------------------------------

    private string LogPath => P("audit.jsonl");

    private AuditLog Log(long maxBytes = AuditLog.DefaultMaxBytes, int keep = AuditLog.DefaultKeep, long minFree = 0, Func<string, long?>? free = null, string? path = null) =>
        new(path ?? LogPath, maxBytes, keep, () => _now, minFree, line => { lock (_warnings) { _warnings.Add(line); } }, free);

    private static void Fill(AuditLog log, int count, int start = 0)
    {
        for (var i = start; i < start + count; i++)
        {
            Assert.True(log.TryAppend(new JsonObject { ["op"] = "x", ["i"] = i }, out var error), error);
        }
    }

    private static byte[] ReadAll(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    [Fact]
    public void AFailedRotationIsNotRetriedForAMinuteEvenWhenTheObstacleIsGone()
    {
        using var log = Log(maxBytes: 400, keep: 2);
        Fill(log, 40);
        var before1 = ReadAll(LogPath + ".1");
        var held = new FileStream(LogPath + ".1", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Fill(log, 30, 100);
        held.Dispose();

        // The obstacle is gone, but the next attempt is a minute after the failed one.
        _now += TimeSpan.FromSeconds(10);
        Fill(log, 5, 200);
        Assert.Equal(before1, ReadAll(LogPath + ".1"));

        _now += TimeSpan.FromSeconds(61);
        Fill(log, 1, 300);
        Assert.NotEqual(before1, ReadAll(LogPath + ".1"));
    }

    [Fact]
    public void ARotationThatFailsHalfwayPutsEveryFileBack()
    {
        using var log = Log(maxBytes: 400, keep: 3);
        Fill(log, 80);
        Assert.True(File.Exists(LogPath + ".3"));
        var before = new[] { 1, 2, 3 }.Select(i => ReadAll(LogPath + "." + i)).ToArray();

        // Shifting .2 to .3 works, then .1 cannot be moved: the .2 content has to come back, and the old .3 too.
        using var held = new FileStream(LogPath + ".1", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Fill(log, 30, 100);

        for (var i = 1; i <= 3; i++)
        {
            Assert.Equal(before[i - 1], ReadAll(LogPath + "." + i));
        }

        Assert.False(File.Exists(LogPath + ".3.drop"));
        Assert.False(File.Exists(LogPath + ".4"));
    }

    [Fact]
    public void ALeftoverDropFileDoesNotStopRotation()
    {
        using var log = Log(maxBytes: 400, keep: 2);
        Fill(log, 4);
        File.WriteAllText(LogPath + ".2", "newer than the drop file\n");
        File.WriteAllText(LogPath + ".2.drop", "left by an earlier rotation\n");
        Fill(log, 40, 10);

        Assert.True(File.Exists(LogPath + ".1"), "rotation did not happen");
        Assert.False(File.Exists(LogPath + ".2.drop"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-4)]
    public void AKeepCountBelowOneStillKeepsOneRotatedFile(int keep)
    {
        using var log = Log(maxBytes: 300, keep: keep);
        Fill(log, 60);
        Assert.True(File.Exists(LogPath + ".1"));
        Assert.False(File.Exists(LogPath + ".0"));
        Assert.False(File.Exists(LogPath + ".2"));
        Assert.True(new FileInfo(LogPath).Length <= 300);
        var last = Encoding.UTF8.GetString(ReadAll(LogPath)).TrimEnd().Split('\n')[^1];
        Assert.Equal(60, (long)JsonNode.Parse(last)!["seq"]!);
    }

    // ---- the audit log: health --------------------------------------------------------------------------------------------

    [Fact]
    public void ExactlyTheReserveIsEnoughAndOneByteLessIsNot()
    {
        long free = 1000;
        using var log = Log(minFree: 1000, free: _ => free);
        Assert.True(log.IsHealthy(out _, force: true));
        free = 999;
        Assert.False(log.IsHealthy(out var reason, force: true));
        Assert.Contains("free", reason);
    }

    [Fact]
    public void AForcedProbeLooksAtTheDiskAgainWhereAnOrdinaryOneTrustsTheLastAnswer()
    {
        long free = 10_000_000;
        using var log = Log(minFree: 1_000_000, free: _ => free);
        Assert.True(log.IsHealthy(out _, force: true));
        free = 5;
        Assert.True(log.IsHealthy(out _), "within the probe interval the last answer stands");
        Assert.False(log.IsHealthy(out _, force: true));
        _now += TimeSpan.FromSeconds(1);
        Assert.False(log.IsHealthy(out _));
    }

    // ---- the audit log: what one record may hold, and what a reader gets ---------------------------------------------------

    private static string Line(string path) => Encoding.UTF8.GetString(ReadAll(path)).TrimEnd('\n');

    private long Size(int fields, int lastLength, out string line)
    {
        var path = P("size-" + Guid.NewGuid().ToString("N")[..6] + ".jsonl");
        using var log = Log(path: path);
        var record = new JsonObject { ["op"] = "x" };
        for (var i = 0; i < fields - 1; i++)
        {
            record["pad" + i] = new string('a', 150);
        }

        record["last"] = new string('b', lastLength);
        Assert.True(log.TryAppend(record, out var error), error);
        line = Line(path);
        return new FileInfo(path).Length;
    }

    [Fact]
    public void ARecordOfExactlyFourThousandNinetySixBytesIsKeptWholeAndOneByteMoreIsReduced()
    {
        // The most whole pad fields that still fit, then a last field sized so the line (newline included) is exactly at the limit.
        var fields = 20;
        while (Size(fields + 1, 1, out var next) <= AuditLog.MaxRecordBytes && !next.Contains("\"truncated\"", StringComparison.Ordinal))
        {
            fields++;
        }

        var last = 1 + AuditLog.MaxRecordBytes - (int)Size(fields, 1, out _);
        Assert.InRange(last, 1, AuditLog.MaxFieldChars);
        Assert.Equal(AuditLog.MaxRecordBytes, Size(fields, last, out var exact));
        Assert.DoesNotContain("\"truncated\"", exact);
        Size(fields, last + 1, out var over);
        Assert.Contains("\"truncated\":true", over);
    }

    [Fact]
    public void ACutStringNeverEndsInHalfASurrogatePair()
    {
        var path = P("cut.jsonl");
        using (var log = Log(path: path))
        {
            Assert.True(log.TryAppend(new JsonObject { ["op"] = new string('a', 158) + "\U0001F600zzz" }, out var error), error);
        }

        Assert.Equal(new string('a', 158) + "~", (string)JsonNode.Parse(Line(path))!["op"]!);
    }

    // ---- the audit log: reading it back ------------------------------------------------------------------------------------

    [Fact]
    public void ReadOwnMatchesTheCallersSidWithoutRegardToCase()
    {
        using var log = Log();
        Assert.True(log.TryAppend(new JsonObject { ["op"] = "x", ["sid"] = "S-1-5-21-AA-BB" }, out var error), error);
        Assert.Single(log.ReadOwn("s-1-5-21-aa-bb", 10, null).Records);
        Assert.Empty(log.ReadOwn("S-1-5-21-AA-BC", 10, null).Records);
    }

    [Fact]
    public void ReadOwnReturnsAFieldOnlyWhenItHasTheKindItIsDocumentedToHave()
    {
        File.WriteAllText(
            LogPath,
            """{"ts":5,"seq":1,"phase":"started","rid":"r1","op":7,"code":"x","outcome":"ok","result_id":3,"sid":"S1","ids":{"vm":"v","n":5}}""" + "\n");
        using var log = Log();
        var record = Assert.Single(log.ReadOwn("S1", 10, null).Records);
        Assert.Equal(["seq", "phase", "rid", "outcome", "ids"], record.Select(p => p.Key).ToArray());
        Assert.Equal(["vm"], ((JsonObject)record["ids"]!).Select(p => p.Key).ToArray());
    }

    // ---- the op tables -----------------------------------------------------------------------------------------------------

    [Fact]
    public void TheProtocolVersionIsOneAndTheCapabilitiesReplySaysSo()
    {
        Assert.Equal(1, OpCatalog.ProtocolVersion);
        Assert.Equal(1, (int)OpCatalog.ToReply()["protocol_version"]!);
    }
}
