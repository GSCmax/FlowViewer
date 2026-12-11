using FlowViewer.Core.Caching;
using FlowViewer.Core.Decoding;

namespace FlowViewer.Core.Tests;

public sealed class SizeIndexStoreTests
{
    [Fact]
    public void MergesPartialUpdatesAndInvalidatesOnArchiveChanges()
    {
        var scratch = Directory.CreateTempSubdirectory("flowviewer-index-");
        try
        {
            var store = new SizeIndexStore(scratch.FullName);
            var identity = new ArchiveIdentity(Path.Combine(scratch.FullName, "pages.zip"), 100, 500);
            var first = new IndexedImageSize(1, "page-1.jpg", new ImageSize(100, 200));
            var second = new IndexedImageSize(2, "page-2.png", new ImageSize(400, 300));
            store.Save(identity, [first]);
            store.Save(identity, [second]);
            Assert.Equal(new[] { first, second }, store.Read(identity));
            Assert.Empty(store.Read(identity with { Length = 101 }));
            Assert.Empty(store.Read(identity with { LastWriteTicks = 501 }));
            store.Clear();
            Assert.Empty(store.Read(identity));
        }
        finally { scratch.Delete(recursive: true); }
    }
}
