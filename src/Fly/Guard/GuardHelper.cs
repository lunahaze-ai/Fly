using System.IO.Pipes;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Fly;

/// <summary>What the user's Fly tells the guard. Any program can send this, so it can only say where the other computer may be, stop or allow sharing with it, and choose the ring and how the pointer goes back.</summary>
internal sealed record GuardWish(bool Share, Guid Peer, string Ip, int Port, bool Quit = false, RingSize Ring = RingSize.Medium, Crossing Crossing = Crossing.Edge, Effect Effect = Effect.Ripple, Effect? Newer = null)
{
    /// <summary>A guard of before 0.8.9 would pass over everything if it doesn't know the effect, so it gets one that it knows.</summary>
    public static (Effect Old, Effect? Newer) Say(Effect e) => e <= Effect.Bloom ? (e, null) : (Effect.Ripple, e);
}
internal sealed record GuardState(int Version, Guid Peer, bool Connected);

[JsonSerializable(typeof(GuardWish)), JsonSerializable(typeof(GuardState))]
internal sealed partial class GuardJson : JsonSerializerContext;

/// <summary>The guard's settings in the registry, where only the system and administrators can read or change them.</summary>
internal static class GuardStore
{
    public const string Path = @"SOFTWARE\Fly\Guard";

    public static GuardPeer? Load()
    {
        using var k = Registry.LocalMachine.OpenSubKey(Path);
        return k?.GetValue("Key") is byte[] { Length: CryptoService.KeySize } key && Guid.TryParse(k.GetValue("Me") as string, out var me) && Guid.TryParse(k.GetValue("Peer") as string, out var peer)
            ? new GuardPeer(me, Environment.MachineName, peer, key) : null;
    }

    public static (bool Share, IPEndPoint? Address) LoadWish()
    {
        using var k = Registry.LocalMachine.OpenSubKey(Path);
        return (k?.GetValue("Share") is 1, IPEndPoint.TryParse(k?.GetValue("Address") as string ?? "", out var a) ? a : null);
    }

    public static void SaveWish(bool share, IPEndPoint address)
    {
        using var k = Registry.LocalMachine.OpenSubKey(Path, true);
        k?.SetValue("Share", share ? 1 : 0);
        k?.SetValue("Address", address.ToString());
    }

    public static (ArrivalLook Ring, Crossing Crossing) LoadLook()
    {
        using var k = Registry.LocalMachine.OpenSubKey(Path);
        return (new(k?.GetValue("Ring") is int r && Enum.IsDefined((RingSize)r) ? (RingSize)r : RingSize.Medium, k?.GetValue("Effect") is int e && Enum.IsDefined((Effect)e) ? (Effect)e : Effect.Ripple), k?.GetValue("Crossing") is int c && Enum.IsDefined((Crossing)c) ? (Crossing)c : Crossing.Edge);
    }

    public static void SaveLook(ArrivalLook ring, Crossing crossing)
    {
        using var k = Registry.LocalMachine.OpenSubKey(Path, true);
        k?.SetValue("Ring", (int)ring.Size);
        k?.SetValue("Effect", (int)ring.Effect);
        k?.SetValue("Crossing", (int)crossing);
    }

    /// <summary>The access list is there before the key is.</summary>
    public static void Save(GuardPeer p, IPEndPoint address)
    {
        var acl = new RegistrySecurity();
        acl.SetAccessRuleProtection(true, false);
        foreach (var who in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            acl.AddAccessRule(new RegistryAccessRule(new SecurityIdentifier(who, null), RegistryRights.FullControl, InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        using var k = Registry.LocalMachine.CreateSubKey(Path, true);
        k.SetAccessControl(acl);
        k.SetValue("Me", p.Me.ToString());
        k.SetValue("Peer", p.Peer.ToString());
        k.SetValue("Key", p.Key);
        SaveWish(true, address);
    }

    public static void Delete()
    {
        Registry.LocalMachine.DeleteSubKeyTree(Path, false);
        using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Fly");
        if (k is { SubKeyCount: 0, ValueCount: 0 }) Registry.LocalMachine.DeleteSubKey(@"SOFTWARE\Fly", false);
    }
}

/// <summary>Runs with the system's rights in the session that the user sees, because the service itself can't reach any screen.</summary>
internal static class GuardHelper
{
    public const string Pipe = "FlyGuard";

    /// <param name="stop">The name of the event by which the service ends this process.</param>
    public static int Run(string stop)
    {
        using var me = WindowsIdentity.GetCurrent();
        if (!me.IsSystem || GuardStore.Load() is not { } peer) return 2;
        AppDomain.CurrentDomain.UnhandledException += (_, e) => GuardLog.Say($"Crashed: {e.ExceptionObject}");
        GuardLog.Say($"Started, version {Guard.Version}");
        (SecureChannel.Waits, Guard.Log) = (true, GuardLog.Say);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var end = EventWaitHandle.OpenExisting(stop);
        using var cts = new CancellationTokenSource();
        var (share, address) = GuardStore.LoadWish();
        var (ring, crossing) = GuardStore.LoadLook();
        using var input = new EverywhereInput(pointer: new(new PointerSettings(wanted: true))) { Ring = ring };
        using var wishes = new GuardWishes(peer.Peer, share, address, GuardStore.SaveWish);
        wishes.LookChanged += (r, c) => { input.Ring = r; crossing = c; GuardStore.SaveLook(r, c); };
        InputTarget? target = null;
        var source = new InputSource(input, () => Edge.Right, () => false, _ => { }, () =>
        {
            if (target is not { Active: true } t) return false;
            _ = Task.Run(t.End); // never wait in the hook
            return true;
        });
        target = new InputTarget(input, () => false, source.Holds, () => crossing);
        AppDomain.CurrentDomain.UnhandledException += (_, _) => target.Release();
        input.Listen(source); // only for the shortcut
        var link = new GuardLink(peer, input, target, () => wishes.Address, () => wishes.Share);
        wishes.Changed += link.Wake;
        var run = Task.Run(() => link.RunAsync(cts.Token));
        var pipe = Task.Run(() => ServePipeAsync(CreatePipe, wishes, () => new GuardState(Guard.Version, peer.Peer, link.Connected), cts.Token));
        end.WaitOne();
        GuardLog.Say("Asked to end");
        cts.Cancel();
        run.Wait(1500);
        target.Release();
        return 0;
    }

    /// <summary>For users at this computer, not for the network.</summary>
    private static NamedPipeServerStream CreatePipe()
    {
        var acl = new PipeSecurity();
        void Rule(WellKnownSidType who, PipeAccessRights what, AccessControlType how) => acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(who, null), what, how));
        Rule(WellKnownSidType.NetworkSid, PipeAccessRights.FullControl, AccessControlType.Deny);
        Rule(WellKnownSidType.InteractiveSid, PipeAccessRights.ReadWrite, AccessControlType.Allow);
        Rule(WellKnownSidType.LocalSystemSid, PipeAccessRights.FullControl, AccessControlType.Allow);
        return NamedPipeServerStreamAcl.Create(Pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Message, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 1024, 1024, acl);
    }

    internal static async Task ServePipeAsync(Func<NamedPipeServerStream> create, GuardWishes wishes, Func<GuardState> state, CancellationToken ct)
    {
        var buffer = new byte[1024];
        while (!ct.IsCancellationRequested)
            try
            {
                using var pipe = create();
                while (true)
                {
                    await pipe.WaitForConnectionAsync(ct);
                    try
                    {
                        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        t.CancelAfter(1000); // nobody can keep it busy
                        int n = await pipe.ReadAsync(buffer, t.Token);
                        if (n > 0 && pipe.IsMessageComplete && JsonSerializer.Deserialize(buffer.AsSpan(0, n), GuardJson.Default.GuardWish) is { } w) wishes.Hear(w);
                        await pipe.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(state(), GuardJson.Default.GuardState), t.Token);
                        while (await pipe.ReadAsync(buffer, t.Token) > 0) { } // until the other side has read the answer and closed
                    }
                    catch (Exception e) when (e is IOException or JsonException or NotSupportedException or OperationCanceledException && !ct.IsCancellationRequested) { }
                    pipe.Disconnect();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            { try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { return; } } // the helper before this one still has it
    }
}

/// <summary>Keeps to what the user's Fly said last. It stays valid after a restart, so that the sign-in screen works too.</summary>
internal sealed class GuardWishes(Guid peer, bool share, IPEndPoint? address, Action<bool, IPEndPoint> save) : IDisposable
{
    private readonly Lock _lock = new();
    private bool _paused;
    private (ArrivalLook, Crossing)? _look;
    public event Action? Changed;
    public event Action<ArrivalLook, Crossing>? LookChanged;
    public bool Share { get { lock (_lock) return share && !_paused; } }
    public IPEndPoint? Address { get { lock (_lock) return address; } }

    public void Hear(GuardWish w)
    {
        lock (_lock)
        {
            // Paired with another computer or with none, or Fly was closed: rest, but remember nothing.
            bool pause = w.Quit || w.Peer != peer;
            var look = (new ArrivalLook(w.Ring, w.Newer ?? w.Effect), w.Crossing);
            if (!pause && look != _look && Enum.IsDefined(w.Ring) && Enum.IsDefined(look.Item1.Effect) && Enum.IsDefined(w.Crossing)) { _look = look; LookChanged?.Invoke(look.Item1, look.Crossing); }
            bool same = pause == _paused;
            _paused = pause;
            if (!pause && IPAddress.TryParse(w.Ip, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && w.Port is > 0 and < 65536)
            {
                var to = new IPEndPoint(ip, w.Port);
                if (w.Share != share || !to.Equals(address)) { same = false; (share, address) = (w.Share, to); save(share, to); }
            }
            if (same) return;
        }
        Changed?.Invoke();
    }

    public void Dispose() => Changed = null;
}
