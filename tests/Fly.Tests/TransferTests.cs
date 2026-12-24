using System.Diagnostics;

namespace Fly.Tests;

public class TransferTests
{
    [Fact]
    public async Task ListensOnceABusyPortIsFree()
    {
        using var p = new Pair();
        using var tcp = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { ExclusiveAddressUse = true };
        using var udp = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp) { ExclusiveAddressUse = true };
        tcp.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.IPv6Any, 0));
        tcp.Listen(1); // on Linux, a port is only taken once somebody listens
        udp.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0));
        int port = ((System.Net.IPEndPoint)tcp.LocalEndPoint!).Port;
        var c = new AppConfig { TransferPort = port, DiscoveryPort = ((System.Net.IPEndPoint)udp.LocalEndPoint!).Port, ReceiveFolder = Path.Combine(p.Dir, "inbox-c") };
        TransferNode Node() => new(c, new Store(Path.Combine(p.Dir, "cfg-c")), new MemoryKeyStore(), "C", Path.Combine(p.Dir, "clip-c")) { ConfirmPairing = _ => Task.FromResult(true) };
        using (var n = Node())
        {
            n.Start();
            Assert.NotNull(n.ListenProblem);
            Assert.NotNull(n.Discovery.Problem);
            tcp.Dispose(); udp.Dispose();
            for (int i = 0; i < 200 && (n.ListenProblem ?? n.Discovery.Problem) is not null; i++) await Task.Delay(50);
            Assert.Null(n.ListenProblem);
            Assert.Null(n.Discovery.Problem);
            await p.A.PairAsync(new(System.Net.IPAddress.Loopback, port), default);
            await p.Send(p.File("a.bin", 1000));
        }
        // A restart right after a transfer, as after an update, gets the same port at once.
        using var again = Node();
        again.Start();
        Assert.Null(again.ListenProblem);
    }

    private static void Same(string a, string b) => Assert.Equal(File.ReadAllBytes(a), File.ReadAllBytes(b));

    [Fact]
    public async Task SendsAwkwardNamesSizesAndDates()
    {
        using var p = await new Pair().Connect();
        var files = new[] { p.File("empty.txt", 0), p.File("ünï 文件 🎉 & 'x' %TEMP%.bin", 1), p.File("chunk.bin", SecureChannel.ChunkSize), p.File("more.bin", SecureChannel.ChunkSize + 1) };
        await p.Send(files);
        foreach (var f in files)
        {
            var got = Path.Combine(p.Inbox, Path.GetFileName(f));
            Same(f, got);
            Assert.Equal(File.GetLastWriteTimeUtc(f), File.GetLastWriteTimeUtc(got));
        }
        Assert.Empty(Directory.GetDirectories(Path.Combine(p.Inbox, ReceiveBatch.WorkName)));
    }

    [Fact]
    public async Task NeverOverwrites()
    {
        using var p = await new Pair().Connect();
        for (int i = 0; i < 3; i++) await p.Send(p.File("report.docx", 1000, i));
        Assert.Equal(["report (1).docx", "report (2).docx", "report.docx"], Directory.GetFiles(p.Inbox).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Same(Path.Combine(p.Source, "report.docx"), Path.Combine(p.Inbox, "report (2).docx"));
    }

    [Fact]
    public async Task SendsFoldersWithEmptySubfolders()
    {
        using var p = await new Pair().Connect();
        var f = p.File("proj/src/a.txt", 5000);
        Directory.CreateDirectory(Path.Combine(p.Source, "proj", "empty"));
        await p.Send(Path.Combine(p.Source, "proj"));
        await p.Send(Path.Combine(p.Source, "proj"));
        Same(f, Path.Combine(p.Inbox, "proj", "src", "a.txt"));
        Same(f, Path.Combine(p.Inbox, "proj (1)", "src", "a.txt"));
        Assert.True(Directory.Exists(Path.Combine(p.Inbox, "proj", "empty")));
    }

    [Fact]
    public async Task ResumesAfterInterruption()
    {
        using var p = await new Pair().Connect();
        var f = p.File("big.bin", 200_000_000);
        using var cts = new CancellationTokenSource();
        void Cut(TransferStatus s) { if (s.Done > 20_000_000) cts.Cancel(); }
        p.A.Progress += Cut;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => p.A.SendAsync(SendBatch.Create(BatchKind.Files, [f]), cts.Token));
        p.A.Progress -= Cut;
        Assert.Empty(Directory.GetFiles(p.Inbox)); // nothing partial is visible
        long resumed = 0;
        p.A.Progress += s => resumed = s.Resumed;
        await p.Send(f);
        Assert.True(resumed > 10_000_000, $"resumed at {resumed}");
        Same(f, Path.Combine(p.Inbox, "big.bin"));
    }

    [Fact]
    public async Task CorruptPartialIsDiscardedAndSentAgain()
    {
        using var p = await new Pair().Connect();
        var f = p.File("x.bin", 3_000_000);
        var batch = SendBatch.Create(BatchKind.Files, [f]);
        var work = Directory.CreateDirectory(Path.Combine(p.Inbox, ReceiveBatch.WorkName, ReceiveBatch.MakeKey(p.A.Me.DeviceId, batch.Offer)));
        File.WriteAllBytes(Path.Combine(work.FullName, "0.partial"), new byte[1_000_000]);
        await p.A.SendAsync(batch, default);
        Same(f, Path.Combine(p.Inbox, "x.bin"));
    }

    [Fact]
    public async Task ReportsWhyTheReceiverRefused()
    {
        using var p = await new Pair().Connect();
        var f = p.File("x.bin", 10);
        File.WriteAllText(p.Inbox, "a file where the receive folder should be");
        var e = await Assert.ThrowsAsync<TransferException>(() => p.Send(f));
        Assert.StartsWith("B: ", e.Message);
        File.Delete(p.Inbox);
    }

    [Fact]
    public async Task ChangedSourceIsNotDelivered()
    {
        using var p = await new Pair().Connect();
        var f = p.File("x.bin", 1000);
        var batch = SendBatch.Create(BatchKind.Files, [f]);
        File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddMinutes(1));
        await Assert.ThrowsAsync<TransferException>(() => p.A.SendAsync(batch, default));
        Assert.Empty(Directory.GetFiles(p.Inbox));
    }

    [Fact]
    public async Task ClipboardBatchGoesToStaging()
    {
        using var p = await new Pair().Connect();
        var got = new TaskCompletionSource<ReceivedBatch>();
        p.B.Received += got.SetResult;
        var f = p.File("clip.txt", 100);
        await p.A.SendAsync(SendBatch.Create(BatchKind.Clipboard, [f]), default);
        var b = await got.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.StartsWith(p.ClipB, b.Paths.Single());
        Same(f, b.Paths.Single());
        Assert.False(Directory.Exists(p.Inbox));
    }

    [Fact]
    public async Task ReceiverCanCancelAndTheSenderStops()
    {
        using var p = await new Pair().Connect();
        var f = p.File("big.bin", 300_000_000);
        p.B.Progress += s => { if (!s.Sending && s.Done > 5_000_000) p.B.CancelReceive(s.Id); };
        var e = await Assert.ThrowsAsync<TransferException>(() => p.Send(f).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("Cancelled on B.", e.Message);
        Assert.Empty(Directory.GetFiles(p.Inbox));
    }

    [Fact, Trait("Category", "Speed")]
    public async Task Speed1GB()
    {
        using var p = await new Pair().Connect();
        var f = p.File("1gb.bin", 1 << 30);
        var w = Stopwatch.StartNew();
        await p.Send(f);
        double mbps = 8.0 * (1L << 30) / 1e6 / w.Elapsed.TotalSeconds;
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "FlyTests", "speed.txt"), $"{mbps:0} Mbps");
        Assert.True(mbps > 800, $"{mbps:0} Mbps");
    }
}
