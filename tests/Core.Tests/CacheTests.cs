using FlowViewer.Core.Caching;

namespace FlowViewer.Core.Tests;

public sealed class CacheTests
{
    [Fact]
    public void EvictsLeastRecentlyUsedAndTracksPixelBytes()
    {
        var cache = new PixelBudgetLruCache<int, string>(32);
        cache.Put(1, "one", 2, 2);
        cache.Put(2, "two", 2, 2);
        Assert.True(cache.TryGet(1, out _));
        cache.Put(3, "three", 2, 2);
        Assert.False(cache.TryGet(2, out _));
        Assert.True(cache.TryGet(1, out _));
        Assert.Equal(32, cache.Bytes);
    }

    [Fact]
    public void KeepsVisibleImagesAndTrimsWhenTheyLeave()
    {
        var cache = new PixelBudgetLruCache<int, string>(16);
        cache.SetVisible([1, 2]);
        cache.Put(1, "one", 2, 2);
        cache.Put(2, "two", 2, 2);
        cache.Put(3, "three", 2, 2);
        Assert.Equal(32, cache.Bytes);
        Assert.False(cache.TryGet(3, out _));
        cache.SetVisible([2]);
        Assert.False(cache.TryGet(1, out _));
        Assert.True(cache.TryGet(2, out _));
        Assert.Equal(16, cache.Bytes);
    }

    [Fact]
    public void ReplacingPreviewAccountsForOnlyTheNewBitmap()
    {
        var cache = new PixelBudgetLruCache<int, string>(100);
        cache.Put(1, "preview", 1, 1);
        cache.Put(1, "large", 4, 4);
        Assert.Equal(64, cache.Bytes);
        Assert.True(cache.TryGet(1, out string? value));
        Assert.Equal("large", value);
        cache.Clear();
        Assert.Equal(0, cache.Bytes);
    }
}
