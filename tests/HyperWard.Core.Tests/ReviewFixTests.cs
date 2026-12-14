using System.Reflection;
using HyperWard.Broker;
using HyperWard.Broker.Client;
using HyperWard.Core;
using HyperWard.Wmi;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>Regression tests for the findings of the two reviews of provision steps 1 to 6.</summary>
public sealed class ReviewFixTests : IDisposable
{
    private readonly string _root = TestTemp.NewPath("hw-fix");

    public ReviewFixTests() => Directory.CreateDirectory(_root);

    public void Dispose() => TestTemp.Delete(_root);

    private static ErrorCode CodeOf(Action act) => Assert.ThrowsAny<HyperWardException>(act).Code;

    private Policy Provision(string? limits = null, string? switches = null) =>
        Policy.Parse("read,provision", null, limits, paths: _root, switches: switches);

    [Theory]
    [InlineData("name‮evil")]
    [InlineData("zero​width")]
    [InlineData("﻿bom")]
    [InlineData("trailing ")]
    [InlineData(" leading")]
    [InlineData("tab\there")]
    public void NamesWithInvisibleOrPaddingCharactersAreRefused(string name)
    {
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ProvisionRules.ValidateName(name, "VM")));
    }

    [Fact]
    public void OrdinaryNamesStillPass()
    {
        ProvisionRules.ValidateName("Web server 01 (lab)", "VM");
        ProvisionRules.ValidateName("日本語の名前", "VM");
    }

    [Theory]
    [InlineData("COM0")]
    [InlineData("LPT0")]
    [InlineData("CONIN$")]
    [InlineData("CONOUT$")]
    [InlineData("COM¹")]
    [InlineData("LPT³")]
    public void MoreReservedDeviceNamesAreRefusedInPaths(string name)
    {
        var policy = Provision();
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => policy.Paths.RequireFile(Path.Combine(_root, name + ".vhdx"), ".vhdx", "test")));
    }

    [Fact]
    public void ParallelCreationsCannotExceedTheVmCap()
    {
        var backend = new InMemoryBackend([]);
        var policy = Policy.Parse("read,provision", null, "vms=5");
        var results = Enumerable.Range(0, 40).AsParallel().WithDegreeOfParallelism(16).Select(i =>
        {
            try
            {
                ConfigOperations.CreateVm(policy, backend, new CreateVmRequest($"vm{i}"));
                return true;
            }
            catch (HyperWardException e) when (e.Code == ErrorCode.PolicyDenied)
            {
                return false;
            }
        }).ToList();
        Assert.Equal(5, results.Count(r => r));
        Assert.Equal(5, backend.ListVms().Count);
    }

    [Fact]
    public void AnImportedDefinitionIsHeldToTheMemoryProcessorAndSwitchRules()
    {
        var backend = new InMemoryBackend([]);
        var definition = Path.Combine(_root, "def.xml");
        File.WriteAllText(definition, "<x/>");
        var request = new ImportRequest(definition);
        var policy = Provision(limits: "memory_mb=4096,processors=2");

        backend.PlannedProcessors = 1;
        backend.PlannedMemoryMb = 1_048_576;
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Import(policy, backend, request)));
        backend.PlannedMemoryMb = 2048;
        backend.PlannedProcessors = 64;
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Import(policy, backend, request)));
        backend.PlannedProcessors = 2;

        var internalSwitch = backend.CreateSwitch(new CreateSwitchRequest("nat", "internal"));
        var privateSwitch = backend.CreateSwitch(new CreateSwitchRequest("lab", "private"));
        backend.PlannedSwitchIds = [internalSwitch.Id];
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Import(policy, backend, request)));
        Assert.Equal(0, backend.PendingPlans);
        Assert.Empty(backend.ListVms());

        backend.PlannedSwitchIds = [privateSwitch.Id];
        Assert.Equal("def", TransferOperations.Import(policy, backend, request).Name);
    }

    [Fact]
    public void ADefaultIdeSlotOnAGenerationOneVmIsRefusedAboveOne()
    {
        var backend = new InMemoryBackend([]);
        var vm = backend.CreateVm(new CreateVmRequest("old", Generation: 1));
        var path = Path.Combine(_root, "d.vhdx");
        File.WriteAllText(path, "x");
        Assert.Equal(
            ErrorCode.InvalidArgument,
            CodeOf(() => DiskOperations.Attach(Provision(), backend, vm.Id, new AttachDiskRequest(path, Location: 5))));
        var trusting = Policy.Parse("read,provision", null, paths: _root, trustExistingDisks: "1");
        Assert.Equal(0, DiskOperations.Attach(trusting, backend, vm.Id, new AttachDiskRequest(path, Location: 0)).Location);
    }

    [Fact]
    public void WqlStringsEscapeBackslashAndQuote()
    {
        Assert.Equal(@"O\'Brien", WmiBackend.WqlString("O'Brien"));
        Assert.Equal(@"trailing\\", WmiBackend.WqlString(@"trailing\"));
        Assert.Equal(@"a\\\'b", WmiBackend.WqlString(@"a\'b"));
    }

    [Fact]
    public void ABrokerConfigWithAnEmptyVmListOrAMisspelledKeyIsRefused()
    {
        var sid = "S-1-5-32-544";
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => BrokerConfig.Parse($$"""{"callers":[{"sid":"{{sid}}","tiers":["read"],"vms":[]}]}""")));
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => BrokerConfig.Parse($$"""{"callers":[{"sid":"{{sid}}","tiers":["read"],"vm":["x"]}]}""")));
        BrokerConfig.Parse($$"""{"callers":[{"sid":"{{sid}}","tiers":["read"]}]}""");
    }

    // A backend that throws an exception no HyperWardException wraps, for the broker's catch-all.
    public class Throwing : DispatchProxy
    {
        public IHyperVBackend Inner { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(IHyperVBackend.ListSwitches)
                ? throw new IOException("disk on fire")
                : targetMethod.Invoke(Inner, args);
    }

    [Fact]
    public async Task AnUnexpectedFailureInTheBrokerStillGetsAReplyAndAnAuditLine()
    {
        var proxy = DispatchProxy.Create<IHyperVBackend, Throwing>();
        ((Throwing)(object)proxy).Inner = new InMemoryBackend([]);
        var pipe = "hw-fix-" + Guid.NewGuid().ToString("N");
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        var audit = new List<string>();
        using var stop = new CancellationTokenSource();
        var server = new BrokerServer(
            pipe, proxy, BrokerConfig.Parse($$"""{"callers":[{"sid":"{{sid}}","tiers":["read"]}]}"""), line => { lock (audit) { audit.Add(line); } });
        var run = Task.Run(() => server.RunAsync(stop.Token));
        try
        {
            using var client = BrokerClient.Connect(pipe);
            Assert.Equal(ErrorCode.Internal, Assert.ThrowsAny<HyperWardException>(() => client.Call("list_vswitches")).Code);
            Assert.NotNull(client.Call("whoami"));
            lock (audit)
            {
                Assert.Contains(audit, l => l.Contains("list_vswitches") && l.Contains("internal error"));
            }
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await run;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }
}
