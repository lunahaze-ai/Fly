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
        var texts = new System.Collections.Concurrent.ConcurrentQueue<ClipContent>();
        p.A.ContentReceived += (c, _) => texts.Enqueue(c);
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

        // Text both ways. Versions before 0.5 only learn that their files are out of date.
        bool old = Environment.GetEnvironmentVariable("FLY_LINUX_OLD") is not null;
        Assert.Equal(!old, await p.A.SendContentAsync(new("ünï 文件\r\nfrom Windows", "<b>ünï</b>", null), default));
        if (old) return;
        for (int i = 0; i < 500 && texts.IsEmpty; i++) await Task.Delay(20);
        Assert.True(texts.TryDequeue(out var t), "no text came back from Linux");
        Assert.Equal("from Linux\r\n文件", t.WindowsText);

        // The mouse goes to Linux and comes back over the same edge.
        var mouse = new InputTests.Computer();
        using var link = new InputLink(p.A, mouse, new AppConfig { ShareInput = true });
        async Task Until(Func<bool> f, string what) { for (int i = 0; i < 400; i++) { if (f()) return; await Task.Delay(20); } Assert.Fail($"{what}: {link.Status}"); }
        await Until(() => link.Status.StartsWith("Ready"), "input");
        mouse.Position = (999, 400);
        Assert.True(mouse.Push(link.Source, 5, 0));
        for (int i = 0; i < 123; i++) mouse.Push(link.Source, 2, 0);
        await Task.Delay(1500); // Linux looks where the pointer is
        Assert.True(link.Source.Away);
        mouse.Push(link.Source, -400, 0);
        await Until(() => !link.Source.Away, "back from Linux");
    }
}
