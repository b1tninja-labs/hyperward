using System.Text.Json;
using HyperWard.Core;
using HyperWard.Wmi;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>The definition file an export reports: the core model, what may be returned, and the file search of the WMI backend.</summary>
public sealed class ExportDefinitionPathTests : IDisposable
{
    private static readonly Guid Vm = new("0f8fad5b-d9cb-469f-a165-70867728950e");
    private readonly string _base = TestTemp.NewPath("hw-exportdef");
    private readonly string _attach;
    private readonly string _exports;

    public ExportDefinitionPathTests()
    {
        _attach = Path.Combine(_base, "attach");
        _exports = Path.Combine(_base, "exports");
        Directory.CreateDirectory(_attach);
        Directory.CreateDirectory(_exports);
    }

    public void Dispose() => TestTemp.Delete(_base);

    private Policy Provision() => Policy.Parse("read,provision", null, null, paths: _attach, exportPaths: _exports);

    private string Put(params string[] parts)
    {
        var path = Path.Combine([_exports, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        return path;
    }

    private string Out => Path.Combine(_exports, "out");

    [Fact]
    public void TheDefinitionNamedAfterTheVmIsFoundAndCheckpointFilesDoNotCount()
    {
        var definition = Put("out", "Virtual Machines", $"{Vm}.vmcx");
        Put("out", "Virtual Machines", $"{Vm}.vmrs");
        Put("out", "Snapshots", $"{Guid.NewGuid()}.vmcx");
        Put("out", "Virtual Hard Disks", "disk.vhdx");
        Assert.Equal(definition, WmiBackend.ExportedDefinition(Out, Vm));
    }

    [Fact]
    public void AFolderNamedForTheVmMaySitAboveTheDefinition()
    {
        var definition = Put("out", "web", "Virtual Machines", $"{Vm.ToString().ToUpperInvariant()}.VMCX");
        Assert.Equal(definition, WmiBackend.ExportedDefinition(Out, Vm));
    }

    [Fact]
    public void NothingIsReportedWhenThereIsNoDefinitionOrNoDirectory()
    {
        Assert.Null(WmiBackend.ExportedDefinition(Out, Vm));
        Put("out", "Virtual Machines", "readme.txt");
        Put("out", "Snapshots", $"{Vm}.vmcx");
        Put("out", $"{Vm}.vmcx");
        Assert.Null(WmiBackend.ExportedDefinition(Out, Vm));
    }

    [Fact]
    public void ADefinitionWithAnotherNameIsNotGuessed()
    {
        Put("out", "Virtual Machines", $"{Guid.NewGuid()}.vmcx");
        Assert.Null(WmiBackend.ExportedDefinition(Out, Vm));
    }

    [Fact]
    public void TwoDefinitionsAreAmbiguousEvenIfOneIsNamedAfterTheVm()
    {
        Put("out", "Virtual Machines", $"{Vm}.vmcx");
        Put("out", "other", "Virtual Machines", $"{Guid.NewGuid()}.vmcx");
        Assert.Null(WmiBackend.ExportedDefinition(Out, Vm));
    }

    [Fact]
    public void TheInMemoryBackendNamesAFileUnderTheExportAndItCanBeImported()
    {
        var backend = new InMemoryBackend([]) { PlannedMemoryMb = 1024, PlannedProcessors = 1 };
        var vm = backend.CreateVm(new CreateVmRequest("src"));
        var info = TransferOperations.Export(Provision(), backend, vm.Id, new ExportRequest(Out));
        Assert.Equal(Path.Combine(Out, "Virtual Machines", $"{vm.Id}.vmcx"), info.DefinitionPath);

        // The fake writes nothing, so the file is put there for the import.
        Directory.CreateDirectory(Path.GetDirectoryName(info.DefinitionPath!)!);
        File.WriteAllText(info.DefinitionPath!, "x");
        var imported = TransferOperations.Import(Provision(), backend, new ImportRequest(info.DefinitionPath!));
        Assert.NotEqual(vm.Id, imported.Id);
    }

    [Fact]
    public void ABackendThatCannotTellReportsNullAndTheExportStillSucceeds()
    {
        var backend = new InMemoryBackend([]) { ExportDefinitionUnknown = true };
        var vm = backend.CreateVm(new CreateVmRequest("src"));
        var info = TransferOperations.Export(Provision(), backend, vm.Id, new ExportRequest(Out));
        Assert.Null(info.DefinitionPath);
        Assert.Equal(Out, info.Directory);
    }

    public static TheoryData<string> NotReturnable() => new()
    {
        @"C:\Windows\System32\evil.vmcx",
        @"relative\x.vmcx",
        @"\\server\share\x.vmcx",
        "bad\u0001name",
        "OTHER-EXPORT",
        "DIRECTORY",
    };

    [Theory]
    [MemberData(nameof(NotReturnable))]
    public void APathThatIsNotInsideThisExportIsNotReturned(string reported)
    {
        var path = reported switch
        {
            "OTHER-EXPORT" => Path.Combine(_exports, "elsewhere", "x.vmcx"),
            "DIRECTORY" => Out,
            _ => reported,
        };
        var backend = new Reporting(new InMemoryBackend([]), path);
        var vm = backend.Inner.CreateVm(new CreateVmRequest("src"));
        Assert.Null(TransferOperations.Export(Provision(), backend, vm.Id, new ExportRequest(Out)).DefinitionPath);
    }

    [Fact]
    public void TheJsonMemberIsAddedAndNothingElseChanges()
    {
        var info = new ExportInfo(Vm, @"D:\e\out", true, false, @"D:\e\out\a.vmcx");
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(info, HyperWardJsonContext.Default.ExportInfo));
        Assert.Equal(
            ["vm_id", "directory", "copied_storage", "included_checkpoints", "definition_path"],
            json.RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(info.DefinitionPath, json.RootElement.GetProperty("definition_path").GetString());

        using var none = JsonDocument.Parse(JsonSerializer.Serialize(info with { DefinitionPath = null }, HyperWardJsonContext.Default.ExportInfo));
        Assert.Equal(JsonValueKind.Null, none.RootElement.GetProperty("definition_path").ValueKind);

        // A reply from before the member existed still reads.
        var old = JsonSerializer.Deserialize(
            $$"""{"vm_id":"{{Vm}}","directory":"D:\\e","copied_storage":true,"included_checkpoints":false}""",
            HyperWardJsonContext.Default.ExportInfo);
        Assert.Null(old!.DefinitionPath);
    }

    private sealed class Reporting(InMemoryBackend inner, string definition) : ForwardingBackend(inner)
    {
        public override ExportInfo ExportVm(Guid vmId, ExportRequest request) =>
            base.ExportVm(vmId, request) with { DefinitionPath = definition };
    }
}
