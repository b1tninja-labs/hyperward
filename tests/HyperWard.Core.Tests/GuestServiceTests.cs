using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary><c>get_guest_info</c> and <c>copy_file_to_guest</c>: policy, path rules, the item parser and the broker operations.</summary>
public sealed class GuestServiceTests
{
    private static readonly VmInfo Running = new(Guid.NewGuid(), "run", VmState.Running, 2, 1024, 5);
    private static readonly VmInfo Off = new(Guid.NewGuid(), "off", VmState.Off, 2, 0, 0);

    private static InMemoryBackend Backend()
    {
        var backend = new InMemoryBackend([Running, Off]);
        backend.EnableGuestServiceInterface(Running.Id);
        backend.EnableGuestServiceInterface(Off.Id);
        return backend;
    }

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    private static (string Root, string File) CopyRoot()
    {
        var root = TestTemp.Create("copy");
        var file = Path.Combine(root, "payload.bin");
        System.IO.File.WriteAllBytes(file, [1, 2, 3]);
        return (root, file);
    }

    private static Policy Exec(string? copyRoot) => Policy.Parse("guest-exec", null, copyPaths: copyRoot);

    /// <summary>The shape a host returned on 2026-12-14, with the name and value put in.</summary>
    private static string Item(string name, string data) =>
        "<INSTANCE CLASSNAME=\"Msvm_KvpExchangeDataItem\"><PROPERTY NAME=\"Caption\" TYPE=\"string\"></PROPERTY>"
        + $"<PROPERTY NAME=\"Data\" TYPE=\"string\"><VALUE>{data}</VALUE></PROPERTY>"
        + $"<PROPERTY NAME=\"Name\" TYPE=\"string\"><VALUE>{name}</VALUE></PROPERTY>"
        + "<PROPERTY NAME=\"Source\" TYPE=\"uint16\"><VALUE>2</VALUE></PROPERTY></INSTANCE>";

    [Fact]
    public void ADataItemIsReadByItsNameAndDataProperties()
    {
        Assert.Equal(new KeyValuePair<string, string>("OSName", "Windows <x> & y"), GuestServiceOperations.ParseDataItem(Item("OSName", "Windows &lt;x&gt; &amp; y")));
        Assert.Equal(new KeyValuePair<string, string>("CSDVersion", ""), GuestServiceOperations.ParseDataItem(Item("CSDVersion", "")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not xml")]
    [InlineData("<INSTANCE/>")]
    [InlineData("<!DOCTYPE x [<!ENTITY a \"b\">]><INSTANCE><PROPERTY NAME=\"Name\"><VALUE>&a;</VALUE></PROPERTY></INSTANCE>")]
    public void AnythingElseIsNotADataItem(string? xml) => Assert.Null(GuestServiceOperations.ParseDataItem(xml));

    [Fact]
    public void InfoNeedsReadAndReportsNothingForAVmThatIsOff()
    {
        var info = GuestServiceOperations.GetInfo(Policy.ReadOnly, Backend(), Running.Id);
        Assert.True(info.Reporting);
        Assert.Equal("In-memory OS", info.Os["OSName"]);
        Assert.False(GuestServiceOperations.GetInfo(Policy.ReadOnly, Backend(), Off.Id).Reporting);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => GuestServiceOperations.GetInfo(Policy.Parse("guest-exec", null), Backend(), Running.Id)));
    }

    [Fact]
    public void AHostsDeprecationNoticeIsNotReportedAsAnAddress()
    {
        var backend = new Publishing(Backend(), [new("NetworkAddressIPv4", "The following Msvm_KvpExchangeDataItem.Name keys are deprecated: NetworkAddressIPv4."), new("RDPAddressIPv4", "192.0.2.1")]);
        var info = GuestServiceOperations.GetInfo(Policy.ReadOnly, backend, Running.Id);
        Assert.Equal(["RDPAddressIPv4"], info.Os.Keys);
    }

    private sealed class Publishing(InMemoryBackend inner, KeyValuePair<string, string>[] items) : ForwardingBackend(inner)
    {
        public override GuestInfoRaw GetGuestInfo(Guid vmId) => new(true, items, []);
    }

    [Theory]
    [InlineData("failed: The file exists. (0x80070050).", ErrorCode.InvalidState)]
    [InlineData("failed: The system cannot find the file specified. (0x80070002).", ErrorCode.NotFound)]
    public void AFailedCopySaysWhatToDo(string detail, ErrorCode code) =>
        Assert.Equal(code, HyperWard.Wmi.WmiBackend.CopyFailure(detail, new GuestCopyRequest("a", @"C:\b"))!.Code);

    [Fact]
    public void AnyOtherCopyFailureIsLeftAsItIs() =>
        Assert.Null(HyperWard.Wmi.WmiBackend.CopyFailure("failed (0x80070005)", new GuestCopyRequest("a", @"C:\b")));

    [Fact]
    public void ACopyInsideTheCopyRootReachesTheBackend()
    {
        var (root, file) = CopyRoot();
        var backend = Backend();
        var done = GuestServiceOperations.CopyFile(Exec(root), backend, Running.Id, new GuestCopyRequest(file, @"C:\Temp\payload.bin", true, true));
        Assert.Equal(3, done.Bytes);
        var (vm, asked) = Assert.Single(backend.Copies);
        Assert.Equal((Running.Id, @"C:\Temp\payload.bin", true, true), (vm, asked.Destination, asked.Overwrite, asked.CreateDirectories));
    }

    [Fact]
    public void ACopyIsRefusedWithoutTheTierTheRootOrAFileInsideIt()
    {
        var (root, file) = CopyRoot();
        var (_, outside) = CopyRoot();
        var backend = Backend();
        ErrorCode Copy(Policy policy, string source, string destination = @"C:\Temp\x") =>
            CodeOf(() => GuestServiceOperations.CopyFile(policy, backend, Running.Id, new GuestCopyRequest(source, destination)));

        // Read and provision do not imply guest-exec, and the disk roots are not copy roots.
        Assert.Equal(ErrorCode.PolicyDenied, Copy(Policy.Parse("read,provision", null, paths: root, copyPaths: root), file));
        Assert.Equal(ErrorCode.PolicyDenied, Copy(Exec(null), file));
        Assert.Equal(ErrorCode.PolicyDenied, Copy(Policy.Parse("guest-exec", null, paths: root), file));
        Assert.Equal(ErrorCode.PolicyDenied, Copy(Exec(root), outside));
        Assert.Equal(ErrorCode.NotFound, Copy(Exec(root), Path.Combine(root, "missing.bin")));
        Assert.Equal(ErrorCode.NotFound, Copy(Exec(root), root));
        Assert.Equal(ErrorCode.InvalidArgument, Copy(Exec(root), Path.Combine(root, "%TEMP%.bin")));
        Assert.Equal(ErrorCode.InvalidArgument, Copy(Exec(root), file, "relative.txt"));
        Assert.Equal(ErrorCode.InvalidArgument, Copy(Exec(root), file, "C:\\a\nb"));
        Assert.Empty(backend.Copies);
    }

    [Fact]
    public void ACopyIntoAStoppedVmOrOneWithTheServiceOffIsRefused()
    {
        var (root, file) = CopyRoot();
        var request = new GuestCopyRequest(file, "/tmp/payload.bin");
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => GuestServiceOperations.CopyFile(Exec(root), Backend(), Off.Id, request)));
        var serviceOff = new InMemoryBackend([Running]);
        Assert.Equal(ErrorCode.InvalidState, CodeOf(() => GuestServiceOperations.CopyFile(Exec(root), serviceOff, Running.Id, request)));
    }

    [Fact]
    public void AnExportRootCannotAlsoBeACopyRoot()
    {
        var root = TestTemp.Create("both");
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => Policy.Parse("guest-exec", null, exportPaths: root, copyPaths: root)));
    }

    [Fact]
    public void TheBrokerServesInfoAndRefusesACopyToACallerWithOnlyRead()
    {
        var server = new BrokerServer("unused", Backend(), new BrokerConfig([]));
        var caller = new BrokerServer.Caller("DOM\\me", ["S-1-5-32-545"], Policy.ReadOnly);
        var info = JsonNode.Parse(server.Handle(caller, $"{{\"op\":\"get_guest_info\",\"vm\":\"{Running.Id}\"}}"))!;
        Assert.True((bool)info["ok"]!, info.ToJsonString());
        Assert.Equal("In-memory OS", (string)info["result"]!["os"]!["OSName"]!);

        var copy = JsonNode.Parse(server.Handle(caller, $"{{\"op\":\"copy_file_to_guest\",\"vm\":\"{Running.Id}\"}}"))!;
        Assert.False((bool)copy["ok"]!);
        Assert.Equal((int)ErrorCode.PolicyDenied, (int)copy["code"]!);
    }
}
