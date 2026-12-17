using HyperWard.Gui.ViewModels;
using Xunit;

namespace HyperWard.Gui.Tests;

public sealed class TextScaleTests
{
    [Theory]
    [InlineData(100, 1.0)]
    [InlineData(150, 1.5)]
    [InlineData(225, 2.25)]
    [InlineData(50, 1.0)]
    [InlineData(400, 2.25)]
    public void APercentBecomesAFactorWithinWhatWindowsOffers(int percent, double factor) =>
        Assert.Equal(factor, TextScale.Factor((int?)percent));

    [Fact]
    public void NoSettingIsNoScaling() => Assert.Equal(1.0, TextScale.Factor((int?)null));

    [Theory]
    [InlineData(null)]
    [InlineData("200")]
    [InlineData(200L)]
    public void ARegistryValueThatIsNotADwordIsIgnored(object? value) => Assert.Equal(1.0, TextScale.Factor(value));

    [Fact]
    public void ADwordRegistryValueIsUsed() => Assert.Equal(2.0, TextScale.Factor((object)200));

    [Fact]
    public void AWindowGrowsByTheFactor() => Assert.Equal(960, TextScale.Fit(480, 2.0, 1920));

    [Fact]
    public void AWindowStopsAtTheRoomThereIs() => Assert.Equal(1000, TextScale.Fit(740, 2.0, 1000));

    [Fact]
    public void AWindowIsNeverMadeSmallerThanItWas() => Assert.Equal(1180, TextScale.Fit(1180, 2.0, 1000));

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(0)]
    public void ASizeThatIsNotSetStaysAsItIs(double size) => Assert.Equal(size, TextScale.Fit(size, 2.0, 1000));
}
