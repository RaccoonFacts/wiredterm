using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WiredTerm.Config;

namespace WiredTerm.Providers;

public class OpenAICompatProvider : IChatProvider
{
    private readonly string _baseUrl;
    private static readonly HttpClient _http = new();

    public string Name { get; }
    public string Model { get; set; }

    public OpenAICompatProvider(string name, string baseUrl, string defaultModel)
    {
        Name = name;
        _baseUrl = baseUrl.TrimEnd('/');
        Model = defaultModel;
    }

    public static OpenAICompatProvider FromOllama(OllamaConfig cfg) =>
        new("ollama", cfg.BaseUrl, cfg.Model);

    public static OpenAICompatProvider FromOpenCode(OpenCodeConfig cfg) =>
        new("opencode", cfg.BaseUrl, cfg.Model);

    public async Task StreamAsync(
        IReadOnlyList<HistoryMessage> history,
        string systemPrompt,
        Action<string> onChunk,
        CancellationToken ct = default)
    {
        var msgs = new List<object> { new { role = "system", content = systemPrompt } };
        msgs.AddRange(history.Select(h =>
        {
            if (h.ImageBase64 != null)
                return (object)new
                {
                    role = h.Role,
                    content = new object[]
                    {
                        new { type = "image_url", image_url = new { url = $"data:{h.ImageMime ?? "image/png"};base64,{h.ImageBase64}" } },
                        new { type = "text", text = h.Content }
                    }
                };
            return (object)new { role = h.Role, content = h.Content };
        }));

        var body = JsonSerializer.Serialize(new { model = Model, stream = true, messages = msgs });

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/v1/chat/completions");
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        while (!reader.EndOfStream && !ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (string.IsNullOrEmpty(line) || !line.StartsWith("data: ")) continue;
            var data = line["data: ".Length..];
            if (data == "[DONE]") break;

            try
            {
                var node = JsonNode.Parse(data);
                var text = node?["choices"]?[0]?["delta"]?["content"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(text)) onChunk(text);
            }
            catch { }
        }
    }
}
