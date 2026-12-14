using System.Text.Json;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

public sealed class TransferTests : IDisposable
{
    private readonly string _base = TestTemp.NewPath("hw-transfer");
    private readonly string _root;
    private readonly string _exports;

    public TransferTests()
    {
        _root = Path.Combine(_base, "attach");
        _exports = Path.Combine(_base, "exports");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_exports);
    }

    public void Dispose() => TestTemp.Delete(_base);

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    private Policy Provision(string? vms = null, string? limits = null) =>
        Policy.Parse("read,provision", vms, limits, paths: _root, exportPaths: _exports);

    private string Make(string name, string text = "<x/>")
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, text);
        return path;
    }

    private (InMemoryBackend Backend, Guid Vm) Host(VmState state = VmState.Off)
    {
        var backend = new InMemoryBackend([]);
        var vm = backend.CreateVm(new CreateVmRequest("src"));
        if (state != VmState.Off)
        {
            backend.SetPower(vm.Id, PowerAction.Start);
            if (state == VmState.Saved)
            {
                backend.SetPower(vm.Id, PowerAction.Save);
            }
        }

        return (backend, vm.Id);
    }

    [Fact]
    public void AnOffOrSavedVmExportsToANewDirectoryInsideTheRoots()
    {
        var (backend, vm) = Host();
        var target = Path.Combine(_exports, "out1");
        var info = TransferOperations.Export(Provision(), backend, vm, new ExportRequest(target));
        Assert.Equal(target, info.Directory);
        Assert.True(info.CopiedStorage);
        Assert.False(info.IncludedCheckpoints);

        var (saved, savedVm) = Host(VmState.Saved);
        Assert.False(TransferOperations.Export(Provision(), saved, savedVm, new ExportRequest(Path.Combine(_exports, "out2"), CopyStorage: false)).CopiedStorage);
    }

    [Fact]
    public void ARunningVmCannotBeExported()
    {
        var (backend, vm) = Host(VmState.Running);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => TransferOperations.Export(Provision(), backend, vm, new ExportRequest(Path.Combine(_exports, "out")))));
    }

    [Fact]
    public void ExportRefusesTheWrongTierScopeDirectoryAndAnExistingTarget()
    {
        var (backend, vm) = Host();
        var other = backend.CreateVm(new CreateVmRequest("other"));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Export(Policy.ReadOnly, backend, vm, new ExportRequest(Path.Combine(_exports, "a")))));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Export(Provision(vms: vm.ToString()), backend, other.Id, new ExportRequest(Path.Combine(_exports, "a")))));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Export(Provision(), backend, vm, new ExportRequest(@"C:\Windows\hw-out"))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => TransferOperations.Export(Provision(), backend, vm, new ExportRequest(@"..\x"))));
        Directory.CreateDirectory(Path.Combine(_exports, "taken"));
        Assert.Equal(ErrorCode.AlreadyExists, CodeOf(() => TransferOperations.Export(Provision(), backend, vm, new ExportRequest(Path.Combine(_exports, "taken")))));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Export(Policy.Parse("read,provision", null, null, paths: null), backend, vm, new ExportRequest(Path.Combine(_exports, "b")))));
    }

    [Fact]
    public void AnImportMakesANewVmWithANewIdentity()
    {
        var (backend, vm) = Host();
        backend.PlannedStoragePaths = [Path.Combine(_root, "disk.vhdx")];
        backend.PlannedMemoryMb = 2048;
        backend.PlannedProcessors = 2;
        var created = TransferOperations.Import(Provision(), backend, new ImportRequest(Make("def.xml")));
        Assert.NotEqual(vm, created.Id);
        Assert.Equal("def", created.Name);
        Assert.Equal(0, backend.PendingPlans);
        Assert.Equal(2, backend.ListVms().Count);
    }

    [Fact]
    public void AnImportWhoseDefinitionPointsOutsideTheRootsIsDestroyedNotRealized()
    {
        var (backend, _) = Host();
        backend.PlannedStoragePaths = [Path.Combine(_root, "ok.vhdx"), @"C:\Windows\secret.vhdx"];
        backend.PlannedMemoryMb = 2048;
        backend.PlannedProcessors = 2;
        var ex = Assert.Throws<HyperWardException>(() => TransferOperations.Import(Provision(), backend, new ImportRequest(Make("def.xml"))));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("secret.vhdx", ex.Message);
        Assert.Equal(0, backend.PendingPlans);
        Assert.Single(backend.ListVms());
    }

    [Fact]
    public void AnImportNeedsProvisionNoVmScopeAndAnInsideExistingDefinition()
    {
        var (backend, vm) = Host();
        var def = Make("def.xml");
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Import(Policy.ReadOnly, backend, new ImportRequest(def))));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Import(Provision(vms: vm.ToString()), backend, new ImportRequest(def))));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Import(Provision(), backend, new ImportRequest(@"C:\Windows\win.xml"))));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => TransferOperations.Import(Provision(), backend, new ImportRequest(Make("def.txt")))));
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => TransferOperations.Import(Provision(), backend, new ImportRequest(Path.Combine(_root, "missing.xml")))));
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => TransferOperations.Import(Provision(), backend, new ImportRequest(def, Path.Combine(_root, "nosnap")))));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Import(Provision(), backend, new ImportRequest(def, @"C:\Windows"))));
        Assert.Equal(0, backend.PendingPlans);
    }

    [Fact]
    public void AnImportHonoursTheVmCountLimit()
    {
        var (backend, _) = Host();
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Import(Provision(limits: "vms=1"), backend, new ImportRequest(Make("def.xml")))));
        Assert.Equal(0, backend.PendingPlans);
    }

    [Fact]
    public void RequestsAreStrictSoThereIsNoWayToKeepTheOldIdentity()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"definition_path":"C:\\x.xml","generate_new_system_identifier":false}""", HyperWardJsonContext.Default.ImportRequest));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("""{"directory":"C:\\x","copy_runtime_information":true}""", HyperWardJsonContext.Default.ExportRequest));
        var ok = JsonSerializer.Deserialize("""{"directory":"C:\\x"}""", HyperWardJsonContext.Default.ExportRequest)!;
        Assert.True(ok.CopyStorage);
        Assert.False(ok.IncludeCheckpoints);
    }

    [Fact]
    public void ExportNeedsExportRootsAndAttachRootsAreNotExportRoots()
    {
        var (backend, vm) = Host();
        var noExport = Policy.Parse("read,provision", null, null, paths: _root);
        var ex = Assert.Throws<HyperWardException>(() => TransferOperations.Export(noExport, backend, vm, new ExportRequest(Path.Combine(_exports, "x"))));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("HYPERWARD_POLICY_EXPORT_PATHS", ex.Message);

        // An attach root is not an export root, even though it is an allowed directory for disks.
        var denied = Assert.Throws<HyperWardException>(() => TransferOperations.Export(Provision(), backend, vm, new ExportRequest(Path.Combine(_root, "x"))));
        Assert.Equal(ErrorCode.PolicyDenied, denied.Code);
        Assert.Contains("outside the allowed directories", denied.Message);

        // And an export root alone allows no attach.
        var onlyExport = Policy.Parse("read,provision", null, null, paths: null, exportPaths: _exports);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => onlyExport.Paths.RequireFile(Path.Combine(_exports, "a.vhdx"), ".vhdx", "t")));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.CreateVhd(onlyExport, backend, new CreateVhdRequest(Path.Combine(_exports, "a.vhdx"), 1), new InMemoryDiskOwnership())));
    }

    [Theory]
    [InlineData("equal")]
    [InlineData("inside")]
    [InlineData("contains")]
    public void ExportRootsThatOverlapAnAttachRootRefuseTheConfiguration(string shape)
    {
        var export = shape switch
        {
            "equal" => _root,
            "inside" => Path.Combine(_root, "sub"),
            _ => _base,
        };
        var ex = Assert.Throws<HyperWardException>(() => Policy.Parse("read,provision", null, null, paths: _root, exportPaths: export));
        Assert.Equal(ErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("HYPERWARD_POLICY_EXPORT_PATHS", ex.Message);
        Assert.Contains("HYPERWARD_POLICY_PATHS", ex.Message);
        Assert.Contains("attached back", ex.Message);

        // A sibling that merely shares a name prefix does not overlap.
        Directory.CreateDirectory(_root + "2");
        Policy.Parse("read,provision", null, null, paths: _root, exportPaths: _root + "2");
        Directory.Delete(_root + "2");
    }

    [Fact]
    public void ExportRootsThatReachAnAttachRootThroughAJunctionAreRefused()
    {
        var link = Path.Combine(_exports, "into-attach");
        var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{_root}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        made.WaitForExit();
        Assert.True(Directory.Exists(link), "the test could not create a junction");
        var ex = Assert.Throws<HyperWardException>(() => Policy.Parse("read,provision", null, null, paths: _root, exportPaths: link));
        Assert.Equal(ErrorCode.InvalidArgument, ex.Code);
        Directory.Delete(link);
    }

    [Fact]
    public void AnAgentCannotExportAFileAndThenAttachIt()
    {
        var (backend, vm) = Host();
        var policy = Provision();
        var target = Path.Combine(_exports, "out");
        TransferOperations.Export(policy, backend, vm, new ExportRequest(target));

        // The export put a disk there (the real backend copies storage); it is outside every attach root.
        Directory.CreateDirectory(target);
        var exported = Path.Combine(target, "disk.vhdx");
        File.WriteAllBytes(exported, [0]);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => DiskOperations.Attach(policy, backend, vm, new AttachDiskRequest(exported), ownership: new InMemoryDiskOwnership())));

        // Nor can a definition in the export root smuggle the disk in through an import: its storage must be in an attach root.
        backend.PlannedStoragePaths = [exported];
        backend.PlannedMemoryMb = 2048;
        backend.PlannedProcessors = 2;
        var definition = Path.Combine(target, "def.xml");
        File.WriteAllText(definition, "<x/>");
        var ex = Assert.Throws<HyperWardException>(() => TransferOperations.Import(policy, backend, new ImportRequest(definition)));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("outside the allowed directories", ex.Message);
        Assert.Equal(0, backend.PendingPlans);
    }

    [Fact]
    public void ImportReadsADefinitionFromAnExportRootOrAnAttachRootButNotFromElsewhere()
    {
        var (backend, _) = Host();
        backend.PlannedStoragePaths = [Path.Combine(_root, "disk.vhdx")];
        backend.PlannedMemoryMb = 2048;
        backend.PlannedProcessors = 2;
        var fromExport = Path.Combine(_exports, "e.xml");
        File.WriteAllText(fromExport, "<x/>");
        Assert.Equal("e", TransferOperations.Import(Provision(), backend, new ImportRequest(fromExport)).Name);
        Assert.Equal("def", TransferOperations.Import(Provision(), backend, new ImportRequest(Make("def.xml"))).Name);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Import(Provision(), backend, new ImportRequest(@"C:\Windows\win.xml"))));

        // With no export roots the attach roots still serve.
        var attachOnly = Policy.Parse("read,provision", null, null, paths: _root);
        Assert.Equal("def", TransferOperations.Import(attachOnly, backend, new ImportRequest(Make("def.xml"))).Name);
    }

    [Fact]
    public void NarrowKeepsTheExportRoots()
    {
        var narrowed = Provision().Narrow([Tier.Provision], null);
        Assert.Equal([_exports], narrowed.ExportPaths.Roots);
        Assert.Equal([_root], narrowed.Paths.Roots);
    }
}
