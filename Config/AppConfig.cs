using System.IO;
using System.Text.Json;

namespace WiredTerm.Config;

public class AppConfig
{
    public string SystemPrompt { get; set; } = "You are connected to the Wired. Be precise and technical.";
    public string DefaultProvider { get; set; } = "claude";
    public string WorkspaceDir { get; set; } = "";
    public string SharedMemoryPath { get; set; } = "";   // legacy, superseded by WorkspaceDir
    public bool SoundsEnabled { get; set; } = true;

    public string ResolvedWorkspaceDir =>
        !string.IsNullOrEmpty(WorkspaceDir)
            ? Environment.ExpandEnvironmentVariables(WorkspaceDir)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "WiredTerm");
    public ClaudeConfig Claude { get; set; } = new();
    public OllamaConfig Ollama { get; set; } = new();
    public OpenCodeConfig OpenCode { get; set; } = new();
    public ComfyConfig Comfy { get; set; } = new();

    public static AppConfig Load()
    {
        var paths = new[]
        {
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "wiredterm", "config.json"),
        };
        foreach (var p in paths)
        {
            if (!File.Exists(p)) continue;
            try
            {
                var json = File.ReadAllText(p);
                return JsonSerializer.Deserialize<AppConfig>(json,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
            }
            catch { }
        }
        return new();
    }
}

public class ClaudeConfig
{
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "claude-sonnet-4-6";
}

public class OllamaConfig
{
    public string BaseUrl { get; set; } = "http://localhost:11434";
    public string Model { get; set; } = "llama3.2";
}

public class OpenCodeConfig
{
    public string BaseUrl { get; set; } = "http://localhost:3000";
    public string Model { get; set; } = "opencode";
}

public class ComfyConfig
{
    public string BaseUrl { get; set; } = "http://localhost:8188";
    public string Checkpoint { get; set; } = "";
    public int Width { get; set; } = 768;
    public int Height { get; set; } = 768;
}
