using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Fly;

/// <summary>
/// Shares the mouse and keyboard with the paired computer. Off unless the user turns it on, on both computers.
/// Each side that is on keeps a connection of its own to the other one, so that crossing the edge takes no time
/// and a file transfer can't stand in the way.
/// </summary>
internal sealed class InputLink : IDisposable
{
    private static readonly TimeSpan AwayPing = TimeSpan.FromMilliseconds(250), IdlePing = TimeSpan.FromSeconds(2);
    /// <summary>Silence for this long during a visit ends it on both sides.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    private readonly TransferNode _node;
    private readonly IInputSystem _system;
    private readonly AppConfig _config;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _lock = new();
    private readonly InputOut _outbox = new(); // under the lock
    private readonly AutoResetEvent _say = new(false);
    private readonly Steadily _steady;
    private volatile bool _laneWorks;
    private long _unanswered, _peakUntil;
    private double _peak;
    private readonly SemaphoreSlim _some = new(0);
    private readonly double[] _trips = new double[1000]; // milliseconds, during visits
    private int _tripCount;
    private volatile bool _connected;
    private long _heard;
    private CancellationTokenSource? _session;
    private readonly SemaphoreSlim _wake = new(0);
    private Guarded? _guard;
    private volatile bool _guarded;
    private sealed record Guarded(SecureChannel Channel, TaskCompletionSource Done);
    /// <summary>The other computer's lock screen and UAC prompts can be used too.</summary>
    public bool UsesGuard => _guarded && _connected;

    private volatile bool _tells; // the other computer's Fly wants to hear of arrivals
    private long _saidSo;
    private object? _toldBy;
    /// <summary>
    /// This computer's guard moves the pointer, but Fly shows where it arrives: the guard may be older and not know the effect that the
    /// user chose. The other computer tells of each arrival. Not on the lock screen and in UAC prompts, where only the guard can draw.
    /// </summary>
    public bool ShowsForGuard => _toldBy is Guid by && by == _node.Peer?.DeviceId && _system.OnDesktop;

    private void OnTold(Msg what)
    {
        if (what is not (Msg.TellsArrivals or Msg.Arrived)) return;
        _toldBy = _node.Peer?.DeviceId;
        if (what == Msg.Arrived && _config.ShareInput && _system.OnDesktop) _system.ShowArrival();
    }

    /// <summary>Says now and then that it will tell of arrivals, because the other computer's Fly may have started again. An older one doesn't understand.</summary>
    private void SayThatItTells()
    {
        long now = Environment.TickCount64;
        if (Source.Away || !_node.Online || _saidSo != 0 && now - _saidSo < 30_000) return;
        _saidSo = now;
        _ = Task.Run(async () => { if (await _node.TellAsync(Msg.TellsArrivals)) _tells = true; });
    }

    public InputSource Source { get; }
    public InputTarget Target { get; }
    /// <summary>One line for the settings page.</summary>
    public string Status
    {
        get => _config.ShareInput && _system.Problem is { } p ? p : Source.Blocked && _connected ? "An administrator window is in front. Click another window, then the mouse can cross." : field;
        private set;
    } = "";
    /// <summary>What keeps the mouse from crossing although the other computer is in reach, or null.</summary>
    public string? Trouble => !_config.ShareInput ? null : _system.Problem ?? (_connected || !_node.Online || Status.Length == 0 ? null : Status);
    public bool InUse => Source.Away || Target.Active;

    /// <summary>Something that the user can't see keeps the mouse or keyboard from working. Each is told now and then, not every time.</summary>
    public event Action<InputNotice>? Noticed;
    private readonly long[] _told = new long[5]; // when it may be told again
    private void Tell(InputNotice what)
    {
        long now = Environment.TickCount64, next = Interlocked.Read(ref _told[(int)what]);
        if (now >= next && Interlocked.CompareExchange(ref _told[(int)what], now + 600_000, next) == next) Noticed?.Invoke(what);
    }

    public InputLink(TransferNode node, IInputSystem system, AppConfig config)
    {
        (_node, _system, _config, _steady) = (node, system, config, new(system));
        Source = new InputSource(system, () => config.PeerSide, () => _connected && !Target!.Active, Push, StopHere, How);
        Target = new InputTarget(system, () => Source.Away || Source.JustBack || !config.ShareInput, Source.Holds, How);
        Source.Held += () => Tell(InputNotice.AdministratorHere);
        Source.LockAsked += () => _ = Task.Run(() => node.TellAsync(Msg.Lock));
        Target.Dropped += () => Tell(InputNotice.CantType);
        Target.LockedOut += () => Tell(InputNotice.LockedHere);
        system.Interrupted += Interrupt;
        AppDomain.CurrentDomain.UnhandledException += OnCrash;
        node.AcceptInput = () => config.ShareInput && system.CanPlay && system.Rival() is null ? Target : null;
        node.WhyNoInput = () => !config.ShareInput ? NoInput.Off : system.Rival() is not null ? NoInput.Rival : NoInput.Permission;
        node.AcceptGuard = UseGuardAsync;
        node.Told += OnTold;
        Apply();
        _ = Task.Run(RunAsync);
    }

    /// <summary>Where the shortcut can't take the mouse over, it can't be the only way.</summary>
    private Crossing How() => _config.Crossing == Crossing.Shortcut && !_system.HearsShortcut ? Crossing.Push : _config.Crossing;

    private ArrivalLook? _ring;

    /// <summary>The setting changed.</summary>
    public void Apply()
    {
        var ring = new ArrivalLook(_config.ArrivalRing, _config.ArrivalEffect);
        if (ring != _ring)
        {
            bool chosen = _ring is not null;
            _system.Ring = _ring = ring;
            if (chosen && _system.SeesPointer) _system.ShowArrival(); // so that the user sees what they chose
        }
        if (!_config.ShareInput) { Source.Return(); Target.Release(); lock (_lock) _session?.Cancel(); }
        _system.Listen(_config.ShareInput ? Source : null);
    }

    /// <summary>The shortcut on the keyboard of the computer that is being used from the other one.</summary>
    private bool StopHere()
    {
        if (!Target.Active) return false;
        _ = Task.Run(Target.End); // never wait in the hook: the target may be waiting for the hook itself
        return true;
    }

    /// <summary>Locked, asleep, or an administrator prompt: everything goes back to where it belongs. Doesn't wait.</summary>
    public void Interrupt()
    {
        Source.Interrupt();
        _ = Task.Run(Target.End);
    }

    private void OnCrash(object s, UnhandledExceptionEventArgs e) => Target.Release();

    /// <summary>Called by the input hook, so it only notes the event and wakes whoever sends it.</summary>
    private void Push(InputEvent e)
    {
        lock (_lock)
        {
            if (!_connected) return;
            if (e.Kind == InputKind.Enter) Interlocked.Exchange(ref _heard, Stopwatch.GetTimestamp()); // the rest before it was no silence
            _outbox.Add(e);
            if (e.Kind == InputKind.Enter && _guarded && _tells) _ = Task.Run(() => _node.TellAsync(Msg.Arrived));
            if (_outbox.Lane) _say.Set();
            if (_outbox.Waiting == 0 && Fast) return; // TCP needn't carry this movement
        }
        WakeTcp();
    }

    private void WakeTcp() { if (_some.CurrentCount == 0) _some.Release(); }

    /// <summary>The fast lane gets through. When answers stay away, TCP carries the movements, too, until they come again.</summary>
    private bool Fast => _laneWorks && (Interlocked.Read(ref _unanswered) is var u && u == 0 || Stopwatch.GetElapsedTime(u).TotalMilliseconds < 150);
    internal bool UsesLane => Fast; // for tests

    /// <summary>The other computer's guard connected. It is used in place of the normal connection until it ends.</summary>
    private async Task UseGuardAsync(SecureChannel ch)
    {
        if (!_config.ShareInput || _system.Rival() is not null) { await ch.SendAsync(Msg.InputRefused, default, _stop.Token); return; }
        await ch.SendAsync(Msg.Pong, default, _stop.Token);
        var g = new Guarded(ch, new(TaskCreationOptions.RunContinuationsAsynchronously));
        Guarded? old;
        lock (_lock)
        {
            (old, _guard) = (_guard, g);
            if (_guarded || !Source.Away) _session?.Cancel(); // a visit through the normal connection isn't interrupted
        }
        old?.Done.TrySetResult();
        _wake.Release();
        await g.Done.Task.WaitAsync(_stop.Token);
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Guarded? guard;
            lock (_lock) { guard = _guard; _guarded = guard is not null; }
            try
            {
                if (!_config.ShareInput) Status = "";
                else if (_system.Rival() is { } rival) Status = $"{rival} is running. Stop it on this computer first, so that the two don't fight over the mouse.";
                else if (guard is not null) await SessionAsync(guard.Channel);
                else if (!_node.Online) Status = "Waiting for the other computer";
                else await SessionAsync();
            }
            catch (Exception) when (_stop.IsCancellationRequested) { return; }
            catch (OperationCanceledException) when (_guard is { } next && next != guard) { } // the guard takes over
            catch (Exception e) when (e is TransferException or SocketException or IOException or OperationCanceledException or CryptographicException or ObjectDisposedException)
            { Status = e is TransferException ? e.Message : "The connection was lost. Trying again…"; }
            finally
            {
                lock (_lock) { _connected = false; _outbox.Clear(); if (_guard == guard) _guard = null; }
                Source.Return();
                guard?.Done.TrySetResult();
            }
            try { await _wake.WaitAsync(1500, _stop.Token); } catch (OperationCanceledException) { }
        }
    }

    private async Task SessionAsync(SecureChannel? guard = null)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        lock (_lock) { if (_guard != null && guard is null) return; _session = cts; }
        try
        {
            using var ch = guard ?? await _node.OpenInputAsync(cts.Token);
            using var close = ch.CloseOn(cts.Token);
            Interlocked.Exchange(ref _heard, Stopwatch.GetTimestamp());
            lock (_lock) { _outbox.Clear(); _connected = true; }
            using var lane = OpenLane(ch);
            ShowStatus();
            var listen = ListenAsync(ch, lane, cts.Token);
            _ = listen.ContinueWith(_ => WakeTcp(), TaskScheduler.Default); // closed: hear of it now and not with the next ping, or the mouse crosses into nothing
            try { await SpeakAsync(ch, guard, lane, listen, cts.Token); }
            finally
            {
                cts.Cancel();
                lock (_lock) { _connected = false; _outbox.Clear(); }
                Source.Return(); // first of all: closing the lane takes up to half a second
                _say.Set();
                try { await listen; } catch (Exception) { }
            }
        }
        finally { _laneWorks = false; lock (_lock) _session = null; }
    }

    /// <summary>Offered with the first ping. Without it everything goes through TCP.</summary>
    private InputLane? OpenLane(SecureChannel ch)
    {
        (_laneWorks, _unanswered) = (false, 0);
        try { return new InputLane(ch, HearLane); }
        catch (SocketException) { return null; }
    }

    // Milliseconds between datagrams: while the mouse moves, until something is confirmed, while the mouse rests (so that no
    // Wi-Fi radio falls asleep and makes the next movement wait), and after it rested long.
    private const int Moving = 3, Unconfirmed = 20, Resting = 40, Long = 250, AtHome = 2000;

    /// <summary>The thread that sends through the fast lane.</summary>
    private void SpeakFast(InputLane lane, CancellationToken ct)
    {
        var buffer = new byte[InputOut.DatagramSize];
        long said = 0, used = 0;
        while (!ct.IsCancellationRequested)
        {
            int n = 0;
            double wait;
            bool late;
            lock (_lock)
            {
                if (!_outbox.Lane) return;
                long now = Stopwatch.GetTimestamp();
                if (_outbox.Unsaid) used = now;
                double since = Stopwatch.GetElapsedTime(said, now).TotalMilliseconds;
                wait = (_outbox.Urgent ? 0 : _outbox.Unsaid ? Moving : !_outbox.Confirmed ? Unconfirmed : !Source.Away ? AtHome : Stopwatch.GetElapsedTime(used, now).TotalSeconds < 30 ? Resting : Long) - since;
                if (wait < 0.3)
                {
                    n = _outbox.Write(buffer, now);
                    said = now;
                    Interlocked.CompareExchange(ref _unanswered, now, 0);
                }
                late = _outbox.Untold && !Fast;
            }
            if (late) WakeTcp();
            if (n > 0) lane.Send(buffer.AsSpan(0, n));
            else _say.WaitOne((int)Math.Ceiling(wait));
        }
    }

    private void HearLane(InputLane lane, ReadOnlyMemory<byte> m)
    {
        var p = m.Span;
        if (p.Length == 0) return; // it only opened the way
        if (p.Length is not (16 or 16 + InputServer.BackSize)) throw new ProtocolException("Bad answer.");
        long now = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref _heard, now);
        Interlocked.Exchange(ref _unanswered, 0);
        _laneWorks = true;
        lock (_lock) _outbox.Confirm(BinaryPrimitives.ReadInt32BigEndian(p[8..]), BinaryPrimitives.ReadInt32BigEndian(p[12..]));
        if (Source.Away) Trip(Stopwatch.GetElapsedTime(BinaryPrimitives.ReadInt64BigEndian(p), now).TotalMilliseconds);
        if (p.Length > 16) ComeBack(p[16..]);
    }

    /// <summary>Keeps the worst of each tenth of a second.</summary>
    private void Trip(double ms)
    {
        _peak = Math.Max(_peak, ms);
        if (Environment.TickCount64 < _peakUntil) return;
        _trips[_tripCount++ % _trips.Length] = _peak;
        (_peak, _peakUntil) = (0, Environment.TickCount64 + 100);
    }

    private async Task SpeakAsync(SecureChannel ch, SecureChannel? guard, InputLane? lane, Task listen, CancellationToken ct)
    {
        var buffer = new byte[InputEvent.Size * InputEvent.MaxBatch];
        var stamp = new byte[11];
        long pinged = 0, kept = 0, looked = Stopwatch.GetTimestamp();
        while (true)
        {
            if (pinged != 0) await _some.WaitAsync(Source.Away ? AwayPing : IdlePing, ct);
            _steady.Use(Source.Away);
            if (listen.IsCompleted) await listen; // tells why
            int n = 0;
            lock (_lock)
            {
                if (_outbox is { Lane: true, Untold: true } && !Fast) _outbox.Tell();
                n = _outbox.Take(buffer);
                if (_outbox.Waiting > 0) WakeTcp();
            }
            if (n > 0) await ch.SendAsync(Msg.Data, buffer.AsMemory(0, n), ct);
            UseWaitingGuard();
            if (guard is not null) SayThatItTells();
            if (guard is null && Volatile.Read(ref _guard) is { } waiting && Stopwatch.GetElapsedTime(kept) > IdlePing)
            {
                kept = Stopwatch.GetTimestamp(); // it would give up without a sign of life
                try { await waiting.Channel.SendAsync(Msg.Ping, stamp.AsMemory(0, 8), _stop.Token); } // never cut off halfway by the end of this session
                catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
                {
                    lock (_lock) if (_guard == waiting) _guard = null; // it comes again by itself
                    waiting.Done.TrySetResult();
                }
            }
            if (Stopwatch.GetElapsedTime(pinged) >= (Source.Away ? AwayPing : IdlePing) * 0.9)
            {
                pinged = Stopwatch.GetTimestamp();
                BinaryPrimitives.WriteInt64BigEndian(stamp, pinged);
                bool offers = lane is not null && !_outbox.Lane;
                if (offers) (stamp[8], stamp[9], stamp[10]) = (InputServer.Offer, (byte)(lane!.Port >> 8), (byte)lane.Port);
                await ch.SendAsync(Msg.Ping, stamp.AsMemory(0, offers ? 11 : 8), ct);
            }
            if (Stopwatch.GetElapsedTime(Interlocked.Read(ref _heard)) > (Source.Away ? Patience : IdlePing * 3)) throw new IOException("Silence.");
            if (!Source.Away && Stopwatch.GetElapsedTime(looked) > IdlePing * 2)
            {
                looked = Stopwatch.GetTimestamp();
                if (_system.Rival() is not null) return;
            }
        }
    }

    private async Task ListenAsync(SecureChannel ch, InputLane? lane, CancellationToken ct)
    {
        while (true)
        {
            var (type, p) = await ch.ReceiveAsync(ct);
            Interlocked.Exchange(ref _heard, Stopwatch.GetTimestamp());
            if (type == Msg.Pong && p.Length is 8 or 11)
            {
                if (lane is not null && !_outbox.Lane && p.Length == 11 && p.Span[8] == InputServer.Taken)
                {
                    lane.Connect(ch.There.Address, p.Span[9] << 8 | p.Span[10]);
                    lock (_lock) _outbox.UseLane();
                    new Thread(() => SpeakFast(lane, ct)) { IsBackground = true, Name = "Input out", Priority = ThreadPriority.Highest }.Start();
                }
                if (!Source.Away) continue;
                if (!_laneWorks) _trips[_tripCount++ % _trips.Length] = Stopwatch.GetElapsedTime(BinaryPrimitives.ReadInt64BigEndian(p.Span)).TotalMilliseconds;
                ShowStatus();
            }
            else if (type == Msg.InputBack && (p.Length is 8 or 16))
                ComeBack(p.Span);
            else throw new ProtocolException($"Unexpected {type}.");
        }
    }

    /// <summary>The other computer ended a visit. May be told more than once.</summary>
    private void ComeBack(ReadOnlySpan<byte> p)
    {
        int along = BinaryPrimitives.ReadInt32BigEndian(p[4..]);
        bool crossed = along is >= 0 and <= 65535;
        (int, int)? used = crossed && p.Length == InputServer.BackSize ? (BinaryPrimitives.ReadInt32BigEndian(p[8..]), BinaryPrimitives.ReadInt32BigEndian(p[12..])) : null;
        int visit = BinaryPrimitives.ReadInt32BigEndian(p);
        if (along is InputTarget.Locked or InputTarget.Administrator && Source.Away && visit == Source.Visit && Volatile.Read(ref _guard) is null)
            Tell(along == InputTarget.Locked ? InputNotice.PeerLocked : InputNotice.PeerAdministrator);
        Source.Return(crossed ? along : null, visit, used);
        UseWaitingGuard();
    }

    /// <summary>A guard that connected during a visit takes over as soon as that is over.</summary>
    private void UseWaitingGuard() { lock (_lock) if (_guard is not null && !_guarded && !Source.Away) _session?.Cancel(); }

    /// <summary>Round trips during visits, in milliseconds.</summary>
    public (double Typical, double Slow, double Worst, int Count) Delay()
    {
        var t = _trips[..Math.Min(_tripCount, _trips.Length)];
        Array.Sort(t);
        return t.Length == 0 ? default : (t[t.Length / 2], t[(int)(t.Length * 0.95)], t[^1], t.Length);
    }

    private void ShowStatus() => Status = (How() == Crossing.Shortcut ? "Ready. Ctrl+Alt+Backspace switches." : _system.HearsShortcut ? "Ready. Ctrl+Alt+Backspace also switches." : "Ready. Ctrl+Alt+Backspace brings the mouse back.") + (_guarded ? " The other computer's lock screen works too." : "") +
        (Delay() is { Count: > 0 } d ? $"\nRound trip: {d.Typical:0.0} ms, 95% under {d.Slow:0.0} ms, worst {d.Worst:0} ms" : "");

    public void Dispose()
    {
        _system.Interrupted -= Interrupt;
        _node.Told -= OnTold;
        AppDomain.CurrentDomain.UnhandledException -= OnCrash;
        _stop.Cancel();
        Source.Return();
        Target.Release();
        _steady.Dispose();
        _system.Dispose();
    }
}
