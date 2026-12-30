using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Fly;

internal enum Msg : byte { Confirm = 1, PairAccept, Ping, Pong, Offer, OfferReply, FileStart, Data, FileEnd, BatchEnd, Result, ClipClear, Content, Input, InputRefused, InputBack, GuardSetup, Side, InUse, Lock, TellsArrivals, Arrived }

/// <summary>
/// Encrypted frames over TCP: [uint32 length][AES-256-GCM ciphertext][16-byte tag].
/// The plaintext is one type byte plus the payload. Each direction has its own key and a counter nonce,
/// so a dropped, repeated or reordered frame fails authentication.
/// One sender and one receiver may run at the same time, never two of either.
/// </summary>
internal sealed class SecureChannel : IDisposable
{
    public const int ChunkSize = 256 * 1024;
    private const int MaxFrame = 32 * 1024 * 1024, Head = 5;

    private readonly Socket _socket;
    private readonly AesGcm _tx, _rx;
    private ulong _txCount, _rxCount;
    private readonly byte[] _txBuf = ArrayPool<byte>.Shared.Rent(Head + ChunkSize + CryptoService.TagSize);
    private byte[] _rxBuf = ArrayPool<byte>.Shared.Rent(Head + ChunkSize + CryptoService.TagSize);
    private readonly byte[] _rxLen = new byte[4];

    public SecureChannel(Socket socket, byte[] txKey, byte[] rxKey)
    {
        _socket = socket;
        _tx = new AesGcm(txKey, CryptoService.TagSize);
        _rx = new AesGcm(rxKey, CryptoService.TagSize);
        (Here, There) = ((IPEndPoint)socket.LocalEndPoint!, (IPEndPoint)socket.RemoteEndPoint!);
        LaneKeys = (CryptoService.LaneKey(txKey), CryptoService.LaneKey(rxKey));
    }

    public IPEndPoint Here { get; }
    public IPEndPoint There { get; }
    /// <summary>For the <see cref="InputLane"/> next to this connection: to send and to receive.</summary>
    public (byte[] Tx, byte[] Rx) LaneKeys { get; }

    /// <summary>Fill this, then call <see cref="SendChunkAsync"/>: the data is encrypted in place.</summary>
    public Memory<byte> ChunkBuffer => _txBuf.AsMemory(Head, ChunkSize);

    public ValueTask SendChunkAsync(int count, CancellationToken ct) => SendFrameAsync(_txBuf, Msg.Data, count, ct);

    public async ValueTask SendAsync(Msg type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        if (payload.Length + 1 > MaxFrame) throw new TransferException("Too many files for one transfer. Send a zip instead.");
        var buf = payload.Length <= ChunkSize ? _txBuf : new byte[Head + payload.Length + CryptoService.TagSize];
        payload.CopyTo(buf.AsMemory(Head));
        await SendFrameAsync(buf, type, payload.Length, ct);
    }

    private async ValueTask SendFrameAsync(byte[] buf, Msg type, int count, CancellationToken ct)
    {
        int plain = count + 1;
        BinaryPrimitives.WriteInt32BigEndian(buf, plain);
        buf[4] = (byte)type;
        Seal(buf, plain);
        await SendAllAsync(_socket, buf.AsMemory(0, 4 + plain + CryptoService.TagSize), ct);
    }

    private void Seal(byte[] buf, int plain)
    {
        Span<byte> nonce = stackalloc byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], _txCount++);
        var body = buf.AsSpan(4, plain);
        _tx.Encrypt(nonce, body, body, buf.AsSpan(4 + plain, CryptoService.TagSize), buf.AsSpan(0, 4));
    }

    /// <summary>The payload stays valid only until the next call.</summary>
    public async ValueTask<(Msg Type, ReadOnlyMemory<byte> Payload)> ReceiveAsync(CancellationToken ct)
    {
        await ReadExactAsync(_socket, _rxLen, ct);
        int plain = BinaryPrimitives.ReadInt32BigEndian(_rxLen);
        if (plain < 1 || plain > MaxFrame) throw new ProtocolException("Bad frame length.");
        int total = plain + CryptoService.TagSize;
        if (_rxBuf.Length < total)
        {
            ArrayPool<byte>.Shared.Return(_rxBuf);
            _rxBuf = ArrayPool<byte>.Shared.Rent(total);
        }
        await ReadExactAsync(_socket, _rxBuf.AsMemory(0, total), ct);
        Open(plain);
        return ((Msg)_rxBuf[0], _rxBuf.AsMemory(1, plain - 1));
    }

    private void Open(int plain)
    {
        Span<byte> nonce = stackalloc byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], _rxCount++);
        var body = _rxBuf.AsSpan(0, plain);
        _rx.Decrypt(nonce, body, _rxBuf.AsSpan(plain, CryptoService.TagSize), body, _rxLen);
    }

    public async Task<ReadOnlyMemory<byte>> ExpectAsync(Msg type, CancellationToken ct)
    {
        var (t, p) = await ReceiveAsync(ct);
        return t == type ? p : throw new ProtocolException($"Expected {type}, got {t}.");
    }

    /// <summary>
    /// Every call keeps a thread until it is done, as in the oldest programs. For the guard: some VPN programs put a layer into
    /// Windows networking that reports a call without a waiting thread as done twice to a process with the system's rights, and
    /// .NET ends the process then. With the same layer, closing the socket doesn't end a call that waits, so none waits for long.
    /// </summary>
    public static volatile bool Waits;

    public static async ValueTask ConnectAsync(Socket s, IPEndPoint to, CancellationToken ct)
    {
        if (!Waits) { await s.ConnectAsync(to, ct); return; }
        await Task.Run(() =>
        {
            s.Blocking = false;
            try { s.Connect(to); }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock) { Wait(s, SelectMode.SelectWrite, ct); }
            if (s.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error) is int and not 0 and var error) throw new SocketException(error);
            s.Blocking = true;
        }, ct);
    }

    private static void Wait(Socket s, SelectMode what, CancellationToken ct)
    {
        while (!s.Poll(50_000, what))
        {
            ct.ThrowIfCancellationRequested();
            if (what == SelectMode.SelectWrite && s.Poll(0, SelectMode.SelectError)) break;
        }
    }

    public static async ValueTask SendAllAsync(Socket s, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        while (data.Length > 0) data = data.Slice(Waits ? await Task.Run(() => { Wait(s, SelectMode.SelectWrite, ct); return s.Send(data.Span); }, ct) : await s.SendAsync(data, SocketFlags.None, ct));
    }

    public static async ValueTask ReadExactAsync(Socket s, Memory<byte> into, CancellationToken ct)
    {
        while (into.Length > 0)
        {
            int n = Waits ? await Task.Run(() => { Wait(s, SelectMode.SelectRead, ct); return s.Receive(into.Span); }, ct) : await s.ReceiveAsync(into, SocketFlags.None, ct);
            if (n == 0) throw new EndOfStreamException("The other computer closed the connection.");
            into = into[n..];
        }
    }

    /// <summary>
    /// Ends the connection when the token is cancelled. Cancelling a read isn't enough: some VPN programs put a layer into
    /// Windows networking that ignores it, and the read would wait until the other side sends something.
    /// </summary>
    public CancellationTokenRegistration CloseOn(CancellationToken ct) => ct.Register(_socket.Dispose);

    /// <summary>Lets a final message reach a peer that is still sending, which an immediate close would destroy.</summary>
    public async Task FinishAsync()
    {
        try
        {
            _socket.Shutdown(SocketShutdown.Send);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            while (await _socket.ReceiveAsync(_rxBuf.AsMemory(), SocketFlags.None, cts.Token) > 0) { }
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    // Buffers are left to the GC instead of the pool: after a cancelled call, the OS may still be touching them.
    public void Dispose()
    {
        _socket.Dispose();
        _tx.Dispose();
        _rx.Dispose();
    }
}
