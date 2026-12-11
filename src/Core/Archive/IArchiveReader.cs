namespace FlowViewer.Core.Archive;

public sealed record ArchiveEntry(int Index, string Name, long UnpackedBytes, bool IsEncrypted);

public enum ZipNameEncoding
{
    Automatic,
    Gbk,
    Utf8,
    Cp437
}

public interface IArchiveReader : IDisposable
{
    IReadOnlyList<ArchiveEntry> Entries { get; }
    Stream OpenEntry(ArchiveEntry entry, CancellationToken cancellationToken = default);
    Stream OpenEntryPrefix(ArchiveEntry entry, int maxBytes, CancellationToken cancellationToken = default);
}

public interface IArchiveReaderFactory
{
    IArchiveReader Open(string path, string? password, ZipNameEncoding encoding = ZipNameEncoding.Automatic,
        CancellationToken cancellationToken = default);
}

public class ArchiveReadException(string message, Exception? inner = null) : IOException(message, inner);
public sealed class ArchivePasswordException(string message) : ArchiveReadException(message);
public sealed class CorruptArchiveException(string message, Exception? inner = null) : ArchiveReadException(message, inner);
public sealed class UnsupportedArchiveException() : ArchiveReadException("请选择 ZIP 或 RAR 压缩包。");
public sealed class SolidArchiveNotSupportedException() : ArchiveReadException("不支持固实 RAR。");
