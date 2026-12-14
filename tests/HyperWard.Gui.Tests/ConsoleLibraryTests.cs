using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HyperWard.Gui.ViewModels;
using Xunit;

namespace HyperWard.Gui.Tests;

/// <summary>Runs only when <c>HYPERWARD_GUI_CONSOLE_DLL</c> names a built <c>rdpvm_ffi.dll</c>.</summary>
internal sealed class RealDllFactAttribute : FactAttribute
{
    public RealDllFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(ConsoleLibrary.PathVariable)))
        {
            Skip = ConsoleLibrary.PathVariable + " is not set";
        }
    }
}

/// <summary>
/// The real DLL against a listener of this test on a free loopback port: never port 2179, Hyper-V or a VM. No credential is ever
/// offered, because the listener's certificate is never the pinned one.
/// </summary>
public sealed class ConsoleLibraryTests
{
    private static IRdpvmApi Load()
    {
        var (api, unavailable) = ConsoleLibrary.Load(
            null,
            name => name == ConsoleLibrary.AllowUnsafeVariable ? "1" : Environment.GetEnvironmentVariable(name),
            Path.Combine(AppContext.BaseDirectory, "no-such-directory"));
        Assert.Null(unavailable);
        return api!;
    }

    private static RdpvmHandle NewHandle(IRdpvmApi api)
    {
        var value = api.New();
        Assert.NotEqual(0ul, value);
        return new RdpvmHandle(api, value);
    }

    [RealDllFact]
    public void TheLibraryLoadsAndAHandleThatNeverConnectedSaysSo()
    {
        var api = Load();
        using var handle = NewHandle(api);
        Assert.Equal(RdpvmStatus.State, api.Poll(handle, out var update));
        Assert.Equal(0u, update.Width);
        Assert.Contains("not connected", api.LastError());
        Assert.Equal(RdpvmStatus.State, api.SendScancode(handle, 0x1E, 0));
        Assert.Equal(RdpvmStatus.Argument, api.Connect(handle, new ConsoleSettings("127.0.0.1", 1, Guid.NewGuid(), false), (_, _) => { }));
        Assert.Contains("pin_sha256", api.LastError());
        Assert.Equal(RdpvmStatus.Handle, api.Free(12345));
    }

    [RealDllFact]
    public async Task AProbeReportsStagesAndAWrongPinIsACertificateError()
    {
        var api = Load();
        using var key = RSA.Create(2048);
        using var issued = new CertificateRequest("CN=console-test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // SChannel cannot serve with a key that was never imported.
        using var certificate = X509CertificateLoader.LoadPkcs12(issued.Export(X509ContentType.Pkcs12), null);
        var expected = VmmsCertificatePins.Fingerprint(certificate.RawData);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        Assert.NotEqual(2179, port);
        var served = new List<byte[]>();
        var server = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                // The pre-connection PDU comes first, in the clear, and starts with its own length.
                var head = new byte[4];
                await stream.ReadExactlyAsync(head);
                var rest = new byte[BitConverter.ToInt32(head) - 4];
                await stream.ReadExactlyAsync(rest);
                served.Add(rest);
                await using var tls = new SslStream(stream);
                try
                {
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate });
                    // Nothing that follows the handshake: the client hangs up.
                    Assert.Equal(0, await tls.ReadAsync(new byte[1]));
                }
                catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException)
                {
                }
            }
        });

        var settings = new ConsoleSettings("127.0.0.1", port, Guid.NewGuid(), true);
        using var handle = NewHandle(api);
        var stages = new List<uint>();
        var status = api.ProbeCertificate(handle, settings, (stage, _) => stages.Add(stage), out var fingerprint);
        Assert.True(status == RdpvmStatus.Ok, api.LastError());
        Assert.Equal(expected, fingerprint);
        Assert.Equal([1u, 2u, 3u], stages);

        var presented = "";
        status = api.Connect(handle, settings with { PinSha256 = new string('0', 64) }, (stage, text) => presented = stage == 3 ? text : presented);
        Assert.Equal(RdpvmStatus.Certificate, status);
        Assert.Contains("certificate", api.LastError());
        Assert.NotEqual("", presented);
        await server.WaitAsync(TimeSpan.FromSeconds(30));
        listener.Stop();
    }

    [RealDllFact]
    public async Task AnInterruptFromAnotherThreadCancelsAConnect()
    {
        var api = Load();
        // Accepted by the system and then silent: the connect waits for TLS.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        using var handle = NewHandle(api);
        var connecting = Task.Run(() =>
        {
            var reached = new List<uint>();
            return api.Connect(handle, new ConsoleSettings("127.0.0.1", port, Guid.NewGuid(), false, new string('0', 64)), (stage, _) => reached.Add(stage));
        });
        using var accepted = await listener.AcceptTcpClientAsync();
        await Task.Delay(200);
        Assert.False(connecting.IsCompleted);
        Assert.Equal(RdpvmStatus.Ok, api.Interrupt(handle));
        Assert.Equal(RdpvmStatus.Cancelled, await connecting.WaitAsync(TimeSpan.FromSeconds(10)));
        listener.Stop();
    }
}
