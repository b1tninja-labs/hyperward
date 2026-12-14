namespace HyperWard.Core;

/// <summary>
/// The one place that decides whether a test hook may run. The hooks (the broker's <c>--fake</c>, the native
/// library's <c>HYPERWARD_BACKEND=fake</c>, the guest connector's <c>HYPERWARD_GUEST_LOOPBACK_TCP</c>) are in the
/// production binaries so the test suites can drive the real DLL and exe. Without an opt-in they are refused,
/// loudly, because a hook that is silently ignored would hide a deployment that someone believes is running the
/// real backend. A production deployment never sets the opt-in.
/// </summary>
public static class TestHooks
{
    /// <summary>The environment variable that opts a process in. Only the exact value "1" counts.</summary>
    public const string EnvironmentVariable = "HYPERWARD_TEST_HOOKS";

    /// <summary>The broker's command-line opt-in. For <c>--fake</c> this flag is the opt-in; the environment variable is not accepted there.</summary>
    public const string BrokerFlag = "--test-hooks";

    /// <summary>True when the environment variable is exactly "1".</summary>
    public static bool EnvironmentOptIn() => Environment.GetEnvironmentVariable(EnvironmentVariable) == "1";

    /// <summary>
    /// Throws unless the caller opted in. <paramref name="explicitOptIn"/> is a flag the caller already parsed;
    /// null means "use the environment variable".
    /// </summary>
    public static void Require(string hook, bool? explicitOptIn = null)
    {
        if (explicitOptIn ?? EnvironmentOptIn())
        {
            return;
        }

        var optIn = explicitOptIn is null ? $"set {EnvironmentVariable}=1" : $"pass {BrokerFlag}";
        throw new HyperWardException(
            ErrorCode.PolicyDenied,
            $"Test hook '{hook}' is refused: it is for tests only and swaps the real Hyper-V path for a stand-in. To run it, {optIn}. A production deployment must never do that.");
    }
}
