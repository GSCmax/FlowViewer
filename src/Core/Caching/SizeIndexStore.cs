using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlowViewer.Core.Archive;
using FlowViewer.Core.Decoding;

namespace FlowViewer.Core.Caching;

public sealed record IndexedImageSize(int EntryIndex, string Name, ImageSize Size);

public readonly record struct ArchiveIdentity(string Path, long Length, long LastWriteTicks)
{
    public static ArchiveIdentity FromPath(string path)
    {
        var info = new FileInfo(path);
        return new ArchiveIdentity(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks);
    }

    public string Key => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        FormattableString.Invariant($"{Path.ToUpperInvariant()}\n{Length}\n{LastWriteTicks}"))));
}

public sealed class SizeIndexStore(string directory, long budget = 128 * 1024 * 1024)
{
    private static readonly object FileGate = new();
    private const long MaxIndexBytes = 24 * 1024 * 1024;

    public IndexedImageSize[] Read(ArchiveIdentity identity)
    {
        lock (FileGate)
        {
            string path = GetPath(identity);
            var file = new FileInfo(path);
            try
            {
                if (!file.Exists || file.Length > MaxIndexBytes)
                    return [];
                using var stream = file.OpenRead();
                return JsonSerializer.Deserialize<IndexedImageSize[]>(stream)?.Where(item => item is not null).ToArray() ?? [];
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                return [];
            }
        }
    }

    public void Save(ArchiveIdentity identity, IReadOnlyCollection<IndexedImageSize> sizes)
    {
        if (sizes.Count == 0)
            return;
        lock (FileGate)
        {
            Directory.CreateDirectory(directory);
            string path = GetPath(identity);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var merged = new Dictionary<int, IndexedImageSize>();
                foreach (var record in Read(identity))
                    merged[record.EntryIndex] = record;
                foreach (var record in sizes)
                    merged[record.EntryIndex] = record;
                using (var stream = File.Create(temporary))
                    JsonSerializer.Serialize(stream, merged.Values);
                if (new FileInfo(temporary).Length <= Math.Min(MaxIndexBytes, budget))
                    File.Move(temporary, path, overwrite: true);
                Trim();
            }
            finally { File.Delete(temporary); }
        }
    }

    public void Clear()
    {
        lock (FileGate)
        {
            if (!Directory.Exists(directory))
                return;
            foreach (string file in Directory.EnumerateFiles(directory, "*.json"))
                File.Delete(file);
        }
    }

    private string GetPath(ArchiveIdentity identity) => Path.Combine(directory, identity.Key + ".json");

    private void Trim()
    {
        long total = 0;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.json")
                     .OrderByDescending(file => file.LastWriteTimeUtc))
        {
            total += file.Length;
            if (total > budget)
                file.Delete();
        }
    }
}
