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
        public void Notify(string title, string text, Action? click) { }
        public void PlayArrival() { }
        public Task<string[]> AskFiles(string title) => Task.FromResult<string[]>([]);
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
        a.Do(() => a.Model.ArrivalRing = (int)RingSize.Off);
        a.Do(() => a.Model.Crossing = (int)Crossing.Push);
        Assert.Equal((Crossing.Push, Crossing.Edge), (a.Saved.Crossing, b.Saved.Crossing));
        Assert.Equal((RingSize.Off, RingSize.Medium), (a.Saved.ArrivalRing, b.Saved.ArrivalRing));
    }
}
