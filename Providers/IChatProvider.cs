namespace WiredTerm.Providers;

public record HistoryMessage(string Role, string Content, string? ImageBase64 = null, string? ImageMime = null);

public interface IChatProvider
{
    string Name { get; }
    string Model { get; set; }

    Task StreamAsync(
        IReadOnlyList<HistoryMessage> history,
        string systemPrompt,
        Action<string> onChunk,
        CancellationToken ct = default);
}
