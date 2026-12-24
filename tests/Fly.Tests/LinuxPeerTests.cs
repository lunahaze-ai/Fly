using System.Net;

namespace Fly.Tests;

/// <summary>
/// Windows with Linux: this engine against a real Linux copy that waits with its panel open.
/// tests/linux-peer.sh plays the user on the Linux side. Does nothing unless FLY_LINUX_PEER says where that copy is.
/// </summary>
public class LinuxPeerTests
{
    [Fact, Trait("Category", "Linux")]
    public async Task PairsAndSendsBothWays()
    {
        if (Environment.GetEnvironmentVariable("FLY_LINUX_PEER") is not { } peer) return;
        using var p = new Pair();
        var got = new System.Collections.Concurrent.ConcurrentQueue<ReceivedBatch>();
        p.A.Received += got.Enqueue;
        await p.A.PairAsync(IPEndPoint.Parse(peer), default);
        await Task.Delay(2000); // until the panel there is closed: while it is open, Fly shows no notification

        // To Linux: files, then a clipboard copy, which the Linux side sends back when it sees it.
        var name = "ünï 文件 100% #1.txt";
        await p.Send(p.File("big.bin", 50_000_000), p.File(name, 1000));
        await p.A.SendAsync(SendBatch.Create(BatchKind.Clipboard, [p.File(name, 1000)]), default);

        // From Linux: a folder with names that Windows can't store.
        for (int i = 0; i < 1000 && got.IsEmpty; i++) await Task.Delay(20);
        Assert.True(got.TryDequeue(out var b), "nothing came back from Linux");
        var folder = b.Paths.Single();
        Assert.Equal(["12_30 notes.txt", "A.txt", "_NUL", "a (1).txt"], Directory.GetFiles(folder).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal));
        Assert.Equal("lower", File.ReadAllText(Path.Combine(folder, "a (1).txt")));
    }
}
