using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

// These change a process-wide environment variable, so they share one collection and never run in parallel
// with each other. No other test reads HYPERWARD_TEST_HOOKS.
[Collection("TestHooksEnvironment")]
public class TestHooksTests
{
    private static void WithEnv(string? value, Action body)
    {
        var old = Environment.GetEnvironmentVariable(TestHooks.EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(TestHooks.EnvironmentVariable, value);
            body();
        }
        finally
        {
            Environment.SetEnvironmentVariable(TestHooks.EnvironmentVariable, old);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("true")]
    [InlineData("yes")]
    [InlineData(" 1")]
    public void AHookIsRefusedUnlessTheVariableIsExactlyOne(string? value)
    {
        WithEnv(value, () =>
        {
            var ex = Assert.Throws<HyperWardException>(() => TestHooks.Require("HYPERWARD_BACKEND=fake"));
            Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
            Assert.Contains("HYPERWARD_TEST_HOOKS=1", ex.Message);
            Assert.Contains("HYPERWARD_BACKEND=fake", ex.Message);
        });
    }

    [Fact]
    public void TheOptInLetsAHookRun()
    {
        WithEnv("1", () => TestHooks.Require("HYPERWARD_GUEST_LOOPBACK_TCP"));
    }

    [Fact]
    public void TheBrokerFlagIsTheOptInForFakeAndTheVariableDoesNotStandInForIt()
    {
        WithEnv("1", () =>
        {
            var ex = Assert.Throws<HyperWardException>(() => TestHooks.Require("--fake", explicitOptIn: false));
            Assert.Contains("--test-hooks", ex.Message);
        });
        WithEnv(null, () => TestHooks.Require("--fake", explicitOptIn: true));
    }
}
