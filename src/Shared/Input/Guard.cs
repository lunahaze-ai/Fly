using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Fly;

/// <summary>What the guard on this computer knows about the computer that may use it.</summary>
/// <param name="Me">This computer's device id.</param> <param name="Peer">The other one's.</param>
internal sealed record GuardPeer(Guid Me, string Name, Guid Peer, byte[] Key);

/// <summary>
/// The guard is a part of Fly that runs with the system's rights, so that the other computer's mouse and keyboard also work on
/// the lock screen and in UAC prompts. Any program of the user could talk to the normal Fly or read its key, and could then
/// confirm a UAC prompt by itself. So the guard has a key of its own, which only the system can read, and an encrypted
/// connection of its own, straight to the other computer. Nothing that arrives any other way is ever played.
/// </summary>
internal static class Guard
{
    /// <summary>Raised when the installed guard has to be replaced.</summary>
    public const int Version = 6;
    /// <summary>For the guard's log.</summary>
    public static Action<string> Log = _ => { };

    /// <summary>Where the controlling computer keeps the guard's key, next to the normal one.</summary>
    public static Guid KeyId(Guid device) => new(CryptoService.Hash("Fly guard v1"u8.ToArray(), device.ToByteArray()).AsSpan(0, 16));

    /// <summary>Agrees on the guard's key. The user compares a code, because the address comes from a program that isn't trusted.</summary>
    /// <returns>The key, or null when the user or the other side said no.</returns>
    public static async Task<byte[]?> PairAsync(IPEndPoint address, Guid me, string name, Guid peer, Func<PairingPrompt, Task<bool>> confirm, CancellationToken ct)
    {
        using var s = await DialAsync(address, ct);
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(10));
        using var close = t.Token.Register(s.Dispose); // see SecureChannel.CloseOn
        using var p = await Handshake.ConnectPairAsync(s, new Identity(me, Handshake.CleanName(name), 0), t.Token, Handshake.ModeGuardPair);
        if (p.Peer.DeviceId != peer) throw new TransferException("A different computer answered at that address.");
        close.Dispose();
        return await Handshake.AgreeAsync(p, confirm, ct) ? p.PairKey : null;
    }

    public static async Task<Socket> DialAsync(IPEndPoint address, CancellationToken ct)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            TransferNode.Tune(s);
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
            t.CancelAfter(TimeSpan.FromSeconds(5));
            using var close = t.Token.Register(s.Dispose);
            await SecureChannel.ConnectAsync(s, address, t.Token);
            return s;
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            s.Dispose();
            ct.ThrowIfCancellationRequested();
            throw new TransferException($"No answer from {address.Address}. Check that Fly is open on that computer.", retry: true);
        }
        catch { s.Dispose(); throw; }
    }
}

/// <summary>Keeps the guard's connection to the other computer and plays what comes through it.</summary>
/// <param name="address">Where the other computer is. Need not be trusted: only the holder of the key can answer there.</param>
/// <param name="allowed">Whether the user wants to share now. Asked again for every message.</param>
internal sealed class GuardLink(GuardPeer peer, IInputSystem system, InputTarget target, Func<IPEndPoint?> address, Func<bool> allowed)
{
    private readonly SemaphoreSlim _wake = new(0);
    public volatile bool Connected;

    /// <summary>Something changed: try again at once.</summary>
    public void Wake() { if (_wake.CurrentCount == 0) _wake.Release(); }

    private bool Allowed() => allowed() && system.Rival() is null;

    public async Task RunAsync(CancellationToken ct)
    {
        int wait = 0;
        string? said = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (Allowed() && address() is { } to && await ServeAsync(to, ct)) wait = 0;
            }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) when (e is TransferException or SocketException or IOException or OperationCanceledException or CryptographicException or ObjectDisposedException)
            {
                var what = $"{e.GetType().Name}{(e is SocketException x ? $" {x.SocketErrorCode}" : "")}";
                if (Connected) said = null;
                if (what != said) Guard.Log(said = what); // the other computer may be off all night
            }
            finally { if (Connected) wait = 0; Connected = false; }
            wait = Math.Min(wait + 2000, 15_000);
            try { await _wake.WaitAsync(wait, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task<bool> ServeAsync(IPEndPoint to, CancellationToken stop)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        using var s = await Guard.DialAsync(to, cts.Token);
        Guard.Log("Reached the other computer");
        using var close = cts.Token.Register(s.Dispose); // see SecureChannel.CloseOn
        var (ch, id) = await Handshake.ConnectSessionAsync(s, new Identity(peer.Me, Handshake.CleanName(peer.Name), 0), peer.Key, cts.Token, Handshake.ModeGuard);
        using var _ = ch;
        if (id.DeviceId != peer.Peer) return false;
        await ch.SendAsync(Msg.Input, default, cts.Token);
        if ((await ch.ReceiveAsync(cts.Token)).Type != Msg.Pong) return false; // sharing is off there
        Connected = true;
        Guard.Log("Connected");
        try { await InputServer.RunAsync(ch, () => Allowed() ? target : null, target, cts); }
        finally { target.Release(); } // whatever happened: no key stays down
        return true;
    }
}

/// <summary>The side of an input connection that plays the events.</summary>
internal static class InputServer
{
    public const int BackSize = 16;
    /// <summary>Marks a ping that offers an <see cref="InputLane"/>, and the answer that takes it. The port follows. Older versions only repeat the ping.</summary>
    public const byte Offer = (byte)'F', Taken = (byte)'G';
    /// <summary>Movements are confirmed this often at most, in milliseconds: the air is shared with everything else.</summary>
    private const int Answer = 8;

    /// <param name="cts">Its cancellation has to close the connection. Its time limit is set here. The caller releases the target afterwards.</param>
    public static async Task RunAsync(SecureChannel ch, Func<InputTarget?> allowed, InputTarget target, CancellationTokenSource cts)
    {
        target.Release();
        var input = new InputIn(target);
        using var one = new SemaphoreSlim(1); // the fast lane has something to send now and then, too
        using var steady = new Steadily(target.System);
        InputLane? lane = null;
        var answer = new byte[16 + BackSize]; // lane's thread only
        long answered = 0;
        try
        {
            while (true)
            {
                Patient();
                var (type, p) = await ch.ReceiveAsync(cts.Token);
                if (input.Ended() is { } ended) await Send(Msg.InputBack, ended); // locked, or stopped by someone here
                steady.Use(target.Active);
                if (type == Msg.Ping)
                {
                    if (allowed() is null) return;
                    if (p.Length == 11 && p.Span[8] == Offer && Take(p.Span) is { } port) p = (byte[])[.. p.Span[..8], Taken, (byte)(port >> 8), (byte)port];
                    await Send(Msg.Pong, p);
                    lane?.Send(default); // opens the way through a firewall on this computer
                    continue;
                }
                if (type != Msg.Data || p.Length % InputEvent.Size != 0) throw new ProtocolException($"Unexpected {type}.");
                for (int i = 0; i < p.Length; i += InputEvent.Size)
                    if (input.Next(InputEvent.Read(p.Span[i..])) is { } back) await Send(Msg.InputBack, back);
            }
        }
        finally { input.Close(); lane?.Dispose(); }

        void Patient() => cts.CancelAfter(target.Active ? InputLink.Patience : TimeSpan.FromSeconds(15));

        int? Take(ReadOnlySpan<byte> offer)
        {
            if (InputLane.Unknown) return null;
            try
            {
                lane ??= new InputLane(ch, Hear);
                lane.Connect(ch.There.Address, offer[9] << 8 | offer[10]);
                return lane.Port;
            }
            catch (SocketException) { return null; } // then everything goes through TCP, as before
        }

        void Hear(InputLane from, ReadOnlyMemory<byte> p)
        {
            var back = input.Hear(p.Span, answer, out int size) ?? input.Ended();
            if (back is not null || p.Span[24] > 0 || Stopwatch.GetElapsedTime(answered).TotalMilliseconds >= Answer)
            {
                answered = Stopwatch.GetTimestamp();
                from.Send(answer.AsSpan(0, size));
            }
            try
            {
                Patient();
                if (back is not null) _ = Send(Msg.InputBack, back).ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // when it fails, the other loop ends as well
            }
            catch (ObjectDisposedException) { } // over
        }

        async Task Send(Msg type, ReadOnlyMemory<byte> payload)
        {
            await one.WaitAsync(cts.Token);
            try { await ch.SendAsync(type, payload, cts.Token); }
            finally { one.Release(); }
        }
    }
}

/// <summary>Keeps the system from saving power while the mouse is used across the two computers, and a little longer.</summary>
internal sealed class Steadily(IInputSystem system) : IDisposable
{
    private long _until;
    private bool _on;

    public void Use(bool now)
    {
        if (now) _until = Environment.TickCount64 + 10_000;
        if (_on != Environment.TickCount64 < _until) Set(!_on);
    }

    private void Set(bool on) { _on = on; system.Steady(on); }
    public void Dispose() { if (_on) Set(false); }
}
