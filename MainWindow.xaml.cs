using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WiredTerm.Agents;
using WiredTerm.Audio;
using WiredTerm.Config;
using WiredTerm.Effects;
using WiredTerm.History;
using WiredTerm.ImageGen;
using WiredTerm.Models;
using WiredTerm.Providers;

namespace WiredTerm;

public partial class MainWindow : Window
{
    // ── App definitions ──────────────────────────────────────────────────────

    record AppDef(string Id, string Title, string ProvId, string Icon, string Hex);
    static readonly AppDef[] Defs =
    [
        new("claude",   "CLAUDE.EXE",   "claude",   "◈", "#c77dff"),
        new("ollama",   "LLAMA.EXE",    "ollama",   "◉", "#f0abfc"),
        new("opencode", "OPENCODE.EXE", "opencode", "◫", "#a78bfa"),
        new("comfy",    "COMFY.EXE",    "comfy",    "◪", "#fb7185"),
        new("agent",    "AGENT.EXE",    "agent",    "⊛", "#00e5ff"),
    ];

    // ── Window state ─────────────────────────────────────────────────────────

    class WinState
    {
        public string Id = "";
        public string ProviderId = "";
        public Border Frame = null!;
        public ItemsControl? ChatList;
        public ScrollViewer? Scroll;
        public TextBox? Input;
        public Border? TaskBtn;
        public ObservableCollection<DisplayItem> Items = [];
        public List<HistoryMessage> History = [];
        public CancellationTokenSource? Cts;
        public bool Hidden = true;
        public (string B64, string Mime)? PendingImage;
    }

    // ── Screensaver symbols ──────────────────────────────────────────────────
    class SsSymbol { public TextBlock Tb = null!; public double X, Y, Vx, Vy; }

    readonly Dictionary<string, WinState> _wins = [];

    // ── Infra ─────────────────────────────────────────────────────────────────

    readonly AppConfig _config;
    readonly Dictionary<string, IChatProvider> _providers;
    readonly ComfyUIClient _comfy;

    int _activeStreams;
    WriteableBitmap? _noiseBmp;
    readonly DispatcherTimer _noiseTick  = new() { Interval = TimeSpan.FromMilliseconds(80) };
    readonly DispatcherTimer _clockTick  = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer _idleTick   = new() { Interval = TimeSpan.FromMinutes(2) };
    readonly DispatcherTimer _ssaverTick = new() { Interval = TimeSpan.FromMilliseconds(50) };
    readonly List<SsSymbol>  _ssSymbols  = [];
    bool _ssaverActive;

    static readonly string[] SsaverGlyphs =
        ["◈","◉","◫","◪","⊛","⊗","⊕","⊘","⌬","⌭","▲","▼","◆",
         "lain","wired","navi","⌚","✦","✧","⟁","⌁","⌀","♤","⚙","☽"];

    // Desktop drag state
    WinState? _drag;
    Point _dragStart, _dragWinPos;
    int _zTop;

    // ── Constructor ──────────────────────────────────────────────────────────

    public MainWindow()
    {
        InitializeComponent();
        _config = AppConfig.Load();
        _comfy  = new ComfyUIClient(_config.Comfy);
        _providers = new(StringComparer.OrdinalIgnoreCase)
        {
            ["claude"]   = new AnthropicProvider(_config.Claude),
            ["ollama"]   = OpenAICompatProvider.FromOllama(_config.Ollama),
            ["opencode"] = OpenAICompatProvider.FromOpenCode(_config.OpenCode),
        };

        SoundEngine.Enabled = _config.SoundsEnabled;
        _noiseTick.Tick  += (_, _) => RefreshNoise();
        _clockTick.Tick  += (_, _) => ClockText.Text = DateTime.Now.ToString("HH:mm:ss");
        _ssaverTick.Tick += SsaverTick;
        _idleTick.Tick   += (_, _) => StartScreensaver();
        _clockTick.Start();

        Root.PreviewMouseDown += (_, _) => ResetIdle();
        Root.PreviewKeyDown   += (_, _) => ResetIdle();

        BuildDesktop();

        var defaultId = Defs.Any(d => d.ProvId == _config.DefaultProvider) ? _config.DefaultProvider : "claude";
        ShowWin(defaultId);
        _ = RunBootAsync();
    }

    // ── Desktop build ────────────────────────────────────────────────────────

    void BuildDesktop()
    {
        int i = 0;
        foreach (var def in Defs)
        {
            MakeIcon(def, 20, 16 + i * 90);
            if      (def.Id == "comfy")  MakeComfyWin(def);
            else if (def.Id == "agent")  MakeAgentWin(def, 130 + i * 18, 14 + i * 18);
            else                         MakeChatWin(def, 130 + i * 18, 14 + i * 18);
            i++;
        }
    }

    void MakeIcon(AppDef def, double left, double top)
    {
        var iconImg = new Image
        {
            Width = 48, Height = 48,
            Source = MakePixelIcon(def.Id),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        RenderOptions.SetBitmapScalingMode(iconImg, BitmapScalingMode.NearestNeighbor);

        var label = new TextBlock
        {
            Text = def.Title,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 9,
            Foreground = new SolidColorBrush(Color.FromRgb(0xe9, 0xd5, 0xff)),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 3, 0, 0),
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 4, ShadowDepth = 1, Opacity = 0.9 },
        };

        var stack = new StackPanel { Width = 76, Cursor = Cursors.Hand };
        stack.Children.Add(iconImg);
        stack.Children.Add(label);

        stack.MouseLeftButtonDown += (s, e) =>
        {
            if (e.ClickCount == 2) { ShowWin(def.Id); e.Handled = true; }
        };

        Canvas.SetLeft(stack, left);
        Canvas.SetTop(stack, top);
        DesktopCanvas.Children.Add(stack);
    }

    static BitmapSource MakePixelIcon(string appId)
    {
        const int W = 32, H = 32;
        var px = new byte[W * H * 4]; // BGRA

        void Set(int x, int y, byte r, byte g, byte b, byte a = 255)
        {
            if ((uint)x >= W || (uint)y >= H) return;
            int i = (y * W + x) * 4;
            px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = a;
        }
        void Blk(int x, int y, int w, int h, byte r, byte g, byte b)
        {
            for (int dy = 0; dy < h; dy++)
                for (int dx = 0; dx < w; dx++)
                    Set(x + dx, y + dy, r, g, b);
        }

        Blk(0, 0, W, H, 0x0d, 0x0b, 0x2a); // dark indigo base

        switch (appId.ToLower())
        {
            case "claude":
                Blk(2, 2, 28, 28, 0x1e, 0x1b, 0x4b);            // indigo field
                Blk(3, 10, 26, 12, 0x2d, 0x1a, 0x5e);            // eye whites (purple)
                Blk(9, 11, 14, 10, 0x7c, 0x3a, 0xed);            // iris
                Blk(12, 13, 8, 6, 0x14, 0x07, 0x2a);             // pupil
                Blk(14, 14, 3, 2, 0xc7, 0x7d, 0xff);             // corneal highlight
                // top lashes
                Blk(4, 8, 2, 2, 0xc7, 0x7d, 0xff);
                Blk(10, 7, 2, 2, 0xc7, 0x7d, 0xff);
                Blk(16, 7, 2, 2, 0xc7, 0x7d, 0xff);
                Blk(22, 8, 2, 2, 0xc7, 0x7d, 0xff);
                break;

            case "ollama":
                Blk(2, 2, 28, 28, 0x1a, 0x0a, 0x05);             // warm dark bg
                Blk(10, 24, 12, 7, 0xc2, 0x41, 0x0a);            // deep orange base
                Blk(8, 19, 16, 6, 0xea, 0x58, 0x0c);             // orange mid
                Blk(10, 14, 12, 6, 0xfb, 0x92, 0x3c);            // amber
                Blk(12, 10, 8, 5, 0xfe, 0xf0, 0x8c);             // yellow core
                Blk(14, 6, 4, 5, 0xff, 0xff, 0xdd);              // white tip
                Blk(11, 12, 3, 3, 0xc2, 0x41, 0x0a);             // shadow flicker L
                Blk(18, 13, 3, 3, 0xc2, 0x41, 0x0a);             // shadow flicker R
                break;

            case "opencode":
                Blk(2, 2, 28, 28, 0x00, 0x00, 0x00);             // black terminal body
                Blk(2, 2, 28, 5, 0x15, 0x80, 0x3d);              // green title bar
                Blk(26, 3, 2, 3, 0x99, 0x1b, 0x1b);              // red close btn
                // > arrow in pixel chunks
                Blk(5, 12, 2, 2, 0x4a, 0xde, 0x80);
                Blk(7, 11, 2, 2, 0x4a, 0xde, 0x80);
                Blk(9, 10, 2, 2, 0x4a, 0xde, 0x80);
                Blk(9, 14, 2, 2, 0x4a, 0xde, 0x80);
                Blk(7, 15, 2, 2, 0x4a, 0xde, 0x80);
                Blk(5, 16, 2, 2, 0x4a, 0xde, 0x80);
                // cursor underscore
                Blk(13, 20, 10, 2, 0x4a, 0xde, 0x80);
                break;

            case "comfy":
                Blk(2, 2, 28, 28, 0x20, 0x05, 0x12);             // dark warm bg
                Blk(3, 3, 26, 21, 0xe1, 0x1d, 0x48);             // pink picture frame
                Blk(5, 5, 22, 17, 0x0a, 0x02, 0x09);             // canvas area
                Blk(6, 6, 20, 8, 0x1e, 0x1b, 0x4b);              // sky indigo
                Blk(6, 14, 20, 7, 0x14, 0x53, 0x2d);             // ground green
                Blk(20, 7, 4, 4, 0xfb, 0xbf, 0x24);              // sun yellow
                Blk(3, 24, 26, 3, 0x9d, 0x17, 0x4d);             // darker bottom strip
                break;

            case "agent":
                Blk(0, 0, W, H, 0x03, 0x0f, 0x18);             // very dark teal
                Blk(3, 11, 26, 10, 0x0a, 0x30, 0x40);          // eye whites (dark cyan tint)
                Blk(9, 12, 14, 8,  0x0e, 0x74, 0x90);          // iris teal
                Blk(12, 13, 8, 6,  0x03, 0x0f, 0x14);          // pupil dark
                Blk(14, 14, 4, 4,  0x00, 0xe5, 0xff);          // bright cyan highlight
                Set(15, 15, 0xff, 0xff, 0xff);                  // specular
                Blk(0, 15, 3, 1,   0x0e, 0x74, 0x90);
                Blk(0, 12, 1, 7,   0x0e, 0x74, 0x90);
                Blk(29, 15, 3, 1,  0x0e, 0x74, 0x90);
                Blk(31, 12, 1, 7,  0x0e, 0x74, 0x90);
                Blk(10, 7, 12, 1,  0x0e, 0x74, 0x90);
                Blk(10, 7, 2, 4,   0x0e, 0x74, 0x90);
                Blk(20, 7, 2, 4,   0x0e, 0x74, 0x90);
                Blk(10, 24, 12, 1, 0x0e, 0x74, 0x90);
                Blk(10, 21, 2, 4,  0x0e, 0x74, 0x90);
                Blk(20, 21, 2, 4,  0x0e, 0x74, 0x90);
                Blk(5, 5, 2, 2,    0x00, 0xe5, 0xff);
                Blk(25, 5, 2, 2,   0x00, 0xe5, 0xff);
                Blk(5, 25, 2, 2,   0x00, 0xe5, 0xff);
                Blk(25, 25, 2, 2,  0x00, 0xe5, 0xff);
                break;
        }

        // 3D bevel: white top-left, shadow bottom-right
        for (int x = 0; x < W; x++) { Set(x, 0, 0xff, 0xff, 0xff); Set(x, H - 1, 0x40, 0x40, 0x60); }
        for (int y = 0; y < H; y++) { Set(0, y, 0xff, 0xff, 0xff); Set(W - 1, y, 0x40, 0x40, 0x60); }

        var wb = new WriteableBitmap(W, H, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, W, H), px, W * 4, 0);
        return wb;
    }

    void MakeChatWin(AppDef def, double left, double top)
    {
        var accent = ParseColor(def.Hex);
        var ws = new WinState { Id = def.Id, ProviderId = def.ProvId };

        // ── Frame ──
        var frame = new Border
        {
            Width = 560, Height = 376,
            Background = new SolidColorBrush(Color.FromRgb(0x07, 0x00, 0x14)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2d, 0x14, 0x58)),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(22) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // ── Title bar ──
        var titleBar = new Border { Cursor = Cursors.SizeAll, Tag = ws };
        titleBar.Background = new LinearGradientBrush(
            Color.FromRgb(0x5b, 0x21, 0xb6),
            Color.FromRgb(0x2a, 0x0e, 0x52), 0.0);
        Grid.SetRow(titleBar, 0);

        var tbGrid = new Grid();
        tbGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tbGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleText = new TextBlock
        {
            Text = $"  {def.Icon}  {def.Title}",
            FontFamily = new FontFamily("Consolas"), FontSize = 10, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xed, 0xe9, 0xfe)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(titleText, 0);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 2, 0) };
        Grid.SetColumn(btnRow, 1);

        var minBtn = MakeWinBtn("_", accent, () => HideWin(def.Id));
        var clsBtn = MakeWinBtn("×", ParseColor("#f472b6"), () => HideWin(def.Id));
        btnRow.Children.Add(minBtn);
        btnRow.Children.Add(clsBtn);

        tbGrid.Children.Add(titleText);
        tbGrid.Children.Add(btnRow);
        titleBar.Child = tbGrid;

        // Title bar drag
        titleBar.MouseLeftButtonDown += TitleBar_Down;

        root.Children.Add(titleBar);

        // ── Content area ──
        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) });
        Grid.SetRow(content, 1);

        // Chat scroll
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Background = Brushes.Transparent,
            Padding = new Thickness(4, 4, 4, 2),
        };
        var chatList = new ItemsControl
        {
            ItemsSource   = ws.Items,
            ItemTemplate  = (DataTemplate)Application.Current.Resources["ChatMsg"],
        };
        scroll.Content = chatList;
        Grid.SetRow(scroll, 0);
        content.Children.Add(scroll);

        // Input row
        var inputBorder = new Border
        {
            BorderBrush     = new SolidColorBrush(Color.FromRgb(0x2d, 0x14, 0x58)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Background      = new SolidColorBrush(Color.FromRgb(0x05, 0x00, 0x10)),
        };
        Grid.SetRow(inputBorder, 1);

        var inputGrid = new Grid();
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });

        var inputBox = new TextBox
        {
            Background              = Brushes.Transparent,
            Foreground              = new SolidColorBrush(Color.FromRgb(0xc4, 0xb5, 0xfd)),
            CaretBrush              = new SolidColorBrush(accent),
            FontFamily              = new FontFamily("Consolas"),
            FontSize                = 11,
            BorderThickness         = new Thickness(0),
            Padding                 = new Thickness(8, 0, 0, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        inputBox.KeyDown += (s, e) =>
        {
            ResetIdle();
            SoundEngine.PlayClick();
            if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && Clipboard.ContainsImage())
            {
                var src = Clipboard.GetImage();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(src));
                using var pms = new MemoryStream();
                encoder.Save(pms);
                var bytes = pms.ToArray();
                ws.PendingImage = (Convert.ToBase64String(bytes), "image/png");
                var preview = new BitmapImage();
                preview.BeginInit();
                preview.StreamSource = new MemoryStream(bytes);
                preview.CacheOption  = BitmapCacheOption.OnLoad;
                preview.EndInit();
                ws.Items.Add(new DisplayItem { Role = "image", Image = preview, Text = "pasted — will attach to next message" });
                ScrollBottom(ws);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Return)
            {
                var txt = inputBox.Text.Trim();
                if (!string.IsNullOrEmpty(txt)) { inputBox.Clear(); _ = ChatAsync(ws, txt); }
                e.Handled = true;
            }
            else if (e.Key == Key.Escape) ws.Cts?.Cancel();
        };
        Grid.SetColumn(inputBox, 0);

        var sendBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x2d, 0x14, 0x58)),
            Cursor = Cursors.Hand,
        };
        sendBorder.Child = new TextBlock
        {
            Text = "⏎", FontFamily = new FontFamily("Consolas"), FontSize = 13,
            Foreground = new SolidColorBrush(accent),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment   = VerticalAlignment.Center,
        };
        sendBorder.MouseLeftButtonDown += (s, e) =>
        {
            var txt = inputBox.Text.Trim();
            if (!string.IsNullOrEmpty(txt)) { inputBox.Clear(); _ = ChatAsync(ws, txt); }
            e.Handled = true;
        };
        Grid.SetColumn(sendBorder, 1);

        inputGrid.Children.Add(inputBox);
        inputGrid.Children.Add(sendBorder);
        inputBorder.Child = inputGrid;
        content.Children.Add(inputBorder);

        root.Children.Add(content);
        frame.Child = root;

        // ── Add to canvas ──
        Canvas.SetLeft(frame, left);
        Canvas.SetTop(frame, top);
        DesktopCanvas.Children.Add(frame);

        // ── Taskbar button ──
        var taskBtn = MakeTaskBtn(def, () => ShowWin(def.Id));
        TaskbarItems.Children.Add(taskBtn);
        ws.TaskBtn  = taskBtn;

        ws.Frame    = frame;
        ws.ChatList = chatList;
        ws.Scroll   = scroll;
        ws.Input    = inputBox;
        _wins[def.Id] = ws;

        var saved = HistoryStore.Load(def.Id);
        if (saved.Count == 0)
        {
            ws.Items.Add(new DisplayItem { Role = "system",
                Text = $"[{def.Title}] connected // {DateTime.Now:yyyy-MM-dd HH:mm}" });
        }
        else
        {
            ws.History = saved;
            foreach (var msg in saved)
                ws.Items.Add(new DisplayItem { Role = msg.Role, Text = msg.Content });
            ws.Items.Add(new DisplayItem { Role = "system",
                Text = $"── {saved.Count} messages restored ──" });
        }
    }

    // ── AGENT.EXE window ─────────────────────────────────────────────────────

    void MakeAgentWin(AppDef def, double left, double top)
    {
        var accent = ParseColor(def.Hex);   // #00e5ff
        var ws = new WinState { Id = def.Id, ProviderId = "agent" };

        var frame = new Border
        {
            Width = 520, Height = 600,
            Background = new SolidColorBrush(Color.FromRgb(0x03, 0x0a, 0x10)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x0e, 0x74, 0x90)),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(22) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var titleBar = new Border { Cursor = Cursors.SizeAll, Tag = ws };
        titleBar.Background = new LinearGradientBrush(
            Color.FromRgb(0x00, 0x40, 0x50), Color.FromRgb(0x00, 0x20, 0x28), 0.0);
        Grid.SetRow(titleBar, 0);

        var tbGrid = new Grid();
        tbGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tbGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tbGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleText = new TextBlock
        {
            Text = $"  ⊛  {def.Title}",
            FontFamily = new FontFamily("Consolas"), FontSize = 10, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(accent),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(titleText, 0);

        var autoTb = new TextBlock
        {
            Text = "AUTO:ON",
            Foreground = new SolidColorBrush(accent),
            FontFamily = new FontFamily("Consolas"), FontSize = 9,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Cursor = Cursors.Hand, Opacity = 0.7,
        };
        var autoExecOn = true;
        autoTb.MouseLeftButtonDown += (s, e) =>
        {
            autoExecOn = !autoExecOn;
            autoTb.Text = autoExecOn ? "AUTO:ON" : "AUTO:OFF";
            autoTb.Opacity = autoExecOn ? 0.7 : 0.35;
            e.Handled = true;
        };
        Grid.SetColumn(autoTb, 1);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 2, 0) };
        Grid.SetColumn(btnRow, 2);
        btnRow.Children.Add(MakeWinBtn("_", accent, () => HideWin(def.Id)));
        btnRow.Children.Add(MakeWinBtn("×", ParseColor("#f87171"), () => HideWin(def.Id)));

        tbGrid.Children.Add(titleText);
        tbGrid.Children.Add(autoTb);
        tbGrid.Children.Add(btnRow);
        titleBar.Child = tbGrid;
        titleBar.MouseLeftButtonDown += TitleBar_Down;
        root.Children.Add(titleBar);

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) });
        Grid.SetRow(content, 1);

        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(16) });

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Background = Brushes.Transparent,
            Padding = new Thickness(4, 4, 4, 2),
        };
        var chatList = new ItemsControl
        {
            ItemsSource = ws.Items,
            ItemTemplate = (DataTemplate)Application.Current.Resources["ChatMsg"],
        };
        scroll.Content = chatList;
        Grid.SetRow(scroll, 0);
        content.Children.Add(scroll);

        var inputBorder = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x0e, 0x74, 0x90)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Background = new SolidColorBrush(Color.FromRgb(0x01, 0x10, 0x18)),
        };
        Grid.SetRow(inputBorder, 1);
        var inputGrid = new Grid();
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });

        var inputBox = new TextBox
        {
            Background = Brushes.Transparent,
            Foreground = new SolidColorBrush(Color.FromRgb(0xcc, 0xf5, 0xff)),
            CaretBrush = new SolidColorBrush(accent),
            FontFamily = new FontFamily("Consolas"), FontSize = 11,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 0, 0, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        inputBox.KeyDown += (s, e) =>
        {
            if (e.Key == Key.Return)
            {
                var txt = inputBox.Text.Trim();
                if (!string.IsNullOrEmpty(txt)) { inputBox.Clear(); _ = SendAgentMessage(ws, txt); }
                e.Handled = true;
            }
            else if (e.Key == Key.Escape) ws.Cts?.Cancel();
        };
        Grid.SetColumn(inputBox, 0);

        var sendBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x0e, 0x74, 0x90)),
            Cursor = Cursors.Hand,
        };
        sendBorder.Child = new TextBlock
        {
            Text = "⏎", FontFamily = new FontFamily("Consolas"), FontSize = 13,
            Foreground = new SolidColorBrush(accent),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        sendBorder.MouseLeftButtonDown += (s, e) =>
        {
            var txt = inputBox.Text.Trim();
            if (!string.IsNullOrEmpty(txt)) { inputBox.Clear(); _ = SendAgentMessage(ws, txt); }
            e.Handled = true;
        };
        Grid.SetColumn(sendBorder, 1);

        inputGrid.Children.Add(inputBox);
        inputGrid.Children.Add(sendBorder);
        inputBorder.Child = inputGrid;
        content.Children.Add(inputBorder);

        // Workspace status bar — shows path, click to open in Explorer
        var workspacePath = _config.ResolvedWorkspaceDir;
        var wsBar = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x01, 0x08, 0x0d)),
            Cursor = Cursors.Hand,
        };
        wsBar.Child = new TextBlock
        {
            Text = $"  📁 {workspacePath}",
            FontFamily = new FontFamily("Consolas"), FontSize = 9,
            Foreground = new SolidColorBrush(Color.FromRgb(0x0e, 0x74, 0x90)),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        wsBar.MouseLeftButtonDown += (s, e) =>
        {
            Directory.CreateDirectory(workspacePath);
            Process.Start(new ProcessStartInfo("explorer.exe", workspacePath) { UseShellExecute = true });
            e.Handled = true;
        };
        Grid.SetRow(wsBar, 2);
        content.Children.Add(wsBar);

        root.Children.Add(content);
        frame.Child = root;

        Canvas.SetLeft(frame, left); Canvas.SetTop(frame, top);
        DesktopCanvas.Children.Add(frame);

        var taskBtn = MakeTaskBtn(def, () => ShowWin(def.Id));
        TaskbarItems.Children.Add(taskBtn);
        ws.TaskBtn = taskBtn;
        ws.Frame = frame;
        ws.ChatList = chatList;
        ws.Scroll = scroll;
        ws.Input = inputBox;
        _wins[def.Id] = ws;

        ws.Items.Add(new DisplayItem { Role = "agent",
            Text = $"[AGENT.EXE] NAVI online // {DateTime.Now:yyyy-MM-dd HH:mm}" });
    }

    async Task SendAgentMessage(WinState ws, string text)
    {
        ws.Items.Add(new DisplayItem { Role = "user", Text = text });
        ws.History.Add(new HistoryMessage("user", text));
        ScrollBottom(ws);
        ws.Cts?.Cancel();
        ws.Cts = new CancellationTokenSource();
        await RunAgentAsync(ws, ws.Cts.Token);
    }

    async Task RunAgentAsync(WinState ws, CancellationToken ct)
    {
        var runner = new AgentRunner(_config);
        DisplayItem? streamItem = null;

        await foreach (var ev in runner.RunAsync(ws.History, ct))
        {
            Dispatcher.Invoke(() =>
            {
                switch (ev.Kind)
                {
                    case AgentEventKind.Stream:
                        if (streamItem == null)
                        {
                            streamItem = new DisplayItem { Role = "agent", Text = "" };
                            ws.Items.Add(streamItem);
                        }
                        streamItem.Text += ev.Text;
                        ScrollBottom(ws);
                        break;

                    case AgentEventKind.ToolCall:
                        streamItem = null;
                        ws.Items.Add(new DisplayItem
                        {
                            Role = "tool-call",
                            Text = $"⚡ {ev.ToolName} → {ev.Text[..Math.Min(ev.Text.Length, 200)]}",
                        });
                        ScrollBottom(ws);
                        break;

                    case AgentEventKind.ToolOutput:
                        ws.Items.Add(new DisplayItem
                        {
                            Role = "tool-out",
                            Text = $"▶ {ev.Text[..Math.Min(ev.Text.Length, 800)]}",
                        });
                        ScrollBottom(ws);
                        break;

                    case AgentEventKind.ToolError:
                        ws.Items.Add(new DisplayItem
                        {
                            Role = "tool-err",
                            Text = $"✗ {ev.Text}",
                        });
                        ScrollBottom(ws);
                        break;

                    case AgentEventKind.Done:
                        streamItem = null;
                        break;
                }
            });
        }
    }

    // ── ComfyUI window ───────────────────────────────────────────────────────

    void MakeComfyWin(AppDef def)
    {
        var ws = new WinState { Id = def.Id, ProviderId = "comfy" };
        var accent = ParseColor(def.Hex);

        var frame = new Border
        {
            Width = 480, Height = 400,
            Background = new SolidColorBrush(Color.FromRgb(0x07, 0x00, 0x14)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x5a, 0x09, 0x28)),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(22) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Title bar
        var titleBar = new Border { Cursor = Cursors.SizeAll, Tag = ws };
        titleBar.Background = new LinearGradientBrush(
            Color.FromRgb(0x9d, 0x17, 0x4d), Color.FromRgb(0x5a, 0x09, 0x28), 0.0);
        Grid.SetRow(titleBar, 0);

        var tbg = new Grid();
        tbg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tbg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tbg.Children.Add(new TextBlock
        {
            Text = $"  {def.Icon}  {def.Title} — image generator",
            FontFamily = new FontFamily("Consolas"), FontSize = 10, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xfd, 0xe6, 0xef)),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var closeBtns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 2, 0) };
        Grid.SetColumn(closeBtns, 1);
        closeBtns.Children.Add(MakeWinBtn("×", ParseColor("#f472b6"), () => HideWin(def.Id)));
        tbg.Children.Add(closeBtns);
        titleBar.Child = tbg;
        titleBar.MouseLeftButtonDown += TitleBar_Down;
        root.Children.Add(titleBar);

        // Body
        var body = new Grid { Margin = new Thickness(12) };
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
        Grid.SetRow(body, 1);

        // Image display area
        var imgBorder = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x5a, 0x09, 0x28)),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(Color.FromRgb(0x03, 0x00, 0x08)),
        };
        var imgDisplay = new Image { Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(imgDisplay, BitmapScalingMode.HighQuality);
        var statusTb = new TextBlock
        {
            Text = "awaiting prompt...",
            FontFamily = new FontFamily("Consolas"), FontSize = 10,
            Foreground = new SolidColorBrush(Color.FromRgb(0x6d, 0x28, 0x5a)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment   = VerticalAlignment.Center,
        };
        var imgGrid = new Grid();
        imgGrid.Children.Add(statusTb);
        imgGrid.Children.Add(imgDisplay);
        imgBorder.Child = imgGrid;
        Grid.SetRow(imgBorder, 0);
        body.Children.Add(imgBorder);

        // Prompt input
        var promptBox = new TextBox
        {
            Background = new SolidColorBrush(Color.FromRgb(0x05, 0x00, 0x10)),
            Foreground = new SolidColorBrush(Color.FromRgb(0xc4, 0xb5, 0xfd)),
            CaretBrush = new SolidColorBrush(accent),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x5a, 0x09, 0x28)),
            BorderThickness = new Thickness(1),
            FontFamily = new FontFamily("Consolas"), FontSize = 11,
            Padding = new Thickness(8, 0, 0, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        Grid.SetRow(promptBox, 1);
        body.Children.Add(promptBox);

        // Generate button
        var genBtn = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x9d, 0x17, 0x4d)),
            Margin = new Thickness(0, 4, 0, 0), Cursor = Cursors.Hand,
        };
        genBtn.Child = new TextBlock
        {
            Text = "⊛  GENERATE", FontFamily = new FontFamily("Consolas"),
            FontSize = 11, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xfd, 0xe6, 0xef)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment   = VerticalAlignment.Center,
        };
        genBtn.MouseLeftButtonDown += async (s, e) =>
        {
            var prompt = promptBox.Text.Trim();
            if (string.IsNullOrEmpty(prompt)) return;
            if (!_comfy.IsConfigured) { statusTb.Text = "comfyui not configured"; return; }
            statusTb.Text = "generating...";
            imgDisplay.Source = null;
            SetNoise(true);
            ws.Cts = new CancellationTokenSource();
            try
            {
                var bmp = await _comfy.GenerateAsync(prompt, ws.Cts.Token);
                imgDisplay.Source = bmp;
                statusTb.Text = "";
            }
            catch (OperationCanceledException) { statusTb.Text = "cancelled"; }
            catch (Exception ex) { statusTb.Text = $"error: {ex.Message}"; }
            finally { SetNoise(false); ws.Cts = null; }
        };
        Grid.SetRow(genBtn, 2);
        body.Children.Add(genBtn);

        root.Children.Add(body);
        frame.Child = root;

        Canvas.SetLeft(frame, 160);
        Canvas.SetTop(frame, 50);
        DesktopCanvas.Children.Add(frame);

        var taskBtn = MakeTaskBtn(def, () => ShowWin(def.Id));
        TaskbarItems.Children.Add(taskBtn);
        ws.TaskBtn = taskBtn;
        ws.Frame = frame;
        _wins[def.Id] = ws;
    }

    // ── Window helpers ───────────────────────────────────────────────────────

    static Border MakeWinBtn(string label, Color accent, Action onClick)
    {
        var btn = new Border
        {
            Width = 16, Height = 14, Margin = new Thickness(1, 0, 0, 0),
            Background = new SolidColorBrush(Color.FromRgb(0x1a, 0x0a, 0x35)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x80, accent.R, accent.G, accent.B)),
            BorderThickness = new Thickness(1), Cursor = Cursors.Hand,
        };
        btn.Child = new TextBlock
        {
            Text = label, FontFamily = new FontFamily("Consolas"), FontSize = 11,
            Foreground = new SolidColorBrush(accent),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment   = VerticalAlignment.Center,
        };
        btn.MouseLeftButtonDown += (s, e) => { onClick(); e.Handled = true; };
        return btn;
    }

    static Border MakeTaskBtn(AppDef def, Action onClick)
    {
        var accent = ParseColor(def.Hex);
        var btn = new Border
        {
            MinWidth = 90, Height = 20, Margin = new Thickness(1, 0, 1, 0),
            Background = new SolidColorBrush(Color.FromRgb(0x1a, 0x09, 0x38)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0xa0, accent.R, accent.G, accent.B)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(2),
            Padding = new Thickness(6, 0, 6, 0), Cursor = Cursors.Hand,
        };
        btn.Child = new TextBlock
        {
            Text = $"{def.Icon} {def.Title}",
            FontFamily = new FontFamily("Consolas"), FontSize = 9,
            Foreground = new SolidColorBrush(Color.FromRgb(0xc4, 0xb5, 0xfd)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        btn.MouseLeftButtonDown += (s, e) => { onClick(); e.Handled = true; };
        return btn;
    }

    void ShowWin(string id)
    {
        if (!_wins.TryGetValue(id, out var ws)) return;
        ws.Frame.Visibility = Visibility.Visible;
        ws.Hidden = false;
        BringFront(ws);
        ws.Input?.Focus();
        UpdateProviderLabel(id);
        HighlightTaskBtn(ws, true);
    }

    void HideWin(string id)
    {
        if (!_wins.TryGetValue(id, out var ws)) return;
        ws.Frame.Visibility = Visibility.Collapsed;
        ws.Hidden = true;
        HighlightTaskBtn(ws, false);
    }

    void BringFront(WinState ws) => Panel.SetZIndex(ws.Frame, ++_zTop);

    void HighlightTaskBtn(WinState ws, bool on)
    {
        if (ws.TaskBtn == null) return;
        ws.TaskBtn.Background = on
            ? new SolidColorBrush(Color.FromRgb(0x2d, 0x14, 0x58))
            : new SolidColorBrush(Color.FromRgb(0x1a, 0x09, 0x38));
    }

    void UpdateProviderLabel(string appId)
    {
        var def = Defs.FirstOrDefault(d => d.Id == appId);
        if (def != null) ActiveProviderText.Text = def.Id.ToUpper();
    }

    // ── Chat ─────────────────────────────────────────────────────────────────

    async Task ChatAsync(WinState ws, string text)
    {
        if (text.StartsWith('/'))
        {
            RunCommand(ws, text);
            return;
        }

        if (!_providers.TryGetValue(ws.ProviderId, out var provider)) return;

        var pending = ws.PendingImage;
        ws.PendingImage = null;
        ws.History.Add(new HistoryMessage("user", text, pending?.B64, pending?.Mime));
        ws.Items.Add(new DisplayItem { Role = "user", Text = text });

        var reply = new DisplayItem { Role = "assistant", Text = "" };
        ws.Items.Add(reply);
        ScrollBottom(ws);

        ws.Cts = new CancellationTokenSource();
        ws.Input!.IsEnabled = false;
        SetNoise(true);

        try
        {
            await provider.StreamAsync(ws.History, _config.SystemPrompt,
                chunk => Dispatcher.InvokeAsync(() => { reply.Text += chunk; ScrollBottom(ws); }),
                ws.Cts.Token);
            ws.History.Add(new HistoryMessage("assistant", reply.Text));
            HistoryStore.Save(ws.Id, ws.History);
            SoundEngine.PlayNotify();
        }
        catch (OperationCanceledException) { reply.Text += " [cancelled]"; }
        catch (Exception ex) { ws.Items.Add(new DisplayItem { Role = "error", Text = ex.Message }); }
        finally
        {
            SetNoise(false);
            ws.Input.IsEnabled = true;
            ws.Input.Focus();
            ws.Cts = null;
        }
    }

    void RunCommand(WinState ws, string raw)
    {
        var parts = raw[1..].Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        var cmd   = parts[0].ToLowerInvariant();
        var arg   = parts.Length > 1 ? parts[1] : "";
        switch (cmd)
        {
            case "clear":
                ws.Items.Clear();
                ws.History.Clear();
                ws.Items.Add(new DisplayItem { Role = "system", Text = "history cleared" });
                break;
            case "help":
                ws.Items.Add(new DisplayItem { Role = "system",
                    Text = "/clear  /model [name[:model]]  /imagine <prompt>  /remember <text>  /recall  /forget  Esc=cancel  Ctrl+V=paste image" });
                break;
            case "model":
                if (string.IsNullOrEmpty(arg)) { ws.Items.Add(new DisplayItem { Role = "system", Text = ws.ProviderId }); break; }
                var sp = arg.Split(':', 2);
                if (_providers.TryGetValue(sp[0], out var p))
                {
                    ws.ProviderId = sp[0];
                    if (sp.Length > 1) p.Model = sp[1];
                    ws.Items.Add(new DisplayItem { Role = "system", Text = $"→ {p.Name} · {p.Model}" });
                }
                else ws.Items.Add(new DisplayItem { Role = "error", Text = $"unknown: {sp[0]}" });
                break;
            case "imagine":
                if (!_comfy.IsConfigured) { ws.Items.Add(new DisplayItem { Role = "error", Text = "comfyui checkpoint not set" }); break; }
                if (!string.IsNullOrEmpty(arg)) _ = ImagineAsync(ws, arg);
                break;
            case "remember":
                if (!string.IsNullOrEmpty(arg))
                {
                    var memPath = GetMemoryPath();
                    Directory.CreateDirectory(Path.GetDirectoryName(memPath)!);
                    File.AppendAllText(memPath, $"\n[{DateTime.Now:yyyy-MM-dd HH:mm}] {arg}");
                    ws.Items.Add(new DisplayItem { Role = "system", Text = $"remembered: {arg}" });
                }
                break;
            case "recall":
            case "mem":
            {
                var mp = GetMemoryPath();
                if (!File.Exists(mp)) { ws.Items.Add(new DisplayItem { Role = "system", Text = "no memory yet. use /remember <text>" }); break; }
                var memText = File.ReadAllText(mp);
                ws.History.Add(new HistoryMessage("user", $"[WIRED MEMORY DUMP]\n{memText}\n[END MEMORY]"));
                ws.Items.Add(new DisplayItem { Role = "system", Text = $"memory injected ({memText.Length} chars)" });
                break;
            }
            case "forget":
            {
                var mp = GetMemoryPath();
                if (File.Exists(mp)) File.Delete(mp);
                ws.Items.Add(new DisplayItem { Role = "system", Text = "shared memory cleared" });
                break;
            }
            default:
                ws.Items.Add(new DisplayItem { Role = "error", Text = $"unknown: /{cmd}" });
                break;
        }
    }

    async Task ImagineAsync(WinState ws, string prompt)
    {
        ws.Items.Add(new DisplayItem { Role = "system", Text = $"generating: {prompt}" });
        ws.Cts = new CancellationTokenSource();
        SetNoise(true);
        try
        {
            var bmp = await _comfy.GenerateAsync(prompt, ws.Cts.Token);
            ws.Items.Add(bmp != null
                ? new DisplayItem { Role = "image", Image = bmp, Text = prompt }
                : new DisplayItem { Role = "error", Text = "generation failed" });
        }
        catch (OperationCanceledException) { ws.Items.Add(new DisplayItem { Role = "system", Text = "cancelled" }); }
        catch (Exception ex) { ws.Items.Add(new DisplayItem { Role = "error", Text = ex.Message }); }
        finally { SetNoise(false); ws.Cts = null; ScrollBottom(ws); }
    }

    // ── Drag (app windows inside Canvas) ────────────────────────────────────

    void TitleBar_Down(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        var ws = (WinState)((FrameworkElement)sender).Tag;
        _drag = ws;
        _dragStart  = e.GetPosition(DesktopCanvas);
        _dragWinPos = new Point(Canvas.GetLeft(ws.Frame), Canvas.GetTop(ws.Frame));
        DesktopCanvas.CaptureMouse();
        BringFront(ws);
        UpdateProviderLabel(ws.Id);
        HighlightTaskBtn(ws, true);
        e.Handled = true;
    }

    void Desktop_MouseMove(object sender, MouseEventArgs e)
    {
        ResetIdle();
        if (_drag == null || e.LeftButton != MouseButtonState.Pressed) { _drag = null; return; }
        var pos = e.GetPosition(DesktopCanvas);
        Canvas.SetLeft(_drag.Frame, _dragWinPos.X + pos.X - _dragStart.X);
        Canvas.SetTop (_drag.Frame, _dragWinPos.Y + pos.Y - _dragStart.Y);
    }

    void Desktop_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _drag = null;
        DesktopCanvas.ReleaseMouseCapture();
    }

    // ── Monitor window drag ──────────────────────────────────────────────────

    void MonitorOuter_MouseDown(object sender, MouseButtonEventArgs e)
    {
        // Only drag if click originated outside the screen area
        if (e.OriginalSource is DependencyObject src && ScreenBorder.IsAncestorOf(src)) return;
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    // ── Taskbar BOOT button ──────────────────────────────────────────────────

    void BootBtn_Click(object sender, MouseButtonEventArgs e)
    {
        // Show all hidden windows
        foreach (var (id, ws) in _wins)
            if (ws.Hidden) ShowWin(id);
    }

    // ── Noise animation ──────────────────────────────────────────────────────

    void SetNoise(bool add)
    {
        _activeStreams = Math.Max(0, _activeStreams + (add ? 1 : -1));
        if (_activeStreams > 0)
        {
            _noiseTick.Start();
            NoiseOverlay.Opacity = 0.10;
        }
        else
        {
            _noiseTick.Stop();
            NoiseOverlay.Opacity = 0;
            NoiseOverlay.Source  = null;
            _noiseBmp = null;
        }
    }

    void RefreshNoise()
    {
        var w = (int)Math.Max(ScreenBorder.ActualWidth,  60);
        var h = (int)Math.Max(ScreenBorder.ActualHeight, 40);
        if (_noiseBmp == null || _noiseBmp.PixelWidth != w || _noiseBmp.PixelHeight != h)
            _noiseBmp = StaticNoise.CreateFrame(w, h);
        else
            StaticNoise.RefillFrame(_noiseBmp);
        NoiseOverlay.Source = _noiseBmp;
    }

    // ── Boot sequence ────────────────────────────────────────────────────────

    async Task RunBootAsync()
    {
        BootOverlay.Visibility = Visibility.Visible;
        SoundEngine.PlayStartup();

        // CRT warmup flicker
        for (int i = 0; i < 10; i++)
        {
            BootOverlay.Opacity = i % 2 == 0 ? 0.05 : 1;
            await Task.Delay(55);
        }
        BootOverlay.Opacity = 1;
        await Task.Delay(200);

        string[] lines =
        [
            "NAVI OS v1.0  (c) 1999 TACHIBANA LABS",
            "",
            "checking memory ... 640K OK",
            "WIRED.SYS ............. OK",
            "NET.SYS ............... OK",
            "DISPLAY.DRV ........... OK",
            "",
            "connecting to THE WIRED...",
            "  > establishing protocol layer",
            "  > handshake: 56.6K",
            "  > authentication: PASS",
            "  > identity: confirmed",
            "",
            "ACCESS GRANTED",
            "",
            "welcome to the wired.",
        ];

        foreach (var line in lines)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                bool highlight = line.Contains("GRANTED") || line.Contains("welcome");
                var tb = new TextBlock
                {
                    Text       = line,
                    FontFamily = new FontFamily("Consolas"),
                    FontSize   = 10.5,
                    Foreground = new SolidColorBrush(highlight
                        ? Color.FromRgb(0xc7, 0x7d, 0xff)
                        : Color.FromRgb(0x00, 0xdd, 0x60)),
                };
                if (highlight)
                    tb.Effect = new DropShadowEffect { Color = Color.FromRgb(0xc7, 0x7d, 0xff), BlurRadius = 8, ShadowDepth = 0, Opacity = 0.8 };
                BootLines.Children.Add(tb);
                BootScroll.ScrollToEnd();
            });
            await Task.Delay(line.Contains("establishing") || line.Contains("handshake") ? 220 : 70);
        }

        await Task.Delay(700);

        for (double op = 1.0; op >= 0; op -= 0.06)
        {
            await Dispatcher.InvokeAsync(() => BootOverlay.Opacity = op);
            await Task.Delay(16);
        }
        await Dispatcher.InvokeAsync(() => BootOverlay.Visibility = Visibility.Collapsed);
        _idleTick.Start();
    }

    // ── Screensaver ──────────────────────────────────────────────────────────

    void StartScreensaver()
    {
        if (_ssaverActive) return;
        _ssaverActive = true;
        _idleTick.Stop();
        SsaverOverlay.Children.Clear();
        _ssSymbols.Clear();
        var rng = new Random();
        double w = Math.Max(ScreenBorder.ActualWidth, 100);
        double h = Math.Max(ScreenBorder.ActualHeight - 26, 100);
        for (int i = 0; i < 30; i++)
        {
            Color col = (i % 3) switch
            {
                0 => Color.FromRgb(0xc7, 0x7d, 0xff),
                1 => Color.FromRgb(0x5b, 0x21, 0xb6),
                _ => Color.FromRgb(0x40, 0x0a, 0x80),
            };
            var sym = new SsSymbol
            {
                X  = rng.NextDouble() * w,
                Y  = rng.NextDouble() * h,
                Vx = (rng.NextDouble() - 0.5) * 0.9,
                Vy = (rng.NextDouble() - 0.5) * 0.9,
                Tb = new TextBlock
                {
                    Text       = SsaverGlyphs[rng.Next(SsaverGlyphs.Length)],
                    FontFamily = new FontFamily("Consolas"),
                    FontSize   = rng.Next(9, 20),
                    Foreground = new SolidColorBrush(col),
                    Opacity    = 0.25 + rng.NextDouble() * 0.65,
                },
            };
            Canvas.SetLeft(sym.Tb, sym.X);
            Canvas.SetTop(sym.Tb, sym.Y);
            SsaverOverlay.Children.Add(sym.Tb);
            _ssSymbols.Add(sym);
        }
        SsaverOverlay.Visibility = Visibility.Visible;
        _ssaverTick.Start();
    }

    void StopScreensaver()
    {
        if (!_ssaverActive) return;
        _ssaverActive = false;
        _ssaverTick.Stop();
        SsaverOverlay.Visibility = Visibility.Collapsed;
        _idleTick.Start();
    }

    void SsaverTick(object? _, EventArgs __)
    {
        double w = SsaverOverlay.ActualWidth;
        double h = SsaverOverlay.ActualHeight;
        foreach (var sym in _ssSymbols)
        {
            sym.X += sym.Vx; sym.Y += sym.Vy;
            if (sym.X < 0) sym.X = w; else if (sym.X > w) sym.X = 0;
            if (sym.Y < 0) sym.Y = h; else if (sym.Y > h) sym.Y = 0;
            Canvas.SetLeft(sym.Tb, sym.X);
            Canvas.SetTop(sym.Tb, sym.Y);
        }
    }

    void ResetIdle()
    {
        if (_ssaverActive) { StopScreensaver(); return; }
        _idleTick.Stop();
        _idleTick.Start();
    }

    // ── Shared memory path ───────────────────────────────────────────────────

    string GetMemoryPath()
    {
        var root = string.IsNullOrEmpty(_config.SharedMemoryPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "wiredterm", "memory")
            : Environment.ExpandEnvironmentVariables(_config.SharedMemoryPath);
        return Path.Combine(root, "shared_memory.md");
    }

    // ── Utilities ────────────────────────────────────────────────────────────

    static void ScrollBottom(WinState ws) =>
        ws.Scroll?.Dispatcher.InvokeAsync(() => ws.Scroll.ScrollToEnd(), DispatcherPriority.Background);

    static Color ParseColor(string hex) => (Color)ColorConverter.ConvertFromString(hex);
}
