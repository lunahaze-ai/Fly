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
        var rings = new List<RingSize>();
        w.LookChanged += (r, _) => rings.Add(r.Size);
        var name = "FlyGuardTest-" + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var serve = Task.Run(() => GuardHelper.ServePipeAsync(() => new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Message, PipeOptions.Asynchronous), w, () => new(7, peer, true), stop.Token));
        async Task Say(GuardWish x) => Assert.Equal(new GuardState(7, peer, true), await GuardClient.AskAsync(x, default, name));
        await Say(new(true, peer, "10.0.0.1", 52526));
        Assert.Equal((0, 0), (changes, saved.Count));
        foreach (var size in new[] { RingSize.Large, RingSize.Large, (RingSize)9, RingSize.Off }) await Say(new(true, peer, "10.0.0.1", 52526, Ring: size));
        await Say(new(true, Guid.NewGuid(), "6.6.6.6", 1, Ring: RingSize.Small)); // not from another user's Fly
        await Say(new(true, peer, "10.0.0.1", 52526, Ring: RingSize.Medium));
        Assert.Equal([RingSize.Medium, RingSize.Large, RingSize.Off, RingSize.Medium], rings);
        var crossings = new List<Crossing>();
        w.LookChanged += (_, c) => crossings.Add(c);
        foreach (var c in new[] { Crossing.Push, Crossing.Push, (Crossing)9, Crossing.Edge }) await Say(new(true, peer, "10.0.0.1", 52526, Crossing: c));
        Assert.Equal([Crossing.Push, Crossing.Edge], crossings);
        var effects = new List<Effect>();
        w.LookChanged += (r, _) => effects.Add(r.Effect);
        foreach (var e in new[] { Effect.Bloom, Effect.Bloom, (Effect)99, Effect.Ripple, Effect.Silk }) await Say(new(true, peer, "10.0.0.1", 52526, Effect: GuardWish.Say(e).Old, Newer: GuardWish.Say(e).Newer));
        Assert.Equal([Effect.Bloom, Effect.Ripple, Effect.Silk], effects);
        Assert.Equal(0, saved.Count);
        Assert.Equal(RingSize.Medium, System.Text.Json.JsonSerializer.Deserialize("{\"Share\":true}", GuardJson.Default.GuardWish)!.Ring); // from Fly 0.6
        changes = 0;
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
                ring.Start(new(RingSize.Off));
                Assert.False(IsWindowVisible(ring.Handle));
                var clock = System.Diagnostics.Stopwatch.StartNew();
                ring.ShowNow(new());
                Assert.InRange(clock.ElapsedMilliseconds, 0, 30);
                Assert.True(IsWindowVisible(ring.Handle));
                while (clock.ElapsedMilliseconds < 1500 && IsWindowVisible(ring.Handle)) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(5); }
                Assert.InRange(clock.ElapsedMilliseconds, 600, 1100);
                int Width(RingSize size) { ring.ShowNow(new(size)); Assert.True(IsWindowVisible(ring.Handle)); var r = new int[4]; GetWindowRect(ring.Handle, r); return r[2] - r[0]; }
                int large = Width(RingSize.Large), small = Width(RingSize.Small); // and again, while the one before still shows
                Assert.InRange((double)large / small, 2.1, 2.5);
            }
            catch (Exception e) { failed = e; }
        });
        t.Start(); t.Join();
        CloseDesktop(d);
        Assert.Null(failed);
    }

    /// <summary>A row for each effect on white, on dark and on a coloured background. For looking at.</summary>
    [Fact] public void EffectPictures()
    {
        double[] at = [0.05, 0.12, 0.2, 0.3, 0.42, 0.55, 0.68, 0.82];
        var effects = Enum.GetValues<Effect>();
        System.Drawing.Color[] back = [System.Drawing.Color.White, System.Drawing.Color.FromArgb(24, 24, 24), System.Drawing.Color.FromArgb(16, 92, 160)];
        int accent = SystemTheme.Accent(false).ToArgb() & 0xFFFFFF;
        using var sheet = new System.Drawing.Bitmap(at.Length * 152, effects.Length * back.Length * 152);
        using var g = System.Drawing.Graphics.FromImage(sheet);
        for (int row = 0; row < effects.Length * back.Length; row++)
        {
            using var brush = new System.Drawing.SolidBrush(back[row % back.Length]);
            g.FillRectangle(brush, 0, row * 152, sheet.Width, 152);
            var ripple = new Ripple(accent, new(Effect: effects[row / back.Length]));
            int side = ripple.Side(2);
            for (int i = 0; i < at.Length; i++)
            {
                var pixels = new uint[side * side];
                ripple.Draw(at[i], 2, pixels);
                using var one = new System.Drawing.Bitmap(side, side, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                var d = one.LockBits(new(0, 0, side, side), System.Drawing.Imaging.ImageLockMode.WriteOnly, one.PixelFormat);
                System.Runtime.InteropServices.Marshal.Copy((int[])(object)pixels, 0, d.Scan0, pixels.Length);
                one.UnlockBits(d);
                g.DrawImage(one, i * 152 + (152 - side) / 2, row * 152, side, side);
            }
        }
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyTests", "ui")).FullName;
        sheet.Save(Path.Combine(folder, "Effects.png"));
        // Right in every size and for everybody: nothing cut off, no wrong colours, something to see, and nothing left at the end.
        var times = new List<string>();
        double slowest = 0;
        foreach (var effect in effects)
        {
            foreach (var size in Enum.GetValues<RingSize>())
                foreach (var (calm, strong) in new[] { (false, false), (true, false), (false, true), (true, true) })
                {
                    var r = new Ripple(accent, new(size, effect), calm, strong);
                    int n = r.Side(1.5), most = 0;
                    var p = new uint[n * n];
                    for (double t = 0; t < 1; t += 0.04)
                    {
                        r.Draw(t, 1.5, p);
                        for (int e = 0; e < n; e++) Assert.True(p[e] == 0 && p[e * n] == 0 && p[e * n + n - 1] == 0 && p[(n - 1) * n + e] == 0, $"{effect} {size} is cut off at the edge at {t}");
                        foreach (var c in p) { most = Math.Max(most, (int)(c >> 24)); if ((c >> 16 & 255) > c >> 24 || (c >> 8 & 255) > c >> 24 || (c & 255) > c >> 24) Assert.Fail($"{effect} has a wrong colour"); }
                    }
                    Assert.InRange(most, 100, 255);
                    r.Draw(1, 1.5, p);
                    Assert.All(p, c => Assert.Equal(0u, c));
                }
            // The mouse waits for the thread that draws.
            var large = new Ripple(0xFF, new(RingSize.Large, effect));
            var frame = new uint[large.Side(2) * large.Side(2)];
            large.Draw(0.5, 2, frame);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 50; i++) large.Draw(i / 50.0, 2, frame);
            slowest = Math.Max(slowest, clock.Elapsed.TotalMilliseconds / 50);
            times.Add($"{effect}: {clock.Elapsed.TotalMilliseconds / 50:0.00} ms a frame, large at 200%");
        }
        File.WriteAllLines(Path.Combine(folder, "effects.txt"), times);
#if DEBUG
        Assert.InRange(slowest, 0, 40); // many times slower than what users get
#else
        Assert.InRange(slowest, 0, 5);
#endif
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
    [DllImport("user32")] private static extern bool GetWindowRect(IntPtr w, [MarshalAs(UnmanagedType.LPArray, SizeConst = 4), Out] int[] r);
    [DllImport("user32", EntryPoint = "CreateDesktopW", CharSet = CharSet.Unicode)] private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, int flags, uint access, IntPtr attributes);
    [DllImport("user32", EntryPoint = "OpenDesktopW", CharSet = CharSet.Unicode)] private static extern IntPtr OpenDesktop(string name, int flags, bool inherit, uint access);
    [DllImport("user32")] private static extern bool CloseDesktop(IntPtr d);
}
