using System.Diagnostics;
using System.Media;
using System.Windows.Forms;

namespace Fly;

/// <summary>The Windows side of the app: tray icon, panel, screen-edge line and dialogs. Runs on the UI thread.</summary>
internal sealed class App : ApplicationContext, IShell
{
    private readonly AppCore _core;
    private readonly TrayIcon _tray;
    private readonly OverlayWindow _overlay;
    private readonly SynchronizationContext _ui;
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 1000 };
    public IInputSystem? Input { get; } = new WindowsInput { Pointer = new(new PointerSettings()) };
    /// <summary>Test copies leave the system alone, and an unpublished build can't be copied as one file.</summary>
    public IGuard? Guard { get; }
    public IPointers? Pointers { get; } // the same for all programs, so test copies leave them alone, too
    private MainWindow? _window; // made when first opened: WPF is not even loaded before that

    public App(string profile, bool background, Uri? testFeed = null)
    {
        SynchronizationContext.SetSynchronizationContext(_ui = new WindowsFormsSynchronizationContext());
#pragma warning disable IL3000 // the empty path is the point: it means "single file"
        if (profile == "default" && typeof(App).Assembly.Location.Length == 0) Guard = new GuardClient();
#pragma warning restore IL3000
        if (profile == "default") Pointers = new PointerSet(new SystemPointers());
        _core = new AppCore(this, profile, new CredentialStore(profile), new ClipboardWatcher(), testFeed);
        _tray = new TrayIcon(() => _window?.Press(), () => { _core.Prepare(); Window().Toggle(); });
        _overlay = new OverlayWindow(_core.Config);
        _overlay.FilesDropped += _core.Send;
        _overlay.Clicked += _core.OpenPanel;
        _overlay.HideRequested += () => Model.ShowOverlay = false;
        _tray.Menu.Opening += (_, _) => BuildMenu();
        BuildMenu(); // an empty menu would refuse to open
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSession;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPower;
        _refresh.Tick += (_, _) => { ShowOverlay(); _core.Tick(); };
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnWindowsSettings;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnScreens;
        _refresh.Start();
        _core.Start(background);
    }

    public MainViewModel Model => _core.Model;
    public void PostOpen() => _core.PostOpen();
    public void Post(Action a) => _ui.Post(_ => a(), null);

    // ---- panel, tray, drop area ----

    private MainWindow Window()
    {
        if (_window is null)
        {
            Model.Monitors = [.. Screen.AllScreens.Select((s, i) => s.Primary ? $"{i + 1} (main)" : $"{i + 1}")];
            _window = new MainWindow(Model, _core);
            _window.IsVisibleChanged += (_, _) => _core.PanelShown(_window.IsVisible);
        }
        return _window;
    }

    public bool PanelVisible => _window?.IsVisible == true;
    public bool PanelActive => _window?.IsActive == true;
    public void OpenPanel(bool activate) => Window().Open(activate);
    public void HidePanel() => _window?.HidePanel();
    private void OnWindowsSettings(object? s, Microsoft.Win32.UserPreferenceChangedEventArgs e) => Post(() => { ApplyLook(); Pointers?.Again(); });
    private void OnScreens(object? s, EventArgs e) => Pointers?.Again(); // another scale needs another size

    private void OnSession(object? s, Microsoft.Win32.SessionSwitchEventArgs e) { _core.EndVisits(); Pointers?.Again(); } // locked, or another user
    private void OnPower(object? s, Microsoft.Win32.PowerModeChangedEventArgs e) { if (e.Mode != Microsoft.Win32.PowerModes.StatusChange) _core.EndVisits(); } // sleep

    private void BuildMenu()
    {
        var m = _tray.Menu.Items;
        m.Clear();
        m.Add(new ToolStripMenuItem(_core.StatusText) { Enabled = false });
        m.Add(new ToolStripSeparator());
        Item("Open Fly", _core.OpenPanel);
        Item("Open received files", _core.OpenReceiveFolder);
        m.Add(new ToolStripSeparator());
        m.Add(new ToolStripMenuItem("Share the clipboard", null, (_, _) => Model.ClipboardSync = !Model.ClipboardSync) { Checked = _core.Config.ClipboardSync });
        if (_core.Link != Link.Unpaired) m.Add(new ToolStripMenuItem("Share mouse and keyboard", null, (_, _) => Model.ShareInput = !Model.ShareInput) { Checked = _core.Config.ShareInput });
        m.Add(new ToolStripSeparator());
        Item("Quit Fly", ExitThread);
        foreach (ToolStripItem i in m) if (i is ToolStripMenuItem) i.Padding = new Padding(0, 4, 8, 4);

        void Item(string text, Action a, bool enabled = true) => m.Add(new ToolStripMenuItem(text, null, (_, _) => a()) { Enabled = enabled });
    }

    public void ShowState(TrayState state, TransferStatus? transfer, string text)
    {
        _tray.Set(state, transfer?.Percent ?? 0, $"{Model.Version}\n{text}");
        _overlay.SetPeer(_core.Link, _core.PeerName);
        _overlay.SetStatus(transfer);
        ShowOverlay();
    }

    private void ShowOverlay()
    {
        bool show = _core.Config.ShowOverlay && _core.Link != Link.Unpaired && !OverlayWindow.FullScreenApp();
        if (_overlay.Visible != show) _overlay.Visible = show;
    }

    public void ApplyLook()
    {
        _tray.UseTheme();
        _overlay.UseTheme();
        _overlay.Place();
        _window?.ApplyTheme();
    }

    public void Notify(string title, string text, Action? click = null) => _tray.Notify(title, text, click);
    public void PlayArrival() => new SoundPlayer(new MemoryStream(AppCore.ArrivalTone())).Play();

    // ---- dialogs and system ----

    public Task<string?> AskFolder(string title, string? start)
    {
        using var d = new FolderBrowserDialog { Description = title, UseDescriptionForTitle = true, InitialDirectory = start ?? "", ShowNewFolderButton = start is not null };
        return Task.FromResult(Ask(d) ? d.SelectedPath : null);
    }

    /// <summary>The panel stays open under a file dialog that it started.</summary>
    private bool Ask(CommonDialog d) => (_window is { IsVisible: true } w ? w.During(d.ShowDialog) : d.ShowDialog()) == DialogResult.OK;

    public void OpenFolder(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
    public void Reveal(string path) => Process.Start("explorer.exe", $"/select,\"{path}\"")?.Dispose();
    public string FirewallName => "Windows Firewall";
    public bool FirewallMatters => true;
    public bool AllowFirewall(AppConfig ports) => SystemSetup.AddFirewallRule();
    public void SetAutoStart(bool on) => SystemSetup.SetAutoStart(on);
    public TimeSpan Idle() => SystemSetup.Idle();
    public void LockScreen() => SystemSetup.LockWorkStation();
    public void StayAwake() { if (SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Offline) SystemSetup.StayAwake(); }
    public void Quit() => ExitThread();

    protected override void ExitThreadCore()
    {
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnWindowsSettings;
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSession;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnScreens;
        Pointers?.Dispose();
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPower;
        _refresh.Dispose();
        Guard?.Dispose();
        _core.Dispose();
        _window?.Exit();
        _overlay.Dispose();
        _tray.Dispose();
        base.ExitThreadCore();
    }
}
