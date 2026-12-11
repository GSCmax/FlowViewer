using System.Buffers.Binary;
using System.Text;

namespace FlowViewer.Core.Archive;

internal static class ZipEncodingProbe
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static int Detect(Stream file, CancellationToken token)
    {
        // The central directory holds the raw filenames and UTF-8 flags without touching file data.
        try
        {
            if (file.Length < 22)
                return 0;
            int tailLength = (int)Math.Min(file.Length, 22 + ushort.MaxValue);
            var tail = new byte[tailLength];
            long tailStart = file.Length - tailLength;
            file.Position = tailStart;
            file.ReadExactly(tail);

            for (int i = tail.Length - 22; i >= 0; i--)
            {
                ReadOnlySpan<byte> end = tail.AsSpan(i);
                if (U32(end) != 0x06054b50 || i + 22 + U16(end[20..]) != tailLength)
                    continue;
                ulong count = U16(end[10..]);
                ulong offset = U32(end[16..]);
                if (count == ushort.MaxValue || offset == uint.MaxValue)
                    (count, offset) = ReadZip64(file, tailStart + i);
                return ChooseCodePage(file, count, offset, token);
            }
            return 0;
        }
        catch (EndOfStreamException) { return 0; }
        finally { file.Position = 0; }
    }

    private static (ulong Count, ulong Offset) ReadZip64(Stream file, long end)
    {
        Span<byte> locator = stackalloc byte[20];
        if (end < locator.Length)
            return default;
        file.Position = end - locator.Length;
        file.ReadExactly(locator);
        ulong offset = U64(locator[8..]);
        if (U32(locator) != 0x07064b50 || offset > (ulong)(end - 20))
            return default;
        Span<byte> zip64 = stackalloc byte[56];
        file.Position = (long)offset;
        file.ReadExactly(zip64);
        return U32(zip64) == 0x06064b50 ? (U64(zip64[32..]), U64(zip64[48..])) : default;
    }

    private static int ChooseCodePage(Stream file, ulong count, ulong offset, CancellationToken token)
    {
        if (offset > (ulong)file.Length)
            return 0;
        file.Position = (long)offset;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding gbk = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        Span<byte> header = stackalloc byte[46];
        byte[] name = new byte[ushort.MaxValue];
        int gbkNames = 0;
        int utf8Names = 0;
        int legacyNames = 0;
        for (ulong index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            file.ReadExactly(header);
            if (U32(header) != 0x02014b50)
                return 0;
            int length = U16(header[28..]);
            if ((U16(header[8..]) & 0x800) == 0)
            {
                Span<byte> bytes = name.AsSpan(0, length);
                file.ReadExactly(bytes);
                if (bytes.IndexOfAnyInRange((byte)128, byte.MaxValue) >= 0)
                {
                    if (TryDecode(Utf8, bytes, out _))
                        utf8Names++;
                    else if (TryDecode(gbk, bytes, out string candidate) &&
                        candidate.Any(c => c is >= '\u4e00' and <= '\u9fff'))
                        gbkNames++;
                    else
                        legacyNames++;
                }
            }
            else
            {
                file.Seek(length, SeekOrigin.Current);
            }
            file.Seek(U16(header[30..]) + U16(header[32..]), SeekOrigin.Current);
        }
        if (gbkNames > utf8Names + legacyNames)
            return 936;
        return utf8Names > 0 && gbkNames == 0 && legacyNames == 0 ? 65001 : 0;
    }

    private static bool TryDecode(Encoding encoding, ReadOnlySpan<byte> bytes, out string decoded)
    {
        try
        {
            decoded = encoding.GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            decoded = "";
            return false;
        }
    }

    private static ushort U16(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt16LittleEndian(data);
    private static uint U32(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt32LittleEndian(data);
    private static ulong U64(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt64LittleEndian(data);
}
