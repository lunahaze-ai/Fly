using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;

namespace Fly.Tests;

/// <summary>The Windows side of the guard without installing it: its pipe, and how it follows from desktop to desktop.</summary>
public class GuardWindowsTests
{
    private static async Task Until(Func<bool> f, string what, int ms = 8000)
    {
        for (var t = Stopwatch.StartNew(); t.ElapsedMilliseconds < ms; await Task.Delay(5)) if (f()) return;
        Assert.Fail(what);
    }

    [Fact] public async Task WishesCanOnlyStopOrMove()
    {
        var peer = Guid.NewGuid();
        var saved = new List<string>();
        var w = new GuardWishes(peer, true, IPEndPoint.Parse("10.0.0.1:52526"), (s, a) => saved.Add($"{s} {a}"));
        int changes = 0;
        w.Changed += () => changes++;
        var name = "FlyGuardTest-" + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var serve = Task.Run(() => GuardHelper.ServePipeAsync(() => new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Message, PipeOptions.Asynchronous), w, () => new(7, peer, true), stop.Token));
        async Task Say(GuardWish x) => Assert.Equal(new GuardState(7, peer, true), await GuardClient.AskAsync(x, default, name));
        await Say(new(true, peer, "10.0.0.1", 52526));
        Assert.Equal((0, 0), (changes, saved.Count));
        await Say(new(true, Guid.NewGuid(), "6.6.6.6", 1)); // paired with another computer, or another user's Fly
        Assert.False(w.Share);
        await Say(new(true, peer, "10.0.0.2", 52526));
        Assert.True(w.Share);
        Assert.Equal("10.0.0.2:52526", w.Address!.ToString());
        await Say(new(true, peer, "10.0.0.2", 52526, Quit: true));
        Assert.False(w.Share);
        await Say(new(false, peer, @"\\evil\x", 52526)); // not an address: nothing of it counts
        Assert.Equal(["True 10.0.0.2:52526"], saved);
        // Nonsense, and a program that connects and stays silent, don't stop the next one.
        using (var bad = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous)) { await bad.ConnectAsync(2000); await bad.WriteAsync(new byte[] { 1, 2, 3 }); }
        using (var silent = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await silent.ConnectAsync(2000);
            await Say(new(false, peer, "10.0.0.2", 52526));
        }
        Assert.Equal("False 10.0.0.2:52526", saved[^1]);
        await Say(new(true, peer, "10.0.0.2", 52526));
        Assert.True(w.Share);
        // Quitting happens on the UI thread, which waits and does nothing else meanwhile.
        bool said = false;
        var ui = new Thread(() => { SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext()); said = GuardClient.SayQuit(new(true, peer, "10.0.0.2", 52526), name); });
        ui.Start(); ui.Join();
        Assert.True(said);
        Assert.False(w.Share);
        stop.Cancel();
        await serve;
    }

    /// <summary>On two desktops of its own that nobody sees. The real one isn't touched.</summary>
    [Fact] public async Task FollowsToTheDesktopInFront()
    {
        string n = Guid.NewGuid().ToString("N")[..8], one = "FlyOne" + n, two = "FlyTwo" + n, front = one;
        var a = CreateDesktop(one, 0, 0, 0, 0x10000000, 0);
        var b = CreateDesktop(two, 0, 0, 0, 0x10000000, 0);
        Assert.True(a != 0 && b != 0);
        try
        {
            using var e = new EverywhereInput(() => OpenDesktop(front, 0, false, 0x10000000));
            e.Listen(new InputSource(e, () => Edge.Right, () => false, _ => { }));
            Assert.Equal((one, one), (e.Desktop, e.HookedOn));
            for (int i = 0; i < 4; i++)
            {
                front = i % 2 == 0 ? two : one;
                Assert.Equal(front, e.Desktop);
                await Until(() => e.HookedOn == front, "hooks follow");
            }
            Assert.True(e.OnDesktop);
            front = "gone";
            Assert.False(e.OnDesktop);
            Assert.False(e.MoveTo(0, 0)); // nothing is played while no desktop can be reached
        }
        finally { CloseDesktop(a); CloseDesktop(b); }
    }

    /// <summary>On a desktop of its own that nobody sees.</summary>
    [Fact] public void RingShowsAndGoes()
    {
        var d = CreateDesktop("FlyRing" + Guid.NewGuid().ToString("N")[..8], 0, 0, 0, 0x10000000, 0);
        Assert.NotEqual(0, d);
        Exception? failed = null;
        var t = new Thread(() =>
        {
            try
            {
                Assert.True(SetThreadDesktop(d));
                using var ring = new ArrivalRing();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                ring.ShowNow();
                Assert.InRange(clock.ElapsedMilliseconds, 0, 60); // the input hook shares its thread
                Assert.True(IsWindowVisible(ring.Handle));
                while (clock.ElapsedMilliseconds < 1500 && IsWindowVisible(ring.Handle)) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(5); }
                Assert.InRange(clock.ElapsedMilliseconds, 400, 900);
                ring.ShowNow(); // and once more
                Assert.True(IsWindowVisible(ring.Handle));
            }
            catch (Exception e) { failed = e; }
        });
        t.Start(); t.Join();
        CloseDesktop(d);
        Assert.Null(failed);
        using var sheet = new System.Drawing.Bitmap(320, 100);
        using var g = System.Drawing.Graphics.FromImage(sheet);
        g.Clear(System.Drawing.Color.White); g.FillRectangle(System.Drawing.Brushes.Black, 160, 0, 160, 100);
        foreach (int x in new[] { 10, 170 }) { using var one = ArrivalRing.Picture(96); using var two = ArrivalRing.Picture(144); g.DrawImage(one, x, 20, one.Width, one.Height); g.DrawImage(two, x + 60, 15, two.Width, two.Height); }
        sheet.Save(Path.Combine(Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyTests", "ui")).FullName, "Ring.png"));
    }

    [Fact] public void SettingsSayWhatIsMissing()
    {
        var p = new PeerRecord(Guid.NewGuid(), "LAPTOP-B", "", 0, default, default);
        Assert.Equal("Set up", GuardClient.Describe(false, null, p, true).Item2);
        Assert.Null(GuardClient.Describe(false, null, null, true).Item1);
        Assert.Null(GuardClient.Describe(false, null, p, false).Item1);
        // It can be removed even when nothing is paired or shared.
        Assert.Equal("Remove", GuardClient.Describe(true, null, null, true).Item2);
        Assert.Equal("Remove", GuardClient.Describe(true, new(Guard.Version, p.DeviceId, false), p, false).Item2);
        Assert.Equal(("LAPTOP-B can type there", "Remove"), GuardClient.Describe(true, new(Guard.Version, p.DeviceId, true), p, true));
        Assert.Equal("Update", GuardClient.Describe(true, new(Guard.Version + 1, p.DeviceId, true), p, true).Item2);
        Assert.Equal("Set up", GuardClient.Describe(true, new(Guard.Version, Guid.NewGuid(), false), p, true).Item2);
        Assert.Equal(2, GuardSetup.Install(["not an address", "x", "y"]));
        Assert.Equal(2, GuardHelper.Run("x")); // only for the system
        Assert.Equal(1, GuardService.Run()); // only when Windows starts it
    }

    [DllImport("user32")] private static extern bool SetThreadDesktop(IntPtr d);
    [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr w);
    [DllImport("user32", EntryPoint = "CreateDesktopW", CharSet = CharSet.Unicode)] private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, int flags, uint access, IntPtr attributes);
    [DllImport("user32", EntryPoint = "OpenDesktopW", CharSet = CharSet.Unicode)] private static extern IntPtr OpenDesktop(string name, int flags, bool inherit, uint access);
    [DllImport("user32")] private static extern bool CloseDesktop(IntPtr d);
}
