using System.Buffers.Binary;
using System.IO;

namespace FlowViewer.Core.Decoding;

public static class SizeProbe
{
    public const int MaxHeaderBytes = 256 * 1024;

    public static ImageSize Probe(Stream data)
    {
        var (size, orientation) = Read(data);
        return orientation is >= 5 and <= 8 ? new ImageSize(size.Height, size.Width) : size;
    }

    public static (ImageSize Size, int Orientation) Read(Stream data)
    {
        long position = data.Position;
        try
        {
            Span<byte> header = stackalloc byte[32];
            int count = data.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            if (count >= 24 && header[0] == 137 && header[1..8].SequenceEqual("PNG\r\n\x1a\n"u8) &&
                header[12..16].SequenceEqual("IHDR"u8))
                return (new ImageSize(I32Be(header[16..]), I32Be(header[20..])), 1);
            if (count >= 26 && header[..2].SequenceEqual("BM"u8))
            {
                int height = I32Le(header[22..]);
                return U32Le(header[14..]) == 12
                    ? (new ImageSize(U16Le(header[18..]), U16Le(header[20..])), 1)
                    : (new ImageSize(I32Le(header[18..]), height == int.MinValue ? 0 : Math.Abs(height)), 1);
            }
            if (count >= 10 && (header[..6].SequenceEqual("GIF87a"u8) || header[..6].SequenceEqual("GIF89a"u8)))
                return (new ImageSize(U16Le(header[6..]), U16Le(header[8..])), 1);
            if (count >= 25 && header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8))
                return (Webp(header[..count]), 1);
            if (count >= 2 && header[0] == 255 && header[1] == 216)
            {
                data.Position = position + 2;
                return ReadJpeg(data, position + MaxHeaderBytes);
            }
            return default;
        }
        catch (EndOfStreamException) { return default; }
        finally { data.Position = position; }
    }

    private static ImageSize Webp(ReadOnlySpan<byte> header)
    {
        var chunk = header[12..16];
        if (header.Length >= 30 && chunk.SequenceEqual("VP8X"u8))
            return new ImageSize(1 + U24(header[24..]), 1 + U24(header[27..]));
        if (chunk.SequenceEqual("VP8L"u8) && header[20] == 0x2f)
        {
            uint bits = U32Le(header[21..]);
            return new ImageSize(1 + (int)(bits & 0x3fff), 1 + (int)((bits >> 14) & 0x3fff));
        }
        if (header.Length >= 30 && chunk.SequenceEqual("VP8 "u8) &&
            header[23..26].SequenceEqual(new byte[] { 0x9d, 0x01, 0x2a }))
            return new ImageSize(U16Le(header[26..]) & 0x3fff, U16Le(header[28..]) & 0x3fff);
        return default;
    }

    private static (ImageSize, int) ReadJpeg(Stream data, long end)
    {
        ImageSize size = default;
        int orientation = 1;
        Span<byte> segmentLength = stackalloc byte[2];
        Span<byte> frame = stackalloc byte[5];
        while (data.Position + 4 <= Math.Min(data.Length, end))
        {
            if (data.ReadByte() != 255)
                break;
            int marker;
            do { marker = data.ReadByte(); } while (marker == 255 && data.Position < end);
            if (marker is <= 0 or 0xDA or 0xD9)
                break;
            if (marker is 0x01 or >= 0xD0 and <= 0xD7)
                continue;
            data.ReadExactly(segmentLength);
            int length = BinaryPrimitives.ReadUInt16BigEndian(segmentLength) - 2;
            long next = data.Position + length;
            if (length < 0 || next > Math.Min(end, data.Length))
                break;

            if (marker == 0xE1 && length >= 14)
            {
                byte[] exif = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    data.ReadExactly(exif.AsSpan(0, length));
                    int tag = ExifOrientation(exif.AsSpan(0, length));
                    if (tag != 0)
                        orientation = tag;
                }
                finally { System.Buffers.ArrayPool<byte>.Shared.Return(exif); }
            }
            else if (length >= 5 && marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or
                0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                data.ReadExactly(frame);
                size = new ImageSize(BinaryPrimitives.ReadUInt16BigEndian(frame[3..]),
                    BinaryPrimitives.ReadUInt16BigEndian(frame[1..]));
            }
            data.Position = next;
        }
        return (size, orientation);
    }

    private static int ExifOrientation(ReadOnlySpan<byte> exif)
    {
        if (!exif[..6].SequenceEqual("Exif\0\0"u8))
            return 0;
        ReadOnlySpan<byte> tiff = exif[6..];
        bool little = tiff[..2].SequenceEqual("II"u8);
        if (!little && !tiff[..2].SequenceEqual("MM"u8))
            return 0;
        if (U16(tiff[2..], little) != 42)
            return 0;
        uint offset = U32(tiff[4..], little);
        if (offset > tiff.Length - 2)
            return 0;
        var fields = tiff[(int)offset..];
        int count = Math.Min(U16(fields, little), (fields.Length - 2) / 12);
        for (int i = 0; i < count; i++)
        {
            var field = fields.Slice(2 + i * 12, 12);
            if (U16(field, little) == 0x112 && U16(field[2..], little) == 3 && U32(field[4..], little) == 1)
            {
                int orientation = U16(field[8..], little);
                return orientation is >= 1 and <= 8 ? orientation : 0;
            }
        }
        return 0;
    }

    private static ushort U16(ReadOnlySpan<byte> data, bool little) =>
        little ? U16Le(data) : BinaryPrimitives.ReadUInt16BigEndian(data);
    private static uint U32(ReadOnlySpan<byte> data, bool little) =>
        little ? U32Le(data) : BinaryPrimitives.ReadUInt32BigEndian(data);
    private static ushort U16Le(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt16LittleEndian(data);
    private static uint U32Le(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt32LittleEndian(data);
    private static int I32Le(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadInt32LittleEndian(data);
    private static int I32Be(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadInt32BigEndian(data);
    private static int U24(ReadOnlySpan<byte> data) => data[0] | data[1] << 8 | data[2] << 16;
}
