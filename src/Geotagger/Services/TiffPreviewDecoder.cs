using System.Buffers.Binary;
using SkiaSharp;

namespace Geotagger.Services;

/// <summary>
/// Decodes baseline uncompressed 8-bit TIFFs, which Skia cannot read. Raw files whose main image Skia and
/// exiftool can't help with (JPEG XL DNGs, for one) often carry only an uncompressed RGB preview, which
/// exiftool hands back as a small TIFF (PreviewTIFF / ThumbnailTIFF).
/// </summary>
internal static class TiffPreviewDecoder
{
    private const int MaxPixels = 64_000_000;

    /// <summary>Returns the image, or null if the file isn't an uncompressed 8-bit grey/RGB(A) TIFF.</summary>
    public static SKBitmap? Decode(string path)
    {
        try { return Decode(File.ReadAllBytes(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public static SKBitmap? Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8) return null;
        bool little = data[0] == 'I' && data[1] == 'I';
        if (!little && !(data[0] == 'M' && data[1] == 'M')) return null;
        if (U16(data, 2, little) != 42) return null;

        long ifd = U32(data, 4, little);
        if (ifd <= 0 || ifd + 2 > data.Length) return null;
        int count = U16(data, (int)ifd, little);
        if (ifd + 2 + count * 12L > data.Length) return null;

        int width = 0, height = 0, compression = 1, photometric = -1, samples = 1, planar = 1;
        int rowsPerStrip = int.MaxValue;
        long[] bits = [1], offsets = [], counts = [];
        for (int i = 0; i < count; i++)
        {
            int e = (int)ifd + 2 + i * 12;
            int tag = U16(data, e, little);
            long[]? values = ReadValues(data, e, little);
            if (values is null || values.Length == 0) continue;
            switch (tag)
            {
                case 0x0100: width = (int)values[0]; break;
                case 0x0101: height = (int)values[0]; break;
                case 0x0102: bits = values; break;
                case 0x0103: compression = (int)values[0]; break;
                case 0x0106: photometric = (int)values[0]; break;
                case 0x0111: offsets = values; break;
                case 0x0115: samples = (int)values[0]; break;
                case 0x0116: rowsPerStrip = (int)Math.Min(values[0], int.MaxValue); break;
                case 0x0117: counts = values; break;
                case 0x011C: planar = (int)values[0]; break;
            }
        }

        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels) return null;
        if (compression != 1 || planar != 1 || bits.Any(b => b != 8) || offsets.Length == 0) return null;
        bool grey = photometric is 0 or 1 && samples is 1 or 2;
        bool rgb = photometric == 2 && samples >= 3;
        if (!grey && !rgb) return null;

        // Gather the strips into one contiguous run of rows.
        int stride = width * samples;
        var pixels = new byte[(long)stride * height];
        long written = 0;
        for (int s = 0; s < offsets.Length && written < pixels.Length; s++)
        {
            long offset = offsets[s];
            long length = s < counts.Length ? counts[s] : (long)Math.Min(rowsPerStrip, height) * stride;
            length = Math.Min(length, pixels.Length - written);
            if (offset < 0 || offset + length > data.Length) return null;
            data.Slice((int)offset, (int)length).CopyTo(pixels.AsSpan((int)written));
            written += length;
        }
        if (written < pixels.Length) return null;

        var output = new byte[(long)width * height * 4];
        for (long p = 0, src = 0, o = 0; p < (long)width * height; p++, src += samples, o += 4)
        {
            byte r, g, b;
            if (grey)
            {
                byte v = photometric == 0 ? (byte)(255 - pixels[src]) : pixels[src];
                r = g = b = v;
            }
            else
            {
                r = pixels[src];
                g = pixels[src + 1];
                b = pixels[src + 2];
            }
            output[o] = r;
            output[o + 1] = g;
            output[o + 2] = b;
            output[o + 3] = 255; // previews are opaque; ignore any alpha/extra samples
        }
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        System.Runtime.InteropServices.Marshal.Copy(output, 0, bitmap.GetPixels(), output.Length);
        return bitmap;
    }

    private static long[]? ReadValues(ReadOnlySpan<byte> data, int entry, bool little)
    {
        int type = U16(data, entry + 2, little);
        long n = U32(data, entry + 4, little);
        int size = type switch { 1 or 2 or 6 or 7 => 1, 3 or 8 => 2, 4 or 9 or 13 => 4, 16 or 17 or 18 => 8, _ => 0 };
        if (size == 0 || n <= 0 || n > 1_000_000) return null;
        long total = n * size;
        long at = total <= 4 ? entry + 8 : U32(data, entry + 8, little);
        if (at < 0 || at + total > data.Length) return null;

        var values = new long[n];
        for (int i = 0; i < n; i++)
        {
            int pos = (int)(at + i * size);
            values[i] = size switch
            {
                1 => data[pos],
                2 => U16(data, pos, little),
                4 => U32(data, pos, little),
                _ => (long)(little ? BinaryPrimitives.ReadUInt64LittleEndian(data[pos..]) : BinaryPrimitives.ReadUInt64BigEndian(data[pos..])),
            };
        }
        return values;
    }

    private static int U16(ReadOnlySpan<byte> d, int pos, bool little) =>
        little ? BinaryPrimitives.ReadUInt16LittleEndian(d[pos..]) : BinaryPrimitives.ReadUInt16BigEndian(d[pos..]);

    private static long U32(ReadOnlySpan<byte> d, int pos, bool little) =>
        little ? BinaryPrimitives.ReadUInt32LittleEndian(d[pos..]) : BinaryPrimitives.ReadUInt32BigEndian(d[pos..]);
}
