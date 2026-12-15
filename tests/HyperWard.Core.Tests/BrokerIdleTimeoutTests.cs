using HyperWard.Broker;
using HyperWard.Core;
using HyperWard.Guest;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>The broker config's <c>guest_idle_timeout_seconds</c>: how long an untouched guest session lives.</summary>
public sealed class BrokerIdleTimeoutTests
{
    private const string Callers = """
        "callers":[{"sid":"S-1-5-21-1-2-3-1001"}]
        """;

    private static BrokerConfig Parse(string value) => BrokerConfig.Parse($$"""{{{Callers}},"guest_idle_timeout_seconds":{{value}}}""");

    private static BrokerServer Server(BrokerConfig config) =>
        new("hw-idle-test-" + Guid.NewGuid().ToString("N"), new InMemoryBackend([]), config);

    [Fact]
    public void LeftOutItIsTheTablesFifteenMinutes()
    {
        var config = BrokerConfig.Parse($$"""{{{Callers}}}""");
        Assert.Equal(TimeSpan.FromMinutes(15), config.GuestIdleTimeout);
        Assert.Equal(GuestSessionTable.DefaultIdleTimeout, config.GuestIdleTimeout);
        Assert.Equal(GuestSessionTable.DefaultIdleTimeout, new BrokerConfig([]).GuestIdleTimeout);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(61)]
    [InlineData(900)]
    [InlineData(3599)]
    [InlineData(3600)]
    public void AValueFromOneMinuteToOneHourIsTaken(int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), Parse(seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)).GuestIdleTimeout);

    [Theory]
    [InlineData("59")]
    [InlineData("3601")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("2147483647")]
    [InlineData("2147483648")]
    [InlineData("90.5")]
    [InlineData("\"900\"")]
    [InlineData("true")]
    public void AnythingElseStopsTheBroker(string value) =>
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => Parse(value)).Code);

    [Fact]
    public void TheRefusalNamesTheKeyAndTheBounds()
    {
        var message = Assert.Throws<HyperWardException>(() => Parse("59")).Message;
        Assert.Contains("guest_idle_timeout_seconds", message, StringComparison.Ordinal);
        Assert.Contains("between 60 and 3600", message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACallerEntryCannotSetIt()
    {
        const string Json = """{"callers":[{"sid":"S-1-5-21-1-2-3-1001","guest_idle_timeout_seconds":3600}]}""";
        Assert.Equal(ErrorCode.InvalidArgument, Assert.Throws<HyperWardException>(() => BrokerConfig.Parse(Json)).Code);
    }

    [Fact]
    public void TheBrokersSessionTableUsesTheConfiguredTime()
    {
        Assert.Equal(TimeSpan.FromSeconds(120), Server(Parse("120")).GuestIdleTimeout);
        Assert.Equal(GuestSessionTable.DefaultIdleTimeout, Server(BrokerConfig.Parse($$"""{{{Callers}}}""")).GuestIdleTimeout);
    }
}
