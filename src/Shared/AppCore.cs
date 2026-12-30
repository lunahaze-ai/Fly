using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Fly;

internal enum TrayState { NoPeer, Connected, Busy }

/// <summary>What each system does its own way. Everything is called on the UI thread, except <see cref="Post"/> and <see cref="AllowFirewall"/>.</summary>
internal interface IShell
{
    void Post(Action a);
    bool PanelVisible { get; }
    bool PanelActive { get; }
    void OpenPanel(bool activate);
    void HidePanel();
    /// <summary>The state changed: update the tray icon, its menu and whatever else shows it.</summary>
    void ShowState(TrayState state, TransferStatus? transfer, string text);
    void ApplyLook();
    /// <summary>A silent notification.</summary>
    void Notify(string title, string text, Action? click = null);
    void PlayArrival();
    Task<string?> AskFolder(string title, string? start = null);
    void OpenFolder(string path);
    void Reveal(string path);
    string FirewallName { get; }
    /// <summary>Whether a firewall may be in the way, so that asking the user makes sense.</summary>
    bool FirewallMatters { get; }
    bool AllowFirewall(AppConfig ports);
    void SetAutoStart(bool on);
    /// <summary>How long ago the mouse or keyboard was used.</summary>
    TimeSpan Idle();
    void Quit();
    /// <summary>The part of Fly for the lock screen and UAC prompts, or null where there is none.</summary>
    IGuard? Guard => null;
    /// <summary>Someone pressed Windows+L on the other keyboard. Nothing to do where the keys themselves work.</summary>
    void LockScreen() { }
    /// <summary>Starts the time until this computer goes to sleep again, unless it runs on battery.</summary>
    void StayAwake() { }
    /// <summary>Null where Fly can't change how the pointer looks.</summary>
    IPointers? Pointers => null;
    /// <summary>Null where Fly can't share the mouse and keyboard yet.</summary>
    IInputSystem? Input { get; }
}

/// <summary>Changes how the pointer looks, for all programs. The user's own comes back with <see cref="PointerStyle.Standard"/> and at the end.</summary>
internal interface IPointers : IDisposable
{
    /// <summary>Doesn't wait.</summary>
    void Use(PointerStyle style);
    /// <summary>The system may have put back its own.</summary>
    void Again();
}

/// <summary>Installs and watches the <see cref="Fly.Guard"/> of this computer.</summary>
internal interface IGuard : IDisposable
{
    /// <summary>For the settings page: a line, and what the button does. No text: nothing to show.</summary>
    (string? Text, string? Button) State(PeerRecord? peer, bool share);
    /// <summary>What the user wants now. The guard hears of it soon.</summary>
    /// <param name="flyShows">Fly itself shows where the pointer arrives, so the guard doesn't.</param>
    void Tell(PeerRecord? peer, AppConfig wants, bool flyShows);
    bool NeedsPairing { get; }
    /// <summary>Asks for administrator rights. An address: installs and pairs. Null: removes.</summary>
    Task ChangeAsync(System.Net.IPEndPoint? address, Identity me, Guid peer);
}

/// <summary>Connects the engine, the clipboard and the panel. The same on every system. Everything here runs on the UI thread.</summary>
internal sealed class AppCore : IHost, IDisposable
{
    private readonly IShell _shell;
    private readonly Store _store;
    private readonly TransferNode _node;
    private readonly ClipboardSync _clip;
    private readonly CancellationTokenSource _stop = new();
    private readonly string _profile;
    private readonly Uri? _testFeed;
    private readonly Dictionary<Guid, CancellationTokenSource> _sends = [];
    private readonly Dictionary<Guid, (TransferStatus Status, long Since)> _active = [];
    private readonly AppUpdate? _update;
    private readonly InputLink? _input;
    private volatile bool _panelOpen; // read by network threads
    private int _copiesAtReceive;

    public AppCore(IShell shell, string profile, IKeyStore keys, IClipboard clipboard, Uri? testFeed)
    {
        (_shell, _profile, _testFeed) = (shell, profile, testFeed);
        var suffix = profile == "default" ? "" : "-" + profile;
        _store = new Store(SettingsFolder(profile));
        _store.ImportFrom(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FlickFile" + suffix));
        Config = _store.LoadConfig();
        _store.DeleteHistory();
        Directory.CreateDirectory(Config.ReceiveFolder);
        var staging = new StagingManager(Path.Combine(Platform.CacheFolder, "Fly" + suffix, "clipboard"));
        _node = new TransferNode(Config, _store, keys, Environment.MachineName + suffix, staging.Root);
        Model = new MainViewModel(Config, this, _node.Me.Name);
        if (_shell.Input is { HearsShortcut: false }) Model.Crossings = [.. Model.Crossings.Take(2)];

        _clip = new ClipboardSync(Config, _node, staging, clipboard, _store.TakeHeld());
        _clip.Failed += m => _shell.Notify("Couldn't share what you copied", m, OpenPanel);
        _clip.PendingChanged += () => Model.SetPending(_clip.Pending);
        _clip.AskToSend += b => _shell.Notify($"Send {Format.Bytes(b.Offer.TotalBytes)} to {_node.Peer?.MachineName}?", $"You copied {b.Title}. Click to send it.", _clip.SendPending);
        _clip.Arrived += OnClipboardArrived;

        _node.AllowPairing = () => _node.Peer is null && _panelOpen; // nobody on the network can make the panel pop up
        _node.ConfirmPairing = p => OnUi(() => { Prepare(); _shell.OpenPanel(false); return Model.ShowCode(p); }).Unwrap();
        _node.PeerChanged += () => Post(Refresh);
        _node.Progress += s => Post(() => OnProgress(s));
        _node.Finished += s => Post(() => { _active.Remove(s.Id); Forget(s.Id); Refresh(); });
        _node.Received += b => Post(() => OnReceived(b));
        _node.ReceiveFailed += (t, m) => Post(() => _shell.Notify($"Couldn't receive {t}", m, OpenPanel));
        _node.ClipboardCleared += () => Post(_clip.OnCleared);
        _node.CopyStamp = () => _clip.LocalCopies;
        _node.CopyAge = () => _clip.CopyAge;
        _node.ContentReceived += (c, stamp) => Post(() => _clip.OnContent(c, stamp));
        _side = SharedSide;
        _node.SideTold += s => Post(() => OnSide(s));
        _node.Told += m => Post(() => OnTold(m));
        Model.CanShareInput = _shell.Input is not null;
        Model.CanChangePointer = _shell.Pointers is not null;
        if (_shell.Input is { } input)
        {
            _input = new InputLink(_node, input, Config);
            _input.Noticed += n => Post(() => Explain(n));
        }
        if (AppUpdate.Create(profile, testFeed) is { } updater)
            _update = new AppUpdate(updater, Model, () => _active.Count > 0 || _sends.Count > 0 || Model.Code is not null || Model.Connecting || _clip.Pending is not null || _input?.InUse == true,
                () => _shell.PanelVisible || _clip.LosesCopyOnExit, StartAgain, testFeed is not null, _shell.Idle);
    }

    public static string SettingsFolder(string profile) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), profile == "default" ? "Fly" : "Fly-" + profile);

    public MainViewModel Model { get; }
    public AppConfig Config { get; }
    public Link Link => _node.Peer is null ? Link.Unpaired : _node.Online ? Link.Connected : Link.Offline;
    public string PeerName => _node.Peer?.MachineName ?? "";
    public string StatusText => Link switch
    {
        Link.Connected => $"Connected to {PeerName}",
        Link.Offline => $"{PeerName} isn't in reach",
        _ => "Not paired yet",
    };

    /// <summary>Call this once the shell can show things.</summary>
    public void Start(bool background)
    {
        _node.Start();
        ShowProblem();
        if (_profile == "default") // test copies leave the system alone
        {
            Model.AskFirewall = _shell.FirewallMatters && !string.Equals(Config.FirewallAskedFor, Platform.Program, StringComparison.OrdinalIgnoreCase);
            ApplyAutoStart();
        }
        _shell.Pointers?.Use(Config.Pointer);
        _shell.ApplyLook();
        Refresh();
        _ = Task.Run(() => ReceiveBatch.CleanStale(Config.ReceiveFolder, TimeSpan.FromDays(7)));
        if (!background) Post(OpenPanel);
    }

    /// <summary>Without a word it would look as if the connection were broken.</summary>
    private void Explain(InputNotice n)
    {
        if (n == InputNotice.LockedHere) { _lockedOut = true; return; } // nobody would see it now
        var (title, text) = n switch
        {
            InputNotice.AdministratorHere => ("The mouse can't cross now", "Windows keeps the mouse with the administrator window in front. Click another window first."),
            InputNotice.CantType => ($"{PeerName} can't click or type here now", "Windows keeps Fly out of administrator windows. To allow it, use this computer's own mouse: click here, then Set up next to Lock screen and UAC."),
            InputNotice.PeerAdministrator => ($"An administrator window is in front on {PeerName}", $"The mouse came back. To use such windows, set up Lock screen and UAC in Fly's settings on {PeerName}."),
            _ => ($"{PeerName} is locked or asks for permission", $"The mouse came back. Unlock {PeerName} with its own keyboard. If it runs Windows, Fly there then offers to set this up."),
        };
        _shell.Notify(title, text, () => { OpenPanel(); Model.Page = 2; });
    }

    private bool _lockedOut, _offered;

    /// <summary>Right after the user had to walk over to this computer to unlock it. Once, until Fly starts again.</summary>
    private void OfferGuard(IGuard guard)
    {
        if (!_lockedOut || _shell.Input is not { OnDesktop: true }) return;
        _lockedOut = false;
        if (_offered || !Config.ShareInput || _node.Peer is null || !guard.NeedsPairing) return;
        _offered = true;
        _shell.Notify($"Unlock this computer from {PeerName}?", "Click here to set it up. Windows asks for permission, then both computers show a code.",
            () => { OpenPanel(); Model.Page = 2; if (guard.NeedsPairing) ChangeGuard(); });
    }

    private bool _asked, _told;
    private string AccessFor => $"{_node.Peer?.DeviceId:N} {Fly.Guard.Version}";

    /// <summary>
    /// As soon as both computers share the mouse. Without the guard they feel like one only until the first password. The question
    /// waits in the panel, and a notification leads there: a UAC prompt out of nowhere would be the wrong thing to say yes to.
    /// </summary>
    private void AskAccess(IGuard guard)
    {
        bool ask = !_asked && Link == Link.Connected && Config.ShareInput && _input is { Trouble: null, InUse: false } && guard.NeedsPairing && Config.AccessAskedFor != AccessFor;
        Model.AskAccess = ask;
        if (!ask || _told) return;
        _told = true;
        if (!_shell.PanelVisible) _shell.Notify("One more step", $"Let {PeerName} also use this computer's password screen and UAC prompts. Click to allow it.", OpenPanel);
    }

    public void SkipAccess()
    {
        Config.AccessAskedFor = AccessFor;
        _store.SaveConfig(Config);
    }

    private void ShowProblem() => Model.Problem = _node.ListenProblem ?? _node.Discovery.Problem;

    /// <summary>Once a second.</summary>
    public void Tick()
    {
        ShowProblem(); // it goes away once the port is free
        if (_shell.PanelVisible && _node.Peer is null) FindPeers();
        if (Model.Link != Link) Refresh(); // the other computer went out of reach
        _update?.Tick();
        _clip.Retry();
        SendSide();
        TellInUse();
        Model.InputStatus = _input?.Status;
        Model.InputTrouble = Link == Link.Connected ? _input?.Trouble : null;
        if (_shell.Guard is not { } guard) return;
        guard.Tell(_node.Peer, Config, _input?.ShowsForGuard == true);
        if (_changingGuard) return;
        OfferGuard(guard);
        AskAccess(guard);
        (Model.GuardText, Model.GuardButton) = guard.State(_node.Peer, Config.ShareInput);
    }

    private void Post(Action a) => _shell.Post(() => { if (!_stop.IsCancellationRequested) a(); });

    private Task<T> OnUi<T>(Func<T> f)
    {
        var t = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _shell.Post(() => { try { t.SetResult(f()); } catch (Exception e) { t.SetException(e); } });
        return t.Task;
    }

    // ---- panel ----

    public void OpenPanel() { Prepare(); _shell.OpenPanel(true); }
    /// <summary>For other threads: a second start of the program asks the first one to come forward.</summary>
    public void PostOpen() => Post(OpenPanel);
    /// <summary>Mouse and keyboard come back to where they belong.</summary>
    public void EndVisits() => _input?.Interrupt();
    public void HideWindow() => _shell.HidePanel();
    /// <summary>The shell reports every change, because network threads can't ask a window.</summary>
    public void PanelShown(bool visible) => _panelOpen = visible;

    public void Prepare() { Model.MyAddress = LocalAddress(_node.Me.Port); FindPeers(); }
    private void FindPeers() => Model.SetFound(_node.Discovery.Peers);

    /// <summary>The address of the adapter with a gateway, since that is the one the other computer can most likely use.</summary>
    private static string LocalAddress(int port)
    {
        List<string> all;
        try
        {
            all = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet)
            .Select(n => n.GetIPProperties())
            .SelectMany(p => p.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).Select(a => (a.Address, Gateway: p.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any)))))
            .OrderByDescending(x => x.Gateway).ThenByDescending(x => x.Address.ToString().StartsWith("192.168.")).Select(x => x.Address.ToString()).ToList();
        }
        catch (NetworkInformationException) { return "no network"; } // the adapters are just changing
        return all.Count == 0 ? "no network" : port == 52526 ? all[0] : $"{all[0]}:{port}";
    }

    private void Refresh()
    {
        Model.SetLink(Link, PeerName);
        TransferStatus? s = _active.Count == 0 ? null : _active.Values.MaxBy(x => x.Status.Total).Status;
        _shell.ShowState(s is not null ? TrayState.Busy : Link == Link.Connected ? TrayState.Connected : TrayState.NoPeer, s,
            s is null ? StatusText : $"{(s.Sending ? "Sending" : "Receiving")} {s.Title}, {s.Percent}%");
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
            Model.Transfers.Add(item = new TransferItem(s.Id, s.Sending, s.Title, PeerName, () => Cancel(s.Id)));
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

    public async void Send(string[] paths)
    {
        var id = Guid.NewGuid();
        var cts = _sends[id] = new CancellationTokenSource();
        var ct = cts.Token;
        var title = paths.Length == 1 ? Path.GetFileName(paths[0]) : $"{paths.Length} items";
        Model.Transfers.Add(new TransferItem(id, true, title, PeerName, () => Cancel(id)));
        try
        {
            var batch = await Task.Run(() => SendBatch.Create(BatchKind.Files, paths, ct, id), ct);
            if (Model.Transfers.FirstOrDefault(t => t.Id == id) is { } item) item.Detail = "Waiting to start";
            await Task.Run(() => _node.SendAsync(batch, ct), ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            // There is no list of past transfers, so this is the place to try again. It continues where it stopped.
            _shell.Notify($"Couldn't send {title}", $"{e.Message} Click to try again.", () => Send(paths));
        }
        finally { _sends.Remove(id); Forget(id); }
    }

    private void OnReceived(ReceivedBatch b)
    {
        if (b.Kind == BatchKind.Clipboard) { _clip.OnReceived(b, _copiesAtReceive); return; }
        if (Config.ArrivalSound) _shell.PlayArrival();
        // While the user looks at the panel, a notification would only repeat it.
        if (!(_shell.PanelVisible && _shell.PanelActive)) _shell.Notify($"Received from {b.Peer}", $"{b.Title}. Click to show it.", () => Reveal(b.Paths[0]));
    }

    private void OnClipboardArrived(ReceivedBatch b, bool onClipboard)
    {
        // Small copies arrive silently, like a normal Ctrl+C.
        if (!onClipboard) _shell.Notify("Copied files arrived", $"You copied something else meanwhile. Click to show {b.Title}.", () => Reveal(b.Paths[0]));
        else if (b.Bytes > Config.ClipboardAutoLimitMb * 1024L * 1024) _shell.Notify("Ready to paste", $"{b.Title} from {b.Peer}");
    }

    private void Reveal(string path)
    {
        if (Path.Exists(path)) _shell.Reveal(path);
        else _shell.Notify("That file isn't there any more", "It was moved, renamed or deleted.");
    }

    // ---- what the panel asks for ----

    public async void Pair(IPEndPoint address)
    {
        Model.PairError = null;
        Model.Connecting = true;
        try { await Task.Run(() => _node.PairAsync(address, _stop.Token)); Model.Page = 0; }
        catch (Exception e) when (!_stop.IsCancellationRequested) { Model.PairError = e.Message; }
        catch (Exception) { }
        finally { Model.Connecting = false; }
    }

    public void RemovePeer() { Model.AskShare = false; _node.RemovePeer(); Refresh(); FindPeers(); }

    public async void AllowFirewall()
    {
        bool ok = await Task.Run(() => _shell.AllowFirewall(Config));
        if (ok) SkipFirewall();
        else _shell.Notify($"{_shell.FirewallName} wasn't changed", "You can allow Fly later, under Connection in Settings.", OpenPanel);
    }

    public void SkipFirewall()
    {
        Config.FirewallAskedFor = Platform.Program;
        _store.SaveConfig(Config);
        Model.AskFirewall = false;
    }

    public void SendPending() => _clip.SendPending();
    public void DismissPending() => _clip.DismissPending();

    private readonly SemaphoreSlim _telling = new(1);
    private Edge? _side; // what the other computer knows, as far as this one can tell
    private Edge? SharedSide => Config.ShareInput ? Config.PeerSide : null;

    private bool _owesSide; // the other computer hasn't heard of the latest choice yet

    /// <summary>The user chose where the other computer is, or turned sharing on. There, this one is on the opposite side.</summary>
    private void TellSide()
    {
        if (_side == SharedSide) return;
        _owesSide = (_side = SharedSide) is not null;
        SendSide();
    }

    /// <summary>Now, or as soon as the other computer is in reach.</summary>
    private async void SendSide()
    {
        if (!_owesSide || !_node.Online || !_telling.Wait(0)) return;
        try
        {
            while (_owesSide && SharedSide is { } now) // always the latest choice
            {
                _owesSide = false;
                if (await Task.Run(() => _node.TellSideAsync(now))) continue;
                _owesSide = true;
                return;
            }
        }
        finally { _telling.Release(); }
    }

    private long _nextInUse;

    /// <summary>While someone is at this computer, the other one shouldn't fall asleep next to them.</summary>
    private void TellInUse()
    {
        long now = Environment.TickCount64;
        if (now < _nextInUse || !Config.ShareInput || !Config.AwakeTogether || !_node.Online || _shell.Idle() > TimeSpan.FromMinutes(1)) return;
        _nextInUse = now + 45_000;
        _ = Task.Run(() => _node.TellAsync(Msg.InUse));
    }

    private void OnTold(Msg what)
    {
        if (!Config.ShareInput) return;
        if (what == Msg.Lock) _shell.LockScreen();
        else if (what == Msg.InUse && Config.AwakeTogether) _shell.StayAwake();
    }

    private long _askShareAgain;

    /// <summary>Sharing was turned on at the other computer, and is off here. Nothing changes without a click here.</summary>
    private void AskShare()
    {
        if (Config.ShareInput || _shell.Input is null || Model.AskShare || Environment.TickCount64 < _askShareAgain) return;
        Model.AskShare = true;
        if (!_shell.PanelVisible) _shell.Notify($"Share the mouse with {PeerName}?", $"It was turned on there. Click to use one mouse and keyboard for both computers.", OpenPanel);
    }

    public void SkipShare() => _askShareAgain = Environment.TickCount64 + 600_000;

    private void OnSide(Edge theirs)
    {
        Config.PeerSide = ScreenMap.Opposite(theirs);
        (_side, _owesSide) = (SharedSide, false);
        _store.SaveConfig(Config);
        AskShare();
        _input?.Apply(); // on Wayland the edge is set at the desktop
        Model.SideChanged();
    }

    public void ConfigChanged()
    {
        _store.SaveConfig(Config);
        if (Config.ShareInput) Model.AskShare = false;
        TellSide();
        _input?.Apply();
        if (_profile == "default") ApplyAutoStart();
        _shell.Pointers?.Use(Config.Pointer);
        _shell.ApplyLook();
        Refresh();
    }

    private void ApplyAutoStart()
    {
        try { _shell.SetAutoStart(Config.StartWithWindows); }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        { _shell.Notify("Couldn't change whether Fly starts when you log in", e.Message); }
    }

    public void Restart() => StartAgain(true);
    public void UpdateNow() => _update?.Press();

    private bool _changingGuard;
    public async void ChangeGuard()
    {
        if (_changingGuard || _shell.Guard is not { } guard || _node.Peer is null && guard.NeedsPairing) return;
        (_changingGuard, _asked, Model.AskAccess) = (true, true, false); // asks again with the next start, if it comes to nothing
        (Model.GuardText, Model.GuardButton) = ("Waiting for you to allow it…", null);
        try
        {
            if (!guard.NeedsPairing) SkipAccess(); // removed on purpose, so don't ask for it again
            var address = guard.NeedsPairing ? await Task.Run(_node.AnnounceGuardAsync) : null;
            await guard.ChangeAsync(address, _node.Me, _node.Peer?.DeviceId ?? default);
        }
        catch (Exception) when (_stop.IsCancellationRequested) { }
        catch (Exception e) { _shell.Notify("The lock screen wasn't changed", e.Message, OpenPanel); }
        finally { _changingGuard = false; }
    }

    private void StartAgain(bool open)
    {
        if (_clip.Held is { } held) _store.SaveHeld(held);
        Process.Start(new ProcessStartInfo(Platform.Program, $"--wait --profile {_profile}{(open ? "" : " --background")}{(_testFeed is null ? "" : $" --update-from {_testFeed}")}"))?.Dispose();
        _shell.Quit();
    }

    public async void PickReceiveFolder()
    {
        if (await _shell.AskFolder("Save received files to", Config.ReceiveFolder) is not { } folder) return;
        Config.ReceiveFolder = folder;
        _store.SaveConfig(Config);
        Model.ReceiveFolderChanged();
    }

    public void OpenReceiveFolder()
    {
        Directory.CreateDirectory(Config.ReceiveFolder);
        _shell.OpenFolder(Config.ReceiveFolder);
    }

    /// <summary>A short falling tone as a WAV file, made here so there is no sound file to ship.</summary>
    public static byte[] ArrivalTone()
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
        return ms.ToArray();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _input?.Dispose();
        _update?.Dispose();
        foreach (var c in _sends.Values) c.Cancel();
        _clip.Dispose();
        _node.Dispose();
    }
}
