using System.Text.Json;
using System.Text.Json.Serialization;
using WinPdf.Core.Annotations;

namespace WinPdf.Core.Services;

public sealed record SavedSignatureEntry(
    string Id,
    string Name,
    List<List<NormalizedPoint>> Strokes,
    uint ColorArgb,
    double AspectRatio);

[JsonSerializable(typeof(List<SavedSignatureEntry>))]
internal partial class SignatureStoreJsonContext : JsonSerializerContext;

/// <summary>
/// AOT-safe local storage for reusable mouse/touch/stylus signatures.
/// </summary>
public static class SignatureStore
{
    private const int MaxSignatures = 12;

    private static string StorePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinPdf", "signatures.json");

    public static List<SavedSignatureEntry> Load()
    {
        try
        {
            if (!File.Exists(StorePath)) return [];
            var json = File.ReadAllText(StorePath);
            return JsonSerializer.Deserialize(json, SignatureStoreJsonContext.Default.ListSavedSignatureEntry) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public static SavedSignatureEntry SaveNew(string name, List<List<NormalizedPoint>> normalizedStrokes, uint colorArgb, double aspectRatio)
    {
        var list = Load();
        var entry = new SavedSignatureEntry(
            Guid.NewGuid().ToString("N"),
            string.IsNullOrWhiteSpace(name) ? $"Signature {list.Count + 1}" : name.Trim(),
            normalizedStrokes,
            colorArgb,
            Math.Clamp(aspectRatio, 0.4, 8.0));

        list.Insert(0, entry);
        if (list.Count > MaxSignatures)
            list.RemoveRange(MaxSignatures, list.Count - MaxSignatures);

        WriteAll(list);
        return entry;
    }

    public static void Remove(string id)
    {
        var list = Load();
        if (list.RemoveAll(s => string.Equals(s.Id, id, StringComparison.Ordinal)) > 0)
        {
            WriteAll(list);
        }
    }

    private static void WriteAll(List<SavedSignatureEntry> list)
    {
        try
        {
            var dir = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(list, SignatureStoreJsonContext.Default.ListSavedSignatureEntry);
            File.WriteAllText(StorePath, json);
        }
        catch
        {
        }
    }
}
