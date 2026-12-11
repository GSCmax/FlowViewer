using System.Runtime.InteropServices;

namespace FlowViewer.Core.Archive;

public static partial class EntryIndex
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif"
    };

    public static bool IsImage(string name)
    {
        string[] parts = name.Split('/', '\\');
        string leaf = parts[^1];
        return Extensions.Contains(Path.GetExtension(leaf)) &&
               !leaf.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) &&
               !parts.Any(part => part.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase) ||
                                  part.StartsWith("._", StringComparison.Ordinal));
    }

    public static ArchiveEntry[] Sort(IEnumerable<ArchiveEntry> entries) =>
        entries.OrderBy(entry => entry.Name, Comparer<string>.Create(StrCmpLogicalW))
            .ThenBy(entry => entry.Index).ToArray();

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int StrCmpLogicalW(string left, string right);
}
