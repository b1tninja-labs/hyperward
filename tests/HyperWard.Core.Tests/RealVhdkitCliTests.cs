using HyperWard.Core;
using Xunit;
using Xunit.Abstractions;

namespace HyperWard.Core.Tests;

/// <summary>
/// The real vhdkit-cli, not the stub. These run only when HYPERWARD_VHDKIT_CLI names the built binary and
/// HYPERWARD_VHDKIT_IMAGES names a directory holding dynamic.vhdx, child-inside.vhdx and child-outside.vhdx (images made by
/// vhdkit's own test builder, not by Hyper-V: no real VHDX has confirmed the GUID byte order). Without the variables each test
/// writes why it did nothing and returns, so a default run stays green and says so.
/// </summary>
public sealed class RealVhdkitCliTests(ITestOutputHelper output)
{
    private static readonly string? Exe = Environment.GetEnvironmentVariable("HYPERWARD_VHDKIT_CLI");
    private static readonly string? Images = Environment.GetEnvironmentVariable("HYPERWARD_VHDKIT_IMAGES");

    private bool Skip()
    {
        if (string.IsNullOrEmpty(Exe) || string.IsNullOrEmpty(Images) || !File.Exists(Exe) || !Directory.Exists(Images))
        {
            output.WriteLine("SKIPPED: set HYPERWARD_VHDKIT_CLI and HYPERWARD_VHDKIT_IMAGES to run against the real vhdkit-cli.");
            return true;
        }

        return false;
    }

    private CliVhdInspector Inspector() => new(Exe!, new CliVhdInspectorOptions { RequireProtectedLocation = false });

    private string Image(string name) => Path.Combine(Images!, name);

    [Fact]
    public void ADynamicImageIsReadWithItsSizesAndIdentity()
    {
        if (Skip())
        {
            return;
        }

        var info = Inspector().Inspect(Image("dynamic.vhdx"));
        Assert.True(info.Valid);
        Assert.Equal(VhdType.Dynamic, info.Type);
        Assert.Equal(8L * 1024 * 1024, info.VirtualSizeBytes);
        Assert.Empty(info.ParentPaths);
        Assert.Equal("a1a1a1a1-a1a1-a1a1-a1a1-a1a1a1a1a1a1:a2a2a2a2-a2a2-a2a2-a2a2-a2a2a2a2a2a2:d3d3d3d3-d3d3-d3d3-d3d3-d3d3d3d3d3d3", info.Identity);
    }

    [Fact]
    public void ADifferencingImageListsEveryParentPath()
    {
        if (Skip())
        {
            return;
        }

        var inside = Inspector().Inspect(Image("child-inside.vhdx"));
        Assert.Equal(VhdType.Differencing, inside.Type);
        Assert.Equal([@".\dynamic.vhdx"], inside.ParentPaths);

        var outside = Inspector().Inspect(Image("child-outside.vhdx"));
        Assert.Equal(VhdType.Differencing, outside.Type);
        Assert.Equal([@".\dynamic.vhdx", @"C:\hw-outside-the-roots\secret-base.vhdx"], outside.ParentPaths);
    }

    [Fact]
    public void AGarbageFileIsAFormatErrorNotACrash()
    {
        if (Skip())
        {
            return;
        }

        var garbage = Path.Combine(Path.GetTempPath(), "hw-real-garbage-" + Guid.NewGuid().ToString("N") + ".vhdx");
        File.WriteAllText(garbage, "this is not a virtual disk");
        try
        {
            Assert.Throws<VhdFormatException>(() => Inspector().Inspect(garbage));
        }
        finally
        {
            File.Delete(garbage);
        }
    }

    [Fact]
    public void ARealAttachAcceptsAParentInsideTheRootsAndRefusesOneOutside()
    {
        if (Skip())
        {
            return;
        }

        var policy = Policy.Parse("read,provision", null, paths: Images);
        var backend = new InMemoryBackend([]);
        var vm = backend.CreateVm(new CreateVmRequest("real-cli")).Id;
        var inspector = Inspector();

        var attached = DiskOperations.Attach(policy, backend, vm, new AttachDiskRequest(Image("child-inside.vhdx")), inspector);
        Assert.Equal(Image("child-inside.vhdx"), attached.Path, ignoreCase: true);

        var other = backend.CreateVm(new CreateVmRequest("real-cli-2")).Id;
        var refusal = Assert.Throws<HyperWardException>(
            () => DiskOperations.Attach(policy, backend, other, new AttachDiskRequest(Image("child-outside.vhdx")), inspector));
        Assert.Equal(ErrorCode.PolicyDenied, refusal.Code);
        Assert.Contains("hw-outside-the-roots", refusal.Message);
        Assert.Empty(backend.ListDisks(other));
    }

    [Fact]
    public void TheDefaultLocationScreenSaysWhetherThisBinaryMayBeUsedHere()
    {
        if (Skip())
        {
            return;
        }

        // Informational: a binary in a folder ordinary users can write to is refused unless the test switch is on.
        var refused = Record.Exception(() => new CliVhdInspector(Exe!));
        output.WriteLine(refused is null
            ? $"The location screen ACCEPTS {Exe}."
            : $"The location screen REFUSES {Exe}: {refused.Message}");
    }
}
