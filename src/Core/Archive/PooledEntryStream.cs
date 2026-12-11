using System.Buffers;

namespace FlowViewer.Core.Archive;

internal sealed class PooledEntryStream : Stream
{
    private const int BlockSize = 64 * 1024;
    private readonly List<byte[]> _blocks = [];
    private long _length;
    private long _position;
    private bool _disposed;

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position { get => _position; set => Seek(value, SeekOrigin.Begin); }

    internal void Append(ReadOnlySpan<byte> source)
    {
        while (!source.IsEmpty)
        {
            int offset = (int)(_length % BlockSize);
            if (offset == 0)
                _blocks.Add(ArrayPool<byte>.Shared.Rent(BlockSize));
            int count = Math.Min(BlockSize - offset, source.Length);
            source[..count].CopyTo(_blocks[^1].AsSpan(offset));
            _length += count;
            source = source[count..];
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int remaining = (int)Math.Clamp(_length - _position, 0, buffer.Length);
        int total = remaining;
        while (remaining > 0)
        {
            int offset = (int)(_position % BlockSize);
            int count = Math.Min(BlockSize - offset, remaining);
            _blocks[(int)(_position / BlockSize)].AsSpan(offset, count).CopyTo(buffer);
            buffer = buffer[count..];
            _position += count;
            remaining -= count;
        }
        return total;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long next = checked(offset + (origin switch
        {
            SeekOrigin.Begin => 0,
            SeekOrigin.Current => _position,
            SeekOrigin.End => _length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        }));
        if (next < 0)
            throw new IOException("条目流的位置不能小于零。");
        return _position = next;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            foreach (byte[] block in _blocks)
                ArrayPool<byte>.Shared.Return(block);
            _blocks.Clear();
        }
        base.Dispose(disposing);
    }
}
