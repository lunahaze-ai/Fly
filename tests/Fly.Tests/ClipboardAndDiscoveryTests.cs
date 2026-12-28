using System.Net;

namespace Fly.Tests;

public class ClipboardPolicyTests
{
    private static readonly ClipboardState
        DeskflowEmpty = new(false, true, false, false), DeskflowText = new(false, true, false, true),
        Ours = new(true, true, true, false), LocalFiles = new(false, false, true, false), LocalText = new(false, false, false, true);

    private static ClipboardPolicy Holding() { var p = new ClipboardPolicy(); p.Hold(["f"]); return p; }

    [Fact] public void RestoresFilesEveryTimeDeskflowEmptiesTheClipboard()
    {
        var p = Holding();
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(ClipboardAction.Restore, p.OnChange(DeskflowEmpty));
            Assert.Equal(ClipboardAction.None, p.OnChange(Ours)); // our own write must not loop
        }
    }

    [Fact] public void SurvivesOldTextShownDuringASwitch()
    {
        var p = Holding();
        Assert.Equal(ClipboardAction.None, p.OnChange(DeskflowText));
        Assert.Equal(ClipboardAction.Restore, p.OnChange(DeskflowEmpty));
    }

    [Fact] public void LocalCopyReplacesHeldFiles()
    {
        var p = Holding();
        Assert.Equal(ClipboardAction.LocalOther, p.OnChange(LocalText));
        Assert.Equal(ClipboardAction.None, p.OnChange(DeskflowEmpty));
        Assert.Equal(ClipboardAction.LocalFiles, p.OnChange(LocalFiles));
    }

    [Fact] public void ReceivedTextIsHeldLikeFiles()
    {
        var p = Holding();
        var c = new ClipContent("t", null, null);
        p.Hold(c);
        Assert.Null(p.Held);
        Assert.Equal(ClipboardAction.None, p.OnChange(DeskflowText));
        Assert.Equal(ClipboardAction.Restore, p.OnChange(DeskflowEmpty));
        Assert.Same(c, p.HeldContent);
        Assert.Equal(ClipboardAction.LocalOther, p.OnChange(LocalText));
        Assert.Null(p.HeldContent);
    }

    [Fact] public async Task ClearReachesThePeer()
    {
        using var p = await new Pair().Connect();
        var got = new TaskCompletionSource();
        p.B.ClipboardCleared += () => got.TrySetResult();
        await p.A.ClearPeerClipboardAsync();
        await got.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }
}

public class ContentPolicyTests
{
    /// <summary>The first bytes of a PNG file, which say its size. The rest is noise.</summary>
    private static byte[] Png(int length, int width = 100, int height = 100)
    {
        var b = new byte[length];
        new Random(1).NextBytes(b);
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(b, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(16), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(20), height);
        return b;
    }

    [Fact] public async Task ContentArrivesExactly()
    {
        using var p = await new Pair().Connect();
        var got = new System.Collections.Concurrent.BlockingCollection<(ClipContent C, int Stamp)>();
        p.B.CopyStamp = () => 7;
        p.B.ContentReceived += (c, s) => got.Add((c, s));
        ClipContent[] all =
        [
            new("ünï 文件 🎉\r\nline", "<b>ü</b>", null, true),
            new(null, "<img src=x>", Png(5_000_000), false, true),
            new(new string('x', ClipContent.Limit), null, null),
        ];
        foreach (var c in all)
        {
            Assert.True(await p.A.SendContentAsync(c, default));
            Assert.True(got.TryTake(out var r, 5000));
            Assert.Equal((c.Text, c.Html, c.Secret, c.Unix, 7), (r.C.Text, r.C.Html, r.C.Secret, r.C.Unix, r.Stamp));
            Assert.Equal(c.Png, r.C.Png);
        }
        await Assert.ThrowsAsync<TransferException>(() => p.A.SendContentAsync(new(new string('x', ClipContent.Limit + 1), null, null), default));
    }

    [Fact] public async Task OnlyTheLatestOfManyQuickCopiesCounts()
    {
        using var p = await new Pair().Connect();
        var got = new System.Collections.Concurrent.ConcurrentQueue<string>();
        p.B.ContentReceived += (c, _) => got.Enqueue(c.Text!);
        for (int round = 0; round < 5; round++)
        {
            CancellationTokenSource? last = null;
            for (int i = 0; i < 20; i++)
            {
                last?.Cancel();
                last = new();
                var send = p.A.SendContentAsync(new($"{round} {i}", null, null), last.Token);
                if (i == 19) Assert.True(await send); else _ = send.ContinueWith(t => t.Exception, TaskScheduler.Default);
                if (i % 5 == 0) await Task.Delay(3);
            }
            Assert.Equal($"{round} 19", got.Last());
        }
    }

    /// <summary>A copy that was made while the computers were apart comes later, but never over a newer one.</summary>
    [Fact] public async Task ALateCopyDoesNotReplaceANewerOne()
    {
        using var p = await new Pair().Connect();
        var got = new System.Collections.Concurrent.ConcurrentQueue<string>();
        p.B.ContentReceived += (c, _) => got.Enqueue(c.Text!);
        var files = new System.Collections.Concurrent.ConcurrentQueue<string>();
        p.B.Received += b => files.Enqueue(b.Title);
        int age = int.MaxValue;
        p.B.CopyAge = () => age;
        Assert.True(await p.A.SendContentAsync(new("late", null, null), default, 60_000));
        age = 5_000;
        Assert.True(await p.A.SendContentAsync(new("older", null, null), default, 60_000));
        await Assert.ThrowsAsync<TransferException>(() => p.A.SendAsync(SendBatch.Create(BatchKind.Clipboard, [p.File("old.txt", 10)], age: 60_000), default));
        Assert.True(await p.A.SendContentAsync(new("now", null, null), default));
        await p.A.SendAsync(SendBatch.Create(BatchKind.Clipboard, [p.File("new.txt", 10)], age: 1_000), default);
        Assert.Equal(["late", "now"], got);
        Assert.Equal(["new.txt"], files);
    }

    [Fact] public async Task FailsSilentlyWhenThePeerIsGone()
    {
        using var p = await new Pair().Connect();
        p.B.Dispose();
        Assert.False(await p.A.SendContentAsync(new("x", null, null), default));
    }

    [Fact] public void RefusesBadContent()
    {
        void Bad(ContentHead h, byte[] b) => Assert.Throws<ProtocolException>(() => ClipContent.Unpack(h, b));
        Bad(new(0, 0, 0, false, false), []);
        Bad(new(5, 0, 0, false, false), new byte[4]);
        Bad(new(-1, 5, 0, false, false), new byte[4]);
        Bad(new(int.MaxValue, int.MaxValue, 6, false, false), new byte[4]);
        Bad(new(0, 0, 40, false, false), new byte[40]);
        Bad(new(0, 0, 40, false, false), Png(40, 60000, 60000)); // would need 14 GB
        Assert.NotNull(ClipContent.Unpack(new(0, 0, 40, false, false), Png(40)).Png);
    }

    [Fact] public void LineEndsFitTheSystem()
    {
        Assert.Equal("a\r\nb\r\n", new ClipContent("a\nb\r\n", null, null, Unix: true).WindowsText);
        Assert.Equal("a\nb\r\n", new ClipContent("a\nb\r\n", null, null).WindowsText); // from Windows: as it was
        Assert.Equal("a\nb\n", new ClipContent("a\nb\r\n", null, null).UnixText);
        Assert.True(new ClipContent("a\r\nb", null, null).SameAs(new("a\nb", "<p>", null)));
        Assert.False(new ClipContent("a", null, null).SameAs(new(null, "a", null)));
    }
}

public class DiscoveryTests
{
    [Fact] public void PacketRoundTrip()
    {
        var me = new Identity(Guid.NewGuid(), "LAPTOP-Ü", 52526);
        var p = DiscoveryService.Encode(me);
        Assert.Equal(me, DiscoveryService.Decode(p));
        Assert.Null(DiscoveryService.Decode(p.AsSpan(1)));
        Assert.Null(DiscoveryService.Decode(p.AsSpan(0, p.Length - 1)));
    }

    [Theory]
    [InlineData("192.168.1.42", 24, "192.168.1.255")] [InlineData("10.1.2.3", 20, "10.1.15.255")]
    public void BroadcastAddress(string a, int prefix, string expected) =>
        Assert.Equal(IPAddress.Parse(expected), DiscoveryService.Broadcast(IPAddress.Parse(a), prefix));

    [Fact] public async Task TwoServicesFindEachOther()
    {
        int port = Pair.FreePort();
        using var a = new DiscoveryService(new Identity(Guid.NewGuid(), "A", 1), port, () => null);
        using var b = new DiscoveryService(new Identity(Guid.NewGuid(), "B", 2), port, () => null);
        var found = new TaskCompletionSource<DiscoveredPeer>();
        a.Seen += p => found.TrySetResult(p);
        a.Start(); b.Start();
        Assert.Equal("B", (await found.Task.WaitAsync(TimeSpan.FromSeconds(10))).Name);
    }
}
