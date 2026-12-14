using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Adversarial review of the inspector's settings handling: a setting that is present but unusable must be refused, never thrown.</summary>
public sealed class CliVhdInspectorReviewTests
{
    [Theory]
    [InlineData(@"C:\a:b\vhdkit-cli.exe")]
    [InlineData(@"C:\a|b\vhdkit-cli.exe")]
    [InlineData(@"C:\a<b>\vhdkit-cli.exe")]
    [InlineData(@"C:\nul")]
    [InlineData(@"C:\con\vhdkit-cli.exe")]
    [InlineData(@"\\?\C:\Windows\System32\cmd.exe")]
    [InlineData(@"\\.\pipe\x")]
    [InlineData(@"C:\Windows\System32\")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData("C:\\Windows\\System32\\cmd.exe\u200b")]
    public void AnUnusableExecutableSettingBecomesAnInspectorThatRefusesEveryDiskAndNeverThrows(string setting)
    {
        var inspector = CliVhdInspector.FromSettings(setting);
        var ex = Assert.ThrowsAny<Exception>(() => inspector.Inspect(@"C:\disks\a.vhdx"));
        Assert.True(ex is HyperWardException or VhdFormatException, ex.GetType().Name);
    }
}
