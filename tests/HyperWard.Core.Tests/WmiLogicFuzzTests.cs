using System.Text;
using System.Xml.Linq;
using HyperWard.Core;
using HyperWard.Wmi;
using NativeCim;
using Xunit;
using static HyperWard.Core.Tests.WmiStorageLogicTests;

namespace HyperWard.Core.Tests;

/// <summary>
/// Seeded randomised tests of the decisions the WMI backend makes on plain rows: <see cref="ImportLogic"/> over planned-system settings
/// (host references, serial pipes, PCI, Fibre Channel and GPU settings, missing memory or processor settings) and then the check the
/// import's policy makes on the plan, and <see cref="SwitchLogic"/> (paths, port kinds, adapters, the read-back). The invariants: only a
/// <see cref="HyperWardException"/> ever comes out, and nothing a policy refuses is ever reported as clean.
/// </summary>
public sealed class WmiLogicFuzzTests : IDisposable
{
    private const string PlanId = "6f9c1a52-7d1e-4b6a-9a3f-0c2d8e4b1a77";

    private readonly string _root = TestTemp.NewPath("hw-wfuzz");

    public WmiLogicFuzzTests() => Directory.CreateDirectory(_root);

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

    // ---- ImportLogic -------------------------------------------------------------------------------------------------------------

    private enum Fate { Fine, Deny, Unreadable }

    /// <summary>A row and what ImportLogic must do about it, known to the generator because the generator made the flaw.</summary>
    private sealed record Planned(
        CimInstance Row, Fate Fate, string[] Paths, Guid? Switch = null, long? Memory = null, long? Processors = null, bool IsMemory = false, bool IsCpu = false);

    private static string SwitchPath(Guid id) =>
        $"\\\\HOST\\root\\virtualization\\v2:Msvm_VirtualEthernetSwitch.CreationClassName=\"Msvm_VirtualEthernetSwitch\",Name=\"{id:D}\"";

    private static readonly string[] RefusedClasses =
    [
        "Msvm_PciExpressSettingData", "Msvm_FibreChannelPortAllocationSettingData", "Msvm_SyntheticGpuSettingData", "msvm_pciexpresssettingdata",
        "MSVM_FIBRECHANNELPORTALLOCATIONSETTINGDATA", "Msvm_GpuPartitionSettingData", "Msvm_PciExpressSettingData2",
    ];

    /// <summary>A path as a definition might name a file: inside the allowed root, or not.</summary>
    private string PathNamed(FuzzRng rng, out bool inside)
    {
        inside = false;
        switch (rng.Next(9))
        {
            case 0:
            case 1:
            case 2:
                inside = true;
                return Path.Combine(_root, rng.Text("abcdef", rng.Between(1, 8)) + ".vhdx");
            case 3: return Path.Combine(_root, "sub", rng.Text("abc", 4) + ".vhdx");
            case 4: return Path.Combine(_root, "..", "esc", "a.vhdx");
            case 5: return @"C:\Windows\System32\config\SAM";
            case 6: return @"\\attacker\share\a.vhdx";
            case 7: return rng.Pick(@"..\a.vhdx", "a.vhdx", @"\\?\C:\x.vhdx", @"\\.\pipe\x", @"\\.\PhysicalDrive0", @"C:\x\a.vhdx:stream", _root + "x\\a.vhdx");
            default: return _root.ToUpperInvariant() + "\\" + rng.Text("xyz", 3) + ".vhdx";
        }
    }

    private Planned RandomRow(FuzzRng rng, Guid[] switches)
    {
        switch (rng.Next(16))
        {
            case 0:
                return new(Row("Msvm_VirtualSystemSettingData", ("InstanceID", "v"), ("HostResource", "not even an array")), Fate.Fine, []);
            case 1:
            case 2:
            {
                var (value, text, readable) = Quantity(rng);
                return new(
                    Row("Msvm_MemorySettingData", ("InstanceID", "m"), ("VirtualQuantity", value)),
                    readable ? Fate.Fine : Fate.Unreadable, [], Memory: readable ? long.Parse(text) : null, IsMemory: true);
            }

            case 3:
            case 4:
            {
                var (value, text, readable) = Quantity(rng);
                return new(
                    Row("Msvm_ProcessorSettingData", ("InstanceID", "p"), ("VirtualQuantity", value)),
                    readable ? Fate.Fine : Fate.Unreadable, [], Processors: readable ? Math.Min(long.Parse(text), int.MaxValue) : null, IsCpu: true);
            }

            case 5:
            case 6:
            {
                var paths = new List<string?>();
                for (var i = rng.Between(0, 3); i > 0; i--)
                {
                    paths.Add(rng.Pick(PathNamed(rng, out _), PathNamed(rng, out _), "", null));
                }

                return new(
                    Row("Msvm_StorageAllocationSettingData", ("InstanceID", "d"), ("HostResource", paths.ToArray())), Fate.Fine,
                    [.. paths.Where(p => !string.IsNullOrEmpty(p))!]);
            }

            case 7:
                return new(Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", "n"), ("HostResource", rng.Pick(Array.Empty<string>(), new[] { "" }, (string[]?)null))), Fate.Fine, []);
            case 8:
            {
                var id = rng.Pick(switches);
                return new(Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", "n"), ("HostResource", new[] { SwitchPath(id) })), Fate.Fine, [], Switch: id);
            }

            case 9:
            {
                var target = rng.Pick(
                    "\\\\.\\root\\virtualization\\v2:Msvm_ExternalEthernetPort.CreationClassName=\"Msvm_ExternalEthernetPort\",DeviceID=\"X\"",
                    "\\\\.\\root\\virtualization\\v2:Msvm_ComputerSystem.CreationClassName=\"Msvm_ComputerSystem\",Name=\"H\"",
                    "Ethernet 2", "x", "\\\\.\\root\\virtualization\\v2:Msvm_VirtualEthernetSwitch.Name=\"not-a-guid\"");
                return new(Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", "n"), ("HostResource", new[] { target })), Fate.Deny, []);
            }

            case 10:
                return new(Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", "n"), ("HostResource", "scalar")), Fate.Unreadable, []);
            case 11:
            {
                var pipe = rng.Pick(@"\\.\pipe\host", @"\\.\pipe\a", "COM1", @"\\.\COM1", @"C:\file");
                var connection = rng.Pick(new[] { pipe }, new[] { "", pipe }, new string?[] { null, pipe }, new[] { pipe, "" });
                return new(Row("Msvm_SerialPortSettingData", ("InstanceID", "s"), ("Connection", connection)), Fate.Deny, []);
            }

            case 12:
            {
                var connection = rng.Pick(Array.Empty<string>(), new[] { "" }, new string?[] { null }, (string[]?)null);
                return new(Row("Msvm_SerialPortSettingData", ("InstanceID", "s"), ("Connection", connection)), Fate.Fine, []);
            }

            case 13:
                return new(Row(rng.Pick(RefusedClasses), ("InstanceID", "x"), rng.OneIn(2) ? ("HostResource", (object?)new[] { "p" }) : ("Other", (object?)"y")), Fate.Deny, []);
            case 14:
            {
                // A DVD or floppy: a host resource that is a file.
                var path = PathNamed(rng, out _);
                return new(Row(rng.Pick("Msvm_StorageAllocationSettingData", "Msvm_ResourceAllocationSettingData"), ("InstanceID", "i"), ("HostResource", new[] { path })), Fate.Fine, [path]);
            }

            case 15 when rng.OneIn(2):
                // A host resource of a shape this backend cannot read is refused, whatever the row is.
                return new(Row(rng.Pick("Msvm_ResourceAllocationSettingData", "Msvm_MemorySettingData", "Msvm_Foo"), ("InstanceID", "r"), ("HostResource", rng.Pick<object>("scalar", 5, new[] { 1 }))), Fate.Unreadable, []);
            default:
                return new(Row("Msvm_ResourceAllocationSettingData", ("InstanceID", "r"), ("HostResource", Array.Empty<string>())), Fate.Fine, []);
        }
    }

    /// <summary>A VirtualQuantity of some type, the number it stands for, and whether Convert.ToInt64 can read it.</summary>
    private static (object? Value, string Text, bool Readable) Quantity(FuzzRng rng)
    {
        var n = rng.Pick(0L, 1L, 2L, 4L, 512L, 2048L, 8192L, 65536L, 4_000_000L, 1L << 40, rng.Between(1, 100_000));
        return rng.Next(12) switch
        {
            0 => ((object?)(ulong)n, n.ToString(), true),
            1 => ((uint)Math.Min(n, uint.MaxValue), Math.Min(n, uint.MaxValue).ToString(), true),
            2 => ((long)n, n.ToString(), true),
            3 => ((ushort)Math.Min(n, ushort.MaxValue), Math.Min(n, ushort.MaxValue).ToString(), true),
            4 => (n.ToString(), n.ToString(), true),
            5 => (null, "", false),
            6 => ("lots", "", false),
            7 => (Guid.NewGuid(), "", false),
            8 => (ulong.MaxValue, "", false),
            9 => ("", "", false),
            10 => (-5L, "-5", true),
            _ => ((int)Math.Min(n, int.MaxValue), Math.Min(n, int.MaxValue).ToString(), true),
        };
    }

    [Fact]
    public void ImportLogicRefusesWhatReachesTheHostAndReportsExactlyWhatItReadOtherwise()
    {
        var switches = new[] { Guid.NewGuid(), Guid.NewGuid() };
        Fuzz.Run(
            "wmi-import-interpret",
            (rng, _, describe) =>
            {
                var rows = new List<Planned>();
                var snapshots = new List<Planned>();
                                for (var i = rng.Between(0, 8); i > 0; i--)
                {
                    var p = RandomRow(rng, switches);
                    (rng.Next(4) == 0 ? snapshots : rows).Add(p);
                }

                // Most plans carry the memory and processor settings of the system itself.
                if (rng.Next(4) != 0)
                {
                    rows.Insert(rng.Between(0, rows.Count), new(Row("Msvm_MemorySettingData", ("InstanceID", "m"), ("VirtualQuantity", 1024UL)), Fate.Fine, [], Memory: 1024, IsMemory: true));
                }

                if (rng.Next(4) != 0)
                {
                    rows.Insert(rng.Between(0, rows.Count), new(Row("Msvm_ProcessorSettingData", ("InstanceID", "p"), ("VirtualQuantity", 2UL)), Fate.Fine, [], Processors: 2, IsCpu: true));
                }

                var ordered = rows.Concat(snapshots).ToList();
                describe(string.Join(" ", ordered.Select(p => $"{p.Row.ClassName}/{p.Fate}")));

                // What the first flawed row says is what must come out: the rows are read in order.
                var firstFlaw = ordered.FirstOrDefault(p => p.Fate != Fate.Fine);
                ImportPlan? plan = null;
                try
                {
                    plan = ImportLogic.Interpret(PlanId, "vm", [.. rows.Select(p => p.Row)], [.. snapshots.Select(p => p.Row)]);
                }
                catch (HyperWardException e)
                {
                    Assert.NotNull(firstFlaw);
                    Assert.Equal(firstFlaw.Fate == Fate.Deny ? ErrorCode.PolicyDenied : ErrorCode.BackendFailure, e.Code);
                    return;
                }

                Assert.Null(firstFlaw);
                Assert.Equal(PlanId, plan.PlanId);
                Assert.Equal(ordered.SelectMany(p => p.Paths), plan.StoragePaths);
                Assert.Equal(ordered.Where(p => p.Switch is not null).Select(p => p.Switch!.Value), plan.SwitchIds);
                var memory = ordered.Where(p => p.IsMemory).Select(p => p.Memory!.Value).ToList();
                var cpus = ordered.Where(p => p.IsCpu).Select(p => p.Processors!.Value).ToList();
                Assert.Equal(memory.Count == 0 ? null : Math.Max(0, memory.Max()), plan.MemoryMb);
                Assert.Equal(cpus.Count == 0 ? null : (int)Math.Max(0, cpus.Max()), plan.Processors);
                Assert.Equal(rows.Any(p => p.IsMemory) && rows.Any(p => p.IsCpu), plan.Reported);
            });
    }

    [Fact]
    public void WhatImportLogicReportsPassesThePolicyCheckOnlyWhenEveryRuleHolds()
    {
        var backend = new InMemoryBackend([]);
        var privateSwitch = backend.CreateSwitch(new CreateSwitchRequest("p", "private")).Id;
        var internalSwitch = backend.CreateSwitch(new CreateSwitchRequest("i", "internal")).Id;
        var unknownSwitch = Guid.NewGuid();
        var ids = new[] { privateSwitch, internalSwitch, unknownSwitch };
        var policy = Policy.Parse("read,provision", null, limits: "memory_mb=4096,processors=4", paths: _root);
        Fuzz.Run(
            "wmi-import-checkplan",
            (rng, _, describe) =>
            {
                var rows = new List<Planned>();
                for (var i = rng.Between(0, 6); i > 0; i--)
                {
                    var p = RandomRow(rng, ids);
                    if (p.Fate == Fate.Fine && p.Row.ClassName != "Msvm_MemorySettingData" && p.Row.ClassName != "Msvm_ProcessorSettingData")
                    {
                        rows.Add(p);
                    }
                }

                rows.Add(new(Row("Msvm_MemorySettingData", ("InstanceID", "m"), ("VirtualQuantity", (ulong)rng.Pick(512, 4096, 4097, 8192, 1L << 40))), Fate.Fine, []));
                rows.Add(new(Row("Msvm_ProcessorSettingData", ("InstanceID", "p"), ("VirtualQuantity", (ulong)rng.Pick(1, 4, 5, 64))), Fate.Fine, []));
                if (rng.Next(5) == 0)
                {
                    rows.RemoveAt(rows.Count - rng.Between(1, 2));
                }

                describe(string.Join(" ", rows.Select(p => p.Row.ClassName)));

                ImportPlan plan;
                try
                {
                    plan = ImportLogic.Interpret(PlanId, "vm", [.. rows.Select(p => p.Row)], []);
                }
                catch (HyperWardException)
                {
                    return;
                }

                IReadOnlyList<string> existing;
                try
                {
                    existing = TransferOperations.CheckPlan(policy, backend, plan, NoVhdInspector.Instance);
                }
                catch (HyperWardException e)
                {
                    // Refusing is always allowed; but a plan with every rule kept must not be refused.
                    var clean = Clean(plan, privateSwitch);
                    Assert.False(clean, "a plan that keeps every rule was refused: " + e.Message);
                    return;
                }

                Assert.Empty(existing);
                Assert.True(plan.Reported, "an unreported plan passed");
                Assert.True(plan.MemoryMb is { } m0 && m0 <= 4096, "memory over the limit passed");
                Assert.True(plan.Processors is { } p0 && p0 <= 4, "processors over the limit passed");
                Assert.All(plan.SwitchIds ?? [], id => Assert.Equal(privateSwitch, id));
                foreach (var path in plan.StoragePaths)
                {
                    var full = Path.GetFullPath(path);
                    Assert.True(
                        full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && !path.Contains(':', StringComparison.Ordinal)
                        || path.StartsWith(_root, StringComparison.OrdinalIgnoreCase) && !path.Contains("..", StringComparison.Ordinal) && path.IndexOf(':', 2) < 0,
                        "a path outside the allowed root passed: " + path);
                }
            });
    }

    /// <summary>Whether a plan keeps every rule the policy in the test states, judged without the policy code.</summary>
    private bool Clean(ImportPlan plan, Guid allowedSwitch) =>
        plan.Reported && plan.MemoryMb is <= 4096 && plan.Processors is <= 4
        && (plan.SwitchIds ?? []).All(s => s == allowedSwitch)
        && plan.StoragePaths.All(p => p.StartsWith(_root + "\\", StringComparison.OrdinalIgnoreCase) && !p.Contains("..", StringComparison.Ordinal) && p.IndexOf(':', 3) < 0
            && Path.GetFileName(p) is { Length: > 0 } && !p.EndsWith('\\'));

    // ---- SwitchLogic -------------------------------------------------------------------------------------------------------------

    /// <summary>Reads <c>Key="value"</c> pairs the way WMI does (a backslash escapes a backslash or a quote), without the production code.</summary>
    private static List<(string Key, string Value)> ParseKeys(string path)
    {
        var at = path.IndexOf('.', path.IndexOf(':'));
        var keys = new List<(string, string)>();
        var i = at + 1;
        while (i < path.Length)
        {
            var eq = path.IndexOf('=', i);
            var key = path[i..eq];
            Assert.Equal('"', path[eq + 1]);
            var sb = new StringBuilder();
            var j = eq + 2;
            while (path[j] != '"')
            {
                if (path[j] == '\\')
                {
                    j++;
                }

                sb.Append(path[j++]);
            }

            keys.Add((key, sb.ToString()));
            i = j + 1;
            if (i < path.Length)
            {
                Assert.Equal(',', path[i]);
                i++;
            }
        }

        return keys;
    }

    private static string AwkwardName(FuzzRng rng) =>
        string.Concat(Enumerable.Range(0, rng.Between(1, 12)).Select(_ => rng.Pick("a", "B", "7", "\\", "\"", ",", "=", " ", "\\\\", "\\\"", "é", "日", ":", ".", "<", "&", "'")));

    [Fact]
    public void PathsBuiltForTheHostAndForAdaptersReadBackAsTheValuesTheyWereBuiltFrom()
    {
        Fuzz.Run(
            "wmi-switch-paths",
            (rng, _, describe) =>
            {
                var hostName = AwkwardName(rng);
                var device = AwkwardName(rng);
                var system = AwkwardName(rng);
                describe($"host {hostName} device {device} system {system}");
                var hostPath = SwitchLogic.HostPath(Row("Msvm_ComputerSystem", ("Name", hostName)));
                Assert.Equal("Msvm_ComputerSystem", SwitchLogic.ClassOfPath(hostPath));
                Assert.Equal(
                    [("CreationClassName", "Msvm_ComputerSystem"), ("Name", hostName)],
                    ParseKeys(hostPath));

                var adapterPath = SwitchLogic.ExternalPortPath(
                    Row("Msvm_ExternalEthernetPort", ("DeviceID", device), ("SystemCreationClassName", "Msvm_ComputerSystem"), ("SystemName", system)));
                Assert.Equal("Msvm_ExternalEthernetPort", SwitchLogic.ClassOfPath(adapterPath));
                Assert.Equal(
                    [("CreationClassName", "Msvm_ExternalEthernetPort"), ("DeviceID", device), ("SystemCreationClassName", "Msvm_ComputerSystem"), ("SystemName", system)],
                    ParseKeys(adapterPath));
            });
    }

    [Fact]
    public void APathWithAKeyMissingOrEmptyIsABackendFailureNeverAnotherException()
    {
        Fuzz.Run(
            "wmi-switch-path-keys",
            (rng, _, describe) =>
            {
                object? Maybe(string v) => rng.Pick<object?>(v, v, null, "", 5, new[] { "x" });
                var row = Row(
                    "Msvm_ExternalEthernetPort", ("DeviceID", Maybe("d")), ("SystemCreationClassName", Maybe("Msvm_ComputerSystem")), ("SystemName", Maybe("h")));
                var complete = row["DeviceID"] is string { Length: > 0 } && row["SystemName"] is string { Length: > 0 } && row["SystemCreationClassName"] is not "";
                describe($"complete {complete}");
                if (complete)
                {
                    Assert.Equal("Msvm_ExternalEthernetPort", SwitchLogic.ClassOfPath(SwitchLogic.ExternalPortPath(row)));
                }
                else
                {
                    Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => SwitchLogic.ExternalPortPath(row)).Code);
                }
            });
    }

    [Fact]
    public void ClassOfPathAgreesWithAPlainReadingOfThePathAndNeverThrowsOrStalls()
    {
        Fuzz.Run(
            "wmi-switch-classofpath",
            (rng, _, describe) =>
            {
                var alphabet = "abcAZ_9:.=\"\\\n é\0,";
                var text = rng.OneIn(8) ? null : rng.Text(alphabet, rng.Pick(0, 1, 5, 40, 3000));
                if (text is not null && rng.OneIn(3))
                {
                    text = "\\\\H\\root:" + rng.Pick("Msvm_Foo", "_x1", "9x", "A", "") + rng.Pick(".", "", "x") + text;
                }

                describe(Fuzz.Show(text));
                var expected = string.Empty;
                if (text is not null)
                {
                    var colon = text.IndexOf(':');
                    if (colon >= 0)
                    {
                        var i = colon + 1;
                        if (i < text.Length && (char.IsAsciiLetter(text[i]) || text[i] == '_'))
                        {
                            var j = i;
                            while (j < text.Length && (char.IsAsciiLetterOrDigit(text[j]) || text[j] == '_'))
                            {
                                j++;
                            }

                            expected = j < text.Length && text[j] == '.' ? text[i..j] : string.Empty;
                        }
                    }
                }

                var task = Task.Run(() => SwitchLogic.ClassOfPath(text));
                Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "ClassOfPath stalled");
                Assert.Equal(expected, task.Result);
            });
    }

    private const string HostResourcePrefix = "\\\\.\\root\\virtualization\\v2:";

    private static string ResourcePath(string cls) => $"{HostResourcePrefix}{cls}.Key=\"1\"";

    [Fact]
    public void ThePortKindIsDecidedByTheFirstHostResourceAlone()
    {
        string?[] pool =
        [
            null, "", "junk", ResourcePath("Msvm_ComputerSystem"), ResourcePath("Msvm_ExternalEthernetPort"), ResourcePath("MSVM_COMPUTERSYSTEM"),
            ResourcePath("Msvm_VirtualEthernetSwitch"), ResourcePath("Msvm_ExternalEthernetPortX"),
        ];
        Fuzz.Run(
            "wmi-switch-portkind",
            (rng, _, describe) =>
            {
                object? host = rng.Next(8) switch
                {
                    0 => null,
                    1 => "scalar",
                    2 => Array.Empty<string?>(),
                    _ => Enumerable.Range(0, rng.Between(1, 3)).Select(_ => rng.Pick(pool)).ToArray(),
                };
                var row = Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", "p"), ("HostResource", host));
                var first = (host as string?[])?.FirstOrDefault();
                describe($"{host?.GetType().Name}: {first}");
                var expected = first is null ? null
                    : first.StartsWith(HostResourcePrefix + "Msvm_ComputerSystem.", StringComparison.OrdinalIgnoreCase) ? "internal"
                    : first.StartsWith(HostResourcePrefix + "Msvm_ExternalEthernetPort.", StringComparison.OrdinalIgnoreCase) ? "external"
                    : null;
                Assert.Equal(expected, SwitchLogic.KindOfPort(row));
            });
    }

    [Fact]
    public void AnAdapterIsFoundOnlyWhenExactlyOneHasTheNameAndIsFreeOnlyWhenNoSwitchNamesIt()
    {
        Fuzz.Run(
            "wmi-switch-adapters",
            (rng, _, describe) =>
            {
                var names = new[] { "Ethernet", "ethernet", "ETHERNET 2", "Wi-Fi", "Ethernet 2", "" };
                var adapters = Enumerable.Range(0, rng.Between(0, 5))
                    .Select(i => Row("Msvm_ExternalEthernetPort", ("Name", rng.OneIn(8) ? (object)5 : rng.Pick(names)), ("DeviceID", $"Microsoft:{i:D4}\\E{i}"), ("SystemName", "H")))
                    .ToArray();
                var wanted = rng.Pick(names);
                describe($"{adapters.Length} adapters, wanted '{wanted}'");
                var matches = adapters.Where(a => a["Name"] is string n && string.Equals(n, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count == 1)
                {
                    Assert.Same(matches[0], SwitchLogic.FindAdapter(adapters, wanted));
                }
                else
                {
                    var e = Assert.Throws<HyperWardException>(() => SwitchLogic.FindAdapter(adapters, wanted));
                    Assert.Equal(matches.Count == 0 ? ErrorCode.NotFound : ErrorCode.InvalidArgument, e.Code);
                }

                if (adapters.Length == 0)
                {
                    return;
                }

                var adapter = rng.Pick(adapters);
                var ports = Enumerable.Range(0, rng.Between(0, 4)).Select(_ =>
                {
                    var other = rng.Pick(adapters);
                    var path = rng.Pick(SwitchLogic.ExternalPortPath(other), SwitchLogic.ExternalPortPath(other), "", ResourcePath("Msvm_ComputerSystem"));
                    return Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", "p"), ("HostResource", rng.OneIn(6) ? Array.Empty<string>() : new[] { path }));
                }).ToList();
                var bound = ports.Any(p =>
                    p["HostResource"] is string[] { Length: > 0 } h && h[0].Contains("Msvm_ExternalEthernetPort", StringComparison.Ordinal)
                    && h[0].Contains($"DeviceID=\"{((string)adapter["DeviceID"]!).Replace("\\", "\\\\")}\"", StringComparison.Ordinal));
                if (bound)
                {
                    Assert.Equal(ErrorCode.InvalidState, Assert.Throws<HyperWardException>(() => SwitchLogic.RequireAdapterFree(adapter, ports)).Code);
                }
                else
                {
                    SwitchLogic.RequireAdapterFree(adapter, ports);
                }
            });
    }

    [Fact]
    public void ReadBackAcceptsExactlyTheShapeThatWasAskedFor()
    {
        var adapter = Row("Msvm_ExternalEthernetPort", ("Name", "Ethernet"), ("DeviceID", "Microsoft:AAAA\\0001"), ("SystemName", "H"));
        var other = Row("Msvm_ExternalEthernetPort", ("Name", "Wi-Fi"), ("DeviceID", "Microsoft:BBBB\\0002"), ("SystemName", "H"));
        var host = Row("Msvm_ComputerSystem", ("Name", "H"));
        var targets = new[] { SwitchLogic.HostPath(host), SwitchLogic.ExternalPortPath(adapter), SwitchLogic.ExternalPortPath(other), SwitchLogic.ExternalPortPath(adapter), "" };
        Fuzz.Run(
            "wmi-switch-verify",
            (rng, _, describe) =>
            {
                var type = rng.Pick("private", "internal", "external", "bogus", "PRIVATE", "");
                var added = Enumerable.Range(0, rng.Between(0, 3))
                    .Select(_ => Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", "p"), ("HostResource", new[] { rng.Pick(targets) })))
                    .ToList();
                var useAdapter = rng.Next(4) != 0;
                var kinds = added.Select(a => SwitchLogic.KindOfPort(a)).ToList();
                describe($"{type} adapter={useAdapter} added=[{string.Join(",", kinds.Select(k => k ?? "none"))}]");
                var first = added.Count > 0 ? ((string[])added[0]["HostResource"]!)[0] : null;
                var good = type switch
                {
                    "private" => added.Count == 0,
                    "internal" => kinds.Count == 1 && kinds[0] == "internal",
                    "external" => kinds.Count == 1 && kinds[0] == "external" && useAdapter && first == SwitchLogic.ExternalPortPath(adapter),
                    _ => false,
                };
                if (good)
                {
                    SwitchLogic.VerifyCreated(type, useAdapter ? adapter : null, added);
                }
                else
                {
                    Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => SwitchLogic.VerifyCreated(type, useAdapter ? adapter : null, added)).Code);
                }
            });
    }

    [Fact]
    public void AnAdapterWhoseIdBeginsAnotherAdaptersIdIsNotTakenForIt()
    {
        // Device ids are not promised to be the same width, so one can be the start of another: a switch bound to "…\0001A" is not
        // bound to "…\0001", and a read-back that found the wrong adapter must not pass for the one that was asked for.
        Fuzz.Run(
            "wmi-switch-id-prefix",
            (rng, _, describe) =>
            {
                var shortId = "Microsoft:" + rng.Text("ABCDEF0123456789", rng.Between(1, 8));
                var longId = shortId + rng.Text("ABCDEF0123456789\\", rng.Between(1, 3));
                var wanted = Row("Msvm_ExternalEthernetPort", ("Name", "A"), ("DeviceID", shortId), ("SystemName", "H"));
                var actual = Row("Msvm_ExternalEthernetPort", ("Name", "B"), ("DeviceID", longId), ("SystemName", "H"));
                describe($"wanted {shortId} got {longId}");
                var port = Row("Msvm_EthernetPortAllocationSettingData", ("InstanceID", "p"), ("HostResource", new[] { SwitchLogic.ExternalPortPath(actual) }));
                Assert.Equal(ErrorCode.BackendFailure, Assert.Throws<HyperWardException>(() => SwitchLogic.VerifyCreated("external", wanted, [port])).Code);
                SwitchLogic.RequireAdapterFree(wanted, [port]);
                Assert.Equal(ErrorCode.InvalidState, Assert.Throws<HyperWardException>(() => SwitchLogic.RequireAdapterFree(actual, [port])).Code);
            });
    }

    [Fact]
    public void APortSettingIsAlwaysWellFormedXmlThatCarriesTheNameAndThePath()
    {
        Fuzz.Run(
            "wmi-switch-portxml",
            (rng, _, describe) =>
            {
                var name = string.Concat(Enumerable.Range(0, rng.Between(1, 20)).Select(_ => rng.Pick("a", "Z", "1", " ", "<", ">", "&", "\"", "'", "é", "日", "-", "_")));
                var device = AwkwardName(rng);
                var path = SwitchLogic.ExternalPortPath(Row("Msvm_ExternalEthernetPort", ("DeviceID", device), ("SystemName", "H")));
                describe($"{name} / {path}");
                var xml = XElement.Parse(SwitchLogic.PortXml(name, path), LoadOptions.PreserveWhitespace);
                Assert.Equal("Msvm_EthernetPortAllocationSettingData", (string)xml.Attribute("CLASSNAME")!);
                Assert.Equal(name, (string)xml.Elements("PROPERTY").Single(p => (string)p.Attribute("NAME")! == "ElementName").Element("VALUE")!);
                Assert.Equal(path, (string)xml.Elements("PROPERTY.ARRAY").Single().Element("VALUE.ARRAY")!.Elements("VALUE").Single());
            });
    }
}
