using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WiredTerm.Config;

namespace WiredTerm.Providers;

public class AnthropicProvider : IChatProvider
{
    private readonly ClaudeConfig _cfg;
    private static readonly HttpClient _http = new();

    public string Name => "claude";
    public string Model { get; set; }

    public AnthropicProvider(ClaudeConfig cfg)
    {
        _cfg = cfg;
        Model = cfg.Model;
    }

    public async Task StreamAsync(
        IReadOnlyList<HistoryMessage> history,
        string systemPrompt,
        Action<string> onChunk,
        CancellationToken ct = default)
    {
        var messages = history.Select(h =>
        {
            if (h.ImageBase64 != null)
                return (object)new
                {
                    role = h.Role,
                    content = new object[]
                    {
                        new { type = "image", source = new { type = "base64", media_type = h.ImageMime ?? "image/png", data = h.ImageBase64 } },
                        new { type = "text", text = h.Content }
                    }
                };
            return (object)new { role = h.Role, content = h.Content };
        }).ToArray();
        var body = JsonSerializer.Serialize(new
        {
            model = Model,
            max_tokens = 4096,
            system = systemPrompt,
            stream = true,
            messages
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
        req.Headers.Add("x-api-key", _cfg.ApiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");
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
                if (node?["type"]?.GetValue<string>() == "content_block_delta")
                {
                    var text = node["delta"]?["text"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(text)) onChunk(text);
                }
            }
            catch { }
        }
    }
}
