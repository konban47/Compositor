using Compositor.Core.Model;
using SkiaSharp;

namespace Compositor.Core.IO.PSD;

/// <summary>
/// Unpacks Photoshop layer channels (Adobe's 2019 specification, Image Data: compression 0 raw and 1
/// PackBits) and lays them out as the bitmaps the model holds.
/// </summary>
internal static class PsdChannelCoder
{
    /// <summary>One channel's plane, cut to the part of the layer the bitmap will hold.</summary>
    public static byte[] Decode(int compression, int width, int height, ReadOnlySpan<byte> data, bool largeDocument,
        PsdCrop? crop)
    {
        if (width <= 0 || height <= 0) return [];
        if (crop is { } cut)
        {
            if (cut.X < 0 || cut.Y < 0 || cut.Width < 0 || cut.Height < 0
                || cut.X + cut.Width > width || cut.Y + cut.Height > height)
            {
                throw PsdFailure.Truncated;
            }
            if (cut.Width <= 0 || cut.Height <= 0) return [];
        }
        return compression switch
        {
            0 => Raw(width, height, data, crop),
            1 => PackBits(width, height, data, largeDocument, crop),
            _ => throw PsdFailure.Compression,
        };
    }

    public static byte[] Decode(int compression, int width, int height, PsdFileCursor input, long end,
        bool largeDocument, PsdCrop? crop, int depth = 8)
    {
        if (width <= 0 || height <= 0) return [];
        var cut = crop ?? new PsdCrop(0, 0, width, height);
        if (cut.X < 0 || cut.Y < 0 || cut.Width < 0 || cut.Height < 0
            || (long)cut.X + cut.Width > width || (long)cut.Y + cut.Height > height) throw PsdFailure.Truncated;
        if (compression == 1) return PackRows(width, height, input, end, RowCounts(input, height, largeDocument), crop);
        if (compression is 2 or 3 && depth == 16)
        {
            // ZIP prediction uses big-endian differences, reset at each scanline.
            var length = end - input.Offset;
            if (length <= 0 || length > DocumentLimits.MaxAssetBytes || width > DocumentLimits.MaxSide * 2 ||
                (long)width * height > DocumentLimits.MaxSurfacePixels * 2L) throw PsdFailure.TooLarge;
            using var source = new MemoryStream(input.Bytes(checked((int)length)), false);
            using var zip = new System.IO.Compression.ZLibStream(source, System.IO.Compression.CompressionMode.Decompress);
            var decoded = MemoryBudget.Allocate<byte>(checked(cut.Width * cut.Height));
            var scanline = new byte[width];
            try
            {
                for (var y = 0; y < height; y++)
                {
                    input.Need(0);
                    zip.ReadExactly(scanline);
                    if (y < cut.Y || y >= cut.Y + cut.Height) continue;
                    if (compression == 3)
                    {
                        ushort previous = 0;
                        for (var x = 0; x < width; x += 2)
                        {
                            previous = unchecked((ushort)(previous + (scanline[x] << 8) + scanline[x + 1]));
                            scanline[x] = (byte)(previous >> 8); scanline[x + 1] = (byte)previous;
                        }
                    }
                    scanline.AsSpan(cut.X, cut.Width).CopyTo(decoded.AsSpan((y - cut.Y) * cut.Width));
                }
                if (zip.ReadByte() != -1) throw PsdFailure.Truncated;
            }
            catch (Exception error) when (error is EndOfStreamException or InvalidDataException) { throw PsdFailure.Truncated; }
            return decoded;
        }
        if (compression != 0) throw PsdFailure.Compression;
        var start = input.Offset;
        if ((long)width * height > end - start) throw PsdFailure.Truncated;
        var result = MemoryBudget.Allocate<byte>(checked(cut.Width * cut.Height));
        for (var row = 0; row < cut.Height; row++)
        {
            input.Offset = start + (long)(cut.Y + row) * width + cut.X;
            input.Read(result.AsSpan(row * cut.Width, cut.Width));
        }
        return result;
    }

    public static int[] RowCounts(PsdFileCursor input, int rows, bool largeDocument)
    {
        var counts = MemoryBudget.Allocate<int>(rows);
        for (var row = 0; row < rows; row++)
        {
            var value = largeDocument ? input.U32() : input.U16();
            if (value > int.MaxValue) throw PsdFailure.TooLarge;
            counts[row] = (int)value;
        }
        return counts;
    }

    public static byte[] PackRows(int width, int height, PsdFileCursor input, long end, int[] counts,
        PsdCrop? crop, int firstRow = 0)
    {
        var cut = crop ?? new PsdCrop(0, 0, width, height);
        var result = MemoryBudget.Allocate<byte>(checked(cut.Width * cut.Height));
        for (var row = 0; row < height; row++)
        {
            var count = counts[firstRow + row];
            if (count > end - input.Offset) throw PsdFailure.Truncated;
            if (row >= cut.Y && row < cut.Y + cut.Height)
            {
                // A row, never the complete compressed channel, is resident while unpacking.
                if (count > DocumentLimits.MaxAssetBytes) throw PsdFailure.TooLarge;
                var bytes = input.Bytes(count); var offset = 0;
                UnpackRow(bytes, ref offset, count, width, result.AsSpan((row - cut.Y) * cut.Width, cut.Width), cut.X);
            }
            else input.Skip(count);
        }
        return result;
    }

    private static byte[] Raw(int width, int height, ReadOnlySpan<byte> data, PsdCrop? crop)
    {
        var expected = width * height;
        if (data.Length < expected) throw PsdFailure.Truncated;
        var cut = crop ?? new PsdCrop(0, 0, width, height);
        var plane = new byte[cut.Width * cut.Height];
        for (var row = 0; row < cut.Height; row++)
        {
            var source = (cut.Y + row) * width + cut.X;
            data.Slice(source, cut.Width).CopyTo(plane.AsSpan(row * cut.Width));
        }
        return plane;
    }

    private static byte[] PackBits(int width, int height, ReadOnlySpan<byte> data, bool largeDocument, PsdCrop? crop)
    {
        var offset = 0;
        var counts = RowCounts(data, ref offset, height, largeDocument);
        return PackRows(width, height, data, counts, ref offset, crop);
    }

    /// <summary>The byte count of each row, which one PackBits block shares across all its channels.</summary>
    public static int[] RowCounts(ReadOnlySpan<byte> data, ref int offset, int rows, bool largeDocument)
    {
        var counts = new int[rows];
        for (var row = 0; row < rows; row++)
        {
            counts[row] = largeDocument ? Count32(data, ref offset) : Count16(data, ref offset);
        }
        return counts;
    }

    /// <summary>
    /// One plane of rows already counted, from where the previous plane stopped. A merged image shares one
    /// count table across its channels, so the plane says where its rows begin in it.
    /// </summary>
    public static byte[] PackRows(int width, int height, ReadOnlySpan<byte> data, int[] counts, ref int offset,
        PsdCrop? crop, int firstRow = 0)
    {
        var cut = crop ?? new PsdCrop(0, 0, width, height);
        var plane = new byte[cut.Width * cut.Height];
        for (var row = 0; row < height; row++)
        {
            var end = offset + counts[firstRow + row];
            if (end > data.Length) throw PsdFailure.Truncated;
            if (row >= cut.Y && row < cut.Y + cut.Height)
            {
                UnpackRow(data, ref offset, end, width, plane.AsSpan((row - cut.Y) * cut.Width, cut.Width), cut.X);
            }
            // Each row starts where its own byte count says, so a row may be padded without losing the next.
            offset = end;
        }
        return plane;
    }

    /// <summary>One PackBits row: runs of the width given, of which the crop's columns are kept.</summary>
    private static void UnpackRow(ReadOnlySpan<byte> data, ref int offset, int end, int width, Span<byte> destination,
        int startX)
    {
        var written = 0;
        while (written < width)
        {
            if (offset >= end) throw PsdFailure.Truncated;
            var count = (sbyte)data[offset++];
            if (count >= 0)
            {
                var run = count + 1;
                if (written + run > width || offset + run > end) throw PsdFailure.Truncated;
                Keep(destination, startX, written, data.Slice(offset, run));
                offset += run;
                written += run;
            }
            else if (count != -128)
            {
                // -128 is a no-op the Macintosh routine emits; every other negative run repeats the next byte.
                var run = 1 - count;
                if (written + run > width || offset >= end) throw PsdFailure.Truncated;
                var value = data[offset++];
                var from = Math.Max(written, startX);
                var to = Math.Min(written + run, startX + destination.Length);
                if (to > from) destination.Slice(from - startX, to - from).Fill(value);
                written += run;
            }
        }
    }

    private static void Keep(Span<byte> destination, int startX, int written, ReadOnlySpan<byte> source)
    {
        var from = Math.Max(written, startX);
        var to = Math.Min(written + source.Length, startX + destination.Length);
        if (to > from) source.Slice(from - written, to - from).CopyTo(destination.Slice(from - startX));
    }

    private static int Count16(ReadOnlySpan<byte> data, ref int offset)
    {
        if (offset + 2 > data.Length) throw PsdFailure.Truncated;
        var count = data[offset] << 8 | data[offset + 1];
        offset += 2;
        return count;
    }

    private static int Count32(ReadOnlySpan<byte> data, ref int offset)
    {
        if (offset + 4 > data.Length) throw PsdFailure.Truncated;
        var count = (int)((uint)data[offset] << 24 | (uint)data[offset + 1] << 16 | (uint)data[offset + 2] << 8 | data[offset + 3]);
        offset += 4;
        return count;
    }

    /// <summary>A layer's pixels: straight (unpremultiplied) sRGB, top row first.</summary>
    public static SKBitmap Rgba(int width, int height, byte[]? red, byte[]? green, byte[]? blue, byte[]? alpha)
    {
        var bitmap = Bitmaps.Allocate(Bitmaps.ColorInfo(width, height));
        var pixels = bitmap.GetPixelSpan();
        var stride = bitmap.RowBytes;
        for (var y = 0; y < height; y++)
        {
            var source = y * width;
            var destination = y * stride;
            for (var x = 0; x < width; x++)
            {
                var at = destination + x * 4;
                pixels[at] = red is null ? (byte)0 : red[source + x];
                pixels[at + 1] = green is null ? (byte)0 : green[source + x];
                pixels[at + 2] = blue is null ? (byte)0 : blue[source + x];
                // A layer with no transparency channel is opaque.
                pixels[at + 3] = alpha is null ? (byte)255 : alpha[source + x];
            }
        }
        return bitmap;
    }

    public static SKBitmap Rgba16(int width, int height, byte[]? red, byte[]? green, byte[]? blue, byte[]? alpha)
    {
        static float Read(byte[]? plane, int index, float fallback = 0) => plane is null ? fallback :
            System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(plane.AsSpan(index * 2)) / 65535f;
        var bitmap = Bitmaps.Allocate(DeepPixels.Info(width, height));
        var values = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bitmap.GetPixelSpan());
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var at = y * bitmap.RowBytes / 4 + x * 4;
            var i = y * width + x;
            values[at] = Read(red, i); values[at + 1] = Read(green, i);
            values[at + 2] = Read(blue, i); values[at + 3] = Read(alpha, i, 1);
        }
        return bitmap;
    }

    /// <summary>An 8-bit grayscale mask: white reveals, black hides.</summary>
    public static SKBitmap Gray(int width, int height, byte[] gray)
    {
        var bitmap = Bitmaps.Allocate(Bitmaps.MaskInfo(width, height));
        var pixels = bitmap.GetPixelSpan();
        var stride = bitmap.RowBytes;
        for (var y = 0; y < height; y++)
        {
            gray.AsSpan(y * width, width).CopyTo(pixels.Slice(y * stride, width));
        }
        return bitmap;
    }
}

/// <summary>The errors reading a Photoshop file reports, as the rest of the importer does.</summary>
internal static class PsdFailure
{
    public static ImportException Truncated => new(ImportError.Unreadable);

    public static ImportException Version => new(ImportError.Unsupported,
        "This Photoshop file uses a format version Compositor can't read.");

    public static ImportException ColorMode => new(ImportError.Unsupported,
        "Only 8-bit or 16-bit RGB and 8-bit CMYK Photoshop files can be imported.");

    public static ImportException Compression => new(ImportError.Unsupported,
        "This Photoshop file uses a layer compression method that isn't supported.");

    public static ImportException TooLarge => new(ImportError.TooLarge);
}
