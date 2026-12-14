using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using HyperWard.Broker;
using HyperWard.Core;
using HyperWard.Guest;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// Tests added while building docs/threat-traceability.md: each is for a mitigation that a mutation (the control removed)
/// left the whole suite green for.
/// </summary>
public sealed class ThreatTraceabilityTests
{
    // R15: the config loader's owner rule. Another test makes the current account an untrusted writer through an ACE, which would
    // refuse the file even without the owner rule; here the only untrusted fact is the owner.
    [Fact]
    public void AnOwnerThatIsNotTrustedIsRefusedEvenWhenNoAceNamesIt()
    {
        var me = WindowsIdentity.GetCurrent().User!;
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var root = TestTemp.NewPath("hw-owner");
        var dir = Directory.CreateDirectory(root).FullName;
        var path = Path.Combine(dir, "broker.json");
        File.WriteAllText(path, $"{{\"callers\":[{{\"sid\":\"{me.Value}\"}}]}}");
        try
        {
            var fileSecurity = new FileSecurity();
            fileSecurity.SetAccessRuleProtection(true, false);
            fileSecurity.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
            fileSecurity.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(fileSecurity);

            var dirSecurity = new DirectorySecurity();
            dirSecurity.SetAccessRuleProtection(true, false);
            dirSecurity.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            dirSecurity.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(dir).SetAccessControl(dirSecurity);

            // Only SYSTEM is trusted; the current account holds a read-only ACE (no write right, so no ACE finding), and owns both.
            var loader = new ConfigLoader(_ => { }, skipAclCheck: false, trusted: [system]);
            var ex = Assert.Throws<HyperWardException>(() => loader.Load(path));
            Assert.Contains("owner is", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            // The owner can always rewrite the ACL, so give it back control to clean up.
            var back = new DirectorySecurity();
            back.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(dir).SetAccessControl(back);
            var backFile = new FileSecurity();
            backFile.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(backFile);
            TestTemp.Delete(root);
        }
    }

    // R22: the job object that confines the vhdkit-cli child must kill it when the broker closes the job (a crash or a timeout path).
    [Fact]
    public void ClosingTheJobKillsAProcessThatWasInIt()
    {
        using var child = Process.Start(new ProcessStartInfo("ping.exe", "-n 120 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        try
        {
            var job = JobObject.Create(512L * 1024 * 1024, 4);
            job.Assign(child);
            Assert.False(child.HasExited);
            job.Dispose();
            Assert.True(child.WaitForExit(15_000), "the process outlived the closed job");
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(true);
            }
        }
    }

    // R7: a guest cannot make the broker allocate more than MaxPayload for one frame.
    [Fact]
    public async Task AFrameLongerThanTheMaximumPayloadIsRefusedBeforeItsBodyIsRead()
    {
        var header = new byte[9];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)(5 + Frame.MaxPayload + 1));
        using var stream = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(() => Frame.ReadAsync(stream, CancellationToken.None));

        var exact = new byte[9 + Frame.MaxPayload];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(exact, (uint)(5 + Frame.MaxPayload));
        using var ok = new MemoryStream(exact);
        var frame = await Frame.ReadAsync(ok, CancellationToken.None);
        Assert.Equal(Frame.MaxPayload, frame!.Value.Payload.Length);

        using var tooShort = new MemoryStream(new byte[] { 4, 0, 0, 0, 0, 0, 0, 0, 0 });
        await Assert.ThrowsAsync<InvalidDataException>(() => Frame.ReadAsync(tooShort, CancellationToken.None));
    }
}
