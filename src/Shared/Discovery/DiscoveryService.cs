using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Fly;

internal sealed record DiscoveredPeer(Guid DeviceId, string Name, IPEndPoint EndPoint, DateTime LastSeen);

/// <summary>UDP heartbeat. It only says where a computer might be; identity is proven later over TCP.</summary>
internal sealed class DiscoveryService(Identity me, int port, Func<IPAddress?> knownPeer) : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan Retry = TimeSpan.FromSeconds(3);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DiscoveredPeer> _peers = new();
    private readonly CancellationTokenSource _cts = new();
    private volatile IPAddress[]? _broadcasts;
    private Socket? _socket;

    public event Action<DiscoveredPeer>? Seen;
    public string? Problem { get; private set; }
    public IReadOnlyList<DiscoveredPeer> Peers =>
        [.. _peers.Values.Where(p => DateTime.UtcNow - p.LastSeen < TimeSpan.FromSeconds(12)).OrderBy(p => p.Name)];

    public void Start()
    {
        if (!Open()) _ = Task.Run(KeepTrying);
    }

    private async Task KeepTrying()
    {
        try { do await Task.Delay(Retry, _cts.Token); while (!Open()); }
        catch (OperationCanceledException) { }
    }

    private bool Open()
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
        try
        {
            s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            if (OperatingSystem.IsWindows()) s.IOControl(unchecked((int)0x9800000C), [0], null); // SIO_UDP_CONNRESET off: ignore ICMP "port unreachable"
            s.Bind(new IPEndPoint(IPAddress.Any, port));
            _socket = s;
            Problem = null;
        }
        catch (SocketException e)
        {
            Problem = $"Fly can't look for computers because port {port} isn't available ({e.SocketErrorCode}). Connect by address, or choose a different discovery port in Settings.";
            s.Dispose();
            return false;
        }
        if (_cts.IsCancellationRequested) { s.Dispose(); return true; }
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        _ = Task.Run(SendLoop);
        _ = Task.Run(ReceiveLoop);
        return true;
    }

    private void OnNetworkChanged(object? s, EventArgs e) => _broadcasts = null;

    private async Task SendLoop()
    {
        var packet = Encode(me);
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                IEnumerable<IPAddress> targets = (_broadcasts ??= BroadcastAddresses()) ?? [];
                if (knownPeer() is { } known) targets = targets.Append(known);
                foreach (var a in targets)
                    try { await _socket!.SendToAsync(packet, SocketFlags.None, new IPEndPoint(a, port), _cts.Token); }
                    catch (SocketException) { _broadcasts = null; } // an adapter went away: list them again next time
            } while (await timer.WaitForNextTickAsync(_cts.Token));
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task ReceiveLoop()
    {
        var buf = new byte[512];
        var any = new IPEndPoint(IPAddress.Any, 0);
        while (!_cts.IsCancellationRequested)
            try
            {
                var r = await _socket!.ReceiveFromAsync(buf, SocketFlags.None, any, _cts.Token);
                if (Decode(buf.AsSpan(0, r.ReceivedBytes)) is not { } id || id.DeviceId == me.DeviceId) continue;
                if (_peers.Count > 200) foreach (var old in _peers.Values.Where(p => DateTime.UtcNow - p.LastSeen > TimeSpan.FromMinutes(1))) _peers.TryRemove(old.DeviceId, out _);
                if (_peers.Count > 1000) continue;
                var peer = new DiscoveredPeer(id.DeviceId, id.Name, new IPEndPoint(((IPEndPoint)r.RemoteEndPoint).Address, id.Port), DateTime.UtcNow);
                _peers[id.DeviceId] = peer;
                Seen?.Invoke(peer);
            }
            catch (SocketException) { try { await Task.Delay(200, _cts.Token); } catch (OperationCanceledException) { return; } }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
    }

    /// <summary>One subnet broadcast per adapter: 255.255.255.255 would leave through one adapter only, often a VPN.</summary>
    /// <returns>Null: the adapters are just changing, as after sleep. Ask again.</returns>
    private static IPAddress[]? BroadcastAddresses()
    {
        var found = new HashSet<IPAddress>();
        NetworkInterface[] all;
        try { all = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { return null; }
        foreach (var nic in all)
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            UnicastIPAddressInformationCollection addresses;
            try { addresses = nic.GetIPProperties().UnicastAddresses; }
            catch (NetworkInformationException) { continue; } // it is just going away
            foreach (var u in addresses)
                if (u.Address.AddressFamily == AddressFamily.InterNetwork && u.PrefixLength is > 0 and < 31)
                    found.Add(Broadcast(u.Address, u.PrefixLength));
        }
        return [.. found];
    }

    internal static IPAddress Broadcast(IPAddress a, int prefix)
    {
        Span<byte> b = stackalloc byte[4];
        a.TryWriteBytes(b, out _);
        BinaryPrimitives.WriteUInt32BigEndian(b, BinaryPrimitives.ReadUInt32BigEndian(b) | (uint)((1UL << (32 - prefix)) - 1));
        return new IPAddress(b);
    }

    internal static byte[] Encode(Identity id)
    {
        var name = Encoding.UTF8.GetBytes(Handshake.CleanName(id.Name));
        return [.. "FLCK"u8, Handshake.Version, .. id.DeviceId.ToByteArray(), (byte)(id.Port >> 8), (byte)id.Port, (byte)name.Length, .. name];
    }

    internal static Identity? Decode(ReadOnlySpan<byte> p)
    {
        if (p.Length < 24 || !p[..4].SequenceEqual("FLCK"u8) || p[4] != Handshake.Version || p.Length != 24 + p[23]) return null;
        int port = p[21] << 8 | p[22];
        return port == 0 ? null : new Identity(new Guid(p.Slice(5, 16)), Handshake.CleanName(Encoding.UTF8.GetString(p[24..])), port);
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _cts.Cancel();
        _socket?.Dispose();
    }
}
