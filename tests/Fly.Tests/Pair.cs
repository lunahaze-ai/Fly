using System.Net;
using System.Net.Sockets;

namespace Fly.Tests;

/// <summary>Two engines on this computer, talking over loopback.</summary>
internal sealed class Pair : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "FlyTests", Guid.NewGuid().ToString("N"));
    public TransferNode A { get; }
    public TransferNode B { get; }
    public Store StoreB { get; }
    public MemoryKeyStore KeysA { get; } = new();
    public string Inbox => Path.Combine(Dir, "inbox-b");
    public string ClipB => Path.Combine(Dir, "clip-b");
    public string Source { get; }

    public Pair()
    {
        Source = Directory.CreateDirectory(Path.Combine(Dir, "source")).FullName;
        StoreB = new Store(Path.Combine(Dir, "cfg-b"));
        // Port 0 = any free port; discovery uses a random port so tests never meet a real Fly.
        A = Make("A", new Store(Path.Combine(Dir, "cfg-a")), KeysA, "inbox-a", "clip-a");
        B = Make("B", StoreB, new MemoryKeyStore(), "inbox-b", "clip-b");
    }

    /// <summary>For TCP and UDP. Below the ports that systems hand out by themselves, and tried first: Windows also reserves whole ranges.</summary>
    public static int FreePort()
    {
        while (true)
        {
            int port = Random.Shared.Next(20000, 32000);
            try
            {
                using Socket t = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true }, u = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
                t.Bind(new IPEndPoint(IPAddress.Any, port));
                u.Bind(new IPEndPoint(IPAddress.Any, port));
                return port;
            }
            catch (SocketException) { }
        }
    }

    private TransferNode Make(string name, Store store, IKeyStore keys, string inbox, string clip)
    {
        var c = new AppConfig { TransferPort = 0, DiscoveryPort = FreePort(), ReceiveFolder = Path.Combine(Dir, inbox) };
        var n = new TransferNode(c, store, keys, name, Path.Combine(Dir, clip)) { ConfirmPairing = _ => Task.FromResult(true) };
        n.Start();
        return n;
    }

    public IPEndPoint AddressB => new(IPAddress.Loopback, B.Me.Port);

    public async Task<Pair> Connect()
    {
        await A.PairAsync(AddressB, default);
        for (int i = 0; B.Peer is null && i < 500; i++) await Task.Delay(10); // B notes it a moment later
        return this;
    }

    public string File(string name, int size, int seed = 1)
    {
        var p = Path.Combine(Source, name);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var b = new byte[size];
        new Random(seed).NextBytes(b);
        System.IO.File.WriteAllBytes(p, b);
        return p;
    }

    public Task Send(params string[] paths) => A.SendAsync(SendBatch.Create(BatchKind.Files, paths), default);

    public void Dispose()
    {
        A.Dispose(); B.Dispose();
        for (int i = 0; i < 20; i++)
            try { Directory.Delete(Dir, true); return; } catch (IOException) { Thread.Sleep(50); } catch (UnauthorizedAccessException) { Thread.Sleep(50); }
    }
}
