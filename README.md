# wiredterm

A WPF AI terminal with a Serial Experiments Lain / 90s CRT aesthetic. Realistic monitor frame with thick bezel, bottom chin with NAVI branding and power LED. Inside the screen: a dark desktop with draggable Win95-style app windows — one per AI provider. Violet scanlines, static noise during streaming.

![preview](preview.png)

## Apps

Double-click any desktop icon to open it. Each runs independently with its own conversation history.

| Icon | App | Provider |
|------|-----|----------|
| ◈ | CLAUDE.EXE | Anthropic Claude |
| ◉ | LLAMA.EXE | Ollama (local Llama) |
| ◫ | OPENCODE.EXE | OpenCode (local) |
| ◪ | COMFY.EXE | ComfyUI image generator |
| ⊛ | AGENT.EXE | Autonomous agent (Ollama + 11 tools) |

## Commands

Inside any chat window:

```
/model [name[:model]]   switch this window's provider
/clear                  clear this window's history
/imagine <prompt>       generate image via ComfyUI
/help                   show commands
Esc                     cancel streaming response
```

AGENT.EXE runs an autonomous agentic loop using a local Ollama model with these tools: `run` (PowerShell), `browse` (Jina reader), `search` (Jina search), `download`, `read_file`, `write_file`, `remember`, `ask_claude` (Haiku API), `clipboard`, `extract`. Give it a goal and it loops until done.

## Setup

1. Edit `config.json` next to the exe — set your Anthropic API key and optionally a ComfyUI checkpoint name
2. `dotnet run` or build with `dotnet publish -c Release`

Requires .NET 8 SDK and Windows (WPF).

## config.json

```json
{
  "systemPrompt": "You are connected to the Wired. Be precise and technical.",
  "defaultProvider": "claude",
  "claude": { "apiKey": "sk-ant-...", "model": "claude-sonnet-4-6" },
  "ollama": { "baseUrl": "http://localhost:11434", "model": "llama3.2" },
  "opencode": { "baseUrl": "http://localhost:3000", "model": "opencode" },
  "comfy": { "baseUrl": "http://localhost:8188", "checkpoint": "", "width": 768, "height": 768 },
  "agent": { "baseUrl": "http://localhost:11434", "model": "llama3.2" }
}
```

ComfyUI image generation is disabled when `checkpoint` is empty.
