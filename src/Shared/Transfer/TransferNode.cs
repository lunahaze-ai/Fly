using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace Fly;

/// <summary>Why a computer doesn't let itself be used.</summary>
internal enum NoInput : byte { Off, Rival, Permission }

internal sealed record PairingPrompt(string PeerName, string Code, CancellationToken Cancelled, bool Guard = false);
internal sealed record ReceivedBatch(BatchKind Kind, string Title, List<string> Paths, long Bytes, string Peer);

/// <summary>
/// The engine without any UI: discovery, pairing, sending and receiving for one paired peer.
/// Events are raised on background threads.
/// </summary>
internal sealed class TransferNode : IDisposable
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    private readonly AppConfig _config;
    private readonly Store _store;
    private readonly IKeyStore _keys;
    private readonly string _clipboardRoot;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _handshakes = new(16);
    private readonly SemaphoreSlim[] _sendLanes = [new(1), new(1)]; // one per BatchKind, so a big file doesn't hold up the clipboard
    private readonly Dictionary<string, (CancellationTokenSource Cts, Task Done)> _receiving = [];
    private readonly Dictionary<Guid, Action> _cancelReceive = [];
    private readonly Lock _lock = new();
    private CancellationTokenSource? _clipboardReceive;
    private Socket? _listener;
    private int _pairing;
    private DateTime _lastSeen;

    public TransferNode(AppConfig config, Store store, IKeyStore keys, string name, string clipboardRoot)
    {
        (_config, _store, _keys, _clipboardRoot) = (config, store, keys, clipboardRoot);
        Me = new Identity(config.DeviceId, Handshake.CleanName(name), config.TransferPort);
        Peer = store.LoadPeer();
        Discovery = new DiscoveryService(Me, config.DiscoveryPort, () => Peer is { } p && IPAddress.TryParse(p.LastIp, out var a) ? a : null);
        Discovery.Seen += d => { if (Peer?.DeviceId == d.DeviceId) Touch(d.EndPoint, d.Name, false); };
    }

    public Identity Me { get; private set; }
    public DiscoveryService Discovery { get; }
    public PeerRecord? Peer { get; private set; }
    public bool Online => Peer is not null && DateTime.UtcNow - _lastSeen < TimeSpan.FromSeconds(20);
    public string? ListenProblem { get; private set; }

    /// <summary>Asked whether an incoming pairing may start. By default only while nothing is paired.</summary>
    public Func<bool>? AllowPairing { get; set; }
    /// <summary>Shows the code and returns true when the user confirms that both screens match.</summary>
    public Func<PairingPrompt, Task<bool>>? ConfirmPairing { get; set; }

    public event Action? PeerChanged;
    public event Action<TransferStatus>? Progress;
    public event Action<TransferStatus>? Finished;
    public event Action<ReceivedBatch>? Received;
    public event Action<string, string>? ReceiveFailed;
    public event Action? ClipboardCleared;
    /// <summary>Copied text, HTML or a picture, and the <see cref="CopyStamp"/> from when it began to arrive.</summary>
    public event Action<ClipContent, int>? ContentReceived;
    /// <summary>Counts the copies made here. Called on background threads.</summary>
    public Func<int>? CopyStamp { get; set; }
    /// <summary>Milliseconds since something was copied here. Called on background threads.</summary>
    public Func<int>? CopyAge { get; set; }
    private bool HasNewerCopy(int age) => age > 0 && CopyAge?.Invoke() < age;

    public void Start()
    {
        if (!Listen()) _ = Task.Run(KeepTryingToListen);
        Discovery.Start();
        _ = Task.Run(PingLoop);
    }

    /// <summary>The system may have lent the port to some other program's outgoing connection. That ends sooner or later.</summary>
    private async Task KeepTryingToListen()
    {
        try { do await Task.Delay(DiscoveryService.Retry, _stop.Token); while (!Listen()); }
        catch (OperationCanceledException) { }
    }

    private bool Listen()
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        try
        {
            s.Bind(new IPEndPoint(IPAddress.Any, _config.TransferPort));
            s.Listen(16);
            Me = Me with { Port = ((IPEndPoint)s.LocalEndPoint!).Port };
            _listener = s;
            if (_stop.IsCancellationRequested) s.Dispose();
            else _ = Task.Run(AcceptLoop);
            ListenProblem = null;
            return true;
        }
        catch (SocketException e)
        {
            ListenProblem = e.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? $"Files can't arrive because another program is using port {_config.TransferPort}. Choose a different transfer port in Settings."
                : $"Files can't arrive because the system won't let Fly use port {_config.TransferPort} ({e.SocketErrorCode}). Choose a different transfer port in Settings.";
            s.Dispose();
            return false;
        }
    }

    // ---- connections ----

    internal static void Tune(Socket s)
    {
        s.NoDelay = true;
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
        s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 3);
        s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 5);
    }

    private CancellationTokenSource Timeout(TimeSpan t, CancellationToken ct)
    {
        var c = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        c.CancelAfter(t);
        return c;
    }

    private async Task<Socket> DialAsync(IPEndPoint ep, CancellationToken ct)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            Tune(s);
            using var t = Timeout(TimeSpan.FromSeconds(5), ct);
            try { await s.ConnectAsync(ep, t.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_stop.IsCancellationRequested)
            { throw new TransferException($"No answer from {ep.Address}. Check that Fly is open on that computer and allowed through its firewall.", retry: true); }
            catch (SocketException e)
            { throw new TransferException($"Can't connect to {ep.Address} ({e.SocketErrorCode}). Check that Fly is open on that computer.", retry: true); }
            return s;
        }
        catch { s.Dispose(); throw; }
    }

    private async Task<SecureChannel> OpenSessionAsync(CancellationToken ct)
    {
        var peer = Peer ?? throw new TransferException("No computer is paired yet.");
        var key = _keys.Load(peer.DeviceId) ?? throw new TransferException("The pairing key is missing. Pair the computers again.");
        if (!IPAddress.TryParse(peer.LastIp, out var ip)) throw new TransferException("The other computer's address is unknown.");
        var ep = new IPEndPoint(ip, peer.Port);
        var s = await DialAsync(ep, ct);
        try
        {
            using var t = Timeout(HandshakeTimeout, ct);
            using var close = t.Token.Register(s.Dispose); // see SecureChannel.CloseOn
            var (ch, id) = await Handshake.ConnectSessionAsync(s, Me, key, t.Token);
            if (id.DeviceId != peer.DeviceId) { ch.Dispose(); throw new TransferException("A different computer answered at that address.", retry: true); }
            Touch(ep, id.Name, true);
            return ch;
        }
        catch { s.Dispose(); throw; }
    }

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
            try
            {
                var s = await _listener!.AcceptAsync(_stop.Token);
                if (!_handshakes.Wait(0)) { s.Dispose(); continue; }
                _ = Task.Run(() => ServeAsync(s));
            }
            catch (SocketException) { await Task.Delay(100); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
    }

    private async Task ServeAsync(Socket s)
    {
        bool holding = true;
        void Release() { if (holding) { holding = false; _handshakes.Release(); } }
        try
        {
            Tune(s);
            using var t = Timeout(HandshakeTimeout, default);
            using var close = t.Token.Register(s.Dispose); // see SecureChannel.CloseOn
            var o = await Handshake.AcceptAsync(s, t.Token);
            var from = ((IPEndPoint)s.RemoteEndPoint!).Address;
            if (o.Mode == Handshake.ModePair)
            {
                if (!(AllowPairing?.Invoke() ?? Peer is null) || Interlocked.CompareExchange(ref _pairing, 1, 0) != 0)
                { await Handshake.RefuseAsync(s, true, t.Token); return; }
                try
                {
                    using var p = await Handshake.AcceptPairAsync(s, o, Me, t.Token);
                    Release();
                    close.Dispose();
                    await CompletePairingAsync(p, from, default);
                }
                finally { Interlocked.Exchange(ref _pairing, 0); }
                return;
            }
            if (o.Mode == Handshake.ModeGuardPair)
            {
                if (Peer?.DeviceId != o.Peer.DeviceId || Environment.TickCount64 > Interlocked.Exchange(ref _guardUntil, 0) || Interlocked.CompareExchange(ref _pairing, 1, 0) != 0)
                { await Handshake.RefuseAsync(s, true, t.Token); return; }
                try
                {
                    using var p = await Handshake.AcceptPairAsync(s, o, Me, t.Token);
                    Release();
                    close.Dispose();
                    if (ConfirmPairing is not null && await Handshake.AgreeAsync(p, c => ConfirmPairing(c with { Guard = true }), _stop.Token) && Peer?.DeviceId == p.Peer.DeviceId)
                        _keys.Save(Guard.KeyId(p.Peer.DeviceId), p.PairKey);
                }
                finally { Interlocked.Exchange(ref _pairing, 0); }
                return;
            }
            if (o.Mode == Handshake.ModeGuard)
            {
                if (Peer?.DeviceId != o.Peer.DeviceId || _keys.Load(Guard.KeyId(o.Peer.DeviceId)) is not { } guardKey)
                { await Handshake.RefuseAsync(s, false, t.Token); return; }
                using var g = await Handshake.AcceptSessionAsync(s, o, Me, guardKey, t.Token);
                Release();
                await g.ExpectAsync(Msg.Input, t.Token);
                close.Dispose();
                if (AcceptGuard is { } accept) await accept(g);
                return;
            }
            if (o.Mode != Handshake.ModeSession || Peer?.DeviceId != o.Peer.DeviceId || _keys.Load(o.Peer.DeviceId) is not { } key)
            { await Handshake.RefuseAsync(s, false, t.Token); return; }
            using var ch = await Handshake.AcceptSessionAsync(s, o, Me, key, t.Token);
            Release();
            Touch(new IPEndPoint(from, o.Peer.Port), o.Peer.Name, true);
            var (type, payload) = await ch.ReceiveAsync(t.Token);
            close.Dispose(); // from here on, each kind of message has its own time limit
            switch (type)
            {
                case Msg.Ping: await ch.SendAsync(Msg.Pong, default, t.Token); break;
                case Msg.ClipClear:
                    lock (_lock) _clipboardReceive?.Cancel();
                    ClipboardCleared?.Invoke();
                    await ch.SendAsync(Msg.Pong, default, t.Token);
                    break;
                case Msg.Content:
                    await ReceiveContentAsync(ch, JsonSerializer.Deserialize(payload.Span, WireJson.Default.ContentHead) ?? throw new ProtocolException("Bad clipboard content."));
                    break;
                case Msg.Side when payload.Length == 1 && payload.Span[0] < 4:
                    SideTold?.Invoke((Edge)payload.Span[0]);
                    await ch.SendAsync(Msg.Pong, default, t.Token);
                    break;
                case Msg.InUse or Msg.Lock or Msg.TellsArrivals or Msg.Arrived:
                    Told?.Invoke(type);
                    await ch.SendAsync(Msg.Pong, default, t.Token);
                    break;
                case Msg.GuardSetup: // its pairing may ask here now; nobody else on the network can make the question pop up
                    Interlocked.Exchange(ref _guardUntil, Environment.TickCount64 + 120_000);
                    await ch.SendAsync(Msg.Pong, default, t.Token);
                    break;
                case Msg.Input: await ServeInputAsync(ch, o.Peer.DeviceId); break;
                case Msg.Offer:
                    var offer = JsonSerializer.Deserialize(payload.Span, WireJson.Default.Offer) ?? throw new ProtocolException("Bad offer.");
                    await ReceiveAsync(ch, o.Peer, offer);
                    break;
            }
        }
        catch (Exception e) when (IsConnectionError(e) || e is TransferException or CryptographicException or JsonException) { } // the caller sees the failure
        catch (Exception e) { ReceiveFailed?.Invoke("a connection", e.Message); }
        finally { Release(); s.Dispose(); }
    }

    private static bool IsConnectionError(Exception e) =>
        e is SocketException or ProtocolException or EndOfStreamException or OperationCanceledException or ObjectDisposedException;

    // ---- pairing ----

    public async Task PairAsync(IPEndPoint ep, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _pairing, 1, 0) != 0) throw new TransferException("A pairing is already in progress.");
        try
        {
            using var s = await DialAsync(ep, ct);
            using var t = Timeout(HandshakeTimeout, ct);
            using var p = await Handshake.ConnectPairAsync(s, Me, t.Token);
            if (p.Peer.DeviceId == Me.DeviceId) throw new TransferException("That address is this computer.");
            if (!await CompletePairingAsync(p, ep.Address, ct)) throw new TransferException("Pairing was cancelled or timed out.");
        }
        catch (Exception e) when (e is IOException or SocketException) { throw new TransferException("The connection was lost while pairing."); }
        finally { Interlocked.Exchange(ref _pairing, 0); }
    }

    private async Task<bool> CompletePairingAsync(Handshake.Pairing p, IPAddress address, CancellationToken ct)
    {
        if (ConfirmPairing is null || !await Handshake.AgreeAsync(p, ConfirmPairing, ct)) return false;
        if (Peer is { } old && old.DeviceId != p.Peer.DeviceId) _keys.Delete(old.DeviceId);
        if (Peer is { } before) _keys.Delete(Guard.KeyId(before.DeviceId));
        _keys.Delete(Guard.KeyId(p.Peer.DeviceId));
        _keys.Save(p.Peer.DeviceId, p.PairKey);
        Peer = new PeerRecord(p.Peer.DeviceId, p.Peer.Name, address.ToString(), p.Peer.Port, DateTime.UtcNow, DateTime.UtcNow);
        _lastSeen = DateTime.UtcNow;
        _store.SavePeer(Peer);
        PeerChanged?.Invoke();
        return true;
    }

    public void RemovePeer()
    {
        if (Peer is not { } p) return;
        _keys.Delete(p.DeviceId);
        _keys.Delete(Guard.KeyId(p.DeviceId));
        Peer = null;
        _store.SavePeer(null);
        PeerChanged?.Invoke();
    }

    /// <summary>Heartbeats aren't authenticated, so they may move the address in memory; only proven contact is saved.</summary>
    private void Touch(IPEndPoint ep, string name, bool proven)
    {
        bool changed;
        lock (_lock)
        {
            if (Peer is not { } p) return;
            var now = p with { LastIp = ep.Address.ToString(), Port = ep.Port, MachineName = name };
            changed = !Online || now != p;
            _lastSeen = DateTime.UtcNow;
            Peer = now;
            if (proven && (changed || DateTime.UtcNow - p.LastSeen > TimeSpan.FromMinutes(5)))
                try { _store.SavePeer(Peer = now with { LastSeen = DateTime.UtcNow }); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // another program looks at the file: next time
        }
        if (changed) PeerChanged?.Invoke();
    }

    /// <summary>Covers networks that block UDP, and notices when the peer goes away.</summary>
    private async Task PingLoop()
    {
        bool was = false;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                if (Peer is not null && DateTime.UtcNow - _lastSeen > TimeSpan.FromSeconds(9))
                    try { await NotifyAsync(Msg.Ping); }
                    catch (Exception e) when (IsConnectionError(e) || e is TransferException or CryptographicException) { }
                if (was != Online) { was = Online; PeerChanged?.Invoke(); }
            } while (await timer.WaitForNextTickAsync(_stop.Token));
        }
        catch (OperationCanceledException) { }
    }

    private async Task NotifyAsync(Msg type, ReadOnlyMemory<byte> payload = default)
    {
        using var ch = await OpenSessionAsync(_stop.Token);
        using var t = Timeout(HandshakeTimeout, default);
        using var close = ch.CloseOn(t.Token);
        await ch.SendAsync(type, payload, t.Token);
        await ch.ExpectAsync(Msg.Pong, t.Token);
    }

    /// <summary>Tells the peer that what it holds from us is no longer the latest copy.</summary>
    public async Task ClearPeerClipboardAsync()
    {
        var lane = _sendLanes[(int)BatchKind.Clipboard]; // in turn, so that it can't overtake or follow the wrong copy
        try
        {
            await lane.WaitAsync(_stop.Token);
            try { await NotifyAsync(Msg.ClipClear); }
            finally { lane.Release(); }
        }
        catch (Exception e) when (IsConnectionError(e) || e is TransferException or CryptographicException) { }
    }

    // ---- mouse and keyboard ----

    /// <summary>Who plays the other computer's mouse and keyboard here; null while the user doesn't want that. Asked again for every message.</summary>
    public Func<InputTarget?>? AcceptInput { get; set; }
    public Func<NoInput>? WhyNoInput { get; set; }
    private CancellationTokenSource? _inputSession;

    /// <summary>The user of the other computer chose where this one is, seen from there.</summary>
    public event Action<Edge>? SideTold;
    /// <summary>So that the choice has to be made on one computer only.</summary>
    public Task<bool> TellSideAsync(Edge side) => TellAsync(Msg.Side, new[] { (byte)side });

    /// <summary><see cref="Msg.InUse"/>: someone uses the other computer. <see cref="Msg.Lock"/>: they pressed Windows+L for this one. For the others see <see cref="InputLink.ShowsForGuard"/>.</summary>
    public event Action<Msg>? Told;
    /// <returns>False: it didn't get there. An older version hangs up on what it doesn't know.</returns>
    public async Task<bool> TellAsync(Msg what, ReadOnlyMemory<byte> payload = default)
    {
        try { await NotifyAsync(what, payload); return true; }
        catch (Exception e) when (IsConnectionError(e) || e is TransferException or CryptographicException) { return false; }
    }

    /// <summary>A connection that carries input events until one side closes it.</summary>
    public async Task<SecureChannel> OpenInputAsync(CancellationToken ct)
    {
        var ch = await OpenSessionAsync(ct);
        try
        {
            using var t = Timeout(HandshakeTimeout, ct);
            using var close = ch.CloseOn(t.Token);
            await ch.SendAsync(Msg.Input, default, t.Token);
            var (type, why) = await ch.ReceiveAsync(t.Token);
            if (type == Msg.Pong) return ch;
            throw new TransferException((why.Length > 0 ? (NoInput)why.Span[0] : NoInput.Off) switch
            {
                NoInput.Rival => "Deskflow or a similar program is running on the other computer. Stop it there first.",
                NoInput.Permission => "The other computer still needs a permission. Its Settings say which.",
                _ => "Turn it on in Fly on the other computer too",
            });
        }
        catch (EndOfStreamException) { ch.Dispose(); throw new TransferException("The other computer needs this version of Fly"); }
        catch { ch.Dispose(); throw; }
    }

    private async Task ServeInputAsync(SecureChannel ch, Guid from)
    {
        InputTarget? Allowed() => Peer?.DeviceId == from ? AcceptInput?.Invoke() : null;
        if (Allowed() is not { } target) { await ch.SendAsync(Msg.InputRefused, new[] { (byte)(WhyNoInput?.Invoke() ?? NoInput.Off) }, _stop.Token); return; }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        lock (_lock) { _inputSession?.Cancel(); _inputSession = cts; } // a reconnect replaces the old one
        using var close = ch.CloseOn(cts.Token);
        try
        {
            await ch.SendAsync(Msg.Pong, default, cts.Token);
            await InputServer.RunAsync(ch, Allowed, target, cts);
        }
        finally
        {
            bool latest;
            lock (_lock) { latest = _inputSession == cts; if (latest) _inputSession = null; }
            if (latest) target.Release(); // whatever happened: no key stays down
        }
    }

    /// <summary>Uses a connection from the other computer's <see cref="Guard"/> until it ends.</summary>
    public Func<SecureChannel, Task>? AcceptGuard { get; set; }
    private long _guardUntil; // when the other computer's announcement of a guard runs out

    /// <summary>Tells the other computer to expect the guard's pairing.</summary>
    public async Task<IPEndPoint> AnnounceGuardAsync()
    {
        try { await NotifyAsync(Msg.GuardSetup); }
        catch (EndOfStreamException) { throw new TransferException("The other computer needs this version of Fly"); }
        return new(IPAddress.Parse(Peer!.LastIp), Peer.Port);
    }

    // ---- copied text, HTML and pictures ----

    /// <summary>False: it didn't arrive, because the peer is gone or runs a version before 0.5.</summary>
    public async Task<bool> SendContentAsync(ClipContent content, CancellationToken ct, int age = 0)
    {
        var (head, body) = content.Pack();
        head = head with { Age = age };
        if (body.Length > ClipContent.Limit) throw new TransferException($"It is too large to paste on the other computer ({Format.Bytes(body.Length)}). Save it as a file and copy that.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var lane = _sendLanes[(int)BatchKind.Clipboard];
        await lane.WaitAsync(linked.Token);
        try
        {
            for (int attempt = 0; ; attempt++)
                try
                {
                    using var ch = await OpenSessionAsync(linked.Token);
                    using var t = Timeout(TimeSpan.FromSeconds(60), linked.Token);
                    using var close = ch.CloseOn(t.Token);
                    await ch.SendAsync(Msg.Content, JsonSerializer.SerializeToUtf8Bytes(head, WireJson.Default.ContentHead), t.Token);
                    try { await ch.ExpectAsync(Msg.Pong, t.Token); }
                    catch (EndOfStreamException) { return false; } // older versions hang up on what they don't know
                    await ch.SendAsync(Msg.Data, body, t.Token);
                    await ch.ExpectAsync(Msg.Pong, t.Token);
                    return true;
                }
                catch (Exception) when (linked.IsCancellationRequested) { throw new OperationCanceledException(linked.Token); }
                catch (Exception e) when (IsConnectionError(e) || e is TransferException or CryptographicException)
                {
                    if (attempt == 2 || e is CryptographicException or TransferException { Retry: false }) return false;
                    await Task.Delay(500 << attempt, linked.Token);
                }
        }
        finally { lane.Release(); }
    }

    private async Task ReceiveContentAsync(SecureChannel ch, ContentHead head)
    {
        using var cts = Timeout(TimeSpan.FromSeconds(60), default);
        using var close = ch.CloseOn(cts.Token);
        lock (_lock) { _clipboardReceive?.Cancel(); _clipboardReceive = cts; } // only the latest copy counts
        try
        {
            int stamp = CopyStamp?.Invoke() ?? 0;
            await ch.SendAsync(Msg.Pong, default, cts.Token);
            var content = ClipContent.Unpack(head, (await ch.ExpectAsync(Msg.Data, cts.Token)).Span);
            lock (_lock) cts.Token.ThrowIfCancellationRequested();
            if (!HasNewerCopy(head.Age)) ContentReceived?.Invoke(content, stamp);
            await ch.SendAsync(Msg.Pong, default, cts.Token);
        }
        finally { lock (_lock) if (_clipboardReceive == cts) _clipboardReceive = null; }
    }

    // ---- sending ----

    public async Task SendAsync(SendBatch batch, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        ct = linked.Token;
        var lane = _sendLanes[(int)batch.Offer.Kind];
        await lane.WaitAsync(ct);
        long total = batch.Offer.TotalBytes;
        var last = new TransferStatus(batch.Id, true, batch.Offer.Kind, batch.Title, 0, total, 0, 0);
        try
        {
            for (int attempt = 0; ; attempt++)
                try
                {
                    await SendOnceAsync(batch, s => { last = s; Progress?.Invoke(s); }, ct);
                    return;
                }
                catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
                catch (Exception e) when (attempt < 4 && (e is TransferException { Retry: true } || IsConnectionError(e)))
                { await Task.Delay(1000 << attempt, ct); }
                catch (Exception e) when (IsConnectionError(e)) { throw new TransferException("The connection was lost."); }
        }
        finally
        {
            lane.Release();
            Finished?.Invoke(last);
        }
    }

    private async Task SendOnceAsync(SendBatch batch, Action<TransferStatus> report, CancellationToken ct)
    {
        using var ch = await OpenSessionAsync(ct);
        await ch.SendAsync(Msg.Offer, JsonSerializer.SerializeToUtf8Bytes(batch.Offer with { Age = batch.Age }, WireJson.Default.Offer), ct);
        var reply = JsonSerializer.Deserialize((await ch.ExpectAsync(Msg.OfferReply, ct)).Span, WireJson.Default.OfferReply)!;
        if (reply.Refused is not null) throw new TransferException(reply.Refused);
        var items = batch.Offer.Items;
        if (reply.Offsets.Length != items.Count) throw new ProtocolException("Bad reply.");

        long done = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (reply.Offsets[i] < -1 || reply.Offsets[i] > items[i].Size) throw new ProtocolException("Bad resume position.");
            done += reply.Offsets[i] == -1 ? items[i].Size : reply.Offsets[i];
        }
        var meter = new ProgressMeter(report, batch.Id, true, batch.Offer.Kind, batch.Title, batch.Offer.TotalBytes, done);
        meter.Update(done, true);

        var result = ReadResultAsync(ch, ct); // may arrive early, when the receiver has to stop
        try
        {
            var head = new byte[12];
            for (int i = 0; i < items.Count && !result.IsCompleted; i++)
            {
                if (reply.Offsets[i] == -1) continue;
                await using var f = OpenSource(batch.Sources[i], items[i]);
                BinaryPrimitives.WriteInt32BigEndian(head, i);
                BinaryPrimitives.WriteInt64BigEndian(head.AsSpan(4), reply.Offsets[i]);
                await ch.SendAsync(Msg.FileStart, head, ct);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long pos = 0, size = items[i].Size, have = reply.Offsets[i];
                while (pos < size && !result.IsCompleted)
                {
                    ct.ThrowIfCancellationRequested();
                    long until = pos < have ? have : size; // first re-read, for the hash, what the receiver already has
                    int n = f.Read(ch.ChunkBuffer.Span[..(int)Math.Min(SecureChannel.ChunkSize, until - pos)]);
                    if (n == 0) throw SourceChanged(items[i]);
                    hash.AppendData(ch.ChunkBuffer.Span[..n]);
                    pos += n;
                    if (pos <= have) continue;
                    await ch.SendChunkAsync(n, ct);
                    meter.Update(done += n);
                }
                if (result.IsCompleted) break;
                if (File.GetLastWriteTimeUtc(batch.Sources[i]).Ticks != items[i].MTime) throw SourceChanged(items[i]);
                await ch.SendAsync(Msg.FileEnd, hash.GetHashAndReset(), ct);
            }
            if (!result.IsCompleted) await ch.SendAsync(Msg.BatchEnd, default, ct);
        }
        catch (Exception e) when (e is SocketException && !ct.IsCancellationRequested)
        {
            // The receiver may have said why before it closed.
            if (await Task.WhenAny(result, Task.Delay(3000, ct)) != result || !result.IsCompletedSuccessfully) throw;
        }
        var r = await result;
        if (r.Error is not null) throw new TransferException(r.Error, r.Retry);
        meter.Update(done, true);
    }

    private static async Task<BatchResult> ReadResultAsync(SecureChannel ch, CancellationToken ct) =>
        JsonSerializer.Deserialize((await ch.ExpectAsync(Msg.Result, ct)).Span, WireJson.Default.BatchResult)!;

    private static TransferException SourceChanged(OfferItem i) => new($"{i.Path} changed while it was being sent. Send it again.");

    private static FileStream OpenSource(string path, OfferItem item)
    {
        try
        {
            var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0, FileOptions.SequentialScan);
            if (f.Length == item.Size && File.GetLastWriteTimeUtc(path).Ticks == item.MTime) return f;
            f.Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new TransferException($"Can't read {item.Path}: {e.Message}"); }
        throw SourceChanged(item);
    }

    // ---- receiving ----

    private async Task ReceiveAsync(SecureChannel ch, Identity peer, Offer offer)
    {
        if (offer.Kind == BatchKind.Clipboard && HasNewerCopy(offer.Age))
        {
            await ch.SendAsync(Msg.OfferReply, JsonSerializer.SerializeToUtf8Bytes(new OfferReply("Something newer was copied there.", []), WireJson.Default.OfferReply), _stop.Token);
            await ch.FinishAsync();
            return;
        }
        string title = "files";
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? key = null;
        TransferStatus? last = null;
        var id = Guid.NewGuid();
        bool userCancelled = false;
        bool clip = offer.Kind == BatchKind.Clipboard;
        try
        {
            var root = clip ? _clipboardRoot : _config.ReceiveFolder;
            using var batch = new ReceiveBatch(root, peer.DeviceId, offer);
            var tops = offer.Items.Where(i => !i.Path.Contains('/')).ToList();
            title = tops.Count == 1 ? tops[0].Path : $"{tops.Count} items";

            // A reconnect can arrive before the broken connection is noticed: end the old one first.
            while (true)
            {
                (CancellationTokenSource Cts, Task Done) old;
                lock (_lock)
                    if (!_receiving.TryGetValue(batch.Key, out old))
                    {
                        _receiving[key = batch.Key] = (cts, finished.Task);
                        if (clip) { _clipboardReceive?.Cancel(); _clipboardReceive = cts; }
                        break;
                    }
                old.Cts.Cancel();
                await old.Done;
            }

            lock (_lock) _cancelReceive[id] = () => { userCancelled = true; cts.Cancel(); };
            var offsets = batch.Prepare();
            var meter = new ProgressMeter(s => { last = s; Progress?.Invoke(s); }, id, false, offer.Kind, title, offer.TotalBytes, batch.Received);
            meter.Update(batch.Received, true);
            await ch.SendAsync(Msg.OfferReply, JsonSerializer.SerializeToUtf8Bytes(new OfferReply(null, offsets), WireJson.Default.OfferReply), cts.Token);
            for (bool more = true; more;)
            {
                var (type, p) = await ch.ReceiveAsync(cts.Token);
                switch (type)
                {
                    case Msg.Data: batch.Write(p.Span); meter.Update(batch.Received); break;
                    case Msg.FileStart when p.Length == 12:
                        batch.Begin(BinaryPrimitives.ReadInt32BigEndian(p.Span), BinaryPrimitives.ReadInt64BigEndian(p.Span[4..]), cts.Token); break;
                    case Msg.FileEnd: batch.End(p.Span); break;
                    case Msg.BatchEnd: more = false; break;
                    default: throw new ProtocolException($"Unexpected {type}.");
                }
            }
            var paths = batch.Finish(clip ? Path.Combine(root, Guid.NewGuid().ToString("N")) : root);
            meter.Update(batch.Received, true);
            if (!clip || !cts.IsCancellationRequested)
                Received?.Invoke(new ReceivedBatch(offer.Kind, title, paths, offer.TotalBytes, peer.Name));
            await SendResult(new BatchResult(null, false));
        }
        catch (OperationCanceledException) when (userCancelled && last is not null)
        {
            await SendResult(new BatchResult($"Cancelled on {Me.Name}.", false));
        }
        catch (Exception e) when (e is TransferException or UnauthorizedAccessException or IOException and not (ProtocolException or EndOfStreamException))
        {
            bool started = last is not null;
            if (e is not TransferException { Retry: true })
            {
                ReceiveFailed?.Invoke(title, e.Message);
            }
            var why = $"{Me.Name}: {e.Message}";
            if (started) await SendResult(new BatchResult(why, e is TransferException { Retry: true }));
            else
            {
                await ch.SendAsync(Msg.OfferReply, JsonSerializer.SerializeToUtf8Bytes(new OfferReply(why, []), WireJson.Default.OfferReply), _stop.Token);
                await ch.FinishAsync();
            }
        }
        finally
        {
            lock (_lock)
            {
                _cancelReceive.Remove(id);
                if (key is not null) _receiving.Remove(key);
                if (_clipboardReceive == cts) _clipboardReceive = null;
            }
            finished.SetResult();
            if (last is not null) Finished?.Invoke(last);
        }

        async Task SendResult(BatchResult r)
        {
            try
            {
                await ch.SendAsync(Msg.Result, JsonSerializer.SerializeToUtf8Bytes(r, WireJson.Default.BatchResult), _stop.Token);
                await ch.FinishAsync();
            }
            catch (SocketException) { }
        }
    }

    /// <summary>Stops one incoming transfer and tells the sender not to try again.</summary>
    public void CancelReceive(Guid id)
    {
        Action? cancel;
        lock (_lock) cancel = _cancelReceive.GetValueOrDefault(id);
        cancel?.Invoke();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener?.Dispose();
        Discovery.Dispose();
    }
}
