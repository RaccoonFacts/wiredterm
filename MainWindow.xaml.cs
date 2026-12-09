using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WiredTerm.Config;
using WiredTerm.Effects;
using WiredTerm.ImageGen;
using WiredTerm.Models;
using WiredTerm.Providers;

namespace WiredTerm;

public partial class MainWindow : Window
{
    private readonly AppConfig _config;
    private readonly Dictionary<string, IChatProvider> _providers;
    private IChatProvider _current;
    private readonly ComfyUIClient _comfy;

    private readonly ObservableCollection<DisplayItem> _items = new();
    private readonly List<HistoryMessage> _history = new();

    private CancellationTokenSource? _streamCts;
    private bool _isThinking;

    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _noiseTimer;
    private WriteableBitmap? _noiseBmp;

    public MainWindow()
    {
        InitializeComponent();
        ChatList.ItemsSource = _items;

        _config = AppConfig.Load();
        _comfy = new ComfyUIClient(_config.Comfy);

        _providers = new Dictionary<string, IChatProvider>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude"]    = new AnthropicProvider(_config.Claude),
            ["ollama"]    = OpenAICompatProvider.FromOllama(_config.Ollama),
            ["opencode"]  = OpenAICompatProvider.FromOpenCode(_config.OpenCode),
        };

        _current = _providers.TryGetValue(_config.DefaultProvider, out var def) ? def : _providers["claude"];
        UpdateModelLabel();

        // Clock
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => ClockLabel.Text = DateTime.Now.ToString("HH:mm:ss");
        _clockTimer.Start();

        // Static noise timer
        _noiseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _noiseTimer.Tick += (_, _) => RefreshNoise();

        SizeChanged += (_, _) => _noiseBmp = null; // invalidate cached size

        AddSystem("connected to the wired  //  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
        InputBox.Focus();
    }

    // ── Input handling ──────────────────────────────────────────────────────

    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Return && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            ProcessInput();
        }
        else if (e.Key == Key.Escape && _isThinking)
        {
            _streamCts?.Cancel();
        }
    }

    private void SendBtn_Click(object sender, RoutedEventArgs e) => ProcessInput();

    private void ProcessInput()
    {
        var text = InputBox.Text.Trim();
        if (string.IsNullOrEmpty(text) || _isThinking) return;
        InputBox.Clear();

        if (text.StartsWith('/'))
            HandleCommand(text);
        else
            _ = SendMessageAsync(text);
    }

    // ── Commands ─────────────────────────────────────────────────────────────

    private void HandleCommand(string raw)
    {
        var parts = raw[1..].Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var cmd = parts[0].ToLowerInvariant();
        var arg = parts.Length > 1 ? parts[1].Trim() : "";

        switch (cmd)
        {
            case "clear":
                _items.Clear();
                _history.Clear();
                AddSystem("history cleared");
                break;

            case "model":
                if (string.IsNullOrEmpty(arg))
                {
                    AddSystem("providers: " + string.Join("  ", _providers.Keys) +
                              "  //  current: " + _current.Name + " · " + _current.Model);
                    return;
                }
                // Format: "claude" or "ollama:llama3.2" or "claude:claude-opus-4-5"
                var split = arg.Split(':', 2);
                var provName = split[0];
                var modelName = split.Length > 1 ? split[1] : null;
                if (_providers.TryGetValue(provName, out var prov))
                {
                    _current = prov;
                    if (!string.IsNullOrEmpty(modelName)) _current.Model = modelName;
                    UpdateModelLabel();
                    AddSystem($"switched to {_current.Name} · {_current.Model}");
                }
                else
                    AddSystem($"unknown provider: {provName}  (claude / ollama / opencode)");
                break;

            case "imagine":
                if (string.IsNullOrEmpty(arg)) { AddSystem("usage: /imagine <prompt>"); return; }
                if (!_comfy.IsConfigured) { AddSystem("comfyui checkpoint not set in config.json"); return; }
                _ = GenerateImageAsync(arg);
                break;

            case "help":
                AddSystem("/model [name[:model]]  /clear  /imagine <prompt>  Esc = cancel stream");
                break;

            default:
                AddSystem($"unknown command: /{cmd}  — type /help");
                break;
        }
    }

    // ── Chat streaming ───────────────────────────────────────────────────────

    private async Task SendMessageAsync(string userText)
    {
        _history.Add(new HistoryMessage("user", userText));
        _items.Add(new DisplayItem { Role = "user", Text = userText });

        var reply = new DisplayItem { Role = "assistant", Text = "" };
        _items.Add(reply);
        ScrollToBottom();

        SetThinking(true);
        _streamCts = new CancellationTokenSource();

        try
        {
            await _current.StreamAsync(
                _history,
                _config.SystemPrompt,
                chunk => Dispatcher.InvokeAsync(() =>
                {
                    reply.Text += chunk;
                    ScrollToBottom();
                }),
                _streamCts.Token);

            _history.Add(new HistoryMessage("assistant", reply.Text));
        }
        catch (OperationCanceledException)
        {
            reply.Text += "\n[cancelled]";
        }
        catch (Exception ex)
        {
            _items.Add(new DisplayItem { Role = "error", Text = ex.Message });
        }
        finally
        {
            SetThinking(false);
        }
    }

    // ── ComfyUI image generation ─────────────────────────────────────────────

    private async Task GenerateImageAsync(string prompt)
    {
        AddSystem($"generating: {prompt}");
        SetThinking(true);
        _streamCts = new CancellationTokenSource();
        try
        {
            var bmp = await _comfy.GenerateAsync(prompt, _streamCts.Token);
            if (bmp != null)
                _items.Add(new DisplayItem { Role = "image", Image = bmp, Text = prompt });
            else
                _items.Add(new DisplayItem { Role = "error", Text = "generation failed or timed out" });
        }
        catch (OperationCanceledException)
        {
            AddSystem("generation cancelled");
        }
        catch (Exception ex)
        {
            _items.Add(new DisplayItem { Role = "error", Text = ex.Message });
        }
        finally
        {
            SetThinking(false);
            ScrollToBottom();
        }
    }

    // ── Thinking state ───────────────────────────────────────────────────────

    private void SetThinking(bool on)
    {
        _isThinking = on;
        ThinkingBadge.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        InputBox.IsEnabled = !on;
        SendBtn.IsEnabled = !on;

        if (on)
        {
            _noiseBmp = null;
            _noiseTimer.Start();
            NoiseOverlay.Opacity = 0.12;
        }
        else
        {
            _noiseTimer.Stop();
            NoiseOverlay.Opacity = 0;
            NoiseOverlay.Source = null;
        }
    }

    private void RefreshNoise()
    {
        var w = (int)Math.Max(ActualWidth - 40, 100);
        var h = (int)Math.Max(ActualHeight - 120, 60);
        // Reuse same bitmap size to avoid GC churn
        if (_noiseBmp == null || _noiseBmp.PixelWidth != w || _noiseBmp.PixelHeight != h)
            _noiseBmp = StaticNoise.CreateFrame(w, h);
        else
            StaticNoise.RefillFrame(_noiseBmp);

        NoiseOverlay.Source = _noiseBmp;
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private void AddSystem(string text)
    {
        _items.Add(new DisplayItem { Role = "system", Text = text });
        ScrollToBottom();
    }

    private void ScrollToBottom() =>
        Dispatcher.InvokeAsync(() => ChatScroll.ScrollToEnd(), DispatcherPriority.Background);

    private void UpdateModelLabel() =>
        ModelLabel.Text = $"{_current.Name}  ·  {_current.Model}";

    // ── Window chrome ────────────────────────────────────────────────────────

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    private void MinBtn_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;
}
