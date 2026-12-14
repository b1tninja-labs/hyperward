using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.AccessControl;
using System.Security.Principal;
using HyperWard.Broker;
using HyperWard.Core;
using HyperWard.Wmi;
using NativeCim;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// Eighth mutation sweep (docs/mutation-sweep.md): the test temp root's retrying delete and its stale-root sweep. Nothing tested
/// them before: a mutant in them could only show up as a leak at the end of a run, which no test sees.
/// </summary>
public sealed class Sweep8TestTempTests
{
    private static readonly MethodInfo SweepMethod =
        typeof(TestTemp).GetMethod("SweepStaleRoots", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("TestTemp.SweepStaleRoots is gone.");

    private static void Sweep(string parent) => SweepMethod.Invoke(null, [parent]);

    // A pid that no process has: Process.GetProcessById refuses it.
    private const int DeadPid = int.MaxValue;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void OpenAndAbandon(string path) => _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);

    [Fact]
    public void DeletingWhatIsNotThereIsADeletion()
    {
        Assert.True(TestTemp.Delete(TestTemp.NewPath("s8-none")));
    }

    [Fact]
    public void ADirectoryTreeWithReadOnlyFilesAndFoldersIsDeleted()
    {
        var root = TestTemp.Create("s8-ro");
        var inner = Directory.CreateDirectory(Path.Combine(root, "a", "b")).FullName;
        var topFile = Path.Combine(root, "top.txt");
        var deepFile = Path.Combine(inner, "deep.txt");
        File.WriteAllText(topFile, "x");
        File.WriteAllText(deepFile, "y");
        File.SetAttributes(topFile, FileAttributes.ReadOnly);
        File.SetAttributes(deepFile, FileAttributes.ReadOnly);

        Assert.True(TestTemp.Delete(root));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void ARootThatHoldsAFileWithTheReadOnlyBitAndNothingElseIsDeleted()
    {
        var root = TestTemp.Create("s8-ro1");
        var file = Path.Combine(root, "one.txt");
        File.WriteAllText(file, "x");
        File.SetAttributes(file, FileAttributes.ReadOnly);

        Assert.True(TestTemp.Delete(root));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void ASingleReadOnlyFileIsDeleted()
    {
        var file = TestTemp.NewPath("s8-file") + ".txt";
        File.WriteAllText(file, "x");
        File.SetAttributes(file, FileAttributes.ReadOnly);

        Assert.True(TestTemp.Delete(file));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void ASingleFileThatIsNotReadOnlyIsDeleted()
    {
        var file = TestTemp.NewPath("s8-plain") + ".txt";
        File.WriteAllText(file, "x");

        Assert.True(TestTemp.Delete(file));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void ADeleteRetriesWhileSomethingHoldsTheFileAndSucceedsOnceItLetsGo()
    {
        var dir = TestTemp.Create("s8-held");
        var file = Path.Combine(dir, "held.txt");
        File.WriteAllText(file, "x");
        var held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
        var release = new Thread(() =>
        {
            Thread.Sleep(450);
            held.Dispose();
        });
        release.Start();

        var sw = Stopwatch.StartNew();
        var deleted = TestTemp.Delete(dir);
        sw.Stop();
        release.Join();

        Assert.True(deleted);
        Assert.False(Directory.Exists(dir));
        // It waited for the release: a delete that did not pause between attempts would have given up in a millisecond.
        Assert.True(sw.ElapsedMilliseconds >= 300, $"{sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void ADeleteThatCannotRemoveItReportsFalseAndLeavesIt()
    {
        var dir = TestTemp.Create("s8-stuck");
        var file = Path.Combine(dir, "stuck.txt");
        File.WriteAllText(file, "x");
        using var held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);

        var deleted = TestTemp.Delete(dir);

        Assert.False(deleted);
        Assert.True(File.Exists(file));
        // And the same for a file named directly, which has its own return.
        Assert.False(TestTemp.Delete(file));
    }

    [Fact]
    public void AHandleThatIsOnlyAbandonedIsCollectedAfterTheFifthFailureAndTheDeleteSucceeds()
    {
        var dir = TestTemp.Create("s8-gc");
        var file = Path.Combine(dir, "abandoned.txt");
        File.WriteAllText(file, "x");
        OpenAndAbandon(file);

        Assert.True(TestTemp.Delete(dir));
        Assert.False(Directory.Exists(dir));
    }

    private static string StaleRoot(string parent, string name, bool withReadOnlyFile = true)
    {
        var dir = Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
        if (withReadOnlyFile)
        {
            var file = Path.Combine(dir, "left.txt");
            File.WriteAllText(file, "x");
            File.SetAttributes(file, FileAttributes.ReadOnly);
        }

        return dir;
    }

    [Fact]
    public void TheSweepRemovesTheRootOfARunWhoseProcessIsGoneAndOnlyThat()
    {
        var parent = TestTemp.Create("s8-sweep");
        var dead = StaleRoot(parent, $"hw-run-{DeadPid}-aaaaaaaa");
        var deadWithDashes = StaleRoot(parent, $"hw-run-{DeadPid}-aa-bb-cc");
        var live = StaleRoot(parent, $"hw-run-{Environment.ProcessId}-bbbbbbbb");
        var notANumber = StaleRoot(parent, "hw-run-abc-cccccccc");
        var noPid = StaleRoot(parent, "hw-run--dddddddd");
        var noDash = StaleRoot(parent, $"hw-run-{DeadPid}");
        var otherName = StaleRoot(parent, $"other-run-{DeadPid}-eeeeeeee");
        // Seven characters, then what would read as a dead run's pid: only the prefix keeps this one out.
        var lookalike = StaleRoot(parent, $"notmine{DeadPid}-eeeeeeee");
        var prefixOnly = StaleRoot(parent, "hw-run-");
        var aFile = Path.Combine(parent, $"hw-run-{DeadPid}-ffffffff");
        File.WriteAllText(aFile, "not a directory");

        Sweep(parent);

        Assert.False(Directory.Exists(dead));
        Assert.False(Directory.Exists(deadWithDashes));
        Assert.True(Directory.Exists(live), "a live run's root must stay");
        Assert.True(Directory.Exists(notANumber));
        Assert.True(Directory.Exists(noPid));
        Assert.True(Directory.Exists(noDash));
        Assert.True(Directory.Exists(otherName));
        Assert.True(Directory.Exists(lookalike));
        Assert.True(Directory.Exists(prefixOnly));
        Assert.True(File.Exists(aFile));
    }

    [Fact]
    public void TheSweepKeepsTheRootOfAProcessThatIsStillRunning()
    {
        var parent = TestTemp.Create("s8-sweep-live");
        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 > nul") { CreateNoWindow = true, UseShellExecute = false })!;
        try
        {
            var running = StaleRoot(parent, $"hw-run-{child.Id}-aaaaaaaa");

            Sweep(parent);

            Assert.True(Directory.Exists(running));
        }
        finally
        {
            child.Kill(entireProcessTree: true);
            child.WaitForExit();
        }
    }

    [Fact]
    public void TheSweepRemovesTheRootOfAProcessThatHasExitedEvenWhileSomeoneStillHoldsItsHandle()
    {
        var parent = TestTemp.Create("s8-sweep-exited");
        using var child = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0") { CreateNoWindow = true, UseShellExecute = false })!;
        child.WaitForExit();
        var gone = StaleRoot(parent, $"hw-run-{child.Id}-aaaaaaaa");

        Sweep(parent);

        Assert.False(Directory.Exists(gone));
    }

    [Fact]
    public void ADeleteTheSystemRefusesForAnyReasonIsAFalseNotAnException()
    {
        var parent = TestTemp.Create("s8-acl");
        var file = Path.Combine(parent, "kept.txt");
        File.WriteAllText(file, "x");
        var me = WindowsIdentity.GetCurrent().User!;
        var denyDelete = new FileSystemAccessRule(me, FileSystemRights.Delete, AccessControlType.Deny);
        var denyChildren = new FileSystemAccessRule(me, FileSystemRights.DeleteSubdirectoriesAndFiles, AccessControlType.Deny);
        var fileInfo = new FileInfo(file);
        var dirInfo = new DirectoryInfo(parent);
        var fileAcl = fileInfo.GetAccessControl();
        var dirAcl = dirInfo.GetAccessControl();
        fileAcl.AddAccessRule(denyDelete);
        dirAcl.AddAccessRule(denyChildren);
        fileInfo.SetAccessControl(fileAcl);
        dirInfo.SetAccessControl(dirAcl);
        try
        {
            Assert.False(TestTemp.Delete(file));
            Assert.True(File.Exists(file));
        }
        finally
        {
            fileAcl.RemoveAccessRule(denyDelete);
            dirAcl.RemoveAccessRule(denyChildren);
            fileInfo.SetAccessControl(fileAcl);
            dirInfo.SetAccessControl(dirAcl);
        }

        Assert.True(TestTemp.Delete(parent));
    }

    [Fact]
    public void TheSweepOfAFolderThatIsNotThereDoesNothingAndDoesNotThrow()
    {
        Sweep(TestTemp.NewPath("s8-missing"));
    }
}

/// <summary>Eighth sweep: the boot device words, the boot order merge, and the boot settings path through the core, the in-memory backend and the WMI helpers.</summary>
public sealed class Sweep8BootTests
{
    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    private static Policy Provision() => Policy.Parse("read,provision", null, null);

    private sealed class Spy(InMemoryBackend inner, int? reportGeneration = null) : ForwardingBackend(inner)
    {
        public int Gets { get; private set; }

        public List<VmPatch> Patches { get; } = [];

        public override VmSettings GetVmSettings(Guid vmId)
        {
            Gets++;
            var settings = base.GetVmSettings(vmId);
            return reportGeneration is { } g ? settings with { Generation = g } : settings;
        }

        public override VmSettings ModifyVm(Guid vmId, VmPatch patch)
        {
            Patches.Add(patch);
            return base.ModifyVm(vmId, patch);
        }
    }

    private static (InMemoryBackend Backend, Guid Vm) Host(int generation)
    {
        var backend = new InMemoryBackend([]);
        return (backend, backend.CreateVm(new CreateVmRequest("s8", generation)).Id);
    }

    [Theory]
    [InlineData("code4")]
    [InlineData("code0")]
    [InlineData("code3")]
    [InlineData("code05")]
    [InlineData("code65536")]
    [InlineData("code")]
    [InlineData("codex")]
    [InlineData("code-5")]
    [InlineData("code+5")]
    [InlineData("code 5")]
    [InlineData("CODE5")]
    public void OnlyTheNamedFormOfAReservedCodeAboveFourIsRead(string word) => Assert.False(BootDevices.TryCodeOfReported(word, out _), word);

    [Theory]
    [InlineData("code5", 5)]
    [InlineData("code65535", 65535)]
    [InlineData("scsi", 4)]
    [InlineData("pxe", 3)]
    [InlineData("network", 3)]
    public void AReservedCodeInItsOwnFormIsRead(string word, int code)
    {
        Assert.True(BootDevices.TryCodeOfReported(word, out var read), word);
        Assert.Equal(code, read);
    }

    [Fact]
    public void TheRefusalsOfARequestedOrderNameWhatWasWrong()
    {
        var pxeTwice = Assert.Throws<HyperWardException>(() => BootDevices.Canonical(["pxe", "network"]));
        Assert.Equal(ErrorCode.InvalidArgument, pxeTwice.Code);
        Assert.Contains("'pxe' twice", pxeTwice.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("network", pxeTwice.Message, StringComparison.Ordinal);

        var unknown = Assert.Throws<HyperWardException>(() => BootDevices.Canonical(["cd", "bogus"]));
        Assert.Contains("Unknown boot device 'bogus'", unknown.Message, StringComparison.Ordinal);
        Assert.Contains(BootDevices.Known, unknown.Message, StringComparison.Ordinal);

        var five = Assert.Throws<HyperWardException>(() => BootDevices.Canonical(["floppy", "cd", "ide", "pxe", "scsi"]));
        Assert.Contains("one to 4 devices", five.Message, StringComparison.Ordinal);
        Assert.Contains("this names 5.", five.Message, StringComparison.Ordinal);

        var none = Assert.Throws<HyperWardException>(() => BootDevices.Canonical([]));
        Assert.Contains("this names 0.", none.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FourDevicesAreAllowedAndOneIsTheSmallestRequest()
    {
        Assert.Equal(["scsi", "ide", "cd", "floppy"], BootDevices.Canonical(["scsi", "ide", "cd", "floppy"]));
        Assert.Equal(["pxe"], BootDevices.Canonical(["network"]));
    }

    [Fact]
    public void ACurrentOrderOfFiveDevicesIsNotWrittenOver()
    {
        var ex = Assert.Throws<HyperWardException>(() => BootDevices.Merge(["floppy", "cd", "ide", "pxe", "scsi"], ["pxe"]));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Contains("four distinct devices", ex.Message, StringComparison.Ordinal);
        Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => BootDevices.Merge(["floppy", "cd", "ide"], ["pxe"])));
        // Five entries of which four are distinct: the count is wrong although the distinct count is right.
        Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => BootDevices.Merge(["floppy", "cd", "ide", "pxe", "pxe"], ["scsi"])));
    }

    [Fact]
    public void ANetworkBootProtocolOnAGenerationOneVmIsRefusedByTheCoreBeforeTheBackendIsAskedToChangeAnything()
    {
        var (backend, vm) = Host(1);
        var spy = new Spy(backend);

        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(Provision(), spy, vm, new VmPatch(NetworkBootProtocol: "ipv6"))));
        Assert.Empty(spy.Patches);
    }

    [Fact]
    public void AGenerationTheHostDoesNotReportIsNotARefusalOfTheProtocol()
    {
        var (backend, vm) = Host(2);
        var spy = new Spy(backend, reportGeneration: 0);

        var after = ConfigOperations.ModifyVm(Provision(), spy, vm, new VmPatch(NetworkBootProtocol: "ipv6"));

        Assert.Equal("ipv6", after.NetworkBootProtocol);
        Assert.Single(spy.Patches);
    }

    [Fact]
    public void AGenerationTheHostDoesNotReportIsNotARefusalOfTheBootOrderEither()
    {
        var (backend, vm) = Host(1);
        var spy = new Spy(backend, reportGeneration: 0);

        var after = ConfigOperations.ModifyVm(Provision(), spy, vm, new VmPatch(BootOrder: ["pxe"]));

        Assert.Equal(["pxe", "floppy", "cd", "ide"], backend.GetVmSettings(vm).BootOrder);
        Assert.Equal(["pxe", "floppy", "cd", "ide"], after.BootOrder);
    }

    [Fact]
    public void ABadBootOrderIsRefusedAsBadBeforeTheVmIsReadWhateverItsStateAndGeneration()
    {
        var (backend, vm) = Host(1);
        backend.SetPower(vm, PowerAction.Start);
        var spy = new Spy(backend);
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(Provision(), spy, vm, new VmPatch(BootOrder: ["pxe", "network"]))));
        Assert.Equal(0, spy.Gets);

        var (gen2, vm2) = Host(2);
        var spy2 = new Spy(gen2);
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ConfigOperations.ModifyVm(Provision(), spy2, vm2, new VmPatch(BootOrder: ["bogus"]))));
        Assert.Equal(0, spy2.Gets);
    }

    [Fact]
    public void TheInMemoryBackendRefusesABootOrderOrProtocolOnAVmThatIsNotOff()
    {
        var (gen1, vm1) = Host(1);
        gen1.SetPower(vm1, PowerAction.Start);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => gen1.ModifyVm(vm1, new VmPatch(BootOrder: ["pxe", "floppy", "cd", "ide"]))));

        var (gen2, vm2) = Host(2);
        gen2.SetPower(vm2, PowerAction.Start);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => gen2.ModifyVm(vm2, new VmPatch(NetworkBootProtocol: "ipv6"))));
    }

    [Fact]
    public void TheInMemoryBackendTakesOnlyAWholeOrderOfKnownDevices()
    {
        var (backend, vm) = Host(1);
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => backend.ModifyVm(vm, new VmPatch(BootOrder: ["pxe", "floppy", "cd"]))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => backend.ModifyVm(vm, new VmPatch(BootOrder: ["pxe", "floppy", "cd", "ide", "pxe"]))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => backend.ModifyVm(vm, new VmPatch(BootOrder: ["pxe", "floppy", "cd", "bogus"]))));
        Assert.Equal(["floppy", "cd", "ide", "pxe"], backend.GetVmSettings(vm).BootOrder);
    }

    [Fact]
    public void AnImportedVmPrefersIpv4()
    {
        var backend = new InMemoryBackend([]);
        var vm = backend.RealizeImport(backend.PlanImport(new ImportRequest("imported.vmcx")).PlanId);
        Assert.Equal("ipv4", backend.GetVmSettings(vm.Id).NetworkBootProtocol);
    }

    [Fact]
    public void ABootOrderWithADeviceNamedTwiceAmongFiveIsNotFourDistinctDevices()
    {
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => WmiBackend.BootOrderCodes(["floppy", "cd", "ide", "pxe", "pxe"])));
        var ex = Assert.Throws<HyperWardException>(() => WmiBackend.BootOrderCodes(["floppy", "cd", "ide"]));
        Assert.Contains("four distinct devices", ex.Message, StringComparison.Ordinal);
        var unknown = Assert.Throws<HyperWardException>(() => WmiBackend.BootOrderCodes(["floppy", "cd", "ide", "bogus"]));
        Assert.Contains("Unknown boot device 'bogus'", unknown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheFirmwareInstanceKeepsAnEmptyListApartFromNoListAndTheInstanceIdAsGiven()
    {
        var empty = WmiBackend.FirmwareXml("id", null, []);
        Assert.Contains("<PROPERTY.ARRAY NAME=\"BootOrder\" TYPE=\"uint16\"><VALUE.ARRAY></VALUE.ARRAY></PROPERTY.ARRAY>", empty, StringComparison.Ordinal);
        Assert.DoesNotContain("BootOrder", WmiBackend.FirmwareXml("id", 4096, null), StringComparison.Ordinal);

        Assert.Contains("<VALUE> Microsoft:abc </VALUE>", WmiBackend.FirmwareXml(" Microsoft:abc ", null, null), StringComparison.Ordinal);
    }
}

/// <summary>Eighth sweep: the adapter kind words, the kind read-back and the kind the core hands the backend.</summary>
public sealed class Sweep8NetworkTests
{
    private static CimInstance Setting(string cls) => new(cls, new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["InstanceID"] = "p" });

    private sealed class Spy(InMemoryBackend inner) : ForwardingBackend(inner)
    {
        public List<AddNicRequest> Requests { get; } = [];

        public override NicInfo AddNic(Guid vmId, AddNicRequest request)
        {
            Requests.Add(request);
            return base.AddNic(vmId, request);
        }
    }

    [Fact]
    public void AClassThatIsNotAKindIsTheSyntheticClass()
    {
        Assert.Equal(NetworkLogic.SyntheticPortClass, NetworkLogic.PortClassOf("bogus"));
        Assert.Equal(NetworkLogic.SyntheticPortClass, NetworkLogic.PortClassOf(""));
        Assert.Equal(NetworkLogic.EmulatedPortClass, NetworkLogic.PortClassOf("legacy"));
    }

    [Fact]
    public void TheReadBackRefusalNamesTheClassItFoundTheKindOfItAndTheClassItWanted()
    {
        var ex = Assert.Throws<HyperWardException>(() => NetworkLogic.RequireKind(Setting(NetworkLogic.SyntheticPortClass), NicKinds.Legacy));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Equal(
            "Read-back after adding a legacy adapter found a Msvm_SyntheticEthernetPortSettingData setting (synthetic), where Msvm_EmulatedEthernetPortSettingData was expected.",
            ex.Message);
        NetworkLogic.RequireKind(Setting(NetworkLogic.EmulatedPortClass), NicKinds.Legacy);
    }

    [Fact]
    public void TheKindRefusalsSayWhichKindsThereAreAndWhatIsWrongWithTheGeneration()
    {
        var bad = Assert.Throws<HyperWardException>(() => NicKinds.Normalize("bogus"));
        Assert.Equal("An adapter kind is one of synthetic, legacy.", bad.Message);
        Assert.Equal(["synthetic", "legacy"], NicKinds.All);

        var gen2 = Assert.Throws<HyperWardException>(() => NicKinds.RequireSupported(NicKinds.Legacy, 2));
        Assert.Contains("generation 2 VM has no legacy adapter", gen2.Message, StringComparison.Ordinal);
        var unknown = Assert.Throws<HyperWardException>(() => NicKinds.RequireSupported(NicKinds.Legacy, 0));
        Assert.Contains("generation is not known", unknown.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("generation 2", unknown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCoreHandsTheBackendTheNormalizedKindAndNeverAMixedCaseOrMissingOne()
    {
        var vm = new VmInfo(Guid.NewGuid(), "k", VmState.Off, 1, 0, 0);
        var spy = new Spy(new InMemoryBackend([vm]));
        var policy = Policy.Parse("read,provision", null, null);

        NetworkOperations.AddNic(policy, spy, vm.Id, new AddNicRequest(AdapterKind: "Legacy"));
        NetworkOperations.AddNic(policy, spy, vm.Id, new AddNicRequest());

        Assert.Equal(["legacy", "synthetic"], spy.Requests.Select(r => r.AdapterKind));
    }
}

/// <summary>Eighth sweep: the opt-in WMI key protector route (switch, return values, the sequence and its rollback).</summary>
public sealed class Sweep8TpmTests
{
    private sealed class Hgs : IHgsClient
    {
        public byte[]? Blob = [1, 2, 3];
        public bool Exists = true;
        public bool GuardianExists(string name) => Exists;
        public void CreateGuardian(string name) => Exists = true;
        public byte[] NewKeyProtector(string guardianName) => Blob!;
    }

    private sealed class Host : ITpmSecurityHost
    {
        public int? Length;
        public bool? Enabled;
        public bool KeyProtectorSticks = true;
        public ErrorCode? EnableFailure;
        public byte[]? SeenByReference;
        public List<string> Calls { get; } = [];

        public int? KeyProtectorLength() => Length;

        public void SetKeyProtector(byte[] keyProtector)
        {
            Calls.Add("setkp");
            SeenByReference = keyProtector;
            if (KeyProtectorSticks)
            {
                Length = keyProtector.Length;
            }
        }

        public void SetTpmEnabled(bool enabled)
        {
            Calls.Add("tpm:" + enabled);
            if (enabled && EnableFailure is { } failure)
            {
                throw new HyperWardException(failure, "enable refused");
            }

            Enabled = enabled;
        }

        public bool? ReadTpmEnabled() => Enabled;
    }

    [Fact]
    public void TheSwitchIsNamedAsDocumentedAndItsRefusalSaysWhatItTakes()
    {
        Assert.Equal("HYPERWARD_TPM_KEY_PROTECTOR", TpmLogic.SwitchVariable);
        var ex = Assert.Throws<HyperWardException>(() => TpmLogic.ParseMode("nope"));
        Assert.Equal(ErrorCode.InvalidArgument, ex.Code);
        Assert.Equal("HYPERWARD_TPM_KEY_PROTECTOR is 'wmi' or 'powershell'; leave it unset for the default.", ex.Message);
    }

    [Theory]
    [InlineData("wmi")]
    [InlineData("WMI")]
    [InlineData("  wmi ")]
    public void TheWmiWordIsTakenInAnyCaseAndTrimmed(string text) => Assert.Equal(TpmKeyProtectorMode.Wmi, TpmLogic.ParseMode(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("powershell")]
    [InlineData("PowerShell")]
    [InlineData(" powershell ")]
    public void NothingOrPowerShellIsTheCmdlet(string? text) => Assert.Equal(TpmKeyProtectorMode.PowerShell, TpmLogic.ParseMode(text));

    [Fact]
    public void AReturnValueOfAKindThatCannotBeReadIsAFailureNamingWhatWasAttempted()
    {
        var ex = Assert.Throws<HyperWardException>(() => TpmLogic.RequireSuccess(new object(), "Making the thing"));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Equal("Making the thing: the host returned no usable return value.", ex.Message);
        Assert.Equal("Making the thing: the host returned no usable return value.", Assert.Throws<HyperWardException>(() => TpmLogic.RequireSuccess(null, "Making the thing")).Message);
        Assert.Equal("Making the thing failed with return value 4096.", Assert.Throws<HyperWardException>(() => TpmLogic.RequireSuccess(4096u, "Making the thing")).Message);
        Assert.Equal("Making the thing failed with return value 1.", Assert.Throws<HyperWardException>(() => TpmLogic.RequireSuccess(1u, "Making the thing")).Message);
        TpmLogic.RequireSuccess(0u, "Making the thing");
    }

    [Fact]
    public void AKeyProtectorOfLengthZeroIsNoKeyProtectorAndOneOfLengthOneIsOne()
    {
        var empty = new Host { Length = 0 };
        TpmLogic.EnableTpm(new Hgs(), empty);
        Assert.Contains("setkp", empty.Calls);

        var one = new Host { Length = 1 };
        TpmLogic.EnableTpm(new Hgs(), one);
        Assert.DoesNotContain("setkp", one.Calls);
        Assert.Equal(["tpm:True"], one.Calls);
    }

    [Fact]
    public void AOneByteKeyProtectorFromTheServiceIsApplied()
    {
        var host = new Host();
        var hgs = new Hgs { Blob = [0x7f] };
        TpmLogic.EnableTpm(hgs, host);
        Assert.Equal(["setkp", "tpm:True"], host.Calls);
        Assert.Equal(1, host.Length);
        Assert.Equal(0, hgs.Blob[0]);
    }

    [Fact]
    public void AKeyProtectorThatTheHostReportsAsEmptyAfterwardsIsAFailureAndRollsTheTpmBack()
    {
        var host = new Host { Length = 0, KeyProtectorSticks = false };
        var ex = Assert.Throws<HyperWardException>(() => TpmLogic.EnableTpm(new Hgs(), host));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Contains("reports no key protector", ex.Message, StringComparison.Ordinal);
        Assert.Equal(["setkp", "tpm:True", "tpm:False"], host.Calls);
    }

    [Fact]
    public void TheCodeOfTheFailureThatCausedTheRollbackIsKept()
    {
        var host = new Host { Length = 5, EnableFailure = ErrorCode.InvalidState };
        var ex = Assert.Throws<HyperWardException>(() => TpmLogic.EnableTpm(new Hgs(), host));
        Assert.Equal(ErrorCode.InvalidState, ex.Code);
        Assert.StartsWith("enable refused ", ex.Message, StringComparison.Ordinal);
        Assert.Contains("The TPM was turned off again.", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("key protector that was applied", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheVeryArrayTheHostWasGivenIsTheOneThatIsZeroed()
    {
        var hgs = new Hgs { Blob = [9, 8, 7, 6] };
        var host = new Host();
        TpmLogic.EnableTpm(hgs, host);
        Assert.Same(hgs.Blob, host.SeenByReference);
        Assert.All(host.SeenByReference!, b => Assert.Equal(0, b));
    }

    [Fact]
    public void TheRawDataRefusalSaysTheKeyProtectorServiceReturnedNone()
    {
        var output = new CimInstance("__PARAMETERS", new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["ReturnValue"] = 0u });
        var ex = Assert.Throws<HyperWardException>(() => HgsWmi.RawDataOf(output));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Equal("The host's key protector service returned no RawData, so the TPM was not changed.", ex.Message);
    }
}

/// <summary>Eighth sweep: the decoding of an indication and the opt-in event source switch.</summary>
public sealed class Sweep8EventTests
{
    private static readonly Guid VmId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static CimInstance Props(string cls, params (string Key, object? Value)[] values) =>
        new(cls, values.ToDictionary(v => v.Key, v => v.Value, StringComparer.OrdinalIgnoreCase));

    private static CimInstance Target(string cls = "Msvm_ComputerSystem", string caption = "Virtual Machine", object? state = null) =>
        Props(cls, ("Name", VmId.ToString()), ("ElementName", "web"), ("EnabledState", state ?? (ushort)2), ("Caption", caption));

    private static CimInstance Event(string cls, CimInstance? target) => Props(cls, ("TargetInstance", target));

    private sealed class NotConvertible : IConvertible
    {
        public TypeCode GetTypeCode() => TypeCode.Object;
        public bool ToBoolean(IFormatProvider? provider) => throw new NotSupportedException();
        public byte ToByte(IFormatProvider? provider) => throw new NotSupportedException();
        public char ToChar(IFormatProvider? provider) => throw new NotSupportedException();
        public DateTime ToDateTime(IFormatProvider? provider) => throw new NotSupportedException();
        public decimal ToDecimal(IFormatProvider? provider) => throw new NotSupportedException();
        public double ToDouble(IFormatProvider? provider) => throw new NotSupportedException();
        public short ToInt16(IFormatProvider? provider) => throw new NotSupportedException();
        public int ToInt32(IFormatProvider? provider) => throw new NotSupportedException();
        public long ToInt64(IFormatProvider? provider) => throw new NotSupportedException();
        public sbyte ToSByte(IFormatProvider? provider) => throw new NotSupportedException();
        public float ToSingle(IFormatProvider? provider) => throw new NotSupportedException();
        public string ToString(IFormatProvider? provider) => "x";
        public object ToType(Type conversionType, IFormatProvider? provider) => throw new NotSupportedException();
        public ushort ToUInt16(IFormatProvider? provider) => throw new NotSupportedException();
        public uint ToUInt32(IFormatProvider? provider) => throw new NotSupportedException();
        public ulong ToUInt64(IFormatProvider? provider) => throw new NotSupportedException();
    }

    private sealed class Subscribe
    {
        public Action<CimInstance>? Indicate { get; private set; }

        public IDisposable? Handle { get; set; }

        public int Opens { get; private set; }

        public IDisposable Open(Action<CimInstance> onIndication, Action<Exception> onError)
        {
            Opens++;
            Indicate = onIndication;
            return Handle ?? new Nothing();
        }

        private sealed class Nothing : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    [Fact]
    public void TheEventClassTheTargetClassAndTheHostCaptionAreMatchedInAnyCase()
    {
        Assert.Equal(new VmIndication(VmId, null), VmIndicationMapper.Map(Event("__instancedeletionevent", Target())));
        Assert.NotNull(VmIndicationMapper.Map(Event("__INSTANCECREATIONEVENT", Target()))!.Value.Vm);
        Assert.NotNull(VmIndicationMapper.Map(Event("__instancemodificationevent", Target()))!.Value.Vm);
        Assert.NotNull(VmIndicationMapper.Map(Event(VmIndicationMapper.Modification, Target("MSVM_COMPUTERSYSTEM")))!.Value.Vm);
        Assert.Null(VmIndicationMapper.Map(Event(VmIndicationMapper.Modification, Target(caption: "hosting computer system"))));
        Assert.Null(VmIndicationMapper.Map(Event(VmIndicationMapper.Deletion, Target(caption: "HOSTING COMPUTER SYSTEM"))));
    }

    [Fact]
    public void AStateThatCannotBeConvertedIsIgnoredNotRaised()
    {
        Assert.Null(VmIndicationMapper.Map(Event(VmIndicationMapper.Modification, Target(state: new object()))));
        Assert.Null(VmIndicationMapper.Map(Event(VmIndicationMapper.Modification, Target(state: 70000))));
        Assert.Null(VmIndicationMapper.Map(Event(VmIndicationMapper.Modification, Target(state: "x"))));
    }

    [Fact]
    public void TheNamesOfTheEventClassesAreWmisAndTheQueriesAreInTheOrderModificationCreationDeletion()
    {
        Assert.Equal("__InstanceCreationEvent", VmIndicationMapper.Creation);
        Assert.Equal("__InstanceModificationEvent", VmIndicationMapper.Modification);
        Assert.Equal("__InstanceDeletionEvent", VmIndicationMapper.Deletion);
        Assert.Equal("Hosting Computer System", VmIndicationMapper.HostCaption);
        Assert.Equal(
            [
                "SELECT * FROM __InstanceModificationEvent WITHIN 2 WHERE TargetInstance ISA 'Msvm_ComputerSystem'",
                "SELECT * FROM __InstanceCreationEvent WITHIN 2 WHERE TargetInstance ISA 'Msvm_ComputerSystem'",
                "SELECT * FROM __InstanceDeletionEvent WITHIN 2 WHERE TargetInstance ISA 'Msvm_ComputerSystem'",
            ],
            WmiVmEvents.Queries);
    }

    [Fact]
    public void TheSwitchVariableIsNamedAsDocumented() => Assert.Equal("HYPERWARD_VM_EVENTS", WmiVmEventSource.SwitchVariable);

    [Fact]
    public void ABlankValueSaysNothingAndAnUnknownOneIsReportedTrimmed()
    {
        var said = new List<string>();
        Assert.Null(WmiVmEventSource.FromEnvironment(_ => "   ", said.Add));
        Assert.Empty(said);

        Assert.Null(WmiVmEventSource.FromEnvironment(_ => "  fast ", said.Add));
        Assert.Equal(["fast"], said);
    }

    [Fact]
    public void TheSourceTheSwitchMakesOpensWithTheSeamItWasGiven()
    {
        var subscribe = new Subscribe();
        using var source = WmiVmEventSource.FromEnvironment(_ => "wmi", null, subscribe.Open)!;
        source.Start(_ => { }, _ => { });
        Assert.Equal(1, subscribe.Opens);
    }

    [Fact]
    public void AnExceptionOfAnyKindWhileDecodingAnIndicationIsSwallowedAndNothingIsReported()
    {
        var subscribe = new Subscribe();
        using var source = new WmiVmEventSource(subscribe.Open);
        var seen = new List<VmChange>();
        source.Start(seen.Add, _ => { });

        subscribe.Indicate!(Event(VmIndicationMapper.Modification, Target(state: new NotConvertible())));

        Assert.Empty(seen);
    }

    private sealed class ThrowingHandle : IDisposable
    {
        public void Dispose() => throw new NotSupportedException("sweep8-handle-marker");
    }

    [Fact]
    public void AHandleThatThrowsWhenItIsDisposedLeavesNoUnobservedTaskException()
    {
        var unobserved = new List<string>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e) => unobserved.Add(e.Exception.ToString());
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            var subscribe = new Subscribe { Handle = new ThrowingHandle() };
            var source = new WmiVmEventSource(subscribe.Open);
            source.Start(_ => { }, _ => { });
            source.Stop();
            Thread.Sleep(300);
            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        Assert.DoesNotContain(unobserved, text => text.Contains("sweep8-handle-marker", StringComparison.Ordinal));
    }
}
