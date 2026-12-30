using System.Diagnostics;
using System.Net;

namespace Fly.Tests;

/// <summary>The guard's protocol, with a made-up mouse.</summary>
[Collection("Input")] // one after another: what InputLane.Lose drops would be missing in all of them
public class GuardTests
{
    private static async Task Until(Func<bool> f, string what, int ms = 8000)
    {
        for (var t = Stopwatch.StartNew(); t.ElapsedMilliseconds < ms; await Task.Delay(5)) if (f()) return;
        Assert.Fail(what);
    }

    /// <summary>A controls B. B has both the normal Fly and a guard.</summary>
    private sealed class World : IDisposable
    {
        public readonly Pair P = new();
        public readonly InputTests.Computer A = new(), B = new(new ScreenRect(0, 0, 2000, 1600));
        public readonly AppConfig Ca = new() { ShareInput = true };
        public InputLink La = null!;
        public InputTarget Target = null!;
        public GuardLink Link = null!;
        public byte[] Key = null!;
        public volatile bool Share = true;
        private readonly CancellationTokenSource _stop = new();
        public IPEndPoint AddressA => new(IPAddress.Loopback, P.A.Me.Port);

        public async Task<World> Start()
        {
            await P.Connect();
            La = new(P.A, A, Ca);
            Key = (await PairGuard())!;
            Assert.NotNull(Key);
            Target = new InputTarget(B, () => false);
            Link = Guarded(Key);
            return this;
        }

        public async Task<byte[]?> PairGuard(bool announce = true, bool say = true)
        {
            string a = "", b = "";
            P.A.ConfirmPairing = p => { a = p.Code; Assert.True(p.Guard); return Task.FromResult(true); };
            if (announce) await P.B.AnnounceGuardAsync();
            var key = await Guard.PairAsync(AddressA, P.B.Me.DeviceId, "B", P.A.Me.DeviceId, p => { b = p.Code; return Task.FromResult(say); }, default);
            if (key is not null) Assert.Equal(a, b);
            return key;
        }

        public GuardLink Guarded(byte[] key)
        {
            var l = new GuardLink(new(P.B.Me.DeviceId, "B", P.A.Me.DeviceId, key), B, Target, () => AddressA, () => Share);
            _ = Task.Run(() => l.RunAsync(_stop.Token));
            return l;
        }

        public async Task Cross() { int rings = B.Rings; A.Position = (999, 400); Assert.True(A.Push(La.Source, 1, 0)); await Until(() => Target.Active && B.Rings > rings, "pointer on B"); }
        public void Dispose() { _stop.Cancel(); La?.Dispose(); P.Dispose(); }
    }

    /// <summary>As the real guard does it: no network call goes on without a thread that waits for it.</summary>
    [Fact] public async Task WorksWithCallsThatWait()
    {
        SecureChannel.Waits = true;
        try
        {
            await TheOtherComputerWorksThroughTheGuard();
            // A silent network: the connection still ends when it should.
            using var deaf = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            deaf.Bind(new IPEndPoint(IPAddress.Loopback, 0)); deaf.Listen();
            var there = deaf.LocalEndPoint!;
            using var s = await Guard.DialAsync((IPEndPoint)deaf.LocalEndPoint!, default);
            using var stop = new CancellationTokenSource(100);
            using var close = stop.Token.Register(s.Dispose);
            var clock = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<Exception>(async () => await SecureChannel.ReadExactAsync(s, new byte[1], stop.Token));
            Assert.InRange(clock.ElapsedMilliseconds, 0, 2000);
            deaf.Close(); // nobody listens there any more
            var refused = await Assert.ThrowsAsync<System.Net.Sockets.SocketException>(async () => { using var n = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp); using var t = new CancellationTokenSource(8000); await SecureChannel.ConnectAsync(n, (IPEndPoint)there, t.Token); });
            Assert.Equal(System.Net.Sockets.SocketError.ConnectionRefused, refused.SocketErrorCode);
            var bound = typeof(System.Net.Sockets.SafeSocketHandle).GetField("_iocpBoundHandle", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            if (OperatingSystem.IsWindows()) Assert.Null(bound!.GetValue(s.SafeHandle)); // what the VPN program's layer gets wrong was never used
        }
        finally { SecureChannel.Waits = false; }
    }

    /// <summary>The guard may be older than Fly and not know the effect. So on the normal desktop Fly shows the arrival itself, every time.</summary>
    [Fact] public async Task FlyShowsTheArrivalForTheGuard()
    {
        using var w = await new World().Start();
        var screen = new InputTests.Computer(new ScreenRect(0, 0, 2000, 1600));
        var config = new AppConfig { ShareInput = true, ArrivalEffect = Effect.Bloom };
        using var fly = new InputLink(w.P.B, screen, config);
        await Until(() => w.La.UsesGuard && w.Link.Connected, "guard connected");
        await Until(() => fly.ShowsForGuard, "Fly on B knows that it is told");
        config.ArrivalEffect = Effect.Silk;
        fly.Apply(); // shows it once
        Assert.Equal(1, screen.Rings);
        for (int i = 2; i < 5; i++)
        {
            await w.Cross();
            await Until(() => screen.Rings == i, $"crossing {i - 1} shows what was chosen");
            Assert.Equal(Effect.Silk, screen.Ring.Effect);
            w.La.Source.Return();
            await Until(() => !w.Target.Active, "back");
            await Until(() => w.La.Source.CanLeave, "ready again");
        }
        Assert.Equal(4, screen.Rings); // once each
        screen.OnDesktop = false; // the lock screen, where only the guard can draw
        Assert.False(fly.ShowsForGuard);
    }

    [Fact] public async Task TheOtherComputerWorksThroughTheGuard()
    {
        using var w = await new World().Start();
        await Until(() => w.La.UsesGuard && w.Link.Connected, "guard connected");
        await Until(() => w.La.Status.Contains("lock screen"), "says so");
        await w.Cross();
        for (int i = 0; i < 100; i++) w.A.Push(w.La.Source, 2, 1);
        w.La.Source.Key(0x1E, true, 0);
        await Until(() => w.B.Down.Count == 1 && w.B.Position.X == 200, "movement and key on B");
        w.Share = false; // turned off on B: the next ping tells, and the key comes up
        await Until(() => !w.Target.Active && w.B.Down.IsEmpty, "B let go");
        await Until(() => !w.La.Source.Away && !w.La.UsesGuard, "mouse back on A");
        w.Share = true;
        await Until(() => w.La.UsesGuard, "connected again");
        await Task.Delay(1050); // the rest after an interrupted visit
        await w.Cross();
        w.A.Push(w.La.Source, -1, 0);
        await Until(() => !w.La.Source.Away && !w.A.Hidden, "back over the edge");
        Assert.Equal(999, w.A.Position.X);
        await w.Cross();
        w.Target.End(); // the shortcut on B
        await Until(() => !w.La.Source.Away, "B ended the visit");

        w.Ca.ShareInput = false; w.La.Apply();
        await Until(() => !w.Link.Connected, "A turned it off");
        w.P.A.RemovePeer();
        Assert.Null(w.P.KeysA.Load(Guard.KeyId(w.P.B.Me.DeviceId)));
    }

    [Fact] public async Task TheGuardTakesOverFromTheNormalConnection()
    {
        using var w = new World();
        await w.P.Connect();
        using var lb = new InputLink(w.P.B, w.B, new() { ShareInput = true, PeerSide = Edge.Left });
        w.La = new(w.P.A, w.A, w.Ca);
        await Until(() => w.La.Status.StartsWith("Ready"), "normal connection");
        Assert.False(w.La.UsesGuard);
        w.A.Position = (999, 400);
        Assert.True(w.A.Push(w.La.Source, 5, 0));
        await Until(() => lb.Target.Active, "visit through the normal connection");
        var key = await w.PairGuard();
        w.Target = new InputTarget(w.B, () => false);
        w.Guarded(key!);
        await Task.Delay(1000);
        Assert.True(w.La.Source.Away); // not interrupted
        w.A.Push(w.La.Source, -5, 0);
        await Until(() => !w.La.Source.Away && !w.A.Hidden, "back");
        await Until(() => w.La.UsesGuard, "takes over at once", 1000);
        await Until(() => w.La.Source.CanLeave, "may go again");
        await w.Cross();
        Assert.False(lb.Target.Active);
    }

    [Fact] public async Task NobodyElseGetsIn()
    {
        using var w = await new World().Start();
        await Until(() => w.La.UsesGuard, "connected");
        // Without the paired Fly's word, no question comes up. An announcement is good for one question only.
        await Assert.ThrowsAsync<TransferException>(() => w.PairGuard(announce: false));
        Assert.Equal(w.Key, w.P.KeysA.Load(Guard.KeyId(w.P.B.Me.DeviceId)));
        Assert.Null(await w.PairGuard(say: false));
        await Assert.ThrowsAsync<TransferException>(() => w.PairGuard(announce: false));
        Assert.Equal(w.Key, w.P.KeysA.Load(Guard.KeyId(w.P.B.Me.DeviceId)));
        // The normal key, which every program of the user can read, doesn't open the guard's connection.
        var normal = w.P.KeysA.Load(w.P.B.Me.DeviceId)!;
        Assert.NotEqual(normal, w.Key);
        using var s = await Guard.DialAsync(w.AddressA, default);
        await Assert.ThrowsAsync<TransferException>(() => Handshake.ConnectSessionAsync(s, new(w.P.B.Me.DeviceId, "B", 0), normal, default, Handshake.ModeGuard));
        // Someone who only pretends to be A can't make the guard play anything.
        using var fake = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        fake.Start();
        var played = new InputTests.Computer();
        var target = new InputTarget(played, () => false);
        using var stop = new CancellationTokenSource();
        var link = new GuardLink(new(w.P.B.Me.DeviceId, "B", w.P.A.Me.DeviceId, w.Key), played, target, () => (IPEndPoint)fake.LocalEndpoint, () => true);
        var run = Task.Run(() => link.RunAsync(stop.Token));
        using (var c = await fake.AcceptSocketAsync())
        {
            var o = await Handshake.AcceptAsync(c, default);
            await Assert.ThrowsAnyAsync<Exception>(() => Handshake.AcceptSessionAsync(c, o, w.P.A.Me, normal, default)); // the key it could have stolen
        }
        await Task.Delay(200);
        Assert.False(link.Connected || target.Active);
        stop.Cancel();
        await run;
    }
}
