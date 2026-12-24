using System.Buffers.Binary;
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
    public const int Version = 2;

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
            await s.ConnectAsync(address, t.Token);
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
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (Allowed() && address() is { } to && await ServeAsync(to, ct)) wait = 0;
            }
            catch (Exception) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) when (e is TransferException or SocketException or IOException or OperationCanceledException or CryptographicException or ObjectDisposedException) { }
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
        using var close = cts.Token.Register(s.Dispose); // see SecureChannel.CloseOn
        var (ch, id) = await Handshake.ConnectSessionAsync(s, new Identity(peer.Me, Handshake.CleanName(peer.Name), 0), peer.Key, cts.Token, Handshake.ModeGuard);
        using var _ = ch;
        if (id.DeviceId != peer.Peer) return false;
        await ch.SendAsync(Msg.Input, default, cts.Token);
        if ((await ch.ReceiveAsync(cts.Token)).Type != Msg.Pong) return false; // sharing is off there
        Connected = true;
        try { await InputServer.RunAsync(ch, () => Allowed() ? target : null, target, cts); }
        finally { target.Release(); } // whatever happened: no key stays down
        return true;
    }
}

/// <summary>The side of an input connection that plays the events.</summary>
internal static class InputServer
{
    /// <param name="cts">Its cancellation has to close the connection. Its time limit is set here. The caller releases the target afterwards.</param>
    public static async Task RunAsync(SecureChannel ch, Func<InputTarget?> allowed, InputTarget target, CancellationTokenSource cts)
    {
        var back = new byte[16];
        target.Release();
        while (true)
        {
            cts.CancelAfter(target.Active ? InputLink.Patience : TimeSpan.FromSeconds(15));
            var (type, p) = await ch.ReceiveAsync(cts.Token);
            if (target.TakeEnded() is { } ended) await Back(ended, -1); // locked, or stopped by someone here
            if (type == Msg.Ping)
            {
                if (allowed() is null) return;
                await ch.SendAsync(Msg.Pong, p, cts.Token);
                continue;
            }
            if (type != Msg.Data || p.Length % InputEvent.Size != 0) throw new ProtocolException($"Unexpected {type}.");
            for (int i = 0; i < p.Length; i += InputEvent.Size)
                if (target.Play(InputEvent.Read(p.Span[i..])) is { } end) await Back(end.Visit, end.Along, end.Along < 0 ? null : target.Used);
        }

        ValueTask Back(int visit, int along, (int X, int Y)? used = null)
        {
            BinaryPrimitives.WriteInt32BigEndian(back, visit);
            BinaryPrimitives.WriteInt32BigEndian(back.AsSpan(4), along);
            BinaryPrimitives.WriteInt32BigEndian(back.AsSpan(8), used?.X ?? 0);
            BinaryPrimitives.WriteInt32BigEndian(back.AsSpan(12), used?.Y ?? 0);
            return ch.SendAsync(Msg.InputBack, back.AsMemory(0, used is null ? 8 : 16), cts.Token); // older versions expect 8
        }
    }
}
