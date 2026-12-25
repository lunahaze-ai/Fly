using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Fly;

/// <summary>
/// The fast lane next to an input connection. TCP keeps everything in order, so one lost packet holds up all that follow, and
/// it waits 200 to 300 ms or longer before it tries again: the pointer freezes. On Wi-Fi that happens all the time.
/// Here each datagram stands on its own: it says where the pointer has got to by now, and repeats the clicks and keys that
/// aren't confirmed yet. So a lost one doesn't matter, because the next one brings everything. TCP carries the clicks and keys
/// as well, and also the movements where a firewall doesn't let datagrams through: whatever arrives first counts, once.
/// Encrypted like the connection, with keys of its own from the same handshake.
/// </summary>
internal sealed class InputLane : IDisposable
{
    public const int MaxSize = 1200;
    private const int Head = 8;
    private readonly Socket _socket;
    private readonly AesGcm _tx, _rx;
    private readonly Action<InputLane, ReadOnlyMemory<byte>> _hear;
    private readonly Lock _sending = new();
    private readonly byte[] _out = new byte[Head + MaxSize + CryptoService.TagSize];
    private ulong _sent, _heard;
    private volatile bool _stop;
    private Thread? _thread;

    /// <summary>For tests: loses the datagrams for which it returns true.</summary>
    internal static Func<bool>? Lose;
    /// <summary>For tests: answers as versions without the fast lane do.</summary>
    internal static bool Unknown;

    public int Port => ((IPEndPoint)_socket.LocalEndPoint!).Port;

    /// <param name="hear">Called on a thread of its own for each datagram that is genuine and newer than all before.</param>
    public InputLane(SecureChannel ch, Action<InputLane, ReadOnlyMemory<byte>> hear)
    {
        _hear = hear;
        var (tx, rx) = ch.LaneKeys;
        _tx = new AesGcm(tx, CryptoService.TagSize);
        _rx = new AesGcm(rx, CryptoService.TagSize);
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
        try { _socket.Bind(new IPEndPoint(ch.Here.Address, 0)); }
        catch { Dispose(); throw; }
    }

    /// <summary>Only what comes from there is read from now on.</summary>
    public void Connect(IPAddress to, int port)
    {
        if (_thread is not null) return;
        _socket.Connect(to, port);
        Platform.SendFirst(_socket);
        _thread = new Thread(Listen) { IsBackground = true, Name = "Input lane", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    /// <summary>Never waits: when the system has no room, a newer one will do.</summary>
    public void Send(ReadOnlySpan<byte> plain)
    {
        lock (_sending)
        {
            if (_stop) return;
            Span<byte> nonce = stackalloc byte[12];
            nonce.Clear();
            BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], ++_sent);
            nonce[4..].CopyTo(_out);
            _tx.Encrypt(nonce, plain, _out.AsSpan(Head, plain.Length), _out.AsSpan(Head + plain.Length, CryptoService.TagSize));
            if (Lose?.Invoke() == true) return;
            try { _socket.Send(_out.AsSpan(0, Head + plain.Length + CryptoService.TagSize), SocketFlags.None, out _); }
            catch (ObjectDisposedException) { }
        }
    }

    private void Listen()
    {
        var into = new byte[Head + MaxSize + CryptoService.TagSize];
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        while (!_stop)
            try
            {
                if (!_socket.Poll(500_000, SelectMode.SelectRead)) continue;
                int n = _socket.Receive(into, 0, into.Length, SocketFlags.None, out var error) - Head - CryptoService.TagSize;
                if (error is not (SocketError.Success or SocketError.WouldBlock or SocketError.ConnectionReset or SocketError.ConnectionRefused or SocketError.MessageSize)) Thread.Sleep(20); // the network is gone for now
                if (error != SocketError.Success || n < 0) continue;
                ulong number = BinaryPrimitives.ReadUInt64BigEndian(into);
                if (number <= _heard) continue; // late or repeated: a newer one said it all
                into.AsSpan(0, Head).CopyTo(nonce[4..]);
                _rx.Decrypt(nonce, into.AsSpan(Head, n), into.AsSpan(Head + n, CryptoService.TagSize), into.AsSpan(Head, n));
                _heard = number;
                _hear(this, into.AsMemory(Head, n));
            }
            catch (Exception e) when (e is CryptographicException or ProtocolException) { } // not from the other computer
            catch (Exception e) when (_stop || e is ObjectDisposedException) { return; }
            catch (SocketException) { Thread.Sleep(20); }
    }

    public void Dispose()
    {
        _stop = true;
        _socket.Dispose();
        if (_thread is { } t && t != Thread.CurrentThread) t.Join(1000);
        lock (_sending) { _tx.Dispose(); _rx.Dispose(); }
    }
}

/// <summary>What the computer with the mouse still has to say. Keeps count, so that the other side can tell what it has played already.</summary>
/// <remarks>Everything but movement goes into a numbered list. Movement is a sum since the last entry of that list, so a newer sum replaces all older ones.</remarks>
internal sealed class InputOut
{
    private const int Keep = 64; // more than that unconfirmed is left to TCP
    public const int DatagramSize = 25 + Keep * InputEvent.Size;
    private readonly List<InputEvent> _queue = []; // for TCP
    private readonly Queue<InputEvent> _open = []; // not confirmed yet
    private int _last, _moves, _told, _x, _y, _saidLast, _saidMoves;

    /// <summary>Both sides have the fast lane.</summary>
    public bool Lane { get; private set; }
    public int Waiting => _queue.Count;
    /// <summary>Movement that TCP hasn't carried.</summary>
    public bool Untold => _moves > _told;
    /// <summary>Something that no datagram has carried.</summary>
    public bool Unsaid => _last != _saidLast || _moves != _saidMoves;
    /// <summary>A click or a key that no datagram has carried.</summary>
    public bool Urgent => _last != _saidLast;
    /// <summary>The other computer has all of it.</summary>
    public bool Confirmed { get; private set; } = true;

    public void Clear()
    {
        _queue.Clear(); _open.Clear();
        (_last, _moves, _told, _x, _y, _saidLast, _saidMoves, Lane, Confirmed) = (0, 0, 0, 0, 0, 0, 0, false, true);
    }

    public void UseLane() => (Lane, _saidLast) = (true, _last);

    public void Add(InputEvent e)
    {
        Confirmed = false;
        if (e.Kind == InputKind.Move)
        {
            if (Lane) (_moves, _x, _y) = (_moves + 1, _x + e.A, _y + e.B);
            else if (_queue.Count > 0 && _queue[^1] is { Kind: InputKind.Move } m) _queue[^1] = new(InputKind.Move, m.A + e.A, m.B + e.B); // never piles up
            else Append(e);
            return;
        }
        if (Untold) Tell();
        Append(e);
        (_moves, _told, _x, _y, _saidMoves) = (0, 0, 0, 0, 0);
    }

    /// <summary>Puts the movement into the list as well.</summary>
    public void Tell()
    {
        _told = _moves;
        Append(new(InputKind.SumX, _moves, _x));
        Append(new(InputKind.SumY, _moves, _y));
    }

    private void Append(InputEvent e)
    {
        _queue.Add(e);
        _last++;
        if (!Lane) return;
        _open.Enqueue(e);
        if (_open.Count > Keep) _open.Dequeue();
    }

    public int Take(Span<byte> into)
    {
        int n = Math.Min(_queue.Count, into.Length / InputEvent.Size);
        for (int i = 0; i < n; i++) _queue[i].Write(into[(i * InputEvent.Size)..]);
        _queue.RemoveRange(0, n);
        return n * InputEvent.Size;
    }

    /// <summary>[time][number of the last entry][movement since: count, x, y][entries not confirmed yet]</summary>
    public int Write(Span<byte> to, long stamp)
    {
        BinaryPrimitives.WriteInt64BigEndian(to, stamp);
        BinaryPrimitives.WriteInt32BigEndian(to[8..], _last);
        BinaryPrimitives.WriteInt32BigEndian(to[12..], _moves);
        BinaryPrimitives.WriteInt32BigEndian(to[16..], _x);
        BinaryPrimitives.WriteInt32BigEndian(to[20..], _y);
        to[24] = (byte)_open.Count;
        int at = 25;
        foreach (var e in _open) { e.Write(to[at..]); at += InputEvent.Size; }
        (_saidLast, _saidMoves) = (_last, _moves);
        return at;
    }

    public void Confirm(int last, int moves)
    {
        if (last > _last || last < 0) return;
        while (_open.Count > _last - last) _open.Dequeue();
        Confirmed = last == _last && moves >= _moves;
    }
}

/// <summary>Plays what comes in on both ways, each thing once and in order.</summary>
internal sealed class InputIn(InputTarget target)
{
    private readonly Lock _lock = new();
    private int _tcp, _last, _moves, _x, _y, _sumX;
    private bool _closed;
    private readonly byte[] _back = new byte[InputServer.BackSize];
    private bool _hasBack;

    /// <summary>After this nothing is played any more.</summary>
    public void Close() { lock (_lock) _closed = true; }

    /// <summary>The next entry from TCP, which never misses one.</summary>
    /// <returns>When the visit ended with it: what to answer.</returns>
    public byte[]? Next(InputEvent e) { lock (_lock) return Entry(++_tcp, e); }

    /// <param name="answer">What to send back.</param> <returns>As above.</returns>
    public byte[]? Hear(ReadOnlySpan<byte> p, Span<byte> answer, out int size)
    {
        if (p.Length < 25 || p.Length != 25 + p[24] * InputEvent.Size) throw new ProtocolException("Bad datagram.");
        int last = BinaryPrimitives.ReadInt32BigEndian(p[8..]), first = last - p[24] + 1;
        byte[]? ended = null;
        lock (_lock)
        {
            for (int i = 0; i < p[24]; i++) if (first + i == _last + 1) ended = Entry(first + i, InputEvent.Read(p[(25 + i * InputEvent.Size)..])) ?? ended;
            // Movement after an entry that isn't here yet has to wait for it.
            if (last == _last) ended = Sum(BinaryPrimitives.ReadInt32BigEndian(p[12..]), BinaryPrimitives.ReadInt32BigEndian(p[16..]), BinaryPrimitives.ReadInt32BigEndian(p[20..])) ?? ended;
            p[..8].CopyTo(answer);
            BinaryPrimitives.WriteInt32BigEndian(answer[8..], _last);
            BinaryPrimitives.WriteInt32BigEndian(answer[12..], _moves);
            size = 16;
            if (_hasBack) { _back.CopyTo(answer[16..]); size += _back.Length; }
        }
        return ended;
    }

    private byte[]? Entry(int number, InputEvent e)
    {
        if (number != _last + 1 || _closed) return null; // the other way was faster
        _last = number;
        switch (e.Kind)
        {
            case InputKind.SumX: _sumX = e.B; return null;
            case InputKind.SumY: return Sum(e.A, _sumX, e.B);
            case InputKind.Move: return Play(e);
            default: (_moves, _x, _y) = (0, 0, 0); return Play(e);
        }
    }

    private byte[]? Sum(int moves, int x, int y)
    {
        if (moves <= _moves || _closed) return null;
        int dx = x - _x, dy = y - _y;
        (_moves, _x, _y) = (moves, x, y);
        return dx == 0 && dy == 0 ? null : Play(new(InputKind.Move, Math.Clamp(dx, -99_999, 99_999), Math.Clamp(dy, -99_999, 99_999)));
    }

    private byte[]? Play(InputEvent e) => target.Play(e) is { } end ? Back(end.Visit, end.Along, end.Along < 0 ? null : target.Used) : null;

    /// <summary>The visit that someone ended on this computer.</summary>
    public byte[]? Ended() { lock (_lock) return target.TakeEnded() is { } end ? Back(end.Visit, end.Along, null) : null; }

    private byte[] Back(int visit, int along, (int X, int Y)? used)
    {
        BinaryPrimitives.WriteInt32BigEndian(_back, visit);
        BinaryPrimitives.WriteInt32BigEndian(_back.AsSpan(4), along);
        BinaryPrimitives.WriteInt32BigEndian(_back.AsSpan(8), used?.X ?? 0);
        BinaryPrimitives.WriteInt32BigEndian(_back.AsSpan(12), used?.Y ?? 0);
        _hasBack = true; // in every answer from now on, because one may get lost
        // The other side goes back to where the pointer was when it refused, and older versions told no movement: 8 bytes then.
        return used is null ? _back[..8] : [.. _back];
    }
}
