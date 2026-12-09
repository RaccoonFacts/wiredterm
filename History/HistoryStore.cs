using System.IO;
using System.Text.Json;
using WiredTerm.Providers;

namespace WiredTerm.History;

public static class HistoryStore
{
    static string GetPath(string appId) =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "wiredterm", "history", $"{appId}.json");

    public static List<HistoryMessage> Load(string appId)
    {
        var path = GetPath(appId);
        if (!File.Exists(path)) return [];
        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<List<HistoryMessage>>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        }
        catch { return []; }
    }

    public static void Save(string appId, IEnumerable<HistoryMessage> history)
    {
        var path = GetPath(appId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var filtered = history.Select(h => h with { ImageBase64 = null, ImageMime = null }).ToList();
        File.WriteAllText(path, JsonSerializer.Serialize(filtered,
            new JsonSerializerOptions { WriteIndented = false }));
    }
}
