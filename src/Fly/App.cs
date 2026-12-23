using System.Diagnostics;
using System.Media;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows.Forms;

namespace Fly;

/// <summary>Connects the engine, the clipboard and the UI. Everything here runs on the UI thread.</summary>
internal sealed class App : ApplicationContext, IHost
{
    private readonly Store _store;
    private readonly AppConfig _config;
    private readonly TransferNode _node;
    private readonly ClipboardFileSync _clip;
    private readonly TrayIcon _tray;
    private readonly OverlayWindow _overlay;
    private readonly SynchronizationContext _ui;
    private readonly CancellationTokenSource _stop = new();
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 1000 };
    private readonly string _profile;
    private readonly Dictionary<Guid, CancellationTokenSource> _sends = [];
    private readonly Dictionary<Guid, (TransferStatus Status, long Since)> _active = [];
    private MainWindow? _window; // made when first opened: WPF is not even loaded before that
    private readonly AppUpdate? _update;
    private readonly Uri? _testFeed;
    private int _copiesAtReceive;

    public App(string profile, bool background, Uri? testFeed = null)
    {
        SynchronizationContext.SetSynchronizationContext(_ui = new WindowsFormsSynchronizationContext());
        (_profile, _testFeed) = (profile, testFeed);
        var suffix = profile == "default" ? "" : "-" + profile;
        _store = new Store(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Fly" + suffix));
        _store.ImportFrom(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FlickFile" + suffix));
        _config = _store.LoadConfig();
        Directory.CreateDirectory(_config.ReceiveFolder);
        var staging = new StagingManager(Path.Combine(Path.GetTempPath(), "Fly" + suffix, "clipboard"));
        _node = new TransferNode(_config, _store, new CredentialStore(profile), Environment.MachineName + suffix, staging.Root);
        Model = new MainViewModel(_config, this, _node.Me.Name);

        _tray = new TrayIcon(() => { Prepare(); _window!.Toggle(); });
        _overlay = new OverlayWindow(_config);
        _overlay.FilesDropped += Send;
        _overlay.Clicked += OpenWindow;
        _overlay.HideRequested += () => Model.ShowOverlay = false;
        _clip = new ClipboardFileSync(_config, _node, staging, _store.TakeHeld());
        _clip.Failed += m => _tray.Notify("Couldn't share the copied files", m, OpenWindow);
        _clip.PendingChanged += () => Model.SetPending(_clip.Pending);
        _clip.AskToSend += b => _tray.Notify($"Send {Format.Bytes(b.Offer.TotalBytes)} to {_node.Peer?.MachineName}?", $"You copied {b.Title}. Click to send it.", _clip.SendPending);
        _clip.Arrived += OnClipboardArrived;
        _tray.Menu.Opening += (_, _) => BuildMenu();
        BuildMenu(); // an empty menu would refuse to open

        _node.AllowPairing = () => _node.Peer is null;
        _node.ConfirmPairing = p => OnUi(() => { Prepare(); _window!.Open(false); return Model.ShowCode(p); }).Unwrap();
        _node.PeerChanged += () => Post(Refresh);
        _node.Progress += s => Post(() => OnProgress(s));
        _node.Finished += s => Post(() => { _active.Remove(s.Id); Forget(s.Id); Refresh(); });
        _node.Received += b => Post(() => OnReceived(b));
        _node.ReceiveFailed += (t, m) => Post(() => _tray.Notify($"Couldn't receive {t}", m, OpenWindow));
        _node.ClipboardCleared += () => Post(_clip.OnCleared);
        _store.HistoryChanged += () => Post(() => Model.SetHistory(_store.LoadHistory()));
        _refresh.Tick += (_, _) => { if (_window?.IsVisible == true && _node.Peer is null) FindPeers(); ShowOverlay(); _update?.Tick(); };
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnWindowsSettings;
        if (AppUpdate.Create(profile, testFeed) is { } updater)
            _update = new AppUpdate(updater, Model, () => _active.Count > 0 || _sends.Count > 0 || Model.Code is not null || Model.Connecting || _clip.Pending is not null,
                () => _window?.IsVisible == true, asked => StartAgain(asked), testFeed is not null);
        _refresh.Start();
        _node.Start();
        Model.SetHistory(_store.LoadHistory());
        Model.Problem = _node.ListenProblem ?? _node.Discovery.Problem;
        if (_profile == "default") // test copies leave the system alone
        {
            Model.AskFirewall = !string.Equals(_config.FirewallAskedFor, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
            ApplyAutoStart();
        }
        ApplyLook();
        Refresh();
        _ = Task.Run(() => ReceiveBatch.CleanStale(_config.ReceiveFolder, TimeSpan.FromDays(7)));
        if (!background) _ui.Post(_ => OpenWindow(), null);
    }

    public MainViewModel Model { get; }

    /// <summary>For other threads: a second start of the program asks the first one to come forward.</summary>
    public void PostOpen() => Post(OpenWindow);

    private void Post(Action a) => _ui.Post(_ => { if (!_stop.IsCancellationRequested) a(); }, null);

    private Task<T> OnUi<T>(Func<T> f)
    {
        var t = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.Post(_ => { try { t.SetResult(f()); } catch (Exception e) { t.SetException(e); } }, null);
        return t.Task;
    }

    // ---- window, tray, drop area ----

    private void OpenWindow() { Prepare(); _window!.Open(true); }
    public void HideWindow() => _window?.HidePanel();
    private void OnWindowsSettings(object? s, Microsoft.Win32.UserPreferenceChangedEventArgs e) => Post(ApplyLook);

    private void Prepare()
    {
        if (_window is null)
        {
            Model.MyAddress = LocalAddress(_node.Me.Port);
            Model.Monitors = [.. Screen.AllScreens.Select((s, i) => s.Primary ? $"{i + 1} (main)" : $"{i + 1}")];
            _window = new MainWindow(Model, this);
        }
        FindPeers();
    }

    private void FindPeers() => Model.SetFound(_node.Discovery.Peers);

    /// <summary>The address of the adapter with a gateway, since that is the one the other computer can most likely use.</summary>
    private static string LocalAddress(int port)
    {
        var all = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet)
            .Select(n => n.GetIPProperties())
            .SelectMany(p => p.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => (a.Address, Gateway: p.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any)))))
            .OrderByDescending(x => x.Gateway).ThenByDescending(x => x.Address.ToString().StartsWith("192.168.")).Select(x => x.Address.ToString()).ToList();
        return all.Count == 0 ? "no network" : port == 52526 ? all[0] : $"{all[0]}:{port}";
    }

    private void BuildMenu()
    {
        var m = _tray.Menu.Items;
        m.Clear();
        m.Add(new ToolStripMenuItem(StatusText()) { Enabled = false });
        m.Add(new ToolStripSeparator());
        Item("Open Fly", OpenWindow);
        if (_node.Peer is not null) { Item("Send files…", PickFiles, _node.Online); Item("Send folder…", PickFolder, _node.Online); }
        Item("Open received files", OpenReceiveFolder);
        m.Add(new ToolStripSeparator());
        m.Add(new ToolStripMenuItem("Share copied files", null, (_, _) => Model.ClipboardSync = !Model.ClipboardSync) { Checked = _config.ClipboardSync });
        m.Add(new ToolStripSeparator());
        Item("Quit Fly", ExitThread);
        foreach (ToolStripItem i in m) if (i is ToolStripMenuItem) i.Padding = new Padding(0, 4, 8, 4);

        void Item(string text, Action a, bool enabled = true) => m.Add(new ToolStripMenuItem(text, null, (_, _) => a()) { Enabled = enabled });
    }

    private Link Link => _node.Peer is null ? Link.Unpaired : _node.Online ? Link.Connected : Link.Offline;
    private string StatusText() => Link switch
    {
        Link.Connected => $"Connected to {_node.Peer!.MachineName}",
        Link.Offline => $"{_node.Peer!.MachineName} isn't in reach",
        _ => "Not paired yet",
    };

    private void Refresh()
    {
        Model.SetLink(Link, _node.Peer?.MachineName ?? "");
        TransferStatus? s = _active.Count == 0 ? null : _active.Values.MaxBy(x => x.Status.Total).Status;
        _tray.Set(s is not null ? TrayState.Busy : Link == Link.Connected ? TrayState.Connected : TrayState.NoPeer, s?.Percent ?? 0,
            $"{Model.Version}\n" + (s is null ? StatusText() : $"{(s.Sending ? "Sending" : "Receiving")} {s.Title}, {s.Percent}%"));
        _overlay.SetPeer(Link, _node.Peer?.MachineName ?? "");
        _overlay.SetStatus(s);
        ShowOverlay();
    }

    private void ShowOverlay()
    {
        bool show = _config.ShowOverlay && Link != Link.Unpaired && !OverlayWindow.FullScreenApp();
        if (_overlay.Visible != show) _overlay.Visible = show;
    }

    private void ApplyLook()
    {
        _tray.UseTheme();
        _overlay.UseTheme();
        _window?.ApplyTheme();
    }

    // ---- transfers ----

    private void OnProgress(TransferStatus s)
    {
        if (!_active.TryGetValue(s.Id, out var known))
        {
            known = (s, Environment.TickCount64);
            if (s is { Sending: false, Kind: BatchKind.Clipboard }) _copiesAtReceive = _clip.LocalCopies;
        }
        _active[s.Id] = known = (s, known.Since);
        var item = Model.Transfers.FirstOrDefault(t => t.Id == s.Id);
        // Small copies are done before anyone could read a card, so they don't flash one.
        if (item is null && (s.Kind == BatchKind.Files || Environment.TickCount64 - known.Since > 400))
            Model.Transfers.Add(item = new TransferItem(s.Id, s.Sending, s.Title, _node.Peer?.MachineName ?? "", () => Cancel(s.Id)));
        item?.Update(s);
        Refresh();
    }

    private void Forget(Guid id)
    {
        if (Model.Transfers.FirstOrDefault(t => t.Id == id) is { } item) Model.Transfers.Remove(item);
    }

    public void Cancel(Guid id)
    {
        if (_sends.TryGetValue(id, out var cts)) cts.Cancel();
        else if (_active.TryGetValue(id, out var a) && a.Status.Sending) _clip.CancelSending();
        else _node.CancelReceive(id);
    }

    void IHost.Send(IReadOnlyList<string> paths) => Send([.. paths]);

    private async void Send(string[] paths)
    {
        var id = Guid.NewGuid();
        var cts = _sends[id] = new CancellationTokenSource();
        var ct = cts.Token;
        string peer = _node.Peer?.MachineName ?? "";
        Model.Transfers.Add(new TransferItem(id, true, paths.Length == 1 ? Path.GetFileName(paths[0]) : $"{paths.Length} items", peer, () => Cancel(id)));
        bool listed = false;
        try
        {
            var batch = await Task.Run(() => SendBatch.Create(BatchKind.Files, paths, ct, id), ct);
            listed = true;
            if (Model.Transfers.FirstOrDefault(t => t.Id == id) is { } item) item.Detail = "Waiting to start";
            await Task.Run(() => _node.SendAsync(batch, ct), ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            // The engine records failures it saw; this one never reached it.
            if (!listed) _store.AddHistory(new HistoryEntry(DateTime.Now, true, peer, paths.Length == 1 ? Path.GetFileName(paths[0]) : $"{paths.Length} items", 0, e.Message, BatchKind.Files, [.. paths]));
            _tray.Notify("Couldn't send the files", e.Message, OpenWindow);
        }
        finally { _sends.Remove(id); Forget(id); }
    }

    /// <summary>The user is looking at the window, so a notification would only repeat it.</summary>
    private bool Watching => _window is { IsVisible: true, IsActive: true };

    private void OnReceived(ReceivedBatch b)
    {
        if (b.Kind == BatchKind.Clipboard) { _clip.OnReceived(b, _copiesAtReceive); return; }
        if (_config.ArrivalSound) Pop();
        if (!Watching) _tray.Notify($"Received from {b.Peer}", $"{b.Title}. Click to show it.", () => Reveal(b.Paths[0]));
    }

    private void OnClipboardArrived(ReceivedBatch b, bool onClipboard)
    {
        // Small copies arrive silently, like a normal Ctrl+C.
        if (!onClipboard) _tray.Notify("Copied files arrived", $"You copied something else meanwhile. Click to show {b.Title}.", () => Reveal(b.Paths[0]));
        else if (b.Bytes > _config.ClipboardAutoLimitMb * 1024L * 1024) _tray.Notify("Ready to paste", $"{b.Title} from {b.Peer}");
    }

    // ---- what the window asks for ----

    public async void Pair(IPEndPoint address)
    {
        Model.PairError = null;
        Model.Connecting = true;
        try { await Task.Run(() => _node.PairAsync(address, _stop.Token)); Model.Page = 0; }
        catch (Exception e) when (!_stop.IsCancellationRequested) { Model.PairError = e.Message; }
        catch (Exception) { }
        finally { Model.Connecting = false; }
    }

    public void RemovePeer() { _node.RemovePeer(); Refresh(); FindPeers(); }

    public async void AllowFirewall()
    {
        bool ok = await Task.Run(SystemSetup.AddFirewallRule);
        if (ok) SkipFirewall();
        else _tray.Notify("Windows Firewall wasn't changed", "You can allow Fly later, under Network options in Settings.", OpenWindow);
    }

    public void SkipFirewall()
    {
        _config.FirewallAskedFor = Environment.ProcessPath!;
        _store.SaveConfig(_config);
        Model.AskFirewall = false;
    }

    public void SendPending() => _clip.SendPending();
    public void DismissPending() => _clip.DismissPending();
    public void ClearHistory() => _store.ClearHistory();

    public void ConfigChanged()
    {
        _store.SaveConfig(_config);
        if (_profile == "default") ApplyAutoStart();
        ApplyLook();
        _overlay.Place();
        Refresh();
    }

    private void ApplyAutoStart()
    {
        try { SystemSetup.SetAutoStart(_config.StartWithWindows); }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        { _tray.Notify("Couldn't change whether Fly starts with Windows", e.Message); }
    }

    public void Restart() => StartAgain(true);
    public void UpdateNow() => _update?.Press();

    private void StartAgain(bool open)
    {
        if (_clip.Held is { } held) _store.SaveHeld(held);
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--wait --profile {_profile}{(open ? "" : " --background")}{(_testFeed is null ? "" : $" --update-from {_testFeed}")}"))?.Dispose();
        ExitThread();
    }

    public void PickFiles()
    {
        using var d = new OpenFileDialog { Multiselect = true, Title = $"Send to {_node.Peer?.MachineName}", CheckFileExists = true };
        if (Ask(d)) Send(d.FileNames);
    }

    public void PickFolder()
    {
        using var d = new FolderBrowserDialog { Description = $"Send a folder to {_node.Peer?.MachineName}", UseDescriptionForTitle = true, ShowNewFolderButton = false };
        if (Ask(d)) Send([d.SelectedPath]);
    }

    /// <summary>The panel stays open under a file dialog that it started.</summary>
    private bool Ask(CommonDialog d) => (_window is { IsVisible: true } w ? w.During(d.ShowDialog) : d.ShowDialog()) == DialogResult.OK;

    public void PickReceiveFolder()
    {
        using var d = new FolderBrowserDialog { Description = "Save received files to", UseDescriptionForTitle = true, InitialDirectory = _config.ReceiveFolder };
        if (!Ask(d)) return;
        _config.ReceiveFolder = d.SelectedPath;
        _store.SaveConfig(_config);
    }

    public void OpenReceiveFolder()
    {
        Directory.CreateDirectory(_config.ReceiveFolder);
        Process.Start(new ProcessStartInfo(_config.ReceiveFolder) { UseShellExecute = true })?.Dispose();
    }

    public void Reveal(string path)
    {
        if (Path.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"")?.Dispose();
        else _tray.Notify("That file isn't there any more", "It was moved, renamed or deleted.");
    }

    /// <summary>A short falling tone, made here so there is no sound file to ship.</summary>
    private static void Pop()
    {
        const int Rate = 22050, Count = Rate / 12;
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write("RIFF"u8); w.Write(36 + Count * 2); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(Count * 2);
        double phase = 0;
        for (int i = 0; i < Count; i++)
        {
            double t = (double)i / Count;
            phase += 2 * Math.PI * (700 - 350 * t) / Rate;
            w.Write((short)(Math.Sin(phase) * Math.Exp(-5 * t) * 6000));
        }
        ms.Position = 0;
        new SoundPlayer(ms).Play();
    }

    protected override void ExitThreadCore()
    {
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnWindowsSettings;
        _stop.Cancel();
        _refresh.Dispose();
        _update?.Dispose();
        foreach (var c in _sends.Values) c.Cancel();
        _clip.Dispose();
        _node.Dispose();
        _window?.Exit();
        _overlay.Dispose();
        _tray.Dispose();
        base.ExitThreadCore();
    }
}
