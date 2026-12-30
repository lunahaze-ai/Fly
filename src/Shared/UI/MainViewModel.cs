using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace Fly;

/// <summary>What the window can ask the app to do.</summary>
internal interface IHost
{
    void HideWindow(); void Send(IReadOnlyList<string> paths); void Cancel(Guid transfer);
    void Pair(IPEndPoint address); void RemovePeer();
    void AllowFirewall(); void SkipFirewall();
    void SendPending(); void DismissPending();
    void OpenReceiveFolder(); void PickReceiveFolder();
    void ConfigChanged(); void Restart(); void UpdateNow(); void ChangeGuard(); void SkipAccess(); void SkipShare();
}

internal abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null, params string[] also)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Raise(name);
        foreach (var a in also) Raise(a);
    }
}

internal sealed class Command(Action run) : ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? _) => true;
    public void Execute(object? _) => run();
}

internal enum Link { Unpaired, Connected, Offline }

internal sealed record FoundPeer(string Name, string Address, ICommand Pair) { public string PairName => $"Pair with {Name}"; }

internal sealed class TransferItem(Guid id, bool sending, string title, string peer, Action cancel) : Observable
{
    private string _title = title, _detail = "Preparing…";
    private int _percent;
    public Guid Id { get; } = id;
    public bool Sending { get; } = sending;
    public string Glyph => Sending ? "\uE898" : "\uE896";
    public string Heading => $"{(Sending ? "Sending" : "Receiving")} {Title}";
    public string Peer { get; } = peer;
    public string Title { get => _title; set => Set(ref _title, value, also: nameof(Heading)); }
    public string Detail { get => _detail; set => Set(ref _detail, value); }
    public int Percent { get => _percent; private set => Set(ref _percent, value); }
    public string CancelName => $"Cancel {Title}";
    public ICommand Cancel { get; } = new Command(cancel);

    public void Update(TransferStatus s)
    {
        Title = s.Title;
        Percent = s.Percent;
        var parts = new List<string> { $"{Format.Bytes(s.Done)} of {Format.Bytes(s.Total)}" };
        if (s.BytesPerSecond > 0)
        {
            parts.Add($"{Format.Bytes(s.BytesPerSecond)}/s");
            if (s.Done < s.Total) parts.Add(Left((s.Total - s.Done) / s.BytesPerSecond));
        }
        Detail = string.Join("  ·  ", parts);
    }

    internal static string Left(double seconds) => seconds switch
    {
        < 5 => "a few seconds left",
        < 60 => $"{Math.Ceiling(seconds / 5) * 5:0} seconds left",
        < 3600 => $"{Math.Ceiling(seconds / 60):0} min left",
        _ => $"{(int)(seconds / 3600)} h {(int)(seconds % 3600 / 60)} min left",
    };
}

/// <summary>Everything the window shows. It knows nothing about the UI toolkit, so the app can keep it current while the window is closed.</summary>
internal sealed class MainViewModel : Observable
{
    private readonly AppConfig _config;
    private readonly IHost _host;
    private Link _link;
    private string _peer = "", _address = "";
    private string? _updateText, _updateButton, _pairError, _pendingTitle, _problem, _code, _codePeer, _portError;
    private bool _connecting, _firewall, _confirmRemove;
    private bool _byAddress;
    private RingSize _size;
    private int _page;
    private string _transferPort, _discoveryPort;
    private TaskCompletionSource<bool>? _pairing;
    private (string, string)[] _foundKeys = [];

    public MainViewModel(AppConfig config, IHost host, string myName)
    {
        (_config, _host, MyName) = (config, host, myName);
        (_transferPort, _discoveryPort) = ($"{config.TransferPort}", $"{config.DiscoveryPort}");
        _size = config.ArrivalRing == RingSize.Off ? RingSize.Medium : config.ArrivalRing;
        Limits = [.. new[] { 25, 100, 500, 1024 }.Append(config.ClipboardAutoLimitMb).Distinct().Order()];
        OpenReceiveFolder = new Command(host.OpenReceiveFolder);
        AllowFirewall = new Command(host.AllowFirewall);
        SkipFirewall = new Command(host.SkipFirewall);
        SendPending = new Command(host.SendPending);
        DismissPending = new Command(host.DismissPending);
        PickReceiveFolder = new Command(host.PickReceiveFolder);
        PairByAddress = new Command(ParseAddress);
        UseAddress = new Command(() => ByAddress = true);
        UpdateNow = new Command(host.UpdateNow);
        ChangeGuard = new Command(host.ChangeGuard);
        Hide = new Command(host.HideWindow);
        OpenSettings = new Command(() => Page = 1);
        Back = new Command(() => Page = Page > 1 ? 1 : 0);
        OpenMouse = new Command(() => Page = 2);
        OpenFiles = new Command(() => Page = 3);
        OpenStart = new Command(() => Page = 4);
        OpenConnection = new Command(() => Page = 5);
        CodesMatch = new Command(() => AnswerCode(true));
        CodesDiffer = new Command(() => AnswerCode(false));
        AskRemove = new Command(() => ConfirmRemove = true);
        CloseDialog = new Command(Dismiss);
        AllowAccess = new Command(() => { AskAccess = false; host.ChangeGuard(); });
        AllowShare = new Command(() => { AskShare = false; ShareInput = true; });
        Remove = new Command(() => { ConfirmRemove = false; host.RemovePeer(); Page = 0; });
        ApplyPorts = new Command(SavePorts);
        Transfers.CollectionChanged += (_, _) => { Raise(nameof(Busy)); Raise(nameof(ShowSend)); };
    }

    public string MyName { get; }
    public string MyAddress { get; set; } = "";
    public string Version { get; } = $"Fly {typeof(MainViewModel).Assembly.GetName().Version?.ToString(3)}";
    public ObservableCollection<TransferItem> Transfers { get; } = [];
    public ObservableCollection<FoundPeer> Found { get; } = [];

    public ICommand OpenReceiveFolder { get; }
    public ICommand AllowFirewall { get; }
    public ICommand SkipFirewall { get; }
    public ICommand SendPending { get; }
    public ICommand DismissPending { get; }
    public ICommand PickReceiveFolder { get; }
    public ICommand PairByAddress { get; }
    public ICommand UseAddress { get; }
    public ICommand UpdateNow { get; }
    public ICommand ChangeGuard { get; }
    public ICommand Hide { get; }
    public ICommand OpenSettings { get; }
    public ICommand Back { get; }
    public ICommand OpenMouse { get; }
    public ICommand OpenFiles { get; }
    public ICommand OpenStart { get; }
    public ICommand OpenConnection { get; }
    public ICommand CodesMatch { get; }
    public ICommand CodesDiffer { get; }
    public ICommand AskRemove { get; }
    public ICommand CloseDialog { get; }
    public ICommand AllowAccess { get; }
    public ICommand AllowShare { get; }
    public ICommand Remove { get; }
    public ICommand ApplyPorts { get; }

    // ---- home ----

    /// <summary>0 is the first page, 1 the overview of the settings, and the others are its parts.</summary>
    public int Page { get => _page; set { if (value >= 0) Set(ref _page, value, also: [nameof(Inner), nameof(PageTitle), .. Summaries]); } }
    public string PageTitle => _page switch { 2 => "Mouse and keyboard", 3 => "Copies and files", 4 => "Start and updates", 5 => "Connection", _ => "Settings" };

    // What the overview says about each part, so that nobody has to open one only to look.
    private static readonly string[] Summaries = [nameof(MouseSummary), nameof(FilesSummary), nameof(StartSummary), nameof(ConnectionSummary)];
    public string MouseSummary => !ShareInput ? "Off" : !Paired ? "On" : $"{Peer} is {_config.PeerSide switch { Edge.Left => "on the left", Edge.Right => "on the right", Edge.Top => "above", _ => "below" }}";
    public string FilesSummary => ClipboardSync ? $"Asks before copies over {LimitNames[Limit]}" : "The clipboard isn't shared";
    public string StartSummary => UpdateText is { Length: > 0 } u ? u : Version;
    public string ConnectionSummary => Paired ? $"Paired with {Peer}" : "Not paired";
    public bool Inner => _page != 0;
    public Link Link => _link;
    public string Peer => _peer;
    public bool Paired => _link != Link.Unpaired;
    public bool Busy => Transfers.Count > 0;
    public bool ShowSend => _link == Link.Connected;
    public string Heading => Paired ? _peer : "Pair your computers";
    public string Status => _link switch
    {
        Link.Connected => "Connected",
        Link.Offline => "Not in reach. Reconnects by itself.",
        _ => "Open Fly on both of them.",
    };
    /// <summary>Setup and pairing stay open while the user looks at the other screen. Otherwise a click elsewhere closes the panel.</summary>
    public bool Stays => !Paired || Code is not null;

    /// <summary>A newly opened panel starts at the beginning, without an old question. A pairing code stays.</summary>
    public void Reset() { Page = 0; ConfirmRemove = false; }

    public void SetLink(Link link, string peer)
    {
        if (_link == link && _peer == peer) return;
        (_link, _peer) = (link, peer);
        foreach (var n in (string[])[nameof(Link), nameof(Peer), nameof(Paired), nameof(Heading), nameof(Status), nameof(Stays), nameof(ShowSend), .. Summaries]) Raise(n);
    }

    /// <summary>A lasting problem, such as a port that another program uses.</summary>
    public string? Problem { get => _problem; set => Set(ref _problem, value); }
    public bool AskFirewall { get => _firewall; set => Set(ref _firewall, value); }
    public string? PendingTitle { get => _pendingTitle; private set => Set(ref _pendingTitle, value); }
    public void SetPending(SendBatch? b) => PendingTitle = b is null ? null : $"{b.Title} ({Format.Bytes(b.Offer.TotalBytes)})";

    // ---- pairing ----

    public bool ByAddress { get => _byAddress; set => Set(ref _byAddress, value); }
    public string Address { get => _address; set => Set(ref _address, value); }
    public string? PairError { get => _pairError; set => Set(ref _pairError, value); }
    public bool Connecting { get => _connecting; set => Set(ref _connecting, value, also: nameof(CanPair)); }
    public bool CanPair => !_connecting;
    public string? Code { get => _code; private set => Set(ref _code, value, also: [nameof(CodeText), nameof(CodeSpoken), nameof(AskShare), nameof(AskAccess), nameof(Dialog), nameof(Stays)]); }
    public string? CodeText => _code is null ? null : $"{_code[..3]} {_code[3..]}";
    public string CodeSpoken => _code is null ? "" : "Code " + string.Join(' ', _code.ToCharArray());
    /// <summary>The question is about the other computer's lock screen, not about pairing.</summary>
    public bool CodeForGuard { get; private set => Set(ref field, value, also: [nameof(CodeTitle), nameof(CodeYes)]); }
    public string CodeTitle => CodeForGuard ? "Lock screen of" : "Pair with";
    public string CodeYes => CodeForGuard ? "Yes, allow" : "Yes, pair";
    public string? CodePeer { get => _codePeer; private set => Set(ref _codePeer, value); }

    public void SetFound(IEnumerable<DiscoveredPeer> peers)
    {
        var list = peers.ToList();
        var keys = list.Select(p => (p.Name, p.EndPoint.ToString())).ToArray();
        if (keys.SequenceEqual(_foundKeys)) return; // keeps focus where it is
        _foundKeys = keys;
        Found.Clear();
        foreach (var p in list) Found.Add(new FoundPeer(p.Name, p.EndPoint.Address.ToString(), new Command(() => _host.Pair(p.EndPoint))));
    }

    private void ParseAddress()
    {
        if (!IPEndPoint.TryParse(Address.Trim(), out var ep) || ep.AddressFamily != AddressFamily.InterNetwork || Address.Count(c => c == '.') != 3)
        { PairError = "Enter an address like 192.168.1.42. Fly shows it on the other computer, in this same place."; return; }
        if (ep.Port == 0) ep.Port = 52526;
        _host.Pair(ep);
    }

    public Task<bool> ShowCode(PairingPrompt p)
    {
        _pairing?.TrySetResult(false);
        var answer = _pairing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CodePeer = p.PeerName;
        CodeForGuard = p.Guard;
        Code = p.Code;
        var ui = SynchronizationContext.Current;
        p.Cancelled.Register(() => ui?.Post(_ => { if (_pairing == answer) AnswerCode(false); }, null));
        return answer.Task;
    }

    private void AnswerCode(bool same)
    {
        Code = null;
        _pairing?.TrySetResult(same);
        _pairing = null;
    }

    // ---- dialogs ----

    public bool ConfirmRemove { get => _confirmRemove; private set => Set(ref _confirmRemove, value, also: [nameof(AskShare), nameof(AskAccess), nameof(Dialog)]); }
    public bool Dialog => Code is not null || ConfirmRemove || AskShare || AskAccess;
    /// <summary>Sharing was turned on at the other computer. It has to be on here, too.</summary>
    public bool AskShare { get => field && Code is null && !ConfirmRemove; set { if (field == value) return; field = value; Raise(); Raise(nameof(AskAccess)); Raise(nameof(Dialog)); } }
    /// <summary>Whether the other computer may also use this one's lock screen, UAC prompts and administrator windows.</summary>
    public bool AskAccess { get => field && Code is null && !ConfirmRemove && !AskShare; set { if (field == value) return; field = value; Raise(); Raise(nameof(Dialog)); } }
    /// <summary>Esc: always the safe answer.</summary>
    public void Dismiss()
    {
        if (AskShare) { AskShare = false; _host.SkipShare(); }
        else if (AskAccess) { AskAccess = false; _host.SkipAccess(); }
        ConfirmRemove = false;
        if (Code is not null) AnswerCode(false);
    }

    // ---- settings: saved as soon as they change ----

    private void Save([CallerMemberName] string? name = null) { Raise(name); foreach (var s in Summaries) Raise(s); _host.ConfigChanged(); }
    public bool ClipboardSync { get => _config.ClipboardSync; set { _config.ClipboardSync = value; Save(); } }
    public bool ShareInput { get => _config.ShareInput; set { _config.ShareInput = value; Save(); } }
    public bool AwakeTogether { get => _config.AwakeTogether; set { _config.AwakeTogether = value; Save(); } }
    public int PeerSide { get => (int)_config.PeerSide; set { if (value >= 0) { _config.PeerSide = (Edge)value; Save(); } } }
    /// <summary>Shorter where the shortcut can't take the mouse over: then something else has to.</summary>
    public IReadOnlyList<string> Crossings { get; set; } = ["Right away", "After a push", "Shortcut only"];
    public int Crossing { get => Math.Min((int)_config.Crossing, Crossings.Count - 1); set { if (value >= 0 && value != Crossing) { _config.Crossing = (Crossing)value; Save(); } } }
    public IReadOnlyList<string> Effects { get; } = ["Off", .. Enum.GetNames<Effect>()];
    /// <summary>What shows where the pointer arrives. The first is nothing.</summary>
    public int Effect
    {
        get => HasEffect ? (int)_config.ArrivalEffect + 1 : 0;
        set
        {
            if (value < 0 || value == Effect) return;
            _config.ArrivalRing = value == 0 ? RingSize.Off : _size;
            if (value > 0) _config.ArrivalEffect = (Effect)(value - 1);
            Raise(nameof(HasEffect));
            Save();
        }
    }
    public bool HasEffect => _config.ArrivalRing != RingSize.Off;
    /// <summary>Small, medium, large. Kept while the effect is off.</summary>
    public int EffectSize { get => (int)_size - 1; set { if (value >= 0 && value != EffectSize) { _size = (RingSize)(value + 1); if (HasEffect) _config.ArrivalRing = _size; Save(); } } }
    public IReadOnlyList<string> Pointers { get; } = Enum.GetNames<PointerStyle>();
    /// <summary>How the pointer looks. The first is the system's own.</summary>
    public int Pointer { get => (int)_config.Pointer; set { if (value >= 0 && value != Pointer) { _config.Pointer = (PointerStyle)value; Save(); } } }
    public bool CanChangePointer { get; set; }
    /// <summary>One line for the user, and below it the measured delay, which only shows when they point at it.</summary>
    public string? InputStatus { get; set => Set(ref field, value, also: nameof(InputLine)); }
    public string? InputLine => InputStatus?.Split('\n')[0];
    /// <summary>False where this system has no way to share them.</summary>
    public bool CanShareInput { get; set; } = true;
    /// <summary>For the first page: sharing is on, but something is in its way.</summary>
    public string? InputTrouble { get; set => Set(ref field, value); }
    /// <summary>The user set the side on the other computer.</summary>
    public void SideChanged() { Raise(nameof(PeerSide)); Raise(nameof(MouseSummary)); }
    /// <summary>About the lock screen and UAC prompts here. Null where that can't be set up.</summary>
    public string? GuardText { get; set => Set(ref field, value); }
    public string? GuardButton { get; set => Set(ref field, value); }
    public bool StartWithWindows { get => _config.StartWithWindows; set { _config.StartWithWindows = value; Save(); } }
    public bool ArrivalSound { get => _config.ArrivalSound; set { _config.ArrivalSound = value; Save(); } }
    public bool AutoUpdate { get => _config.AutoUpdate; set { _config.AutoUpdate = value; Save(); } }
    public string? UpdateText { get => _updateText; set => Set(ref _updateText, value, also: nameof(StartSummary)); }
    /// <summary>What the user can do about updates now, if anything.</summary>
    public string? UpdateButton { get => _updateButton; set => Set(ref _updateButton, value); }
    public bool ShowOverlay { get => _config.ShowOverlay; set { _config.ShowOverlay = value; Save(); } }
    public int OverlayEdge { get => (int)_config.OverlayEdge; set { if (value >= 0) { _config.OverlayEdge = (Edge)value; Save(); } } }
    public int OverlayMonitor { get => Math.Min(_config.OverlayMonitor, Monitors.Count - 1); set { if (value >= 0) { _config.OverlayMonitor = value; Save(); } } }
    public string ReceiveFolder => _config.ReceiveFolder;
    public void ReceiveFolderChanged() => Raise(nameof(ReceiveFolder));
    public IReadOnlyList<string> Monitors { get; set; } = ["1"];
    public bool ManyMonitors => Monitors.Count > 1;
    private int[] Limits { get; }
    public IReadOnlyList<string> LimitNames => [.. Limits.Select(m => m >= 1024 && m % 1024 == 0 ? $"{m / 1024} GB" : $"{m} MB")];
    public int Limit { get => Array.IndexOf(Limits, _config.ClipboardAutoLimitMb); set { if (value >= 0) { _config.ClipboardAutoLimitMb = Limits[value]; Save(); } } }

    public string TransferPort { get => _transferPort; set => Set(ref _transferPort, value, also: nameof(PortsChanged)); }
    public string DiscoveryPort { get => _discoveryPort; set => Set(ref _discoveryPort, value, also: nameof(PortsChanged)); }
    public string? PortError { get => _portError; private set => Set(ref _portError, value); }
    public bool PortsChanged => _transferPort.Trim() != $"{_config.TransferPort}" || _discoveryPort.Trim() != $"{_config.DiscoveryPort}";

    private void SavePorts()
    {
        if (!int.TryParse(_transferPort, out int t) || !int.TryParse(_discoveryPort, out int d) || t is < 1024 or > 65535 || d is < 1024 or > 65535)
        { PortError = "Ports are numbers from 1024 to 65535."; return; }
        PortError = null;
        (_config.TransferPort, _config.DiscoveryPort) = (t, d);
        _host.ConfigChanged();
        _host.Restart();
    }
}
