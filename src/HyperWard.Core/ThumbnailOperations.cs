using System.IO.Compression;

namespace HyperWard.Core;

/// <summary>The raw thumbnail a backend returns: <see cref="Width"/> by <see cref="Height"/> pixels of RGB 565, two bytes each, little-endian, row by row.</summary>
/// <param name="Width">Pixels per row.</param>
/// <param name="Height">Rows.</param>
/// <param name="Rgb565">The pixels. Untrusted: it is the guest's screen as the host drew it.</param>
public sealed record ThumbnailRaw(int Width, int Height, byte[] Rgb565);

/// <summary>What <c>get_thumbnail</c> returns: the screen as a PNG, base64 encoded. Pixels only; decode it as an image, never as text.</summary>
/// <param name="VmId">The VM.</param>
/// <param name="Width">Pixels per row.</param>
/// <param name="Height">Rows.</param>
/// <param name="Format">Always <c>png</c>.</param>
/// <param name="Data">The PNG file, base64.</param>
public sealed record ThumbnailInfo(Guid VmId, int Width, int Height, string Format, string Data);

/// <summary>
/// <c>get_thumbnail</c> with its checks, in the order every caller (the C ABI and the broker) must run them: the tier on the VM,
/// the size limits, the backend, then the checks on what the backend returned, and the conversion from RGB 565 to PNG.
/// </summary>
public static class ThumbnailOperations
{
    /// <summary>The widest thumbnail that can be asked for.</summary>
    public const int MaxWidth = 640;

    /// <summary>The tallest thumbnail that can be asked for.</summary>
    public const int MaxHeight = 480;

    /// <summary>The size asked for when the caller names none.</summary>
    public const int DefaultWidth = 320;

    /// <summary>The height asked for when the caller names none.</summary>
    public const int DefaultHeight = 240;

    /// <summary>The most PNG bytes a reply carries (before base64). A 640 by 480 image of 8-bit RGB is 921,600 bytes raw, so this never refuses a legal size.</summary>
    public const int MaxPngBytes = 1024 * 1024;

    /// <summary>Takes a thumbnail of a VM. Read, on the VM.</summary>
    public static ThumbnailInfo Get(Policy policy, IHyperVBackend backend, Guid vm, int? width, int? height)
    {
        policy.Require(Tier.Read, vm, "get_thumbnail");
        var w = width ?? DefaultWidth;
        var h = height ?? DefaultHeight;
        if (w is < 1 or > MaxWidth || h is < 1 or > MaxHeight)
        {
            throw new HyperWardException(
                ErrorCode.InvalidArgument, $"A thumbnail is 1 to {MaxWidth} pixels wide and 1 to {MaxHeight} high.");
        }

        var raw = backend.GetThumbnail(vm, w, h);

        // The backend is not trusted to honor the size: check what came back before decoding any of it.
        if (raw is null || raw.Rgb565 is null || raw.Width < 1 || raw.Width > MaxWidth || raw.Height < 1 || raw.Height > MaxHeight
            || raw.Rgb565.LongLength != (long)raw.Width * raw.Height * 2)
        {
            throw new HyperWardException(
                ErrorCode.BackendFailure, "Hyper-V returned a thumbnail whose size does not match its pixel data, so it was discarded.");
        }

        var png = EncodePng(raw.Width, raw.Height, raw.Rgb565);
        if (png.Length > MaxPngBytes)
        {
            throw new HyperWardException(ErrorCode.BackendFailure, $"The thumbnail is larger than {MaxPngBytes} bytes as a PNG, so it was discarded.");
        }

        return new ThumbnailInfo(vm, raw.Width, raw.Height, "png", Convert.ToBase64String(png));
    }

    /// <summary>
    /// Converts RGB 565 pixels (little-endian, two bytes each) to a PNG file of 8-bit RGB, with no filtering. Each channel is
    /// scaled to the full 0 to 255 range, so white stays white.
    /// </summary>
    public static byte[] EncodePng(int width, int height, ReadOnlySpan<byte> rgb565)
    {
        // The caps also keep the scanline buffer (height * (1 + 3 * width)) far from int overflow for any caller.
        if (width < 1 || height < 1 || width > MaxWidth || height > MaxHeight || rgb565.Length != (long)width * height * 2)
        {
            throw new ArgumentException("The pixel data does not match the size.");
        }

        var scanlines = new byte[height * (1 + width * 3)];
        var o = 0;
        var i = 0;
        for (var y = 0; y < height; y++)
        {
            scanlines[o++] = 0; // filter type: none
            for (var x = 0; x < width; x++)
            {
                int pixel = rgb565[i] | (rgb565[i + 1] << 8);
                i += 2;
                scanlines[o++] = (byte)(((pixel >> 11) & 31) * 255 / 31);
                scanlines[o++] = (byte)(((pixel >> 5) & 63) * 255 / 63);
                scanlines[o++] = (byte)((pixel & 31) * 255 / 31);
            }
        }

        using var output = new MemoryStream();
        output.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

        Span<byte> header = stackalloc byte[13];
        WriteBigEndian(header[..4], (uint)width);
        WriteBigEndian(header[4..8], (uint)height);
        header[8] = 8; // bit depth
        header[9] = 2; // colour type: truecolour
        WriteChunk(output, "IHDR"u8, header);

        using (var compressed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(scanlines);
            }

            WriteChunk(output, "IDAT"u8, compressed.GetBuffer().AsSpan(0, (int)compressed.Length));
        }

        WriteChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        WriteBigEndian(word, (uint)data.Length);
        output.Write(word);
        output.Write(type);
        output.Write(data);
        var crc = Crc32(Crc32(0, type), data);
        WriteBigEndian(word, crc);
        output.Write(word);
    }

    private static void WriteBigEndian(Span<byte> destination, uint value)
    {
        destination[0] = (byte)(value >> 24);
        destination[1] = (byte)(value >> 16);
        destination[2] = (byte)(value >> 8);
        destination[3] = (byte)value;
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }

    /// <summary>CRC-32 as PNG uses it (ISO 3309), continuing from <paramref name="crc"/>.</summary>
    internal static uint Crc32(uint crc, ReadOnlySpan<byte> data)
    {
        var c = ~crc;
        foreach (var b in data)
        {
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        }

        return ~c;
    }
}
