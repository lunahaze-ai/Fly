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
    private readonly Dictionary<int, WindowIcon> _icons = []; // by progress in tenths, or -1 without a transfer
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(1) };
    private AppCore _core = null!;
    private Desktop _desktop = null!;
    private TrayIcon _tray = null!;
    private MainWindow? _window;
    private (Link, string, bool, bool) _menuShows;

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
        int key = state == TrayState.Busy ? (transfer?.Percent ?? 0) / 10 : -1;
        if (!_icons.TryGetValue(key, out var icon)) _icons[key] = icon = Draw(key < 0 ? null : key / 10.0);
        if (_tray.Icon != icon) _tray.Icon = icon;
        text = $"{_core.Model.Version}: {text}";
        if (_tray.ToolTipText != text) _tray.ToolTipText = text;
        var shows = (_core.Link, _core.PeerName, _core.Config.ClipboardSync, _core.Config.ShareInput);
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
        var share = new NativeMenuItem("Share the clipboard") { ToggleType = MenuItemToggleType.CheckBox, IsChecked = _core.Config.ClipboardSync };
        share.Click += (_, _) => _core.Model.ClipboardSync = !_core.Model.ClipboardSync;
        m.Add(share);
        if (_core.Link != Link.Unpaired)
        {
            var mouse = new NativeMenuItem("Share mouse and keyboard") { ToggleType = MenuItemToggleType.CheckBox, IsChecked = _core.Config.ShareInput };
            mouse.Click += (_, _) => _core.Model.ShareInput = !_core.Model.ShareInput;
            m.Add(mouse);
        }
        m.Add(new NativeMenuItemSeparator());
        Item("Quit Fly", Quit);

        void Item(string title, Action a, bool enabled = true)
        {
            var i = new NativeMenuItem(title) { IsEnabled = enabled };
            i.Click += (_, _) => a();
            m.Add(i);
        }
    }

    public void ApplyLook() { } // the tray icon is the same in every theme

    /// <summary>The app icon. During a transfer, a line at its lower edge fills up.</summary>
    private static WindowIcon Draw(double? part)
    {
        const int N = 48;
        using var file = Avalonia.Platform.AssetLoader.Open(new Uri("avares://Fly/Assets/fly.png"));
        using var app = Bitmap.DecodeToWidth(file, N, BitmapInterpolationMode.HighQuality);
        using var bmp = new RenderTargetBitmap(new PixelSize(N, N));
        using (var g = bmp.CreateDrawingContext())
        {
            g.DrawImage(app, new Rect(0, 0, N, N));
            if (part is { } p)
            {
                g.FillRectangle(new SolidColorBrush(Color.FromRgb(20, 40, 120)), new Rect(6, 39, 36, 6));
                g.FillRectangle(Brushes.White, new Rect(6, 39, 36 * Math.Max(0.1, p), 6));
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

    public IInputSystem? Input => field ??= LinuxInput.Open(AppCore.SettingsFolder(Program.Profile));
    public void Quit()
    {
        _window?.Exit();
        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }
}
