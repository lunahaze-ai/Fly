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
        w.LookChanged += (r, _) => rings.Add(r);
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
                ring.Start(RingSize.Off);
                Assert.False(IsWindowVisible(ring.Handle));
                var clock = System.Diagnostics.Stopwatch.StartNew();
                ring.ShowNow(RingSize.Medium);
                Assert.InRange(clock.ElapsedMilliseconds, 0, 30); // the input hook shares its thread
                Assert.True(IsWindowVisible(ring.Handle));
                while (clock.ElapsedMilliseconds < 1500 && IsWindowVisible(ring.Handle)) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(5); }
                Assert.InRange(clock.ElapsedMilliseconds, 600, 1100);
                int Width(RingSize size) { ring.ShowNow(size); Assert.True(IsWindowVisible(ring.Handle)); var r = new int[4]; GetWindowRect(ring.Handle, r); return r[2] - r[0]; }
                int large = Width(RingSize.Large), small = Width(RingSize.Small); // and again, while the one before still shows
                Assert.InRange((double)large / small, 2.1, 2.5);
            }
            catch (Exception e) { failed = e; }
        });
        t.Start(); t.Join();
        CloseDesktop(d);
        Assert.Null(failed);
    }

    /// <summary>Rows: white, grey, black and a picture-like background; at 100 and 200 percent. For looking at.</summary>
    [Fact] public void RipplePictures()
    {
        double[] at = [0.03, 0.08, 0.15, 0.25, 0.4, 0.55, 0.7, 0.85];
        using var sheet = new System.Drawing.Bitmap(at.Length * 152, 4 * 152 + 80);
        using var g = System.Drawing.Graphics.FromImage(sheet);
        System.Drawing.Color[] back = [System.Drawing.Color.White, System.Drawing.Color.FromArgb(128, 128, 128), System.Drawing.Color.FromArgb(24, 24, 24), System.Drawing.Color.FromArgb(16, 92, 160)];
        for (int row = 0; row < 5; row++)
        {
            using var brush = new System.Drawing.SolidBrush(back[row % 4]);
            g.FillRectangle(brush, 0, row * 152, sheet.Width, 152);
            for (int i = 0; i < at.Length; i++)
            {
                double scale = row == 4 ? 1 : 2;
                int side = new Ripple(0).Side(scale);
                var pixels = new uint[side * side];
                var accent = SystemTheme.Accent(false);
                new Ripple(accent.ToArgb() & 0xFFFFFF).Draw(at[i], scale, pixels);
                Assert.All(pixels, p => Assert.True((p >> 16 & 255) <= p >> 24 && (p >> 8 & 255) <= p >> 24 && (p & 255) <= p >> 24)); // or it would glow in wrong colours
                for (int e = 0; e < side; e++) Assert.True(pixels[e] >> 24 == 0 && pixels[e * side] >> 24 == 0, "cut off at the edge");
                using var one = new System.Drawing.Bitmap(side, side, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                var d = one.LockBits(new(0, 0, side, side), System.Drawing.Imaging.ImageLockMode.WriteOnly, one.PixelFormat);
                System.Runtime.InteropServices.Marshal.Copy((int[])(object)pixels, 0, d.Scan0, pixels.Length);
                one.UnlockBits(d);
                g.DrawImage(one, i * 152 + (152 - side) / 2, row * 152 + (row == 4 ? 2 : 0), side, side);
            }
        }
        sheet.Save(Path.Combine(Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyTests", "ui")).FullName, "Ripple.png"));
        foreach (var size in Enum.GetValues<RingSize>())
            foreach (var strong in new[] { false, true })
            {
                var r = new Ripple(0xFF, size, false, strong);
                int n = r.Side(1.5);
                var p = new uint[n * n];
                for (double at1 = 0; at1 < 1; at1 += 0.05) { r.Draw(at1, 1.5, p); for (int e = 0; e < n; e++) Assert.True(p[e] == 0 && p[e * n] == 0, $"{size} is cut off at the edge"); }
            }
        // Nothing is left at the end, and drawing takes next to no time: the mouse waits for the thread that does it.
        var last = new uint[new Ripple(0, RingSize.Large).Side(2) * new Ripple(0, RingSize.Large).Side(2)];
        new Ripple(0xFF, RingSize.Large).Draw(1, 2, last);
        Assert.All(last, p => Assert.Equal(0u, p));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 100; i++) new Ripple(0xFF, RingSize.Large).Draw(i / 100.0, 2, last);
        Assert.InRange(clock.Elapsed.TotalMilliseconds / 100, 0, 3);
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "FlyTests", "ui", "ripple.txt"), $"{clock.Elapsed.TotalMilliseconds / 100:0.00} ms a frame at 200%");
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
