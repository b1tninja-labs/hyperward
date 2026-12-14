using System.IO.Compression;
using System.Text.Json.Nodes;
using HyperWard.Broker;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary><c>get_thumbnail</c>: limits, policy, the RGB 565 to PNG conversion and the broker operation.</summary>
public sealed class ThumbnailTests
{
    private static readonly VmInfo Running = new(Guid.NewGuid(), "run", VmState.Running, 2, 1024, 5);
    private static readonly VmInfo Off = new(Guid.NewGuid(), "off", VmState.Off, 2, 0, 0);

    private static InMemoryBackend Backend() => new([Running, Off]);

    private static ErrorCode CodeOf(Action act) => Assert.Throws<HyperWardException>(act).Code;

    /// <summary>A minimal PNG reader for the shape the encoder writes: checks the CRCs and returns the 8-bit RGB pixels.</summary>
    private static (int Width, int Height, byte[] Rgb) ReadPng(byte[] png)
    {
        Assert.True(png.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }));
        var pos = 8;
        int w = 0, h = 0;
        var idat = new MemoryStream();
        var ended = false;
        while (pos < png.Length)
        {
            var length = (int)ToUInt(png, pos);
            var type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
            var data = png.AsSpan(pos + 8, length);
            Assert.Equal(ToUInt(png, pos + 8 + length), ThumbnailOperations.Crc32(0, png.AsSpan(pos + 4, 4 + length)));
            switch (type)
            {
                case "IHDR":
                    w = (int)ToUInt(png, pos + 8);
                    h = (int)ToUInt(png, pos + 12);
                    Assert.Equal(new byte[] { 8, 2, 0, 0, 0 }, data[8..].ToArray());
                    break;
                case "IDAT":
                    idat.Write(data);
                    break;
                case "IEND":
                    ended = true;
                    Assert.Equal(0, length);
                    break;
            }

            pos += 12 + length;
        }

        Assert.True(ended);
        Assert.Equal(png.Length, pos);
        idat.Position = 0;
        using var inflated = new MemoryStream();
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress))
        {
            zlib.CopyTo(inflated);
        }

        var raw = inflated.ToArray();
        Assert.Equal(h * (1 + w * 3), raw.Length);
        var rgb = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
        {
            Assert.Equal(0, raw[y * (1 + w * 3)]);
            Array.Copy(raw, y * (1 + w * 3) + 1, rgb, y * w * 3, w * 3);
        }

        return (w, h, rgb);
    }

    private static uint ToUInt(byte[] b, int at) => (uint)((b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3]);

    [Fact]
    public void Crc32MatchesTheStandardCheckValue() =>
        Assert.Equal(0xCBF43926u, ThumbnailOperations.Crc32(0, "123456789"u8));

    [Fact]
    public void EncodingScalesEachChannelToTheFullRangeAndKeepsPixelOrder()
    {
        // Little-endian RGB 565: white, pure red, pure green, pure blue, black, and one mixed value.
        ushort[] pixels = [0xFFFF, 0xF800, 0x07E0, 0x001F, 0x0000, 0x8410];
        var bytes = pixels.SelectMany(p => new[] { (byte)p, (byte)(p >> 8) }).ToArray();
        var (w, h, rgb) = ReadPng(ThumbnailOperations.EncodePng(3, 2, bytes));
        Assert.Equal((3, 2), (w, h));
        Assert.Equal(
            new byte[] { 255, 255, 255, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 16 * 255 / 31, 32 * 255 / 63, 16 * 255 / 31 },
            rgb);
    }

    [Theory]
    [InlineData(0, 1, 0)]
    [InlineData(1, 0, 0)]
    [InlineData(2, 2, 7)]
    public void EncodingRefusesPixelDataThatDoesNotMatchTheSize(int w, int h, int length) =>
        Assert.Throws<ArgumentException>(() => ThumbnailOperations.EncodePng(w, h, new byte[length]));

    [Fact]
    public void ARunningVmGivesADeterministicPictureAndAnOffVmGivesBlack()
    {
        var backend = Backend();
        var first = ThumbnailOperations.Get(Policy.ReadOnly, backend, Running.Id, 16, 8);
        var second = ThumbnailOperations.Get(Policy.ReadOnly, backend, Running.Id, 16, 8);
        Assert.Equal(first, second);
        Assert.Equal(("png", 16, 8), (first.Format, first.Width, first.Height));
        var (_, _, rgb) = ReadPng(Convert.FromBase64String(first.Data));
        Assert.Contains(rgb, b => b != 0);
        Assert.Equal(0, rgb[0]); // top-left: no red
        Assert.Equal(255, rgb[(16 - 1) * 3]); // top-right: full red

        var black = ReadPng(Convert.FromBase64String(ThumbnailOperations.Get(Policy.ReadOnly, backend, Off.Id, 16, 8).Data));
        Assert.All(black.Rgb, b => Assert.Equal(0, b));
    }

    [Fact]
    public void NoSizeMeansTheDefaultAndTheLimitsAreInclusive()
    {
        var backend = Backend();
        var d = ThumbnailOperations.Get(Policy.ReadOnly, backend, Running.Id, null, null);
        Assert.Equal((ThumbnailOperations.DefaultWidth, ThumbnailOperations.DefaultHeight), (d.Width, d.Height));
        var max = ThumbnailOperations.Get(Policy.ReadOnly, backend, Running.Id, 640, 480);
        Assert.Equal((640, 480), (max.Width, max.Height));
        Assert.InRange(Convert.FromBase64String(max.Data).Length, 1, ThumbnailOperations.MaxPngBytes);
        _ = ThumbnailOperations.Get(Policy.ReadOnly, backend, Running.Id, 1, 1);
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(10, 0)]
    [InlineData(-1, 10)]
    [InlineData(641, 10)]
    [InlineData(10, 481)]
    [InlineData(65536, 10)]
    public void SizesOutsideTheLimitsAreRefusedBeforeTheBackendIsAsked(int w, int h)
    {
        var backend = new CountingBackend(Backend());
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(() => ThumbnailOperations.Get(Policy.ReadOnly, backend, Running.Id, w, h)));
        Assert.Equal(0, backend.Calls);
    }

    [Fact]
    public void ThePolicyIsCheckedFirstAndAnUnknownVmIsNotFound()
    {
        var backend = new CountingBackend(Backend());
        var noRead = Policy.Parse("operate", null);
        Assert.Equal(ErrorCode.PolicyDenied, CodeOf(() => ThumbnailOperations.Get(noRead, backend, Running.Id, 9999, 1)));
        Assert.Equal(0, backend.Calls);
        Assert.Equal(ErrorCode.NotFound, CodeOf(() => ThumbnailOperations.Get(Policy.ReadOnly, backend, Guid.NewGuid(), 4, 4)));
    }

    [Theory]
    [InlineData(4, 4, 31)]
    [InlineData(4, 4, 33)]
    [InlineData(0, 4, 0)]
    [InlineData(641, 1, 1282)]
    [InlineData(2, 481, 1924)]
    public void AReplyWhoseSizeDoesNotMatchItsPixelsIsDiscarded(int w, int h, int length)
    {
        var backend = new CountingBackend(Backend()) { Override = new ThumbnailRaw(w, h, new byte[length]) };
        Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => ThumbnailOperations.Get(Policy.ReadOnly, backend, Running.Id, 4, 4)));
    }

    [Fact]
    public void ABackendMayAnswerWithAnotherLegalSizeAndTheReplyReportsIt()
    {
        var backend = new CountingBackend(Backend()) { Override = new ThumbnailRaw(2, 1, new byte[4]) };
        var info = ThumbnailOperations.Get(Policy.ReadOnly, backend, Running.Id, 4, 4);
        Assert.Equal((2, 1), (info.Width, info.Height));
    }

    [Fact]
    public void AReplyWithNoPixelDataAtAllIsDiscardedAsABackendFailureNotANullReference()
    {
        var backend = new CountingBackend(Backend()) { Override = new ThumbnailRaw(4, 4, null!) };
        Assert.Equal(ErrorCode.BackendFailure, CodeOf(() => ThumbnailOperations.Get(Policy.ReadOnly, backend, Running.Id, 4, 4)));
    }

    [Theory]
    [InlineData(641, 1, 1282)]
    [InlineData(1, 481, 962)]
    public void EncodePngRefusesASizeAboveTheLimitsEvenWhenThePixelDataMatches(int w, int h, int length)
    {
        Assert.Throws<ArgumentException>(() => ThumbnailOperations.EncodePng(w, h, new byte[length]));
    }

    // ---- the broker ----------------------------------------------------------------------------------------------------

    private static BrokerServer.Caller Me(string tiers = "read") => new("DOM\\me", ["S-1-5-32-545"], Policy.Parse(tiers, null));

    private static JsonNode Reply(BrokerServer server, BrokerServer.Caller caller, string request) => JsonNode.Parse(server.Handle(caller, request))!;

    [Fact]
    public void TheBrokerReturnsAPngAndCapabilitiesListsTheOperation()
    {
        var server = new BrokerServer("unused", Backend(), new BrokerConfig([]));
        var reply = Reply(server, Me(), $"{{\"op\":\"get_thumbnail\",\"vm\":\"{Running.Id}\",\"width\":32,\"height\":24}}");
        Assert.True((bool)reply["ok"]!, reply.ToJsonString());
        var result = reply["result"]!;
        Assert.Equal(("png", 32, 24), ((string)result["format"]!, (int)result["width"]!, (int)result["height"]!));
        Assert.Equal(Running.Id.ToString(), (string)result["vm_id"]!);
        var (w, h, _) = ReadPng(Convert.FromBase64String((string)result["data"]!));
        Assert.Equal((32, 24), (w, h));

        var info = OpCatalog.Find("get_thumbnail")!;
        Assert.Equal((Tier.Read, true, OpStatus.Verified), (info.Tier, info.NamesVm, info.Status));
    }

    [Theory]
    [InlineData("\"width\":\"big\"")]
    [InlineData("\"width\":1.5")]
    [InlineData("\"height\":null,\"width\":[1]")]
    [InlineData("\"width\":700")]
    public void TheBrokerRefusesABadSize(string fields)
    {
        var server = new BrokerServer("unused", Backend(), new BrokerConfig([]));
        var reply = Reply(server, Me(), $"{{\"op\":\"get_thumbnail\",\"vm\":\"{Running.Id}\",{fields}}}");
        Assert.False((bool)reply["ok"]!);
        Assert.Equal((int)ErrorCode.InvalidArgument, (int)reply["code"]!);
    }

    [Fact]
    public void TheBrokerNeedsTheReadTierAndAVm()
    {
        var server = new BrokerServer("unused", Backend(), new BrokerConfig([]));
        var denied = Reply(server, Me("operate"), $"{{\"op\":\"get_thumbnail\",\"vm\":\"{Running.Id}\"}}");
        Assert.Equal((int)ErrorCode.PolicyDenied, (int)denied["code"]!);
        var missing = Reply(server, Me(), "{\"op\":\"get_thumbnail\"}");
        Assert.Equal((int)ErrorCode.InvalidArgument, (int)missing["code"]!);
    }

    [Fact]
    public void TheBrokerAuditsTheRequestWithoutTheImage()
    {
        var dir = TestTemp.NewPath("hw-thumb");
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "audit.jsonl");
            using var log = new AuditLog(path);
            var server = new BrokerServer("unused", Backend(), new BrokerConfig([]), auditLog: log);
            var ok = Reply(server, Me(), $"{{\"op\":\"get_thumbnail\",\"vm\":\"{Running.Id}\"}}");
            Assert.True((bool)ok["ok"]!);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var text = new StreamReader(stream).ReadToEnd();
            Assert.Contains("get_thumbnail", text);
            Assert.Contains(Running.Id.ToString(), text);
            Assert.DoesNotContain((string)ok["result"]!["data"]!, text);
        }
        finally
        {
            TestTemp.Delete(dir);
        }
    }

    private sealed class CountingBackend(InMemoryBackend inner) : ForwardingBackend(inner)
    {
        public int Calls { get; private set; }

        public ThumbnailRaw? Override { get; init; }

        public override ThumbnailRaw GetThumbnail(Guid vmId, int width, int height)
        {
            Calls++;
            return Override ?? base.GetThumbnail(vmId, width, height);
        }
    }
}
