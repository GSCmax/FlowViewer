namespace FlowViewer.Core.Scheduling;

public readonly record struct ScheduledWork<TKey>(TKey Key, int Priority);

public sealed class DecodeScheduler<TKey, TWorker> : IDisposable
    where TKey : notnull
    where TWorker : class, IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<TKey, CancellationTokenSource> _running = [];
    private readonly Dictionary<TKey, int> _pending = [];
    private readonly PriorityQueue<TKey, (int Priority, long Order)> _queue = new();
    private readonly Func<CancellationToken, TWorker> _openWorker;
    private readonly Action<TWorker, TKey, CancellationToken> _execute;
    private readonly Action<TKey, Exception, CancellationToken> _onError;
    private long _order;
    private bool _disposed;

    public DecodeScheduler(int workerCount, Func<CancellationToken, TWorker> openWorker,
        Action<TWorker, TKey, CancellationToken> execute, Action<TKey, Exception, CancellationToken> onError)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workerCount);
        _openWorker = openWorker;
        _execute = execute;
        _onError = onError;

        var workers = new Task[workerCount];
        for (int i = 0; i < workers.Length; i++)
            workers[i] = Task.Factory.StartNew(Run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Completion = Task.WhenAll(workers);
    }

    public Task Completion { get; }

    public void Update(IEnumerable<ScheduledWork<TKey>> desiredWork)
    {
        var desired = new Dictionary<TKey, int>();
        foreach (var item in desiredWork)
            desired[item.Key] = desired.TryGetValue(item.Key, out int existing) ? Math.Min(existing, item.Priority) : item.Priority;

        lock (_gate)
        {
            if (_disposed)
                return;
            foreach (var (key, source) in _running)
                if (!desired.ContainsKey(key))
                    source.Cancel();

            _pending.Clear();
            _queue.Clear();
            foreach (var (key, priority) in desired)
            {
                if (!_running.TryGetValue(key, out var running))
                {
                    _pending.Add(key, priority);
                    _queue.Enqueue(key, (priority, _order++));
                }
                else if (running.IsCancellationRequested)
                {
                    _pending.Add(key, priority);
                }
            }

            Monitor.PulseAll(_gate);
        }
    }

    private void Run()
    {
        TWorker? worker = null;
        try
        {
            while (TakeWork(out TKey key, out var source))
            {
                try
                {
                    worker ??= _openWorker(source.Token);
                    _execute(worker, key, source.Token);
                }
                catch (OperationCanceledException) when (source.IsCancellationRequested) { }
                catch (Exception error)
                {
                    if (!source.IsCancellationRequested)
                        _onError(key, error, source.Token);
                }
                finally
                {
                    lock (_gate)
                    {
                        _running.Remove(key);
                        source.Dispose();
                        if (_pending.TryGetValue(key, out int priority))
                        {
                            _queue.Enqueue(key, (priority, _order++));
                            Monitor.Pulse(_gate);
                        }
                    }
                }
            }
        }
        finally { worker?.Dispose(); }
    }

    private bool TakeWork(out TKey key, out CancellationTokenSource source)
    {
        lock (_gate)
        {
            while (!_disposed)
            {
                if (_queue.TryDequeue(out key!, out _))
                {
                    _pending.Remove(key);
                    source = new CancellationTokenSource();
                    _running.Add(key, source);
                    return true;
                }
                Monitor.Wait(_gate);
            }
            key = default!;
            source = null!;
            return false;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _pending.Clear();
            _queue.Clear();
            foreach (var source in _running.Values)
                source.Cancel();
            Monitor.PulseAll(_gate);
        }
    }
}
