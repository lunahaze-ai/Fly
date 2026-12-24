using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Fly;

internal sealed record Identity(Guid DeviceId, string Name, int Port);

/// <summary>Unencrypted opening messages: version check, then a paired session or a new pairing.</summary>
internal static class Handshake
{
    public const byte Version = 1, ModeSession = 1, ModePair = 2, ModeGuard = 3, ModeGuardPair = 4;
    private const byte StatusOk = 0, StatusUnknownPeer = 1, StatusBusy = 2, StatusVersion = 3;

    public sealed record Pairing(SecureChannel Channel, Identity Peer, byte[] PairKey, string Code) : IDisposable
    {
        public void Dispose() => Channel.Dispose();
    }

    // ---- client ----

    public static async Task<(SecureChannel, Identity)> ConnectSessionAsync(Socket s, Identity me, byte[] pairKey, CancellationToken ct, byte mode = ModeSession)
    {
        using var eph = CryptoService.NewEphemeral();
        var hello = Pack(w => { Header(w, mode, me); w.Write(RandomNumberGenerator.GetBytes(32)); Blob(w, CryptoService.PublicKey(eph)); });
        await WriteAsync(s, hello, ct);
        var reply = await ReadAsync(s, ct);
        using var r = Reader(reply);
        CheckStatus(r.ReadByte());
        var peer = ReadIdentity(r);
        Bytes(r, 32);
        var pub = Blob(r);
        var (c2s, s2c) = CryptoService.SessionKeys(CryptoService.Agree(eph, pub), pairKey, CryptoService.Hash(hello, reply));
        var ch = new SecureChannel(s, c2s, s2c);
        try
        {
            await ch.SendAsync(Msg.Confirm, default, ct);
            await ch.ExpectAsync(Msg.Confirm, ct);
            return (ch, peer);
        }
        catch (Exception e) when (e is CryptographicException or EndOfStreamException)
        {
            ch.Dispose();
            throw new TransferException("The pairing keys don't match. Remove the pairing on both computers and pair again.");
        }
        catch { ch.Dispose(); throw; }
    }

    public static async Task<Pairing> ConnectPairAsync(Socket s, Identity me, CancellationToken ct, byte mode = ModePair)
    {
        using var eph = CryptoService.NewEphemeral();
        var pub = CryptoService.PublicKey(eph);
        var nonce = RandomNumberGenerator.GetBytes(32);
        // The commitment fixes our key before we see theirs, so nobody in the middle can search for a matching code.
        var m1 = Pack(w => { Header(w, mode, me); w.Write(CryptoService.Hash(nonce, pub)); });
        await WriteAsync(s, m1, ct);
        var m2 = await ReadAsync(s, ct);
        using var r = Reader(m2);
        CheckStatus(r.ReadByte());
        var peer = ReadIdentity(r);
        Bytes(r, 32);
        var theirPub = Blob(r);
        var m3 = Pack(w => { w.Write(nonce); Blob(w, pub); });
        await WriteAsync(s, m3, ct);
        var th = CryptoService.Hash(m1, m2, m3);
        var (key, c2s, s2c) = CryptoService.PairingKeys(CryptoService.Agree(eph, theirPub), th);
        return new Pairing(new SecureChannel(s, c2s, s2c), peer, key, CryptoService.PairingCode(th));
    }

    // ---- server ----

    public sealed record Opening(byte Mode, Identity Peer, byte[] Raw, byte[] Rest);

    public static async Task<Opening> AcceptAsync(Socket s, CancellationToken ct)
    {
        var raw = await ReadAsync(s, ct);
        using var r = Reader(raw);
        if (!Bytes(r, 4).AsSpan().SequenceEqual("FLCK"u8)) throw new ProtocolException("Not a Fly connection.");
        if (r.ReadByte() != Version)
        {
            await WriteAsync(s, [StatusVersion], ct);
            throw new ProtocolException("Different Fly version.");
        }
        byte mode = r.ReadByte();
        var peer = ReadIdentity(r);
        return new Opening(mode, peer, raw, r.ReadBytes(4096));
    }

    public static Task RefuseAsync(Socket s, bool busy, CancellationToken ct) => WriteAsync(s, [busy ? StatusBusy : StatusUnknownPeer], ct);

    public static async Task<SecureChannel> AcceptSessionAsync(Socket s, Opening o, Identity me, byte[] pairKey, CancellationToken ct)
    {
        using var r = Reader(o.Rest);
        Bytes(r, 32);
        var theirPub = Blob(r);
        using var eph = CryptoService.NewEphemeral();
        var shared = CryptoService.Agree(eph, theirPub);
        var reply = Pack(w => { w.Write(StatusOk); WriteIdentity(w, me); w.Write(RandomNumberGenerator.GetBytes(32)); Blob(w, CryptoService.PublicKey(eph)); });
        await WriteAsync(s, reply, ct);
        var (c2s, s2c) = CryptoService.SessionKeys(shared, pairKey, CryptoService.Hash(o.Raw, reply));
        var ch = new SecureChannel(s, s2c, c2s);
        try
        {
            await ch.ExpectAsync(Msg.Confirm, ct);
            await ch.SendAsync(Msg.Confirm, default, ct);
            return ch;
        }
        catch { ch.Dispose(); throw; }
    }

    public static async Task<Pairing> AcceptPairAsync(Socket s, Opening o, Identity me, CancellationToken ct)
    {
        if (o.Rest.Length != 32) throw new ProtocolException("Bad pairing request.");
        using var eph = CryptoService.NewEphemeral();
        var m2 = Pack(w => { w.Write(StatusOk); WriteIdentity(w, me); w.Write(RandomNumberGenerator.GetBytes(32)); Blob(w, CryptoService.PublicKey(eph)); });
        await WriteAsync(s, m2, ct);
        var m3 = await ReadAsync(s, ct);
        using var r = Reader(m3);
        var nonce = Bytes(r, 32);
        var theirPub = Blob(r);
        if (!CryptographicOperations.FixedTimeEquals(CryptoService.Hash(nonce, theirPub), o.Rest))
            throw new ProtocolException("Pairing commitment mismatch.");
        var th = CryptoService.Hash(o.Raw, m2, m3);
        var (key, c2s, s2c) = CryptoService.PairingKeys(CryptoService.Agree(eph, theirPub), th);
        return new Pairing(new SecureChannel(s, s2c, c2s), o.Peer, key, CryptoService.PairingCode(th));
    }

    /// <summary>Asks the user on both sides whether the codes match. True only when both said yes.</summary>
    public static async Task<bool> AgreeAsync(Pairing p, Func<PairingPrompt, Task<bool>> confirm, CancellationToken ct)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromMinutes(2));
        var remote = p.Channel.ExpectAsync(Msg.PairAccept, t.Token);
        _ = remote.ContinueWith(_ => { try { t.Cancel(); } catch (ObjectDisposedException) { } }, TaskContinuationOptions.OnlyOnFaulted);
        bool ok = false;
        try
        {
            ok = await confirm(new PairingPrompt(p.Peer.Name, p.Code, t.Token));
            if (!ok) return false;
            await p.Channel.SendAsync(Msg.PairAccept, default, t.Token);
            await remote;
            return true;
        }
        catch (Exception e) when (e is SocketException or ProtocolException or EndOfStreamException or OperationCanceledException or ObjectDisposedException or CryptographicException) { return false; }
        finally { if (!ok) t.Cancel(); }
    }

    // ---- encoding ----

    private static void CheckStatus(byte status)
    {
        switch (status)
        {
            case StatusOk: return;
            case StatusUnknownPeer: throw new TransferException("The other computer isn't paired with this one. Pair them again.");
            case StatusBusy: throw new TransferException("Open Fly on the other computer, then try again. If it is paired with another computer, unpair it there first.");
            case StatusVersion: throw new TransferException("The two computers run different Fly versions.");
            default: throw new ProtocolException("Unknown reply.");
        }
    }

    private static void Header(BinaryWriter w, byte mode, Identity me)
    {
        w.Write("FLCK"u8); w.Write(Version); w.Write(mode); WriteIdentity(w, me);
    }

    private static void WriteIdentity(BinaryWriter w, Identity me)
    {
        w.Write(me.DeviceId.ToByteArray()); w.Write((ushort)me.Port); Blob(w, Encoding.UTF8.GetBytes(me.Name));
    }

    private static Identity ReadIdentity(BinaryReader r)
    {
        var id = new Guid(Bytes(r, 16));
        int port = r.ReadUInt16();
        return new Identity(id, CleanName(Encoding.UTF8.GetString(Blob(r))), port);
    }

    public static string CleanName(string s)
    {
        s = new string(s.Where(c => !char.IsControl(c)).Take(40).ToArray()).Trim();
        return s.Length == 0 ? "Unknown" : s;
    }

    private static byte[] Pack(Action<BinaryWriter> f)
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms)) f(w);
        return ms.ToArray();
    }

    private static BinaryReader Reader(byte[] b) => new(new MemoryStream(b));
    private static void Blob(BinaryWriter w, byte[] b) { w.Write((ushort)b.Length); w.Write(b); }
    private static byte[] Blob(BinaryReader r) => Bytes(r, r.ReadUInt16());
    private static byte[] Bytes(BinaryReader r, int n)
    {
        var b = r.ReadBytes(n);
        return b.Length == n ? b : throw new ProtocolException("Message too short.");
    }

    private static ValueTask WriteCore(Socket s, byte[] b, CancellationToken ct) =>
        SecureChannel.SendAllAsync(s, (byte[])[(byte)(b.Length >> 8), (byte)b.Length, .. b], ct);
    private static Task WriteAsync(Socket s, byte[] b, CancellationToken ct) => WriteCore(s, b, ct).AsTask();

    private static async Task<byte[]> ReadAsync(Socket s, CancellationToken ct)
    {
        var len = new byte[2];
        await SecureChannel.ReadExactAsync(s, len, ct);
        int n = len[0] << 8 | len[1];
        if (n is 0 or > 1024) throw new ProtocolException("Bad handshake length.");
        var b = new byte[n];
        await SecureChannel.ReadExactAsync(s, b, ct);
        return b;
    }
}
