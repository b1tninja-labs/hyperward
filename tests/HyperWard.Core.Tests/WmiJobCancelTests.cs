using HyperWard.Wmi;
using NativeCim;
using NativeCim.Interop;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>What a request to terminate a job came to. A refused or failed request is not a cancel.</summary>
public sealed class WmiJobCancelTests
{
    private static CimInstance Returned(uint value) =>
        new("__PARAMETERS", new Dictionary<string, object?> { ["ReturnValue"] = value });

    [Theory]
    [InlineData(0u)]
    [InlineData(4096u)]
    public void AnAcceptedRequestIsACancel(uint returnValue) =>
        Assert.True(WmiBackend.TerminateAccepted(() => Returned(returnValue)));

    [Theory]
    [InlineData(32768u)]
    [InlineData(32775u)]
    public void ARefusedRequestIsNotACancel(uint returnValue) =>
        Assert.False(WmiBackend.TerminateAccepted(() => Returned(returnValue)));

    [Fact]
    public void ARequestThatFailsBecauseTheJobHasEndedDoesNotFailTheCall() =>
        Assert.False(WmiBackend.TerminateAccepted(() => throw new MiException(MiResult.NotFound, "the job is gone")));
}
