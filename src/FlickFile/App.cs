using System.Diagnostics;
using System.Media;

namespace FlickFile;

/// <summary>Connects the engine, the clipboard and the UI. Everything here runs on the UI thread.</summary>
internal sealed class App : ApplicationContext
{
    private readonly Store _store;
    private readonly AppConfig _config;
    private readonly TransferNode _node;
    private readonly ClipboardFileSync _clip;
    private readonly TrayIcon _tray;
    private readonly OverlayWindow _overlay;
    private readonly SynchronizationContext _ui;
    private readonly CancellationTokenSource _stop = new();
    private readonly string _profile;
    private readonly Dictionary<Type, Form> _windows = [];
    private readonly Dictionary<(bool, BatchKind), TransferStatus> _active = [];
    private CancellationTokenSource _cancelSends = new();
    private volatile bool _peersOpen;
    private int _copiesAtReceive;

    public App(string profile)
    {
        SynchronizationContext.SetSynchronizationContext(_ui = new WindowsFormsSynchronizationContext());
        _profile = profile;
        var suffix = profile == "default" ? "" : "-" + profile;
        _store = new Store(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FlickFile" + suffix));
        _config = _store.LoadConfig();
        Directory.CreateDirectory(_config.ReceiveFolder);
        var staging = new StagingManager(Path.Combine(Path.GetTempPath(), "FlickFile" + suffix, "clipboard"));
        _node = new TransferNode(_config, _store, new CredentialStore(profile), Environment.MachineName + suffix, staging.Root);

        _tray = new TrayIcon(OpenReceiveFolder);
        _overlay = new OverlayWindow(_config);
        _overlay.FilesDropped += Send;
        _overlay.HideRequested += () => ShowOverlay(false);
        _clip = new ClipboardFileSync(_config, _node, staging);
        _clip.Failed += m => _tray.Notify("Clipboard sync failed", m, error: true);
        _clip.AskToSend += b => _tray.Notify($"Copied {Format.Bytes(b.Offer.TotalBytes)}", $"Click to send {b.Title} to {_node.Peer?.MachineName}.", _clip.SendPending);
        _clip.Arrived += OnClipboardArrived;
        BuildMenu(); // needs _clip; an empty menu would refuse to open
        _tray.Menu.Opening += (_, _) => BuildMenu();

        _node.AllowPairing = () => _node.Peer is null || _peersOpen;
        _node.ConfirmPairing = p => OnUi(() => { var f = new PairingForm(p); f.Show(); return f.Answer; }).Unwrap();
        _node.PeerChanged += () => Post(Refresh);
        _node.Progress += s => Post(() =>
        {
            if (!s.Sending && s.Kind == BatchKind.Clipboard && !_active.ContainsKey((false, s.Kind))) _copiesAtReceive = _clip.LocalCopies;
            _active[(s.Sending, s.Kind)] = s;
            Refresh();
        });
        _node.Finished += s => Post(() => { _active.Remove((s.Sending, s.Kind)); Refresh(); });
        _node.Received += b => Post(() => OnReceived(b));
        _node.ReceiveFailed += (t, m) => Post(() => _tray.Notify($"Couldn't receive {t}", m, error: true));
        _node.ClipboardCleared += () => Post(_clip.OnCleared);
        _node.Start();
        Refresh();
        if (_config.ShowOverlay) _overlay.Show();
        _ = Task.Run(() => ReceiveBatch.CleanStale(_config.ReceiveFolder, TimeSpan.FromDays(7)));
        _ui.Post(_ => FirstRun(), null);
    }

    private void Post(Action a) => _ui.Post(_ => { if (!_stop.IsCancellationRequested) a(); }, null);

    private Task<T> OnUi<T>(Func<T> f)
    {
        var t = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.Post(_ => { try { t.SetResult(f()); } catch (Exception e) { t.SetException(e); } }, null);
        return t.Task;
    }

    private void FirstRun()
    {
        if (_node.ListenProblem is { } p) _tray.Notify("FlickFile", p, error: true);
        if (_profile != "default") return; // test copies leave the system alone
        ApplyAutoStart();
        if (!string.Equals(_config.FirewallAskedFor, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
        {
            _config.FirewallAskedFor = Environment.ProcessPath!;
            _store.SaveConfig(_config);
            if (MessageBox.Show("Allow the other computer to reach FlickFile?\n\nThis adds a Windows Firewall rule for FlickFile, limited to your local network. Windows will ask for admin approval.",
                    "FlickFile", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes) AddFirewallRule();
        }
        if (_node.Peer is null) Open(() => new PeersForm(_node));
    }

    private void ApplyAutoStart()
    {
        try { SystemSetup.SetAutoStart(_config.StartWithWindows); }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        { _tray.Notify("Couldn't change login start", e.Message, error: true); }
    }

    private async void AddFirewallRule()
    {
        bool ok = await Task.Run(SystemSetup.AddFirewallRule);
        _tray.Notify("FlickFile", ok ? "The firewall rule is in place." : "The firewall rule was not added. Use the tray menu to try again.", error: !ok);
    }

    private void BuildMenu()
    {
        var m = _tray.Menu.Items;
        m.Clear();
        m.Add(new ToolStripMenuItem(PeerText()) { Enabled = false });
        m.Add(new ToolStripSeparator());
        bool paired = _node.Peer is not null;
        Item("Send files...", PickFiles, paired);
        Item("Send folder...", PickFolder, paired);
        if (_clip.PendingText() is { } t) Item(t, _clip.SendPending, true);
        if (_active.Keys.Any(k => k.Item1)) Item("Cancel sending", () => { _cancelSends.Cancel(); _cancelSends = new(); _clip.CancelSending(); }, true);
        Item("Open receive folder", OpenReceiveFolder);
        m.Add(new ToolStripSeparator());
        Item("Peers...", () => Open(() => new PeersForm(_node)));
        Item("History...", () => Open(() => new HistoryForm(_store.LoadHistory())));
        Item("Settings...", () => Open(() => new SettingsForm(_config, OnSettingsSaved)));
        m.Add(new ToolStripMenuItem("Show drop area", null, (_, _) => ShowOverlay(!_config.ShowOverlay)) { Checked = _config.ShowOverlay });
        Item("Add firewall rule...", AddFirewallRule);
        m.Add(new ToolStripSeparator());
        Item("Quit", ExitThread);

        void Item(string text, Action a, bool enabled = true) => m.Add(new ToolStripMenuItem(text, null, (_, _) => a()) { Enabled = enabled });
    }

    private string PeerText() => _node.Peer is not { } p ? "Not paired" : _node.Online ? $"Connected to {p.MachineName}" : $"{p.MachineName} not found";

    private void Refresh()
    {
        TransferStatus? s = _active.Count == 0 ? null : _active.Values.MaxBy(x => x.Total);
        var state = s is not null ? TrayState.Busy : _node.Online ? TrayState.Connected : TrayState.NoPeer;
        _tray.Set(state, s is null ? $"FlickFile: {PeerText()}" : $"{(s.Sending ? "Sending" : "Receiving")} {s.Percent}% ({Format.Bytes(s.BytesPerSecond)}/s)");
        _overlay.SetPeer(PeerText());
        _overlay.SetStatus(s);
    }

    private void Open<T>(Func<T> make) where T : Form
    {
        if (_windows.TryGetValue(typeof(T), out var f) && !f.IsDisposed) { f.Activate(); return; }
        f = _windows[typeof(T)] = make();
        if (f is PeersForm) { _peersOpen = true; f.FormClosed += (_, _) => _peersOpen = false; }
        f.Show();
        f.Activate();
    }

    private void ShowOverlay(bool on)
    {
        _config.ShowOverlay = on;
        _store.SaveConfig(_config);
        _overlay.Visible = on;
    }

    private void OnSettingsSaved(bool portsChanged)
    {
        _store.SaveConfig(_config);
        if (_profile == "default") ApplyAutoStart();
        _overlay.Place();
        _overlay.Visible = _config.ShowOverlay;
        if (portsChanged) _tray.Notify("FlickFile", "Quit and start FlickFile again to use the new ports.");
    }

    private void PickFiles()
    {
        using var d = new OpenFileDialog { Multiselect = true, Title = "Send files", CheckFileExists = true };
        if (d.ShowDialog() == DialogResult.OK) Send(d.FileNames);
    }

    private void PickFolder()
    {
        using var d = new FolderBrowserDialog { Description = "Send folder", UseDescriptionForTitle = true, ShowNewFolderButton = false };
        if (d.ShowDialog() == DialogResult.OK) Send([d.SelectedPath]);
    }

    private async void Send(string[] paths)
    {
        var ct = _cancelSends.Token;
        try
        {
            var batch = await Task.Run(async () =>
            {
                var b = SendBatch.Create(BatchKind.Files, paths, ct);
                await _node.SendAsync(b, ct);
                return b;
            }, ct);
            _tray.Notify("Transfer complete", $"{batch.Title} sent to {_node.Peer?.MachineName}.");
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { _tray.Notify("Transfer failed", e.Message, error: true); }
    }

    private void OnReceived(ReceivedBatch b)
    {
        if (b.Kind == BatchKind.Clipboard) { _clip.OnReceived(b, _copiesAtReceive); return; }
        if (_config.Sounds) Pop();
        _tray.Notify("File received", $"{b.Title} from {b.Peer}", () => Reveal(b.Paths[0]));
    }

    private void OnClipboardArrived(ReceivedBatch b, bool onClipboard)
    {
        // Small copies arrive silently, like a normal Ctrl+C.
        if (!onClipboard) _tray.Notify("Copied files arrived", $"The clipboard here was in use. Click to open {b.Title}.", () => Reveal(b.Paths[0]));
        else if (b.Bytes > _config.ClipboardAutoLimitMb * 1024L * 1024) _tray.Notify("Ready to paste", $"{b.Title} from {b.Peer}");
    }

    private void OpenReceiveFolder()
    {
        Directory.CreateDirectory(_config.ReceiveFolder);
        Process.Start(new ProcessStartInfo(_config.ReceiveFolder) { UseShellExecute = true })?.Dispose();
    }

    private static void Reveal(string path) => Process.Start("explorer.exe", $"/select,\"{path}\"")?.Dispose();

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
        _stop.Cancel();
        _cancelSends.Cancel();
        _clip.Dispose();
        _node.Dispose();
        _overlay.Dispose();
        _tray.Dispose();
        base.ExitThreadCore();
    }
}
