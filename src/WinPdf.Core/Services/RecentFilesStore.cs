using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinPdf.Core.Services;

public sealed record RecentFileEntry(
    string FilePath,
    string FileName,
    DateTimeOffset LastOpenedUtc,
    int PageCount,
    long FileSizeBytes = 0,
    DateTimeOffset? LastModifiedUtc = null)
{
    [JsonIgnore]
    public string FileSizeDisplay => FormatFileSize(FileSizeBytes);

    [JsonIgnore]
    public string LastModifiedDisplay =>
        LastModifiedUtc.HasValue ? LastModifiedUtc.Value.ToLocalTime().ToString("d") : "—";

    [JsonIgnore]
    public string LastModifiedTooltip =>
        LastModifiedUtc.HasValue ? $"Last modified: {LastModifiedUtc.Value.ToLocalTime():g}" : string.Empty;

    public static string FormatFileSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        if (bytes >= 1024L * 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        if (bytes >= 1024L * 1024L) return $"{bytes / (1024.0 * 1024.0):F2} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }
}

[JsonSerializable(typeof(List<RecentFileEntry>))]
internal partial class RecentFilesJsonContext : JsonSerializerContext;

public static class RecentFilesStore
{
    private const int MaxEntries = 24;

    private static string DefaultStorePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPdf", "recent.json");

    public static List<RecentFileEntry> Load() => LoadFrom(DefaultStorePath);

    public static List<RecentFileEntry> LoadFrom(string storePath)
    {
        try
        {
            if (!File.Exists(storePath)) return [];
            var json = File.ReadAllText(storePath);
            var list = JsonSerializer.Deserialize(json, RecentFilesJsonContext.Default.ListRecentFileEntry) ?? [];
            return list
                .Where(e => File.Exists(e.FilePath))
                .Take(MaxEntries)
                .Select(EnrichFromDisk)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public static List<RecentFileEntry> Record(string filePath, int pageCount) =>
        RecordTo(filePath, pageCount, DefaultStorePath);

    public static List<RecentFileEntry> RecordTo(string filePath, int pageCount, string storePath)
    {
        var entries = LoadFrom(storePath);
        entries.RemoveAll(e => string.Equals(e.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        var entry = EnrichFromDisk(new RecentFileEntry(filePath, Path.GetFileName(filePath), DateTimeOffset.UtcNow, pageCount));
        entries.Insert(0, entry);
        if (entries.Count > MaxEntries)
            entries.RemoveRange(MaxEntries, entries.Count - MaxEntries);

        SaveTo(entries, storePath);
        return entries;
    }

    public static List<RecentFileEntry> Remove(string filePath) => RemoveFrom(filePath, DefaultStorePath);

    public static List<RecentFileEntry> RemoveFrom(string filePath, string storePath)
    {
        var entries = LoadFrom(storePath);
        entries.RemoveAll(e => string.Equals(e.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
        SaveTo(entries, storePath);
        return entries;
    }

    public static void Clear() => SaveTo([], DefaultStorePath);

    public static RecentFileEntry EnrichFromDisk(RecentFileEntry entry)
    {
        try
        {
            var fi = new FileInfo(entry.FilePath);
            if (!fi.Exists) return entry;
            return entry with
            {
                FileSizeBytes = fi.Length,
                LastModifiedUtc = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero)
            };
        }
        catch
        {
            return entry;
        }
    }

    private static void SaveTo(List<RecentFileEntry> entries, string storePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(storePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(entries, RecentFilesJsonContext.Default.ListRecentFileEntry);
            File.WriteAllText(storePath, json);
        }
        catch
        {
        }
    }
}
