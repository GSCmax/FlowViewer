using System.IO.Compression;
using System.Text;
using FlowViewer.Core.Archive;

namespace FlowViewer.Core.Tests;

public sealed class ArchiveTests : IDisposable
{
    private readonly string _scratch = Directory.CreateTempSubdirectory("flowviewer-test-").FullName;

    [Theory]
    [InlineData("Manga/1.jpg", true)]
    [InlineData("manga\\1.WEBP", true)]
    [InlineData("manga/../图.GIF", true)]
    [InlineData("manga/__MACOSX/page.png", false)]
    [InlineData("__macosx\\valid.jpeg", false)]
    [InlineData("manga/._hidden/page.png", false)]
    [InlineData("._image.jpg", false)]
    [InlineData("Thumbs.db", false)]
    [InlineData("image.jpg/notes.txt", false)]
    public void FiltersArchivePaths(string name, bool expected) => Assert.Equal(expected, EntryIndex.IsImage(name));

    [Fact]
    public void ZipListsNaturalOrderAndCanReadAgainAfterAnAbortedPrefix()
    {
        string path = Path.Combine(_scratch, "pages.zip");
        byte[] page = Enumerable.Range(0, 500_000).Select(index => (byte)index).ToArray();
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            Add(zip, "page10.jpg", page);
            Add(zip, "__MACOSX/ignored.jpg", page);
            Add(zip, "page2.png", page);
            zip.CreateEntry("dir.jpg/");
        }

        using var reader = new SevenZipArchiveReaderFactory().Open(path, null);
        Assert.Equal(new[] { "page2.png", "page10.jpg" }, reader.Entries.Select(entry => entry.Name));
        using var prefix = reader.OpenEntryPrefix(reader.Entries[1], 257);
        Assert.Equal(257, prefix.Length);
        byte[] header = new byte[257];
        prefix.ReadExactly(header);
        Assert.Equal(page[..257], header);

        using var full = reader.OpenEntry(reader.Entries[1]);
        full.Seek(65_530, SeekOrigin.Begin);
        var slice = new byte[20];
        full.ReadExactly(slice);
        Assert.Equal(page[65_530..65_550], slice);
    }

    [Theory]
    [InlineData(ZipNameEncoding.Automatic)]
    [InlineData(ZipNameEncoding.Gbk)]
    public void DecodesGbkNamesWithoutUtf8Flag(ZipNameEncoding encoding)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string path = Path.Combine(_scratch, "gbk.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create, Encoding.GetEncoding(936)))
            Add(zip, "漫画/章节2.jpg", [1, 2, 3]);
        using var reader = new SevenZipArchiveReaderFactory().Open(path, null, encoding);
        Assert.Equal("漫画/章节2.jpg", Assert.Single(reader.Entries).Name.Replace('\\', '/'));
    }

    [Fact]
    public void ExplicitCodePagePreservesTheZipUtf8Flag()
    {
        string path = Path.Combine(_scratch, "utf8.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create, Encoding.UTF8))
            Add(zip, "漫画😀.png", [1]);
        using var reader = new SevenZipArchiveReaderFactory().Open(path, null, ZipNameEncoding.Gbk);
        Assert.Equal("漫画😀.png", Assert.Single(reader.Entries).Name);
    }

    [Fact]
    public void ReportsUnrecognizedAndDamagedArchivesSeparately()
    {
        var factory = new SevenZipArchiveReaderFactory();
        string path = Path.Combine(_scratch, "sample.zip");
        File.WriteAllText(path, "text");
        Assert.Throws<UnsupportedArchiveException>(() => factory.Open(path, null));
        File.WriteAllBytes(path, "PK\x03\x04"u8.ToArray());
        Assert.Throws<CorruptArchiveException>(() => factory.Open(path, null));
    }

    private static void Add(ZipArchive zip, string name, byte[] data)
    {
        using var stream = zip.CreateEntry(name).Open();
        stream.Write(data);
    }

    public void Dispose() => Directory.Delete(_scratch, recursive: true);
}
