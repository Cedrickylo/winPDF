using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinPdf.Core.Services;

public sealed record UserBookmarkEntry(string Id, string Title, int PageIndex, DateTimeOffset CreatedUtc);

[JsonSerializable(typeof(Dictionary<string, List<UserBookmarkEntry>>))]
internal partial class UserBookmarksJsonContext : JsonSerializerContext;

/// <summary>
/// AOT-safe local storage for user-added bookmarks per PDF file path.
/// </summary>
public static class UserBookmarksStore
{
    private static string StorePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPdf", "bookmarks.json");

    private static Dictionary<string, List<UserBookmarkEntry>> LoadAll()
    {
        try
        {
            if (!File.Exists(StorePath)) return new(StringComparer.OrdinalIgnoreCase);
            var json = File.ReadAllText(StorePath);
            var raw = JsonSerializer.Deserialize(json, UserBookmarksJsonContext.Default.DictionaryStringListUserBookmarkEntry);
            return raw is null
                ? new(StringComparer.OrdinalIgnoreCase)
                : new(raw, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void SaveAll(Dictionary<string, List<UserBookmarkEntry>> map)
    {
        try
        {
            var dir = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(map, UserBookmarksJsonContext.Default.DictionaryStringListUserBookmarkEntry);
            File.WriteAllText(StorePath, json);
        }
        catch
        {
            // Ignore non-fatal storage issues
        }
    }

    public static List<UserBookmarkEntry> LoadForDocument(string filePath)
    {
        var map = LoadAll();
        return map.TryGetValue(filePath, out var list)
            ? list.OrderBy(b => b.PageIndex).ToList()
            : [];
    }

    public static UserBookmarkEntry Add(string filePath, string title, int pageIndex)
    {
        var map = LoadAll();
        if (!map.TryGetValue(filePath, out var list))
        {
            list = [];
            map[filePath] = list;
        }

        var entry = new UserBookmarkEntry(Guid.NewGuid().ToString("N"), title.Trim(), pageIndex, DateTimeOffset.UtcNow);
        list.Add(entry);
        SaveAll(map);
        return entry;
    }

    public static void Remove(string filePath, string bookmarkId)
    {
        var map = LoadAll();
        if (!map.TryGetValue(filePath, out var list)) return;
        if (list.RemoveAll(b => string.Equals(b.Id, bookmarkId, StringComparison.Ordinal)) > 0)
        {
            SaveAll(map);
        }
    }
}
