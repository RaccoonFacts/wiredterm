using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media.Imaging;
using WiredTerm.Config;

namespace WiredTerm.ImageGen;

public class ComfyUIClient
{
    private readonly ComfyConfig _cfg;
    private static readonly HttpClient _http = new();

    public ComfyUIClient(ComfyConfig cfg) => _cfg = cfg;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_cfg.Checkpoint);

    public async Task<BitmapImage?> GenerateAsync(string prompt, CancellationToken ct = default)
    {
        if (!IsConfigured) return null;

        long seed = new Random().NextInt64(0, long.MaxValue);
        var workflow = BuildWorkflow(prompt, seed);
        var reqBody = JsonSerializer.Serialize(new { prompt = workflow });

        using var postResp = await _http.PostAsync(
            $"{_cfg.BaseUrl}/prompt",
            new StringContent(reqBody, Encoding.UTF8, "application/json"),
            ct);
        postResp.EnsureSuccessStatusCode();

        var postJson = await postResp.Content.ReadAsStringAsync(ct);
        var promptId = JsonNode.Parse(postJson)?["prompt_id"]?.GetValue<string>();
        if (string.IsNullOrEmpty(promptId)) return null;

        for (int i = 0; i < 120 && !ct.IsCancellationRequested; i++)
        {
            await Task.Delay(2000, ct);
            var histJson = await _http.GetStringAsync($"{_cfg.BaseUrl}/history/{promptId}", ct);
            var hist = JsonNode.Parse(histJson);
            var outputs = hist?[promptId]?["outputs"]?.AsObject();
            if (outputs == null) continue;

            foreach (var node in outputs)
            {
                var images = node.Value?["images"]?.AsArray();
                if (images == null || images.Count == 0) continue;
                var img = images[0];
                var filename = img?["filename"]?.GetValue<string>();
                if (string.IsNullOrEmpty(filename)) continue;
                var subfolder = img?["subfolder"]?.GetValue<string>() ?? "";
                var type = img?["type"]?.GetValue<string>() ?? "output";

                var url = $"{_cfg.BaseUrl}/view?filename={Uri.EscapeDataString(filename)}" +
                          $"&subfolder={Uri.EscapeDataString(subfolder)}&type={type}";
                var bytes = await _http.GetByteArrayAsync(url, ct);

                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.StreamSource = new System.IO.MemoryStream(bytes);
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
        }
        return null;
    }

    private JsonObject BuildWorkflow(string prompt, long seed)
    {
        return new JsonObject
        {
            ["3"] = new JsonObject {
                ["class_type"] = "KSampler",
                ["inputs"] = new JsonObject {
                    ["cfg"] = 7.5, ["denoise"] = 1.0,
                    ["latent_image"] = new JsonArray { JsonValue.Create("5"), JsonValue.Create(0) },
                    ["model"] = new JsonArray { JsonValue.Create("4"), JsonValue.Create(0) },
                    ["negative"] = new JsonArray { JsonValue.Create("7"), JsonValue.Create(0) },
                    ["positive"] = new JsonArray { JsonValue.Create("6"), JsonValue.Create(0) },
                    ["sampler_name"] = "dpm_2_ancestral", ["scheduler"] = "karras",
                    ["seed"] = seed, ["steps"] = 25
                }
            },
            ["4"] = new JsonObject {
                ["class_type"] = "CheckpointLoaderSimple",
                ["inputs"] = new JsonObject { ["ckpt_name"] = _cfg.Checkpoint }
            },
            ["5"] = new JsonObject {
                ["class_type"] = "EmptyLatentImage",
                ["inputs"] = new JsonObject {
                    ["batch_size"] = 1, ["height"] = _cfg.Height, ["width"] = _cfg.Width
                }
            },
            ["6"] = new JsonObject {
                ["class_type"] = "CLIPTextEncode",
                ["inputs"] = new JsonObject {
                    ["clip"] = new JsonArray { JsonValue.Create("4"), JsonValue.Create(1) },
                    ["text"] = prompt
                }
            },
            ["7"] = new JsonObject {
                ["class_type"] = "CLIPTextEncode",
                ["inputs"] = new JsonObject {
                    ["clip"] = new JsonArray { JsonValue.Create("4"), JsonValue.Create(1) },
                    ["text"] = "ugly, blurry, low quality, watermark, text, logo"
                }
            },
            ["8"] = new JsonObject {
                ["class_type"] = "VAEDecode",
                ["inputs"] = new JsonObject {
                    ["samples"] = new JsonArray { JsonValue.Create("3"), JsonValue.Create(0) },
                    ["vae"] = new JsonArray { JsonValue.Create("4"), JsonValue.Create(2) }
                }
            },
            ["9"] = new JsonObject {
                ["class_type"] = "SaveImage",
                ["inputs"] = new JsonObject {
                    ["filename_prefix"] = "wiredterm",
                    ["images"] = new JsonArray { JsonValue.Create("8"), JsonValue.Create(0) }
                }
            }
        };
    }
}
