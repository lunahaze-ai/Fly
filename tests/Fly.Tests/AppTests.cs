using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

namespace Fly.Tests;

/// <summary>Two complete apps without their windows, each with a UI thread of its own.</summary>
public class AppTests
{
    private sealed class NoClipboard : IClipboard
    {
        public event Action? Changed { add { } remove { } }
        public uint Sequence => 0;
        public ClipboardState State => default;
        public bool TakesOverCopies => false;
        public Task<List<string>?> ReadFilesAsync() => Task.FromResult<List<string>?>(null);
        public Task<bool> WriteFilesAsync(IReadOnlyList<string> f, uint? s) => Task.FromResult(true);
        public Task<ClipContent?> ReadContentAsync() => Task.FromResult<ClipContent?>(null);
        public Task<bool> WriteContentAsync(ClipContent c, uint? s) => Task.FromResult(true);
        public Task ClearOwnAsync() => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class FakeGuard : IGuard
    {
        public int Asked;
        public bool NeedsPairing { get; set; } = true;
        public (string?, string?) State(PeerRecord? peer, bool share) => (null, null);
        public void Tell(PeerRecord? peer, AppConfig wants) { }
        public Task ChangeAsync(IPEndPoint? address, Identity me, Guid peer) { Asked++; return Task.CompletedTask; }
        public void Dispose() { }
    }

    private sealed class FakeApp : SynchronizationContext, IShell, IDisposable
    {
        private readonly BlockingCollection<Action> _todo = [];
        private readonly string _profile = "test" + Guid.NewGuid().ToString("N")[..12], _dir = Path.Combine(Path.GetTempPath(), "FlyTests", Guid.NewGuid().ToString("N"));
        public readonly InputTests.Computer Computer = new();
        public AppCore Core = null!;
        public MainViewModel Model => Core.Model;
        public int Port { get; } = Pair.FreePort();

        public FakeApp()
        {
            new Store(AppCore.SettingsFolder(_profile)).SaveConfig(new() { ReceiveFolder = _dir, TransferPort = Port, DiscoveryPort = Pair.FreePort(), AutoUpdate = false });
            new Thread(() => { SetSynchronizationContext(this); foreach (var a in _todo.GetConsumingEnumerable()) a(); }) { IsBackground = true }.Start();
            Do(() => { Core = new AppCore(this, _profile, new MemoryKeyStore(), new NoClipboard(), null); Core.Start(true); Core.PanelShown(true); });
        }

        public void Do(Action f) { var t = new TaskCompletionSource(); _todo.Add(() => { try { f(); t.SetResult(); } catch (Exception e) { t.SetException(e); } }); t.Task.GetAwaiter().GetResult(); }
        public override void Post(SendOrPostCallback d, object? state) => Post(() => d(state));
        public void Post(Action a) { try { _todo.Add(a); } catch (InvalidOperationException) { } }
        public AppConfig Saved => new Store(AppCore.SettingsFolder(_profile)).LoadConfig();

        public IInputSystem? Input => Computer;
        public bool PanelVisible => true;
        public bool PanelActive => true;
        public void OpenPanel(bool activate) { }
        public void HidePanel() { }
        public void ShowState(TrayState state, TransferStatus? transfer, string text) { }
        public void ApplyLook() { }
        public void Notify(string title, string text, Action? click) => Notes.Enqueue((title, click));
        public readonly ConcurrentQueue<(string Title, Action? Click)> Notes = new();
        public FakeGuard Lock = new();
        public IGuard? Guard => Lock;
        public void PlayArrival() { }
        public Task<string?> AskFolder(string title, string? start) => Task.FromResult<string?>(null);
        public void OpenFolder(string path) { }
        public void Reveal(string path) { }
        public string FirewallName => "";
        public bool FirewallMatters => false;
        public bool AllowFirewall(AppConfig ports) => true;
        public void SetAutoStart(bool on) { }
        public TimeSpan Idle() => default;
        public void Quit() { }

        public void Dispose()
        {
            Do(Core.Dispose);
            _todo.CompleteAdding();
            foreach (var d in new[] { AppCore.SettingsFolder(_profile), Path.Combine(Platform.CacheFolder, "Fly-" + _profile), _dir })
                try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch (IOException) { }
        }
    }

    private static async Task Until(Func<bool> f, string what)
    {
        for (var t = Stopwatch.StartNew(); t.ElapsedMilliseconds < 8000; await Task.Delay(10)) if (f()) return;
        Assert.Fail(what);
    }

    [Fact] public async Task TheOtherComputerFollowsTheChosenSide()
    {
        using FakeApp a = new(), b = new();
        a.Do(() => a.Core.Pair(new(IPAddress.Loopback, b.Port)));
        await Until(() => a.Model.Code is not null && b.Model.Code is not null, "codes");
        a.Do(() => a.Model.CodesMatch.Execute(null));
        b.Do(() => b.Model.CodesMatch.Execute(null));
        await Until(() => a.Core.Link == Link.Connected && b.Core.Link == Link.Connected, "paired");

        a.Do(() => a.Model.ShareInput = true); // both start with "on the right"
        await Until(() => b.Model.PeerSide == (int)Edge.Left, "B follows when A turns it on");
        Assert.False(b.Model.ShareInput); // but nothing is turned on for B
        await Until(() => { a.Do(a.Core.Tick); return a.Model.InputTrouble?.Contains("other computer too") == true; }, "A's first page says what is missing");
        b.Do(() => b.Model.ShareInput = true);
        await Until(() => { a.Do(a.Core.Tick); return a.Model.InputTrouble is null && a.Model.InputStatus!.StartsWith("Ready"); }, "ready");
        Assert.Equal((int)Edge.Right, a.Model.PeerSide);

        string? raised = null;
        a.Model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.PeerSide)) raised = e.PropertyName; };
        b.Do(() => { b.Model.PeerSide = (int)Edge.Right; b.Model.PeerSide = (int)Edge.Bottom; b.Model.PeerSide = (int)Edge.Top; }); // quickly through the list
        await Until(() => a.Model.PeerSide == (int)Edge.Bottom, "A follows B's last choice");
        await Task.Delay(500);
        Assert.Equal(((int)Edge.Bottom, (int)Edge.Top, nameof(MainViewModel.PeerSide)), (a.Model.PeerSide, b.Model.PeerSide, raised)); // and it doesn't echo
        Assert.Equal(Edge.Bottom, a.Saved.PeerSide);
        a.Do(() => a.Model.Effect = 0);
        a.Do(() => a.Model.Crossing = (int)Crossing.Push);
        Assert.Equal((Crossing.Push, Crossing.Edge), (a.Saved.Crossing, b.Saved.Crossing));
        Assert.Equal((RingSize.Off, RingSize.Medium), (a.Saved.ArrivalRing, b.Saved.ArrivalRing));
    }

    /// <summary>A's mouse can't use B's lock screen. Once B is unlocked, B offers to change that.</summary>
    [Fact] public async Task OffersTheLockScreenAfterUnlocking()
    {
        using FakeApp a = new(), b = new();
        a.Do(() => a.Core.Pair(new(IPAddress.Loopback, b.Port)));
        await Until(() => a.Model.Code is not null && b.Model.Code is not null, "codes");
        a.Do(() => a.Model.CodesMatch.Execute(null));
        b.Do(() => b.Model.CodesMatch.Execute(null));
        await Until(() => a.Core.Link == Link.Connected && b.Core.Link == Link.Connected, "paired");
        a.Do(() => a.Model.ShareInput = true);
        await Until(() => b.Model.PeerSide == (int)Edge.Left, "sides agree");
        b.Do(() => b.Model.ShareInput = true);
        await Until(() => a.Computer.Heard is { CanLeave: true }, "ready");
        // Asked as soon as the mouse is shared, and not again after "Not now".
        await Until(() => { b.Do(b.Core.Tick); return b.Model.AskAccess; }, "asks for access");
        Assert.True(b.Model.Dialog);
        b.Do(() => b.Model.CloseDialog.Execute(null));
        b.Do(b.Core.Tick);
        Assert.False(b.Model.AskAccess || b.Model.Dialog);
        Assert.NotEqual("", b.Saved.AccessAskedFor);
        Assert.Equal(0, b.Lock.Asked);
        // "Allow" starts the setup at once.
        await Until(() => { a.Do(a.Core.Tick); return a.Model.AskAccess; }, "asks for access on A");
        a.Do(() => a.Model.AllowAccess.Execute(null));
        await Until(() => a.Lock.Asked == 1, "sets it up");
        a.Do(a.Core.Tick);
        Assert.False(a.Model.AskAccess);
        Assert.Equal("", a.Saved.AccessAskedFor);
        bool Offered() => b.Notes.Any(n => n.Title.StartsWith("Unlock this computer"));

        a.Computer.Position = (999, 400);
        Assert.True(a.Computer.Push(a.Computer.Heard!, 5, 0));
        await Until(() => b.Computer.Position.X < 100, "arrived");
        b.Computer.OnDesktop = false; b.Computer.Interrupt();
        await Until(() => !a.Computer.Heard!.Away, "back");
        await Until(() => a.Notes.Any(n => n.Title.Contains("is locked")), "A hears why");
        b.Do(b.Core.Tick);
        Assert.False(Offered()); // nobody would see it
        b.Computer.OnDesktop = true;
        b.Do(b.Core.Tick);
        Assert.True(Offered());
        b.Do(() => b.Notes.Last().Click!());
        await Until(() => b.Lock.Asked == 1, "one click is enough");
        Assert.Equal(2, b.Model.Page);
        int notes = b.Notes.Count;
        b.Do(b.Core.Tick);
        Assert.Equal(notes, b.Notes.Count);
    }
}
