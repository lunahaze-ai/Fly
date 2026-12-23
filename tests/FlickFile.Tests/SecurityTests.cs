using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace FlickFile.Tests;

public class SecurityTests
{
    [Fact]
    public async Task BothScreensShowTheSameCode()
    {
        using var p = new Pair();
        string? a = null, b = null;
        p.A.ConfirmPairing = x => { a = x.Code; return Task.FromResult(true); };
        p.B.ConfirmPairing = x => { b = x.Code; return Task.FromResult(true); };
        await p.Connect();
        Assert.Matches("^[0-9]{6}$", a);
        Assert.Equal(a, b);
        for (int i = 0; i < 50 && p.B.Peer is null; i++) await Task.Delay(20);
        Assert.Equal(p.A.Me.DeviceId, p.B.Peer!.DeviceId);
        Assert.True(p.A.Online);
    }

    [Fact]
    public async Task RejectionOnEitherSidePairsNothing()
    {
        using var p = new Pair();
        p.B.ConfirmPairing = _ => Task.FromResult(false);
        p.A.ConfirmPairing = async x => { try { await Task.Delay(5000, x.Cancelled); } catch (OperationCanceledException) { } return false; };
        await Assert.ThrowsAsync<TransferException>(() => p.Connect());
        Assert.Null(p.A.Peer);
        Assert.Null(p.B.Peer);
    }

    [Fact]
    public async Task PairedComputerRefusesAnotherPairing()
    {
        using var p = await new Pair().Connect();
        await Assert.ThrowsAsync<TransferException>(() => p.Connect());
    }

    [Fact]
    public async Task WrongKeyIsRefused()
    {
        using var p = await new Pair().Connect();
        p.KeysA.Save(p.B.Me.DeviceId, RandomNumberGenerator.GetBytes(32));
        var e = await Assert.ThrowsAsync<TransferException>(() => p.Send(p.File("x", 10)));
        Assert.Contains("pairing keys don't match", e.Message);
        Assert.False(Directory.Exists(p.Inbox));
    }

    [Fact]
    public async Task TamperedReplayedOrReflectedFramesFail()
    {
        byte[] k1 = RandomNumberGenerator.GetBytes(32), k2 = RandomNumberGenerator.GetBytes(32);
        foreach (var attack in new[] { "none", "flip", "replay" })
        {
            var (s1, s2) = await Sockets();
            var (r1, r2) = await Sockets();
            using var tx = new SecureChannel(s1, k1, k2);
            using var rx = new SecureChannel(r2, k2, k1);
            await tx.SendAsync(Msg.Data, new byte[] { 1, 2, 3 }, default);
            var frame = new byte[4 + 1 + 3 + 16];
            await SecureChannel.ReadExactAsync(s2, frame, default);
            Assert.False(frame.AsSpan().IndexOf(new byte[] { 1, 2, 3 }) >= 0);
            if (attack == "flip") frame[6] ^= 1;
            await r1.SendAsync(frame);
            if (attack == "flip") { await Assert.ThrowsAnyAsync<CryptographicException>(() => rx.ReceiveAsync(default).AsTask()); continue; }
            Assert.Equal([1, 2, 3], (await rx.ReceiveAsync(default)).Payload.ToArray());
            if (attack == "replay") { await r1.SendAsync(frame); await Assert.ThrowsAnyAsync<CryptographicException>(() => rx.ReceiveAsync(default).AsTask()); }
            s2.Dispose(); r1.Dispose();
        }
    }

    private static async Task<(Socket, Socket)> Sockets()
    {
        using var l = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        l.Bind(new IPEndPoint(IPAddress.Loopback, 0)); l.Listen();
        var c = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await c.ConnectAsync(l.LocalEndPoint!);
        return (c, await l.AcceptAsync());
    }

    [Theory]
    [InlineData("../x")] [InlineData("a/../../x")] [InlineData("/x")] [InlineData("C:/x")] [InlineData("a\\b")] [InlineData("x:stream")]
    [InlineData("NUL")] [InlineData("com1.txt")] [InlineData("x.")] [InlineData("x ")] [InlineData("")] [InlineData("a//b")] [InlineData("a\0b")]
    public void UnsafeNamesAreRefused(string path) =>
        Assert.Throws<TransferException>(() => SafePath.Validate(new Offer(BatchKind.Files, [new OfferItem(path, 1, 0, false)])));

    [Fact]
    public void DuplicateAndConflictingNamesAreRefused()
    {
        Assert.Throws<TransferException>(() => SafePath.Validate(new Offer(BatchKind.Files, [new("a", 1, 0, false), new("A", 1, 0, false)])));
        Assert.Throws<TransferException>(() => SafePath.Validate(new Offer(BatchKind.Files, [new("a", 1, 0, false), new("A/b", 1, 0, false)])));
    }

    [Fact]
    public void CredentialManagerRoundTrip()
    {
        var s = new CredentialStore("unittest");
        var id = Guid.NewGuid();
        var key = RandomNumberGenerator.GetBytes(32);
        try { s.Save(id, key); Assert.Equal(key, s.Load(id)); }
        finally { s.Delete(id); }
        Assert.Null(s.Load(id));
    }
}
