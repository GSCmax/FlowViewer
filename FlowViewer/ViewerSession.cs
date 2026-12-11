using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FlowViewer.Core.Archive;
using FlowViewer.Core.Caching;
using FlowViewer.Core.Decoding;
using FlowViewer.Core.Layout;
using FlowViewer.Core.Scheduling;
using FlowViewer.Rendering;

namespace FlowViewer;

internal sealed class ViewerSession : IDisposable
{
    private readonly record struct PictureRequest(int Index, int Width);
    private sealed record CachedPicture(int RequestedWidth, BitmapSource Bitmap);

    private const long CacheBudget = 1024L * 1024 * 1024;
    private readonly PixelBudgetLruCache<int, CachedPicture> _pictures = new(CacheBudget);
    private readonly Dictionary<int, string> _failures = [];
    private readonly ImageSize[] _sizes;
    private readonly DecodeScheduler<PictureRequest, IArchiveReader> _scheduler;
    private readonly CancellationTokenSource _probeStop = new();
    private readonly Task _probe;
    private readonly VirtualizedImageViewport _viewport;
    private readonly SevenZipArchiveReaderFactory _archiveFactory;
    private readonly SizeIndexStore _indexes;
    private readonly WicDecoder _decoder = new();
    private readonly string? _password;
    private readonly Action<string, Exception> _log;
    private readonly Action _statusChanged;
    private int _probePivot;
    private bool _disposed;

    public ViewerSession(ArchiveIdentity identity, ArchiveEntry[] entries, string? password,
        IndexedImageSize[] cachedSizes, VirtualizedImageViewport viewport, SizeIndexStore indexes,
        SevenZipArchiveReaderFactory archiveFactory, Action statusChanged, Action<string, Exception> log)
    {
        Identity = identity;
        Entries = entries;
        _password = password;
        _viewport = viewport;
        _indexes = indexes;
        _archiveFactory = archiveFactory;
        _statusChanged = statusChanged;
        _log = log;
        _sizes = new ImageSize[entries.Length];
        var byIndex = new Dictionary<int, IndexedImageSize>();
        foreach (var item in cachedSizes)
            byIndex[item.EntryIndex] = item;
        Layout = new LayoutModel(entries.Length, 1, 16);
        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (byIndex.TryGetValue(entry.Index, out var known) && known.Name == entry.Name && known.Size.IsValid)
            {
                _sizes[i] = known.Size;
                Layout.SetSize(i, known.Size);
            }
        }

        int workers = Math.Max(1, Environment.ProcessorCount - 1);
        _scheduler = new DecodeScheduler<PictureRequest, IArchiveReader>(
            Math.Min(workers, Math.Max(1, entries.Length)), OpenWorker, Decode, OnDecodeError);
        ImageSize[] initialSizes = (ImageSize[])_sizes.Clone();
        _probe = Task.Factory.StartNew(() => Probe(initialSizes, _probeStop.Token), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public ArchiveIdentity Identity { get; }
    public ArchiveEntry[] Entries { get; }
    public LayoutModel Layout { get; }
    public long CacheBytes => _pictures.Bytes;
    public int FailedCount => _failures.Count;
    public Task Completion => Task.WhenAll(_scheduler.Completion, _probe);

    public ViewportImage GetImage(int index) =>
        _pictures.TryGet(index, out var picture) ? new ViewportImage(picture.Bitmap, null) :
        new ViewportImage(null, _failures.GetValueOrDefault(index));

    public bool IsLoading(ViewportRange range)
    {
        for (int index = Math.Max(0, range.First); index <= range.Last; index++)
            if (!_failures.ContainsKey(index) && (!_pictures.TryGet(index, out var picture) ||
                !range.Fast && picture.RequestedWidth < range.PixelWidth))
                return true;
        return false;
    }

    public void Update(ViewportRange range)
    {
        if (_disposed)
            return;
        if (range.First < 0)
        {
            _scheduler.Update([]);
            return;
        }
        Volatile.Write(ref _probePivot, range.First);
        int visibleCount = range.Last - range.First + 1;
        _pictures.SetVisible(Enumerable.Range(range.First, visibleCount));
        int width = range.Fast ? Math.Max(1, range.PixelWidth / 8) : range.PixelWidth;
        var jobs = new List<ScheduledWork<PictureRequest>>();
        for (int index = range.First; index <= range.Last; index++)
            Request(index, width, 0, jobs);
        if (!range.Fast)
        {
            int frontCount = Math.Clamp(visibleCount * 2, 3, 18);
            int backCount = Math.Clamp(visibleCount, 1, 6);
            int front = range.Direction > 0 ? range.Last : range.First;
            int back = range.Direction > 0 ? range.First : range.Last;
            for (int step = 1; step <= frontCount; step++)
                Request(front + range.Direction * step, width, 100 + step, jobs);
            for (int step = 1; step <= backCount; step++)
                Request(back - range.Direction * step, width, 200 + step, jobs);
        }
        _scheduler.Update(jobs);
        _statusChanged();
    }

    private void Request(int index, int width, int priority, List<ScheduledWork<PictureRequest>> jobs)
    {
        if ((uint)index >= (uint)Entries.Length || _failures.ContainsKey(index) ||
            _pictures.TryGet(index, out var picture) && picture.RequestedWidth >= width)
            return;
        jobs.Add(new ScheduledWork<PictureRequest>(new PictureRequest(index, width), priority));
    }

    private IArchiveReader OpenWorker(CancellationToken token) => _archiveFactory.OpenWorker(Identity.Path, _password, token);

    private void Decode(IArchiveReader reader, PictureRequest job, CancellationToken token)
    {
        ImageSize size;
        BitmapSource bitmap;
        using (Stream source = reader.OpenEntry(Entries[job.Index], token))
        {
            size = _decoder.ProbeSize(source);
            bitmap = _decoder.Decode(source, job.Width, token);
        }
        Publish(() =>
        {
            bool hasBetter = _pictures.TryGet(job.Index, out var cached) && cached.RequestedWidth > job.Width;
            if (!hasBetter)
                _pictures.Put(job.Index, new CachedPicture(job.Width, bitmap), bitmap.PixelWidth, bitmap.PixelHeight);

            if (!_sizes[job.Index].IsValid && size.IsValid)
            {
                _sizes[job.Index] = size;
                _viewport.ApplySizes([(job.Index, size)]);
            }
            else
            {
                _viewport.Redraw();
                _statusChanged();
            }
        }, token);
    }

    private void OnDecodeError(PictureRequest job, Exception error, CancellationToken token)
    {
        _log($"图片读取失败 · {Entries[job.Index].Name}", error);
        try
        {
            Publish(() =>
            {
                _failures[job.Index] = error switch
                {
                    ArchivePasswordException => "条目密码无效",
                    CorruptArchiveException => "压缩条目损坏或不完整",
                    ArchiveReadException or InvalidDataException => error.Message,
                    _ => "无法解码此图片"
                };
                _viewport.Redraw();
                _statusChanged();
            }, token);
        }
        catch (OperationCanceledException) { }
    }

    private void Probe(ImageSize[] indexed, CancellationToken token)
    {
        int[] unknown = Enumerable.Range(0, indexed.Length).Where(i => !indexed[i].IsValid).ToArray();
        if (unknown.Length == 0)
            return;
        var forward = new RemainingPositions(unknown.Length);
        var backward = new RemainingPositions(unknown.Length);

        var batch = new List<(int Index, ImageSize Size)>(24);
        var sincePublish = Stopwatch.StartNew();
        var sinceSave = Stopwatch.StartNew();
        int unsaved = 0;
        try
        {
            using IArchiveReader reader = OpenWorker(token);
            for (int remaining = unknown.Length; remaining > 0; remaining--)
            {
                token.ThrowIfCancellationRequested();
                int pivot = Volatile.Read(ref _probePivot);
                int position = Array.BinarySearch(unknown, pivot);
                int right = position >= 0 ? position : ~position;
                int left = position >= 0 ? position : right - 1;
                int after = forward.Find(right);
                int before = unknown.Length - 1 - backward.Find(unknown.Length - 1 - left);
                position = before < 0 || after < unknown.Length && unknown[after] - pivot <= pivot - unknown[before]
                    ? after : before;
                forward.Remove(position);
                backward.Remove(unknown.Length - 1 - position);
                int index = unknown[position];
                try
                {
                    using Stream header = reader.OpenEntryPrefix(Entries[index], SizeProbe.MaxHeaderBytes, token);
                    ImageSize size = _decoder.ProbeSize(header);
                    if (size.IsValid)
                    {
                        indexed[index] = size;
                        batch.Add((index, size));
                        unsaved++;
                    }
                }
                catch (ArchiveReadException)
                {
                    // The decode job owns the visible error state for this page.
                }
                if (batch.Count >= 24 || batch.Count > 0 && sincePublish.ElapsedMilliseconds >= 90)
                {
                    ApplyProbeBatch(batch, token);
                    sincePublish.Restart();
                }
                if (unsaved >= 1024 && sinceSave.Elapsed.TotalSeconds >= 5)
                {
                    SaveSizes(indexed);
                    unsaved = 0;
                    sinceSave.Restart();
                }
            }
            ApplyProbeBatch(batch, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { _log("尺寸探测已结束", error); }
        finally
        {
            if (unsaved > 0)
                SaveSizes(indexed);
        }
    }

    // A deleted slot points to its next live neighbor. A mirrored instance supplies the previous neighbor.
    private sealed class RemainingPositions(int count)
    {
        private readonly int[] _next = Enumerable.Range(0, count + 1).ToArray();

        public int Find(int position)
        {
            while (_next[position] != position)
            {
                _next[position] = _next[_next[position]];
                position = _next[position];
            }
            return position;
        }

        public void Remove(int position) => _next[position] = Find(position + 1);
    }

    private void ApplyProbeBatch(List<(int Index, ImageSize Size)> batch, CancellationToken token)
    {
        if (batch.Count == 0)
            return;
        Publish(() =>
        {
            foreach (var (index, size) in batch)
                _sizes[index] = size;
            _viewport.ApplySizes(batch);
        }, token);
        batch.Clear();
    }

    private void SaveSizes(ImageSize[] sizes)
    {
        try
        {
            var records = new List<IndexedImageSize>();
            for (int index = 0; index < sizes.Length; index++)
                if (sizes[index].IsValid)
                    records.Add(new IndexedImageSize(Entries[index].Index, Entries[index].Name, sizes[index]));
            _indexes.Save(Identity, records);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log("无法保存尺寸索引", error);
        }
    }

    private void Publish(Action action, CancellationToken token) =>
        _viewport.Dispatcher.InvokeAsync(() =>
        {
            if (!_disposed && !token.IsCancellationRequested)
                action();
        }, DispatcherPriority.Background, token).Task.GetAwaiter().GetResult();

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _scheduler.Dispose();
        _probeStop.Cancel();
        _ = _probe.ContinueWith(_ => _probeStop.Dispose(), TaskScheduler.Default);
        _pictures.Clear();
    }
}
