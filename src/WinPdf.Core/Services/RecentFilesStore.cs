using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinPdf.Core.Services;

public sealed record RecentFileEntry(string FilePath, string FileName, DateTimeOffset LastOpenedUtc, int PageCount);

[JsonSerializable(typeof(List<RecentFileEntry>))]
internal partial class RecentFilesJsonContext : JsonSerializerContext;

public static class RecentFilesStore
{
    private const int MaxEntries = 24;

    private static string StorePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPdf", "recent.json");

    public static List<RecentFileEntry> Load()
    {
        try
        {
            if (!File.Exists(StorePath)) return [];
            var json = File.ReadAllText(StorePath);
            var list = JsonSerializer.Deserialize(json, RecentFilesJsonContext.Default.ListRecentFileEntry) ?? [];
            return list.Where(e => File.Exists(e.FilePath)).Take(MaxEntries).ToList();
        }
        catch
        {
            return [];
        }
    }

    public static List<RecentFileEntry> Record(string filePath, int pageCount)
    {
        var entries = Load();
        entries.RemoveAll(e => string.Equals(e.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        entries.Insert(0, new RecentFileEntry(filePath, Path.GetFileName(filePath), DateTimeOffset.UtcNow, pageCount));
        if (entries.Count > MaxEntries)
            entries.RemoveRange(MaxEntries, entries.Count - MaxEntries);

        Save(entries);
        return entries;
    }

    public static List<RecentFileEntry> Remove(string filePath)
    {
        var entries = Load();
        entries.RemoveAll(e => string.Equals(e.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        Save(entries);
        return entries;
    }

    public static void Clear()
    {
        Save([]);
    }

    private static void Save(List<RecentFileEntry> entries)
    {
        try
        {
            var dir = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(entries, RecentFilesJsonContext.Default.ListRecentFileEntry);
            File.WriteAllText(StorePath, json);
        }
        catch
        {
        }
    }
}
