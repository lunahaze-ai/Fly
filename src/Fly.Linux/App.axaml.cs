using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Fly;

/// <summary>The Linux side of the app: tray icon, panel, dialogs. Runs on the UI thread.</summary>
internal sealed partial class App : Application, IShell
{
    private readonly Dictionary<(TrayState, int, bool), WindowIcon> _icons = [];
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(1) };
    private AppCore _core = null!;
    private Desktop _desktop = null!;
    private TrayIcon _tray = null!;
    private MainWindow? _window;
    private (Link, string, bool) _menuShows;
    private (TrayState State, int Percent) _now;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    internal AppCore Core => _core;
    internal MainWindow? Panel => _window;

    public override void OnFrameworkInitializationCompleted()
    {
        base.OnFrameworkInitializationCompleted();
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime life) Begin(life);
    }

    private void Begin(IClassicDesktopStyleApplicationLifetime life)
    {
        var profile = Program.Profile;
        _desktop = new Desktop(Post);
        _core = new AppCore(this, profile, new FileKeyStore(Path.Combine(AppCore.SettingsFolder(profile), "keys")), new X11Clipboard(), Program.TestFeed);
        _tray = new TrayIcon { ToolTipText = "Fly", Menu = [], IsVisible = true };
        _tray.Clicked += (_, _) => { if (PanelVisible) HidePanel(); else _core.OpenPanel(); };
        TrayIcon.SetIcons(this, [_tray]);
        ActualThemeVariantChanged += (_, _) => ApplyLook();
        _refresh.Tick += (_, _) => _core.Tick();
        _refresh.Start();
        life.Exit += (_, _) => { _refresh.Stop(); _core.Dispose(); _desktop.Dispose(); };
        _core.Start(Program.Background);
        _ = Task.Run(async () =>
        {
            try { while (true) { using var s = await Program.Door!.AcceptAsync(); _core.PostOpen(); } }
            catch (Exception e) when (e is ObjectDisposedException or System.Net.Sockets.SocketException) { }
        });
    }

    public void Post(Action a) => Dispatcher.UIThread.Post(a);

    // ---- panel and tray ----

    private MainWindow Window()
    {
        if (_window is null)
        {
            _window = new MainWindow(_core.Model, _core);
            _window.PropertyChanged += (_, e) => { if (e.Property == Visual.IsVisibleProperty) _core.PanelShown(_window.IsVisible); };
        }
        return _window;
    }

    public bool PanelVisible => _window?.IsVisible == true;
    public bool PanelActive => _window?.IsActive == true;
    public void OpenPanel(bool activate) => Window().Open(activate);
    public void HidePanel() => _window?.HidePanel();

    public void ShowState(TrayState state, TransferStatus? transfer, string text)
    {
        _now = (state, transfer?.Percent ?? 0);
        ApplyLook();
        text = $"{_core.Model.Version}: {text}";
        if (_tray.ToolTipText != text) _tray.ToolTipText = text;
        var shows = (_core.Link, _core.PeerName, _core.Config.ClipboardSync);
        if (shows == _menuShows && _tray.Menu!.Items.Count > 0) return;
        _menuShows = shows;
        var m = _tray.Menu!.Items;
        m.Clear();
        m.Add(new NativeMenuItem(_core.StatusText) { IsEnabled = false });
        m.Add(new NativeMenuItemSeparator());
        Item("Open Fly", _core.OpenPanel);
        if (_core.Link != Link.Unpaired) { Item("Send files…", _core.PickFiles, _core.Link == Link.Connected); Item("Send folder…", _core.PickFolder, _core.Link == Link.Connected); }
        Item("Open received files", _core.OpenReceiveFolder);
        m.Add(new NativeMenuItemSeparator());
        var share = new NativeMenuItem("Share copied files") { ToggleType = MenuItemToggleType.CheckBox, IsChecked = _core.Config.ClipboardSync };
        share.Click += (_, _) => _core.Model.ClipboardSync = !_core.Model.ClipboardSync;
        m.Add(share);
        m.Add(new NativeMenuItemSeparator());
        Item("Quit Fly", Quit);

        void Item(string title, Action a, bool enabled = true)
        {
            var i = new NativeMenuItem(title) { IsEnabled = enabled };
            i.Click += (_, _) => a();
            m.Add(i);
        }
    }

    public void ApplyLook()
    {
        // GNOME's top bar is dark in both themes.
        bool white = ActualThemeVariant == ThemeVariant.Dark || (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "").Contains("GNOME");
        var key = (_now.State, _now.State == TrayState.Busy ? _now.Percent / 10 : 0, white);
        if (!_icons.TryGetValue(key, out var icon)) _icons[key] = icon = Draw(key.State, key.Item2 / 10.0, white ? Colors.White : Color.FromRgb(27, 27, 27));
        if (_tray.Icon != icon) _tray.Icon = icon;
    }

    /// <summary>The same plane as on Windows. Connected: solid. Not connected: its outline. Busy: above a line that fills.</summary>
    private static WindowIcon Draw(TrayState s, double part, Color color)
    {
        const double N = 48, Line = N / 16;
        double k = s == TrayState.Busy ? N * 0.78 : N, x = (N - k) / 2;
        Point P(double a, double b) => new(x + a * k, b * k);
        var ink = new SolidColorBrush(color);
        using var bmp = new RenderTargetBitmap(new PixelSize((int)N, (int)N));
        using (var g = bmp.CreateDrawingContext())
        {
            if (s == TrayState.NoPeer)
                g.DrawGeometry(null, new Pen(ink, Line * 1.15, lineJoin: PenLineJoin.Round), new PolylineGeometry([P(.88, .12), P(.12, .43), P(.42, .58), P(.59, .87), P(.88, .12)], false));
            else // two parts with a gap: the fold
            {
                g.DrawGeometry(ink, null, new PolylineGeometry([P(.95, .06), P(.05, .42), P(.40, .56)], true));
                g.DrawGeometry(ink, null, new PolylineGeometry([P(.95, .06), P(.44, .60), P(.60, .95)], true));
            }
            if (s == TrayState.Busy)
            {
                g.FillRectangle(new SolidColorBrush(color, 0.35), new Rect(0, N - 2 * Line, N, 2 * Line));
                g.FillRectangle(ink, new Rect(0, N - 2 * Line, N * Math.Max(0.08, part), 2 * Line));
            }
        }
        var png = new MemoryStream();
        bmp.Save(png, new PngBitmapEncoderOptions());
        png.Position = 0;
        return new WindowIcon(png);
    }

    // ---- dialogs and system ----

    public void Notify(string title, string text, Action? click = null) => _desktop.Notify(title, text, click);
    public void PlayArrival() => Desktop.Play(AppCore.ArrivalTone());

    public async Task<string[]> AskFiles(string title) =>
        [.. (await Window().During(s => s.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = true }))).Select(f => f.TryGetLocalPath()).OfType<string>()];

    public async Task<string?> AskFolder(string title, string? start) =>
        (await Window().During(async s => await s.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, SuggestedStartLocation = start is null ? null : await s.TryGetFolderFromPathAsync(start) }))).FirstOrDefault()?.TryGetLocalPath();

    public void OpenFolder(string path) => Desktop.OpenFolder(path);
    public void Reveal(string path) => _desktop.Reveal(path);
    public string FirewallName => "The firewall";
    public bool FirewallMatters => Desktop.FirewallIsOn();
    public bool AllowFirewall(AppConfig ports) => Desktop.AllowFirewall(ports.TransferPort, ports.DiscoveryPort);
    public void SetAutoStart(bool on) => Desktop.SetAutoStart(on);

    /// <summary>
    /// Linux has no common way to ask. An update waits for this on Windows; here it installs once the panel is closed and
    /// nothing is being sent. The restart takes about a second, and copied files are kept across it.
    /// </summary>
    public TimeSpan Idle() => TimeSpan.MaxValue;

    public void Quit()
    {
        _window?.Exit();
        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }
}
