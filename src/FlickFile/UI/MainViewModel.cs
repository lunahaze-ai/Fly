using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace FlickFile;

/// <summary>What the window can ask the app to do.</summary>
internal interface IHost
{
    void PickFiles(); void PickFolder(); void Send(IReadOnlyList<string> paths); void Cancel(Guid transfer);
    void Pair(IPEndPoint address); void RemovePeer();
    void AllowFirewall(); void SkipFirewall();
    void SendPending(); void DismissPending();
    void OpenReceiveFolder(); void PickReceiveFolder(); void Reveal(string path); void CopyText(string text);
    void ConfigChanged(); void Restart(); void ClearHistory();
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

internal sealed class ActivityItem(HistoryEntry e, IHost host, DateTime now)
{
    private bool Cancelled => e.Error == "Cancelled";
    public string Title => e.What;
    public bool Failed => e.Error is not null && !Cancelled;
    public string? Error => Failed ? e.Error : null;
    public string Glyph => Failed ? "\uE7BA" : Cancelled ? "\uE711" : e.Sent ? "\uE898" : "\uE896";
    public string Detail => string.Join("  ·  ", $"{(Cancelled ? "Cancelled" : Failed ? e.Sent ? "Not sent to" : "Not received from" : e.Sent ? "Sent to" : "From")}{(Cancelled ? "" : " " + e.Peer)}",
        Format.Bytes(e.Bytes), e.Time.ToString("t"));
    public string Day => e.Time.Date == now.Date ? "Today" : e.Time.Date == now.Date.AddDays(-1) ? "Yesterday" : e.Time.ToString(e.Time.Year == now.Year ? "dddd, MMMM d" : "MMMM d, yyyy");
    public bool CanReveal => !e.Sent && e.Error is null && e.Paths is { Count: > 0 };
    public bool CanRetry => e.Sent && e.Error is not null && e.Kind == BatchKind.Files && e.Paths is { Count: > 0 };
    public string RevealName => $"Show {Title} in folder";
    public string RetryName => $"Send {Title} again";
    public ICommand Reveal { get; } = new Command(() => host.Reveal(e.Paths![0]));
    public ICommand Retry { get; } = new Command(() => host.Send(e.Paths!));
}

/// <summary>Everything the window shows. It knows nothing about WPF, so the app can keep it current while the window is closed.</summary>
internal sealed class MainViewModel : Observable
{
    private readonly AppConfig _config;
    private readonly IHost _host;
    private List<HistoryEntry> _history = [];
    private Link _link;
    private string _peer = "", _address = "";
    private string? _pairError, _pendingTitle, _problem, _code, _codePeer, _portError;
    private bool _connecting, _firewall, _confirmRemove, _confirmClear;
    private int _page, _filter;
    private string _transferPort, _discoveryPort;
    private TaskCompletionSource<bool>? _pairing;
    private (string, string)[] _foundKeys = [];

    public MainViewModel(AppConfig config, IHost host, string myName)
    {
        (_config, _host, MyName) = (config, host, myName);
        (_transferPort, _discoveryPort) = ($"{config.TransferPort}", $"{config.DiscoveryPort}");
        Limits = [.. new[] { 25, 100, 500, 1024 }.Append(config.ClipboardAutoLimitMb).Distinct().Order()];
        PickFiles = new Command(host.PickFiles);
        PickFolder = new Command(host.PickFolder);
        OpenReceiveFolder = new Command(host.OpenReceiveFolder);
        AllowFirewall = new Command(host.AllowFirewall);
        SkipFirewall = new Command(host.SkipFirewall);
        SendPending = new Command(host.SendPending);
        DismissPending = new Command(host.DismissPending);
        PickReceiveFolder = new Command(() => { host.PickReceiveFolder(); Raise(nameof(ReceiveFolder)); });
        PairByAddress = new Command(ParseAddress);
        CopyAddress = new Command(() => host.CopyText(MyAddress));
        CodesMatch = new Command(() => AnswerCode(true));
        CodesDiffer = new Command(() => AnswerCode(false));
        ShowAll = new Command(() => Page = 1);
        AskRemove = new Command(() => ConfirmRemove = true);
        AskClear = new Command(() => ConfirmClear = true);
        CloseDialog = new Command(Dismiss);
        Remove = new Command(() => { ConfirmRemove = false; host.RemovePeer(); Page = 0; });
        Clear = new Command(() => { ConfirmClear = false; host.ClearHistory(); });
        ApplyPorts = new Command(SavePorts);
        Transfers.CollectionChanged += (_, _) => { Raise(nameof(Busy)); Raise(nameof(ShowSend)); };
    }

    public string MyName { get; }
    public string MyAddress { get; set; } = "";
    public string Version { get; } = $"FlickFile {typeof(MainViewModel).Assembly.GetName().Version?.ToString(3)}";
    public ObservableCollection<TransferItem> Transfers { get; } = [];
    public ObservableCollection<FoundPeer> Found { get; } = [];
    public IReadOnlyList<ActivityItem> Recent { get; private set; } = [];
    public IReadOnlyList<ActivityItem> Activity { get; private set; } = [];

    public ICommand PickFiles { get; }
    public ICommand PickFolder { get; }
    public ICommand OpenReceiveFolder { get; }
    public ICommand AllowFirewall { get; }
    public ICommand SkipFirewall { get; }
    public ICommand SendPending { get; }
    public ICommand DismissPending { get; }
    public ICommand PickReceiveFolder { get; }
    public ICommand PairByAddress { get; }
    public ICommand CopyAddress { get; }
    public ICommand CodesMatch { get; }
    public ICommand CodesDiffer { get; }
    public ICommand ShowAll { get; }
    public ICommand AskRemove { get; }
    public ICommand AskClear { get; }
    public ICommand CloseDialog { get; }
    public ICommand Remove { get; }
    public ICommand Clear { get; }
    public ICommand ApplyPorts { get; }

    // ---- home ----

    public int Page { get => _page; set { if (value >= 0) Set(ref _page, value); } }
    public Link Link => _link;
    public string Peer => _peer;
    public bool Paired => _link != Link.Unpaired;
    public bool Busy => Transfers.Count > 0;
    public bool ShowSend => _link == Link.Connected;
    public string Status => _link switch
    {
        Link.Connected => "Connected",
        Link.Offline => $"{_peer} is out of reach",
        _ => "Pair your other computer",
    };
    public string StatusDetail => _link switch
    {
        Link.Connected when ClipboardSync => $"Copy files here, then paste them on {_peer}.",
        Link.Connected => "Copy and paste is paused. You can still send files below.",
        Link.Offline => $"FlickFile reconnects on its own once {_peer} is awake, on this network and running FlickFile.",
        _ => "Open FlickFile on both computers. Each one appears here by itself when they share a network.",
    };

    public void SetLink(Link link, string peer)
    {
        if (_link == link && _peer == peer) return;
        (_link, _peer) = (link, peer);
        foreach (var n in new[] { nameof(Link), nameof(Peer), nameof(Paired), nameof(Status), nameof(StatusDetail), nameof(ShowSend) }) Raise(n);
    }

    /// <summary>A lasting problem, such as a port that another program uses.</summary>
    public string? Problem { get => _problem; set => Set(ref _problem, value); }
    public bool AskFirewall { get => _firewall; set => Set(ref _firewall, value); }
    public string? PendingTitle { get => _pendingTitle; private set => Set(ref _pendingTitle, value); }
    public void SetPending(SendBatch? b) => PendingTitle = b is null ? null : $"{b.Title} ({Format.Bytes(b.Offer.TotalBytes)})";

    // ---- pairing ----

    public string Address { get => _address; set => Set(ref _address, value); }
    public string? PairError { get => _pairError; set => Set(ref _pairError, value); }
    public bool Connecting { get => _connecting; set => Set(ref _connecting, value, also: nameof(CanPair)); }
    public bool CanPair => !_connecting;
    public string? Code { get => _code; private set => Set(ref _code, value, also: [nameof(CodeText), nameof(CodeSpoken), nameof(Dialog)]); }
    public string? CodeText => _code is null ? null : $"{_code[..3]} {_code[3..]}";
    public string CodeSpoken => _code is null ? "" : "Code " + string.Join(' ', _code.ToCharArray());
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
        { PairError = "Enter an address like 192.168.1.42. The other computer shows its address on this same screen."; return; }
        if (ep.Port == 0) ep.Port = 52526;
        _host.Pair(ep);
    }

    public Task<bool> ShowCode(PairingPrompt p)
    {
        _pairing?.TrySetResult(false);
        var answer = _pairing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CodePeer = p.PeerName;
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

    public bool ConfirmRemove { get => _confirmRemove; private set => Set(ref _confirmRemove, value, also: nameof(Dialog)); }
    public bool ConfirmClear { get => _confirmClear; private set => Set(ref _confirmClear, value, also: nameof(Dialog)); }
    public bool Dialog => Code is not null || ConfirmRemove || ConfirmClear;
    /// <summary>Esc: always the safe answer.</summary>
    public void Dismiss() { ConfirmRemove = ConfirmClear = false; if (Code is not null) AnswerCode(false); }

    // ---- activity ----

    public int Filter { get => _filter; set { if (value >= 0) { Set(ref _filter, value); BuildActivity(); } } }
    public bool NoActivity => Activity.Count == 0;
    public bool HasRecent => Recent.Count > 0;
    public bool HasHistory => _history.Count > 0;
    public string EmptyText => _history.Count == 0 ? "Files you send and receive will appear here." : "Nothing matches this filter.";

    public void SetHistory(List<HistoryEntry> h) { _history = h; BuildActivity(); }

    private void BuildActivity()
    {
        var all = _history.Select(e => new ActivityItem(e, _host, DateTime.Now)).ToList();
        Recent = [.. all.Take(3)];
        Activity = [.. all.Where((a, i) => _filter switch { 1 => _history[i].Sent, 2 => !_history[i].Sent, 3 => a.Failed, _ => true })];
        foreach (var n in new[] { nameof(Recent), nameof(Activity), nameof(NoActivity), nameof(HasRecent), nameof(HasHistory), nameof(EmptyText) }) Raise(n);
    }

    // ---- settings: saved as soon as they change ----

    private void Save([CallerMemberName] string? name = null) { Raise(name); _host.ConfigChanged(); }
    public bool ClipboardSync { get => _config.ClipboardSync; set { _config.ClipboardSync = value; Save(); Raise(nameof(StatusDetail)); } }
    public bool StartWithWindows { get => _config.StartWithWindows; set { _config.StartWithWindows = value; Save(); } }
    public bool Sounds { get => _config.Sounds; set { _config.Sounds = value; Save(); } }
    public bool ShowOverlay { get => _config.ShowOverlay; set { _config.ShowOverlay = value; Save(); } }
    public int OverlayEdge { get => (int)_config.OverlayEdge; set { if (value >= 0) { _config.OverlayEdge = (Edge)value; Save(); } } }
    public int OverlayMonitor { get => Math.Min(_config.OverlayMonitor, Monitors.Count - 1); set { if (value >= 0) { _config.OverlayMonitor = value; Save(); } } }
    public int Theme { get => (int)_config.Theme; set { if (value >= 0) { _config.Theme = (ThemeChoice)value; Save(); } } }
    public string ReceiveFolder => _config.ReceiveFolder;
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
