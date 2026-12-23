using System.Net;

namespace FlickFile.Tests;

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

    [Fact] public async Task ClearReachesThePeer()
    {
        using var p = await new Pair().Connect();
        var got = new TaskCompletionSource();
        p.B.ClipboardCleared += () => got.TrySetResult();
        await p.A.ClearPeerClipboardAsync();
        await got.Task.WaitAsync(TimeSpan.FromSeconds(5));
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
        int port = Random.Shared.Next(20000, 60000);
        using var a = new DiscoveryService(new Identity(Guid.NewGuid(), "A", 1), port, () => null);
        using var b = new DiscoveryService(new Identity(Guid.NewGuid(), "B", 2), port, () => null);
        var found = new TaskCompletionSource<DiscoveredPeer>();
        a.Seen += p => found.TrySetResult(p);
        a.Start(); b.Start();
        Assert.Equal("B", (await found.Task.WaitAsync(TimeSpan.FromSeconds(10))).Name);
    }
}
