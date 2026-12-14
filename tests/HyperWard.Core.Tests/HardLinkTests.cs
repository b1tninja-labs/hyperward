using System.Diagnostics;
using System.Runtime.InteropServices;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>R3 and R2: a hard-linked file is refused, a path that opens outside the roots is refused, and a plan that reports nothing is refused.</summary>
public sealed class HardLinkTests : IDisposable
{
    private readonly string _base = TestTemp.NewPath("hw-link");
    private readonly string _root;
    private readonly string _outside;
    private readonly Policy _policy;

    public HardLinkTests()
    {
        _root = Path.Combine(_base, "root");
        _outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
        _policy = Policy.Parse("read,provision", null, null, _root, trustExistingDisks: "1");
    }

    public void Dispose()
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(_root))
            {
                if (new DirectoryInfo(dir).Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    Directory.Delete(dir);
                }
            }

            TestTemp.Delete(_base);
        }
        catch (IOException)
        {
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string linkName, string existing, nint security);

    private static void Link(string linkName, string existing) =>
        Assert.True(CreateHardLinkW(linkName, existing, 0), $"CreateHardLink failed with {Marshal.GetLastWin32Error()}");

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    private string Disk(string directory, string name)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, [0]);
        return path;
    }

    [Fact]
    public void AnOrdinaryFileInsideARootIsAccepted()
    {
        _policy.Paths.RequireExistingFile(Disk(_root, "a.vhdx"), "t");
    }

    [Fact]
    public void AHardLinkInsideTheRootToAFileOutsideItIsRefusedAndNamed()
    {
        var target = Disk(_outside, "secret.vhdx");
        var link = Path.Combine(_root, "innocent.vhdx");
        Link(link, target);

        var ex = Assert.Throws<HyperWardException>(() => _policy.Paths.RequireExistingFile(link, "vm_disk_attach"));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("innocent.vhdx", ex.Message);
        Assert.Contains("2 hard links", ex.Message);
    }

    [Fact]
    public void AttachRefusesAHardLinkedDiskAndAcceptsOnceItIsAlone()
    {
        var backend = new InMemoryBackend([]);
        var vm = backend.CreateVm(new CreateVmRequest("v")).Id;
        var target = Disk(_outside, "secret.vhdx");
        var link = Path.Combine(_root, "innocent.vhdx");
        Link(link, target);

        var ex = Assert.Throws<HyperWardException>(() => DiskOperations.Attach(_policy, backend, vm, new(link)));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("innocent.vhdx", ex.Message);
        Assert.Empty(backend.ListDisks(vm));

        File.Delete(target);
        Assert.Equal(link, DiskOperations.Attach(_policy, backend, vm, new(link)).Path);
    }

    [Fact]
    public void AHardLinkBetweenTwoNamesInsideTheRootIsAlsoRefused()
    {
        var first = Disk(_root, "one.vhdx");
        Link(Path.Combine(_root, "two.vhdx"), first);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => _policy.Paths.RequireExistingFile(first, "t")));
    }

    [Fact]
    public void ANameThatOpensOutsideTheRootsIsRefusedByTheHandleCheck()
    {
        var target = Disk(_outside, "secret.vhdx");
        var link = Path.Combine(_root, "jct");
        var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{_outside}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        made.WaitForExit();
        Assert.True(Directory.Exists(link), "the test could not create a junction");

        // Given the string check already passed, as if the junction had been swapped in after it, the open itself shows where the path leads.
        var ex = Assert.Throws<HyperWardException>(() => _policy.Paths.RequireExistingFile(Path.Combine(link, "secret.vhdx"), "vm_disk_attach"));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("outside the allowed directories", ex.Message);
        Assert.True(File.Exists(target));
    }

    [Fact]
    public void AFileThatCannotBeOpenedFailsClosed()
    {
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => _policy.Paths.RequireExistingFile(Path.Combine(_root, "missing.vhdx"), "t")));
    }

    [Fact]
    public void ImportRefusesAHardLinkedDefinitionAndAHardLinkedDisk()
    {
        var backend = new InMemoryBackend([]) { PlannedMemoryMb = 2048, PlannedProcessors = 2 };
        var definition = Path.Combine(_root, "def.xml");
        Link(definition, Disk(_outside, "outside.xml"));
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => TransferOperations.Import(_policy, backend, new ImportRequest(definition))));

        File.Delete(definition);
        File.WriteAllText(definition, "<x/>");
        var disk = Path.Combine(_root, "d.vhdx");
        Link(disk, Disk(_outside, "o.vhdx"));
        backend.PlannedStoragePaths = [disk];
        var ex = Assert.Throws<HyperWardException>(() => TransferOperations.Import(_policy, backend, new ImportRequest(definition)));
        Assert.Equal(ErrorCode.PolicyDenied, ex.Code);
        Assert.Contains("d.vhdx", ex.Message);
        Assert.Equal(0, backend.PendingPlans);
        Assert.Empty(backend.ListVms());
    }

    [Fact]
    public void AnEmptyOrUnreportedPlanIsRefusedNotPassed()
    {
        var definition = Path.Combine(_root, "def.xml");
        File.WriteAllText(definition, "<x/>");
        var request = new ImportRequest(definition);
        var inner = new InMemoryBackend([]);

        // Reported, but empty: a real definition always has at least one thing the policy can check.
        var ex = Assert.Throws<HyperWardException>(() => TransferOperations.Import(_policy, inner, request));
        Assert.Equal(ErrorCode.BackendFailure, ex.Code);
        Assert.Contains("reported nothing the policy can check", ex.Message);
        Assert.Equal(0, inner.PendingPlans);

        // Not reported at all, even with plausible values.
        inner.PlannedMemoryMb = 1024;
        inner.PlannedProcessors = 1;
        inner.PlannedReported = false;
        Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => TransferOperations.Import(_policy, inner, request)));
        inner.PlannedReported = true;

        // Memory or processors unknown: null means the backend could not tell, which is a refusal.
        inner.PlannedMemoryMb = null;
        inner.PlannedStoragePaths = [Disk(_root, "x.vhdx")];
        Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => TransferOperations.Import(_policy, inner, request)));
        inner.PlannedMemoryMb = 1024;
        inner.PlannedProcessors = null;
        Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => TransferOperations.Import(_policy, inner, request)));

        Assert.Equal(0, inner.PendingPlans);
        Assert.Empty(inner.ListVms());

        // With everything reported it goes through.
        inner.PlannedProcessors = 1;
        Assert.Equal("def", TransferOperations.Import(_policy, inner, request).Name);
    }
}
