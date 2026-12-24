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
    private readonly List<InputEvent> _queue = [];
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

    public InputLink(TransferNode node, IInputSystem system, AppConfig config)
    {
        (_node, _system, _config) = (node, system, config);
        Source = new InputSource(system, () => config.PeerSide, () => _connected && !Target!.Active, Push, StopHere, How);
        Target = new InputTarget(system, () => Source.Away || Source.JustBack || !config.ShareInput, Source.Holds, How);
        system.Interrupted += Interrupt;
        AppDomain.CurrentDomain.UnhandledException += OnCrash;
        node.AcceptInput = () => config.ShareInput && system.CanPlay && system.Rival() is null ? Target : null;
        node.WhyNoInput = () => !config.ShareInput ? NoInput.Off : system.Rival() is not null ? NoInput.Rival : NoInput.Permission;
        node.AcceptGuard = UseGuardAsync;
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

    /// <summary>Called by the input hook. Movements that wait for the network are added up, so they never pile up.</summary>
    private void Push(InputEvent e)
    {
        lock (_lock)
        {
            if (!_connected) return;
            if (e.Kind == InputKind.Move && _queue.Count > 0 && _queue[^1] is { Kind: InputKind.Move } m) { _queue[^1] = new(InputKind.Move, m.A + e.A, m.B + e.B); return; }
            _queue.Add(e);
        }
        _some.Release();
    }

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
                lock (_lock) { _connected = false; _queue.Clear(); if (_guard == guard) _guard = null; }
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
            lock (_lock) { _queue.Clear(); _connected = true; }
            ShowStatus();
            var listen = ListenAsync(ch, cts.Token);
            try { await SpeakAsync(ch, listen, cts.Token); }
            finally { cts.Cancel(); try { await listen; } catch (Exception) { } }
        }
        finally { lock (_lock) _session = null; }
    }

    private async Task SpeakAsync(SecureChannel ch, Task listen, CancellationToken ct)
    {
        var buffer = new byte[InputEvent.Size * InputEvent.MaxBatch];
        var stamp = new byte[8];
        long pinged = 0, looked = Stopwatch.GetTimestamp();
        while (true)
        {
            await _some.WaitAsync(Source.Away ? AwayPing : IdlePing, ct);
            if (listen.IsCompleted) await listen; // tells why
            int n = 0;
            lock (_lock)
            {
                n = Math.Min(_queue.Count, InputEvent.MaxBatch);
                for (int i = 0; i < n; i++) _queue[i].Write(buffer.AsSpan(i * InputEvent.Size));
                _queue.RemoveRange(0, n);
                if (_queue.Count > 0) _some.Release();
            }
            if (n > 0) await ch.SendAsync(Msg.Data, buffer.AsMemory(0, n * InputEvent.Size), ct);
            if (Stopwatch.GetElapsedTime(pinged) >= (Source.Away ? AwayPing : IdlePing) * 0.9)
            {
                pinged = Stopwatch.GetTimestamp();
                BinaryPrimitives.WriteInt64BigEndian(stamp, pinged);
                await ch.SendAsync(Msg.Ping, stamp, ct);
            }
            if (Stopwatch.GetElapsedTime(Interlocked.Read(ref _heard)) > (Source.Away ? Patience : IdlePing * 3)) throw new IOException("Silence.");
            if (!Source.Away && Stopwatch.GetElapsedTime(looked) > IdlePing * 2)
            {
                looked = Stopwatch.GetTimestamp();
                if (_system.Rival() is not null) return;
            }
        }
    }

    private async Task ListenAsync(SecureChannel ch, CancellationToken ct)
    {
        while (true)
        {
            var (type, p) = await ch.ReceiveAsync(ct);
            Interlocked.Exchange(ref _heard, Stopwatch.GetTimestamp());
            if (type == Msg.Pong && p.Length == 8)
            {
                if (!Source.Away) continue;
                _trips[_tripCount++ % _trips.Length] = Stopwatch.GetElapsedTime(BinaryPrimitives.ReadInt64BigEndian(p.Span)).TotalMilliseconds;
                ShowStatus();
            }
            else if (type == Msg.InputBack && (p.Length is 8 or 16))
            {
                int along = BinaryPrimitives.ReadInt32BigEndian(p.Span[4..]);
                (int, int)? used = p.Length == 16 ? (BinaryPrimitives.ReadInt32BigEndian(p.Span[8..]), BinaryPrimitives.ReadInt32BigEndian(p.Span[12..])) : null;
                Source.Return(along is >= 0 and <= 65535 ? along : null, BinaryPrimitives.ReadInt32BigEndian(p.Span), used);
            }
            else throw new ProtocolException($"Unexpected {type}.");
        }
    }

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
        AppDomain.CurrentDomain.UnhandledException -= OnCrash;
        _stop.Cancel();
        Source.Return();
        Target.Release();
        _system.Dispose();
    }
}
