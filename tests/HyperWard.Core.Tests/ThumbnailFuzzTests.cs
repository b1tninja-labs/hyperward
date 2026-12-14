using System.IO.Compression;
using System.Reflection;
using HyperWard.Core;
using Xunit;

namespace HyperWard.Core.Tests;

/// <summary>
/// A PNG reader written for the tests and sharing no code with the encoder: its own bitwise CRC-32 and Adler-32, strict chunk order, a
/// check of the zlib header and trailer around the framework's inflate, and every length checked. It refuses anything the encoder
/// should never write, so a round trip through it says something about the encoder's output rather than about itself.
/// </summary>
internal static class PngDecoder
{
    internal sealed record Image(int Width, int Height, byte[] Rgb);

    internal static uint Crc(ReadOnlySpan<byte> data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            c ^= b;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
        }

        return ~c;
    }

    internal static uint Adler(ReadOnlySpan<byte> data)
    {
        uint a = 1, b = 0;
        foreach (var x in data)
        {
            a = (a + x) % 65521;
            b = (b + a) % 65521;
        }

        return (b << 16) | a;
    }

    private static uint U32(ReadOnlySpan<byte> s, int at) => (uint)((s[at] << 24) | (s[at + 1] << 16) | (s[at + 2] << 8) | s[at + 3]);

    private static void Need(bool condition, string what)
    {
        if (!condition)
        {
            throw new InvalidDataException(what);
        }
    }

    /// <summary>Decodes a PNG of 8-bit truecolour with filter type 0 on every row, or throws <see cref="InvalidDataException"/>.</summary>
    internal static Image Decode(byte[] png, bool checkAdler = true)
    {
        Need(png.Length >= 8 + 25 + 12, "too short");
        Need(png.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }), "signature");
        var pos = 8;
        var names = new List<string>();
        int width = 0, height = 0;
        using var idat = new MemoryStream();
        while (pos < png.Length)
        {
            Need(pos + 12 <= png.Length, "truncated chunk header");
            var length = U32(png, pos);
            Need(length <= int.MaxValue && pos + 12L + length <= png.Length, "chunk length runs past the file");
            var l = (int)length;
            var type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
            Need(type.All(char.IsAsciiLetter), "chunk type");
            Need(U32(png, pos + 8 + l) == Crc(png.AsSpan(pos + 4, 4 + l)), "crc of " + type);
            names.Add(type);
            var data = png.AsSpan(pos + 8, l);
            switch (type)
            {
                case "IHDR":
                    Need(names.Count == 1 && l == 13, "IHDR first and 13 bytes");
                    width = (int)U32(data, 0);
                    height = (int)U32(data, 4);
                    Need(width > 0 && height > 0, "IHDR size");
                    Need(data[8] == 8 && data[9] == 2 && data[10] == 0 && data[11] == 0 && data[12] == 0, "IHDR format");
                    break;
                case "IDAT":
                    Need(names[^2] is "IHDR" or "IDAT", "IDAT directly after IHDR or IDAT");
                    idat.Write(data);
                    break;
                case "IEND":
                    Need(l == 0 && pos + 12 == png.Length, "IEND last and empty");
                    break;
                default:
                    Need(false, "unexpected chunk " + type);
                    break;
            }

            pos += 12 + l;
        }

        Need(names.Count >= 3 && names[0] == "IHDR" && names[^1] == "IEND" && names.Contains("IDAT"), "chunk order " + string.Join(",", names));

        var z = idat.ToArray();
        Need(z.Length >= 6, "zlib stream too short");
        Need((z[0] & 0x0F) == 8 && (z[0] >> 4) <= 7 && ((z[0] << 8) | z[1]) % 31 == 0 && (z[1] & 0x20) == 0, "zlib header");
        using var inflated = new MemoryStream();
        using (var deflate = new DeflateStream(new MemoryStream(z, 2, z.Length - 6), CompressionMode.Decompress))
        {
            deflate.CopyTo(inflated);
        }

        var raw = inflated.ToArray();
        if (checkAdler)
        {
            Need(U32(z, z.Length - 4) == Adler(raw), "adler-32");
        }

        var stride = 1 + width * 3;
        Need(raw.LongLength == (long)height * stride, $"inflated length {raw.Length} for {width}x{height}");
        var rgb = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            Need(raw[y * stride] == 0, "filter type");
            Buffer.BlockCopy(raw, y * stride + 1, rgb, y * width * 3, width * 3);
        }

        return new Image(width, height, rgb);
    }
}

/// <summary>
/// Seeded randomised tests of <see cref="ThumbnailOperations"/>: the RGB 565 to PNG encoder through <see cref="PngDecoder"/>, and what
/// <see cref="ThumbnailOperations.Get"/> does with the sizes it is asked for and with whatever a backend hands back.
/// </summary>
public sealed class ThumbnailFuzzTests
{
    private static readonly Guid Vm = Guid.Parse("00000000-0000-0000-0000-0000000000a1");

    /// <summary>Pixels of a kind PNG compresses differently: noise, one colour, gradients, stripes, extremes.</summary>
    private static byte[] Pixels(FuzzRng rng, int w, int h)
    {
        var bytes = new byte[w * h * 2];
        switch (rng.Next(5))
        {
            case 0:
                for (var i = 0; i < bytes.Length; i++)
                {
                    bytes[i] = (byte)rng.Next(256);
                }

                break;
            case 1:
                var c = (ushort)rng.NextU64();
                for (var i = 0; i < bytes.Length; i += 2)
                {
                    bytes[i] = (byte)c;
                    bytes[i + 1] = (byte)(c >> 8);
                }

                break;
            case 2:
                for (var i = 0; i < bytes.Length; i++)
                {
                    bytes[i] = (byte)(i * 7 / 3);
                }

                break;
            case 3:
                for (var i = 0; i < bytes.Length; i += 2)
                {
                    var v = (i / 2 / Math.Max(1, w)) % 2 == 0 ? (ushort)0xFFFF : (ushort)0;
                    bytes[i] = (byte)v;
                    bytes[i + 1] = (byte)(v >> 8);
                }

                break;
            default:
                for (var i = 0; i < bytes.Length; i++)
                {
                    bytes[i] = rng.Pick((byte)0, (byte)0xFF, (byte)0x1F, (byte)0xF8, (byte)0x07, (byte)0xE0);
                }

                break;
        }

        return bytes;
    }

    private static int Dimension(FuzzRng rng, int max) => rng.Next(6) switch
    {
        0 => 1,
        1 => max,
        2 => rng.Between(1, 4),
        3 => max - rng.Between(0, 2),
        _ => rng.Between(1, 70),
    };

    [Fact]
    public void EveryImageRoundTripsThroughAnIndependentDecoder()
    {
        Fuzz.Run(
            "png-roundtrip",
            (rng, i, describe) =>
            {
                // A few full-size images (they are the slow case); the rest are small.
                var big = i % 400 == 0;
                var w = big ? ThumbnailOperations.MaxWidth : Dimension(rng, ThumbnailOperations.MaxWidth);
                var h = big ? ThumbnailOperations.MaxHeight : (w > 200 ? rng.Between(1, 6) : Dimension(rng, ThumbnailOperations.MaxHeight));
                var pixels = Pixels(rng, w, h);
                describe($"{w}x{h}");
                var png = ThumbnailOperations.EncodePng(w, h, pixels);
                Assert.True(png.Length <= ThumbnailOperations.MaxPngBytes);
                var image = PngDecoder.Decode(png);
                Assert.Equal((w, h), (image.Width, image.Height));
                for (var p = 0; p < w * h; p++)
                {
                    int v = pixels[p * 2] | (pixels[p * 2 + 1] << 8);
                    Assert.Equal((byte)(((v >> 11) & 31) * 255 / 31), image.Rgb[p * 3]);
                    Assert.Equal((byte)(((v >> 5) & 63) * 255 / 63), image.Rgb[p * 3 + 1]);
                    Assert.Equal((byte)((v & 31) * 255 / 31), image.Rgb[p * 3 + 2]);
                }
            });
    }

    [Fact]
    public void ChannelScalingKeepsTheEndsAndNeverDecreases()
    {
        // Every one of the 65,536 values, in one image: 256 by 256.
        var all = new byte[65536 * 2];
        for (var v = 0; v < 65536; v++)
        {
            all[v * 2] = (byte)v;
            all[v * 2 + 1] = (byte)(v >> 8);
        }

        var image = PngDecoder.Decode(ThumbnailOperations.EncodePng(256, 256, all));
        for (var v = 0; v < 65536; v++)
        {
            var (r, g, b) = (image.Rgb[v * 3], image.Rgb[v * 3 + 1], image.Rgb[v * 3 + 2]);
            _ = g;
            if (((v >> 11) & 31) == 31)
            {
                Assert.Equal(255, r);
            }

            if (((v >> 11) & 31) == 0)
            {
                Assert.Equal(0, r);
            }

            if (((v >> 5) & 63) == 63)
            {
                Assert.Equal(255, g);
            }

            if ((v & 31) == 31)
            {
                Assert.Equal(255, b);
            }

            if (v > 0 && (v >> 11) == ((v - 1) >> 11))
            {
                Assert.True(r >= image.Rgb[(v - 1) * 3] || (v & 0x7FF) == 0);
            }
        }
    }

    [Fact]
    public void TheDecoderRefusesAnySingleBitOfDamageSoTheRoundTripChecksEveryByte()
    {
        Fuzz.Run(
            "png-damage",
            (rng, _, describe) =>
            {
                var w = rng.Between(1, 12);
                var h = rng.Between(1, 12);
                var png = ThumbnailOperations.EncodePng(w, h, Pixels(rng, w, h));
                var at = rng.Next(png.Length);
                var bit = rng.Next(8);
                describe($"{w}x{h} byte {at} bit {bit}");
                var damaged = (byte[])png.Clone();
                damaged[at] ^= (byte)(1 << bit);
                Assert.Throws<InvalidDataException>(() => PngDecoder.Decode(damaged));
            },
            count: Math.Min(Fuzz.Iterations, 600));
    }

    [Fact]
    public void ACorruptAdlerAloneIsCaughtAndTheEncodersOwnIsRight()
    {
        Fuzz.Run(
            "png-adler",
            (rng, _, describe) =>
            {
                var w = rng.Between(1, 20);
                var h = rng.Between(1, 20);
                var png = ThumbnailOperations.EncodePng(w, h, Pixels(rng, w, h));
                describe($"{w}x{h}");
                PngDecoder.Decode(png);

                // Find the IDAT, flip a bit of its Adler-32 and repair the chunk CRC: only the Adler check can notice now.
                var pos = 8;
                while (System.Text.Encoding.ASCII.GetString(png, pos + 4, 4) != "IDAT")
                {
                    pos += 12 + (int)((uint)((png[pos] << 24) | (png[pos + 1] << 16) | (png[pos + 2] << 8) | png[pos + 3]));
                }

                var length = (png[pos] << 24) | (png[pos + 1] << 16) | (png[pos + 2] << 8) | png[pos + 3];
                var adlerAt = pos + 8 + length - 4 + rng.Next(4);
                var bad = (byte[])png.Clone();
                bad[adlerAt] ^= (byte)(1 << rng.Next(8));
                var crc = PngDecoder.Crc(bad.AsSpan(pos + 4, 4 + length));
                bad[pos + 8 + length] = (byte)(crc >> 24);
                bad[pos + 9 + length] = (byte)(crc >> 16);
                bad[pos + 10 + length] = (byte)(crc >> 8);
                bad[pos + 11 + length] = (byte)crc;
                var ex = Assert.Throws<InvalidDataException>(() => PngDecoder.Decode(bad));
                Assert.Equal("adler-32", ex.Message);
                PngDecoder.Decode(bad, checkAdler: false);
            });
    }

    [Fact]
    public void ThePrivateCrcAndTheEncodersAgreeOnEverything()
    {
        Fuzz.Run(
            "png-crc",
            (rng, _, describe) =>
            {
                var data = new byte[rng.Between(0, 300)];
                for (var i = 0; i < data.Length; i++)
                {
                    data[i] = (byte)rng.Next(256);
                }

                describe($"{data.Length} bytes");
                Assert.Equal(PngDecoder.Crc(data), ThumbnailOperations.Crc32(0, data));
                var split = rng.Between(0, data.Length);
                Assert.Equal(PngDecoder.Crc(data), ThumbnailOperations.Crc32(ThumbnailOperations.Crc32(0, data.AsSpan(0, split)), data.AsSpan(split)));
            });
    }

    [Fact]
    public void PixelDataThatDoesNotMatchTheSizeIsRefusedWithAnArgumentException()
    {
        Fuzz.Run(
            "png-mismatch",
            (rng, _, describe) =>
            {
                var w = rng.Pick(0, -1, 1, 2, 3, 640, 65536, int.MaxValue, int.MinValue);
                var h = rng.Pick(0, -1, 1, 2, 3, 480, 65536, int.MaxValue, int.MinValue);
                var length = rng.Pick(0, 1, 2, 3, 4, 7, 8, 11, 12, 100);
                describe($"{w}x{h} with {length} bytes");
                var matches = w > 0 && h > 0 && (long)w * h * 2 == length;
                if (matches)
                {
                    Assert.NotEmpty(ThumbnailOperations.EncodePng(w, h, new byte[length]));
                }
                else
                {
                    Assert.Throws<ArgumentException>(() => ThumbnailOperations.EncodePng(w, h, new byte[length]));
                }
            });
    }

    // ---- Get, against a backend that says whatever it likes --------------------------------------------------------------------

    /// <summary>A backend whose GetThumbnail is a function the test sets; any other call fails the test.</summary>
    public class ScriptedBackend : DispatchProxy
    {
        internal Func<Guid, int, int, ThumbnailRaw> Reply { get; set; } = null!;

        internal int Calls;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Assert.Equal(nameof(IHyperVBackend.GetThumbnail), targetMethod!.Name);
            Interlocked.Increment(ref Calls);
            return Reply((Guid)args![0]!, (int)args[1]!, (int)args[2]!);
        }
    }

    private static (IHyperVBackend Backend, ScriptedBackend Script) Scripted(Func<Guid, int, int, ThumbnailRaw> reply)
    {
        var backend = DispatchProxy.Create<IHyperVBackend, ScriptedBackend>();
        var script = (ScriptedBackend)(object)backend;
        script.Reply = reply;
        return (backend, script);
    }

    /// <summary>What a hostile backend might say: sizes and buffers that agree, or are a byte off, or are odd, or overflow an int.</summary>
    private static ThumbnailRaw Hostile(FuzzRng rng, int askedW, int askedH, out bool legal)
    {
        var w = rng.Pick(askedW, askedW, 1, ThumbnailOperations.MaxWidth, ThumbnailOperations.MaxWidth + 1, 0, -1, 65536, int.MaxValue, int.MinValue, rng.Between(1, 700));
        var h = rng.Pick(askedH, askedH, 1, ThumbnailOperations.MaxHeight, ThumbnailOperations.MaxHeight + 1, 0, -1, 65536, int.MaxValue, int.MinValue, rng.Between(1, 500));
        var inRange = w is >= 1 and <= ThumbnailOperations.MaxWidth && h is >= 1 and <= ThumbnailOperations.MaxHeight;
        var exact = inRange ? w * h * 2 : rng.Pick(0, 1, 2, 4);
        var length = rng.Next(5) switch
        {
            0 => exact - 1,
            1 => exact + 1,
            2 => exact + 2,
            3 => exact / 2 | 1,
            _ => exact,
        };
        length = Math.Max(0, length);
        legal = inRange && length == exact;
        return new ThumbnailRaw(w, h, new byte[length]);
    }

    [Fact]
    public void ABackendReplyIsAcceptedOnlyWhenItsSizeAndItsPixelsAgreeAndAreWithinTheLimits()
    {
        Fuzz.Run(
            "thumbnail-backend-reply",
            (rng, _, describe) =>
            {
                var askedW = rng.Between(1, ThumbnailOperations.MaxWidth);
                var askedH = rng.Between(1, ThumbnailOperations.MaxHeight);
                ThumbnailRaw? given = null;
                var legal = false;
                var (backend, _) = Scripted((_, _, _) =>
                {
                    given = Hostile(rng, askedW, askedH, out legal);
                    return given;
                });
                describe($"asked {askedW}x{askedH}");
                try
                {
                    var info = ThumbnailOperations.Get(Policy.ReadOnly, backend, Vm, askedW, askedH);
                    describe($"asked {askedW}x{askedH}, backend gave {given!.Width}x{given.Height} with {given.Rgb565.Length} bytes");
                    Assert.True(legal, "a reply whose size and pixels disagree, or that is beyond the limits, was accepted");
                    Assert.Equal((given.Width, given.Height), (info.Width, info.Height));
                    var image = PngDecoder.Decode(Convert.FromBase64String(info.Data));
                    Assert.Equal((info.Width, info.Height), (image.Width, image.Height));
                    Assert.Equal("png", info.Format);
                    Assert.Equal(Vm, info.VmId);
                }
                catch (HyperWardException e)
                {
                    describe($"asked {askedW}x{askedH}, backend gave {given!.Width}x{given.Height} with {given.Rgb565.Length} bytes");
                    Assert.False(legal, "a legal reply was refused: " + e.Message);
                    Assert.Equal(ErrorCode.BackendFailure, e.Code);
                }
            });
    }

    [Fact]
    public void SizesAreCheckedBeforeTheBackendAndAnOutOfScopeCallerNeverReachesIt()
    {
        var policies = new[]
        {
            Policy.ReadOnly,
            Policy.Parse("operate", null),
            Policy.Parse("read", "00000000-0000-0000-0000-0000000000b2"),
            Policy.Parse("read", Vm.ToString()),
            new Policy([]),
        };
        var sizes = new int?[]
        {
            null, 1, 2, 320, 479, 480, 481, 639, 640, 641, 0, -1, int.MinValue, int.MaxValue, 65536, 1 << 30,
        };
        Fuzz.Run(
            "thumbnail-get-checks",
            (rng, _, describe) =>
            {
                var policy = rng.Pick(policies);
                var width = rng.Pick(sizes);
                var height = rng.Pick(sizes);
                describe($"width {width} height {height}");
                var (backend, script) = Scripted((_, w, h) => new ThumbnailRaw(w, h, new byte[w * h * 2]));
                var wanted = (width ?? ThumbnailOperations.DefaultWidth, height ?? ThumbnailOperations.DefaultHeight);
                var permitted = policy.Allows(Tier.Read, Vm);
                var sized = wanted.Item1 is >= 1 and <= ThumbnailOperations.MaxWidth && wanted.Item2 is >= 1 and <= ThumbnailOperations.MaxHeight;
                if (permitted && sized)
                {
                    var info = ThumbnailOperations.Get(policy, backend, Vm, width, height);
                    Assert.Equal(wanted, (info.Width, info.Height));
                    Assert.Equal(1, script.Calls);
                }
                else
                {
                    var e = Assert.Throws<HyperWardException>(() => ThumbnailOperations.Get(policy, backend, Vm, width, height));
                    Assert.Equal(permitted ? ErrorCode.InvalidArgument : ErrorCode.PolicyDenied, e.Code);
                    Assert.Equal(0, script.Calls);
                }
            });
    }
}
