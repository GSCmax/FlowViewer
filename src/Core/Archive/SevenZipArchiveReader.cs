using System.Runtime.InteropServices;

namespace FlowViewer.Core.Archive;

public sealed class SevenZipArchiveReaderFactory : IArchiveReaderFactory
{
    public IArchiveReader Open(string path, string? password, ZipNameEncoding encoding = ZipNameEncoding.Automatic,
        CancellationToken cancellationToken = default) =>
        OpenCore(path, password, encoding, catalog: true, cancellationToken);

    // The session already has stable native entry IDs. Workers only open the native handle.
    public IArchiveReader OpenWorker(string path, string? password, CancellationToken cancellationToken) =>
        OpenCore(path, password, ZipNameEncoding.Automatic, catalog: false, cancellationToken);

    private static SevenZipArchiveReader OpenCore(string path, string? password, ZipNameEncoding encoding,
        bool catalog, CancellationToken cancellationToken)
    {
        var input = new ArchiveInput(path, cancellationToken);
        INativeArchive? native = null;
        SevenZipArchiveReader? reader = null;
        try
        {
            byte format = input.DetectFormat(path);
            native = SevenZipNative.Create(format);
            if (catalog && format == 1)
            {
                int codePage = encoding switch
                {
                    ZipNameEncoding.Gbk => 936,
                    ZipNameEncoding.Utf8 => 65001,
                    ZipNameEncoding.Cp437 => 437,
                    _ => ZipEncodingProbe.Detect(input.File, cancellationToken)
                };

                if (codePage != 0)
                {
                    nint name = Marshal.StringToCoTaskMemUni("cp");
                    try
                    {
                        var value = new PropVariant { Type = 19, Unsigned = (uint)codePage };
                        Marshal.ThrowExceptionForHR(((IArchiveProperties)native).SetProperties(ref name, ref value, 1));
                    }
                    finally { Marshal.FreeCoTaskMem(name); }
                }
            }

            var callback = new OpenCallback(password, cancellationToken);
            ulong maxCheck = 0;
            int result = native.Open(input, ref maxCheck, callback);
            cancellationToken.ThrowIfCancellationRequested();
            if (result != 0)
            {
                if (callback.Requested)
                    throw new ArchivePasswordException("需要正确的压缩包密码，或加密头已损坏。");
                throw new CorruptArchiveException("压缩包目录无法读取。");
            }

            reader = new SevenZipArchiveReader(native, input, password);
            if (format != 1 && reader.Property(ArchiveProperty.Solid).Boolean)
                throw new SolidArchiveNotSupportedException();
            if (reader.Property(ArchiveProperty.ErrorFlags).Number != 0)
                throw new CorruptArchiveException("压缩包目录损坏或不完整。");
            if (catalog)
                reader.LoadCatalog(cancellationToken);
            return reader;
        }
        catch
        {
            if (reader is not null)
                reader.Dispose();
            else
            {
                if (native is not null)
                    Marshal.FinalReleaseComObject(native);
                input.Dispose();
            }
            throw;
        }
        finally
        {
            input.Token = default;
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class OpenCallback(string? password, CancellationToken token) : IOpenCallback, IArchivePassword
    {
        public bool Requested { get; private set; }
        public int SetTotal(nint files, nint bytes) => token.IsCancellationRequested ? SevenZipNative.Abort : 0;
        public int SetCompleted(nint files, nint bytes) => SetTotal(files, bytes);
        public int CryptoGetTextPassword(out nint value)
        {
            Requested = true;
            value = password is null ? 0 : Marshal.StringToBSTR(password);
            return password is null ? SevenZipNative.Abort : SetTotal(0, 0);
        }
    }
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class ArchiveInput : IArchiveStream, IDisposable
{
    public ArchiveInput(string path, CancellationToken token)
    {
        File = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Token = token;
    }

    public FileStream File { get; }
    public CancellationToken Token { get; set; }

    public byte DetectFormat(string path)
    {
        Span<byte> signature = stackalloc byte[8];
        int count = File.ReadAtLeast(signature, signature.Length, throwOnEndOfStream: false);
        File.Position = 0;
        if (count >= 4 && (signature[..4].SequenceEqual("PK\x03\x04"u8) ||
                           signature[..4].SequenceEqual("PK\x05\x06"u8) ||
                           signature[..4].SequenceEqual("PK\x07\x08"u8)))
            return 1; // ZIP
        if (count >= 7 && signature[..6].SequenceEqual("Rar!\x1A\x07"u8))
        {
            if (signature[6] == 0)
                return 3; // RAR
            if (count == 8 && signature[6] == 1 && signature[7] == 0)
                return 0xCC; // RAR5
        }
        if ((count >= 2 && signature[..2].SequenceEqual("PK"u8) && Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase)) ||
            (count >= 4 && signature[..4].SequenceEqual("Rar!"u8)))
            throw new CorruptArchiveException("压缩包文件头不完整。");
        throw new UnsupportedArchiveException();
    }

    public unsafe int Read(nint buffer, uint size, nint processedSize)
    {
        if (processedSize != 0)
            *(uint*)processedSize = 0;
        if (Token.IsCancellationRequested)
            return SevenZipNative.Abort;
        try
        {
            int read = File.Read(new Span<byte>((void*)buffer, checked((int)size)));
            if (processedSize != 0)
                *(uint*)processedSize = (uint)read;
            return 0;
        }
        catch (IOException) { return SevenZipNative.Fail; }
    }

    public unsafe int Seek(long offset, uint origin, nint newPosition)
    {
        if (Token.IsCancellationRequested)
            return SevenZipNative.Abort;
        try
        {
            long position = File.Seek(offset, (SeekOrigin)origin);
            if (newPosition != 0)
                *(ulong*)newPosition = (ulong)position;
            return 0;
        }
        catch (IOException) { return SevenZipNative.Fail; }
    }

    public void Dispose() => File.Dispose();
}

internal sealed class SevenZipArchiveReader(INativeArchive native, ArchiveInput input, string? password) : IArchiveReader
{
    private const long MaxEntryBytes = 64L * 1024 * 1024;
    private bool _disposed;
    public IReadOnlyList<ArchiveEntry> Entries { get; private set; } = [];

    internal void LoadCatalog(CancellationToken token)
    {
        Check(native.GetNumberOfItems(out uint count));
        var images = new List<ArchiveEntry>();
        ArchiveEntry? passwordSample = null;
        for (uint index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            if (ItemProperty(index, ArchiveProperty.IsDirectory, static value => value.Boolean))
                continue;
            string name = ItemProperty(index, ArchiveProperty.Path, static value => value.Text);
            long size = (long)Math.Min(ItemProperty(index, ArchiveProperty.Size, static value => value.Number), long.MaxValue);
            bool encrypted = ItemProperty(index, ArchiveProperty.Encrypted, static value => value.Boolean);
            var entry = new ArchiveEntry(checked((int)index), name, size, encrypted);
            if (EntryIndex.IsImage(name))
                images.Add(entry);
            if (encrypted && (passwordSample is null || size < passwordSample.UnpackedBytes))
                passwordSample = entry;
        }
        if (passwordSample is not null)
        {
            if (password is null)
                throw new ArchivePasswordException("此压缩包需要密码。");
            // Authenticate one entry without retaining its bytes.
            Extract(passwordSample, null, long.MaxValue, token);
        }
        Entries = EntryIndex.Sort(images);
    }

    public Stream OpenEntry(ArchiveEntry entry, CancellationToken cancellationToken = default)
    {
        if (entry.UnpackedBytes > MaxEntryBytes)
            throw new ArchiveReadException("此图片条目超过 64 MiB，无法预览。");
        return Read(entry, MaxEntryBytes, prefix: false, cancellationToken);
    }

    public Stream OpenEntryPrefix(ArchiveEntry entry, int maxBytes, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        return Read(entry, maxBytes, prefix: true, cancellationToken);
    }

    private Stream Read(ArchiveEntry entry, long limit, bool prefix, CancellationToken token)
    {
        var output = new PooledEntryStream();
        try
        {
            Extract(entry, output, limit, token, prefix);
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private void Extract(ArchiveEntry entry, PooledEntryStream? output, long limit, CancellationToken token, bool prefix = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();
        uint index = checked((uint)entry.Index);
        var callback = new ExtractCallback(password, output, limit, token);
        input.Token = token;
        int result;
        try { result = native.Extract(ref index, 1, 0, callback); }
        finally { input.Token = default; }
        token.ThrowIfCancellationRequested();

        if (callback.LimitReached)
        {
            if (prefix)
                return;
            throw new ArchiveReadException("此图片条目超过 64 MiB，无法预览。");
        }
        if (callback.OperationResult == 9 || (callback.Requested && password is null))
            throw new ArchivePasswordException("压缩包密码错误或缺失。");
        if (callback.OperationResult == 1)
            throw new ArchiveReadException("该条目的压缩方式不受支持。");
        if (result != 0 || callback.OperationResult != 0)
            throw new CorruptArchiveException($"无法读取条目“{entry.Name}”，数据可能已损坏。");
    }

    internal PropVariant Property(ArchiveProperty property)
    {
        PropVariant value = default;
        try
        {
            Check(native.GetArchiveProperty(property, ref value));
            return new PropVariant { Type = value.Type, Unsigned = value.Unsigned };
        }
        finally { SevenZipNative.PropVariantClear(ref value); }
    }

    private T ItemProperty<T>(uint index, ArchiveProperty property, Func<PropVariant, T> convert)
    {
        PropVariant value = default;
        try
        {
            Check(native.GetProperty(index, property, ref value));
            return convert(value);
        }
        finally { SevenZipNative.PropVariantClear(ref value); }
    }

    private static void Check(int result)
    {
        if (result != 0)
            throw new CorruptArchiveException("无法读取压缩包目录属性。");
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { native.Close(); }
        finally
        {
            Marshal.FinalReleaseComObject(native);
            input.Dispose();
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class ExtractCallback(string? password, PooledEntryStream? output, long limit, CancellationToken token)
        : IExtractCallback, IArchivePassword, IArchiveOutput
    {
        private long _written;
        public bool Requested { get; private set; }
        public bool LimitReached { get; private set; }
        public int OperationResult { get; private set; } = -1;

        private int Status => token.IsCancellationRequested ? SevenZipNative.Abort : 0;
        public int SetTotal(ulong total) => Status;
        public int SetCompleted(nint completed) => Status;
        public int PrepareOperation(int mode) => Status;
        public int SetOperationResult(int result)
        {
            OperationResult = result;
            return Status;
        }

        public int GetStream(uint index, out IArchiveOutput? stream, int mode)
        {
            stream = mode == 0 ? this : null;
            return Status;
        }

        public int CryptoGetTextPassword(out nint value)
        {
            Requested = true;
            value = password is null ? 0 : Marshal.StringToBSTR(password);
            return password is null ? SevenZipNative.Abort : Status;
        }

        public unsafe int Write(nint buffer, uint size, nint processedSize)
        {
            if (processedSize != 0)
                *(uint*)processedSize = 0;
            if (token.IsCancellationRequested)
                return SevenZipNative.Abort;
            int count = (int)Math.Min(size, limit - _written);
            output?.Append(new ReadOnlySpan<byte>((void*)buffer, count));
            _written += count;
            if (processedSize != 0)
                *(uint*)processedSize = (uint)count;
            LimitReached = count < size;
            return LimitReached ? SevenZipNative.Abort : 0;
        }
    }
}
