using System.Collections.Concurrent;
using FlowViewer.Core.Scheduling;

namespace FlowViewer.Core.Tests;

public sealed class SchedulerTests
{
    private sealed class Worker : IDisposable
    {
        public void Dispose() { }
    }

    [Fact]
    public async Task ChoosesVisibleThenForwardThenBackward()
    {
        var order = new ConcurrentQueue<int>();
        using var first = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var completed = new CountdownEvent(3);
        using var scheduler = new DecodeScheduler<int, Worker>(1, _ => new Worker(), (_, job, token) =>
        {
            if (job == 0)
            {
                first.Set();
                release.Wait(token);
                return;
            }
            order.Enqueue(job);
            completed.Signal();
        }, (_, error, _) => throw error);

        scheduler.Update([new(0, 0)]);
        Assert.True(first.Wait(TimeSpan.FromSeconds(5)));
        scheduler.Update([new(0, 0), new(3, 200), new(2, 100), new(1, 0)]);
        release.Set();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(5)));
        scheduler.Dispose();
        await scheduler.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { 1, 2, 3 }, order);
    }

    [Fact]
    public async Task CancelsRunningAndDropsWorkOutsideTheNewRange()
    {
        using var first = new ManualResetEventSlim();
        var executed = new ConcurrentQueue<int>();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var successor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var scheduler = new DecodeScheduler<int, Worker>(1, _ => new Worker(), (_, job, token) =>
        {
            executed.Enqueue(job);
            if (job == 1)
            {
                first.Set();
                if (token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)))
                    cancelled.TrySetResult();
                token.ThrowIfCancellationRequested();
            }
            if (job == 3)
                successor.TrySetResult();
        }, (_, error, _) => throw error);

        scheduler.Update([new(1, 0), new(2, 200)]);
        Assert.True(first.Wait(TimeSpan.FromSeconds(5)));
        scheduler.Update([new(3, 0)]);
        await Task.WhenAll(cancelled.Task, successor.Task).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { 1, 3 }, executed.ToArray());
    }

    [Fact]
    public async Task ReschedulesTheSameKeyIfItReturnsBeforeCancellationCompletes()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int calls = 0;
        using var scheduler = new DecodeScheduler<int, Worker>(1, _ => new Worker(), (_, _, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                first.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(5));
                token.ThrowIfCancellationRequested();
            }
            again.TrySetResult();
        }, (_, error, _) => throw error);
        scheduler.Update([new(1, 0)]);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
        scheduler.Update([]);
        scheduler.Update([new(1, 0)]);
        release.Set();
        await again.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, calls);
    }
}
