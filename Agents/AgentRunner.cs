using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using WiredTerm.Config;
using WiredTerm.Providers;

namespace WiredTerm.Agents;

public enum AgentEventKind { Stream, ToolCall, ToolOutput, ToolError, Done }
public record AgentEvent(AgentEventKind Kind, string Text, string? ToolName = null);

public class AgentRunner
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(90) };
    static readonly Regex ToolRx = new(@"<(\w+)>([\s\S]*?)</\1>", RegexOptions.Compiled);

    static string BuildSystemPrompt(string workspaceDir) => $"""
        You are NAVI, an autonomous agent running on this PC. Complete tasks using your tools.
        Think step by step. Use tools, observe results, continue until the task is done.

        WORKSPACE: {workspaceDir}
        — Your working directory. Relative paths resolve here. User can drop files here for you.
        — Your persistent memory is at: {workspaceDir}\memory.md

        TOOLS — output a tag in your response to call a tool:
        <run>powershell_script</run>                      — execute PowerShell on this PC
        <browse>https://url.com</browse>                  — read a webpage as clean text
        <search>query terms</search>                      — web search
        <download>https://url|filename.ext</download>     — download to workspace (or abs path)
        <read_file>filename.txt</read_file>               — read file (relative = workspace)
        <write_file>filename.txt|content here</write_file>— write file (relative = workspace)
        <remember>fact to save</remember>                 — append to workspace memory.md
        <ask_claude>hard question</ask_claude>            — escalate to Claude API for complex reasoning
        <clipboard>get</clipboard>                        — read clipboard text
        <extract>archive.zip|dest\</extract>              — extract archive (relative = workspace)

        Rules:
        - Use tools to actually do things, don't just describe them
        - After each tool result, decide if more steps are needed
        - For destructive ops (delete, format, rm -rf), warn before executing
        - Max 10 tool calls per message
        - State your final answer clearly when done
        """;

    readonly string _ollamaUrl;
    readonly string _ollamaModel;
    readonly string? _claudeApiKey;
    readonly string _workspaceDir;
    readonly string _memoryPath;

    public string WorkspaceDir => _workspaceDir;

    public AgentRunner(AppConfig config)
    {
        _ollamaUrl    = (config.Ollama.BaseUrl ?? "http://localhost:11434").TrimEnd('/');
        _ollamaModel  = config.Ollama.Model ?? "llama3.2";
        _claudeApiKey = config.Claude.ApiKey;
        _workspaceDir = config.ResolvedWorkspaceDir;
        Directory.CreateDirectory(_workspaceDir);
        _memoryPath = !string.IsNullOrEmpty(config.SharedMemoryPath)
            ? Environment.ExpandEnvironmentVariables(config.SharedMemoryPath)
            : Path.Combine(_workspaceDir, "memory.md");
    }

    string Abs(string path) =>
        Path.IsPathRooted(path) ? path : Path.Combine(_workspaceDir, path);

    public async IAsyncEnumerable<AgentEvent> RunAsync(
        List<HistoryMessage> history,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        int iterations = 0;
        const int Max = 10;

        while (iterations++ < Max && !ct.IsCancellationRequested)
        {
            var msgs = new List<object> { new { role = "system", content = BuildSystemPrompt(_workspaceDir) } };
            foreach (var h in history)
                msgs.Add(new { role = h.Role == "tool" ? "user" : h.Role, content = h.Content });

            var body = System.Text.Json.JsonSerializer.Serialize(new
            {
                model   = _ollamaModel,
                messages = msgs,
                stream  = true,
                options = new { temperature = 0.7 }
            });

            var sb = new StringBuilder();
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_ollamaUrl}/api/chat")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };

            // Can't yield inside catch — capture error first, yield after
            AgentEvent? connectError = null;
            HttpResponseMessage? resp = null;
            try { resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); }
            catch (Exception ex)
            {
                connectError = new AgentEvent(AgentEventKind.ToolError, $"Ollama unreachable: {ex.Message}");
            }
            if (connectError != null || resp == null) { yield return connectError!; yield break; }

            var chunks = new List<string>();
            using (resp)
            {
                using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream);
                while (!reader.EndOfStream && !ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    string chunk = "";
                    bool done = false;
                    try
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(line);
                        chunk = doc.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";
                        done = doc.RootElement.TryGetProperty("done", out var doneEl) && doneEl.GetBoolean();
                    }
                    catch { }
                    if (chunk.Length > 0) chunks.Add(chunk);
                    if (done) break;
                }
            }
            foreach (var c in chunks) { sb.Append(c); yield return new AgentEvent(AgentEventKind.Stream, c); }

            var full = sb.ToString();
            history.Add(new HistoryMessage("assistant", full));

            var matches = ToolRx.Matches(full);
            if (matches.Count == 0) break;

            var toolOutput = new StringBuilder();
            foreach (Match m in matches)
            {
                if (ct.IsCancellationRequested) break;
                var tool = m.Groups[1].Value;
                var args = m.Groups[2].Value.Trim();
                yield return new AgentEvent(AgentEventKind.ToolCall, args, tool);

                string result;
                bool toolErr = false;
                try
                {
                    result = tool switch
                    {
                        "run"        => await ExecRun(args, ct),
                        "browse"     => await ExecBrowse(args, ct),
                        "search"     => await ExecSearch(args, ct),
                        "download"   => await ExecDownload(args, _workspaceDir, ct),
                        "read_file"  => ExecReadFile(Abs(args)),
                        "write_file" => ExecWriteFile(args, _workspaceDir),
                        "remember"   => ExecRemember(args),
                        "ask_claude" => await ExecAskClaude(args, ct),
                        "clipboard"  => ExecClipboard(),
                        "extract"    => await ExecExtract(args, _workspaceDir, ct),
                        _            => $"[unknown tool: {tool}]"
                    };
                }
                catch (Exception ex) { result = $"ERROR: {ex.Message}"; toolErr = true; }

                // yield outside try/catch (C# limitation)
                yield return toolErr
                    ? new AgentEvent(AgentEventKind.ToolError, result, tool)
                    : new AgentEvent(AgentEventKind.ToolOutput, result, tool);
                toolOutput.AppendLine($"[TOOL: {tool}]\n{result}\n");
            }
            history.Add(new HistoryMessage("tool", toolOutput.ToString().Trim()));
        }

        yield return new AgentEvent(AgentEventKind.Done, "");
    }

    // ── Tool implementations ─────────────────────────────────────────────────

    static async Task<string> ExecRun(string script, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute  = false,
            CreateNoWindow   = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(script);
        using var proc = Process.Start(psi)!;
        // 30s hard timeout — kill if CT fires or timeout expires
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        try
        {
            var stdout = await proc.StandardOutput.ReadToEndAsync(linked.Token);
            var stderr = await proc.StandardError.ReadToEndAsync(linked.Token);
            await proc.WaitForExitAsync(linked.Token);
            var out_ = (stdout + (stderr.Length > 0 ? "\n[stderr]\n" + stderr : "")).Trim();
            return out_.Length == 0 ? $"[exit {proc.ExitCode}, no output]"
                                    : out_[..Math.Min(out_.Length, 4000)];
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return timeoutCts.IsCancellationRequested ? "[killed: 30s timeout]" : "[killed: cancelled]";
        }
    }

    static async Task<string> ExecBrowse(string url, CancellationToken ct)
    {
        var text = await Http.GetStringAsync($"https://r.jina.ai/{url}", ct);
        return text[..Math.Min(text.Length, 6000)];
    }

    static async Task<string> ExecSearch(string query, CancellationToken ct)
    {
        var enc  = Uri.EscapeDataString(query);
        var text = await Http.GetStringAsync($"https://s.jina.ai/{enc}", ct);
        return text[..Math.Min(text.Length, 4000)];
    }

    static async Task<string> ExecDownload(string args, string workspaceDir, CancellationToken ct)
    {
        var sep = args.IndexOf('|');
        if (sep < 0) return "ERROR: format is url|filename_or_path";
        var url      = args[..sep].Trim();
        var destArg  = args[(sep + 1)..].Trim();
        var dest     = Path.IsPathRooted(destArg) ? destArg : Path.Combine(workspaceDir, destArg);
        var dir = Path.GetDirectoryName(dest);
        if (dir != null) Directory.CreateDirectory(dir);
        var bytes = await Http.GetByteArrayAsync(url, ct);
        await File.WriteAllBytesAsync(dest, bytes, ct);
        return $"Downloaded {bytes.Length:N0} bytes → {dest}";
    }

    static string ExecReadFile(string path)
    {
        if (!File.Exists(path)) return $"ERROR: not found: {path}";
        var text = File.ReadAllText(path);
        return text[..Math.Min(text.Length, 6000)];
    }

    static string ExecWriteFile(string args, string workspaceDir)
    {
        var sep = args.IndexOf('|');
        if (sep < 0) return "ERROR: format is path|content";
        var pathArg = args[..sep].Trim();
        var path    = Path.IsPathRooted(pathArg) ? pathArg : Path.Combine(workspaceDir, pathArg);
        var content = args[(sep + 1)..];
        var dir = Path.GetDirectoryName(path);
        if (dir != null) Directory.CreateDirectory(dir);
        File.WriteAllText(path, content);
        return $"Written {content.Length} chars → {path}";
    }

    static string ExecClipboard()
    {
        string? text = null;
        Application.Current.Dispatcher.Invoke(() => text = Clipboard.GetText());
        return string.IsNullOrEmpty(text) ? "[clipboard empty]" : text![..Math.Min(text!.Length, 4000)];
    }

    static Task<string> ExecExtract(string args, string workspaceDir, CancellationToken _)
    {
        var sep = args.IndexOf('|');
        if (sep < 0) return Task.FromResult("ERROR: format is archive|dest_dir");
        var archArg = args[..sep].Trim();
        var destArg = args[(sep + 1)..].Trim();
        var archive = Path.IsPathRooted(archArg) ? archArg : Path.Combine(workspaceDir, archArg);
        var dest    = Path.IsPathRooted(destArg) ? destArg : Path.Combine(workspaceDir, destArg);
        if (!File.Exists(archive)) return Task.FromResult($"ERROR: archive not found: {archive}");
        try
        {
            Directory.CreateDirectory(dest);
            System.IO.Compression.ZipFile.ExtractToDirectory(archive, dest, overwriteFiles: true);
            return Task.FromResult($"Extracted → {dest}");
        }
        catch (Exception ex) { return Task.FromResult($"ERROR: {ex.Message}"); }
    }

    string ExecRemember(string fact)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_memoryPath)!);
            File.AppendAllText(_memoryPath, $"\n- [AGENT {DateTime.Now:yyyy-MM-dd HH:mm}]: {fact}");
            return $"Saved: {fact}";
        }
        catch (Exception ex) { return $"ERROR saving memory: {ex.Message}"; }
    }

    async Task<string> ExecAskClaude(string question, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_claudeApiKey))
            return "[ask_claude unavailable: no API key in config]";
        var body = System.Text.Json.JsonSerializer.Serialize(new
        {
            model      = "claude-haiku-4-5",
            max_tokens = 1024,
            messages   = new[] { new { role = "user", content = question } }
        });
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("x-api-key", _claudeApiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");
        using var resp = await Http.SendAsync(req, ct);
        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("content")[0].GetProperty("text").GetString() ?? json;
    }
}
