# wiredterm

A graphical AI terminal with a Serial Experiments Lain aesthetic. Deep purple CRT TV frame, violet glow, scanlines, and static noise that fires while the model is thinking.

![preview](preview.svg)

## Providers

Switchable mid-session with `/model`:

| Provider | Command |
|----------|---------|
| Claude (Anthropic) | `/model claude` or `/model claude:claude-opus-4-5` |
| Llama via Ollama | `/model ollama` or `/model ollama:llama3.2` |
| OpenCode (local) | `/model opencode` |

## Commands

```
/model [name[:model]]   switch provider, or list available ones
/clear                  wipe chat history
/imagine <prompt>       generate an image via ComfyUI
/help                   show commands
Esc                     cancel a streaming response
```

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
  "comfy": { "baseUrl": "http://localhost:8188", "checkpoint": "", "width": 768, "height": 768 }
}
```

ComfyUI image generation is disabled when `checkpoint` is empty.
