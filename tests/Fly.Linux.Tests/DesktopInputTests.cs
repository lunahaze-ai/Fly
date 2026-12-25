using System.Diagnostics;
using System.Runtime.InteropServices;
using Tmds.DBus.Protocol;

namespace Fly.Tests;

/// <summary>Real X servers and a real GNOME, without a screen. See tests/linux.sh and tests/linux-wayland.sh.</summary>
public class DesktopInputTests
{
    private const int Ctrl = 0xA2 << 16 | 0x1D, Alt = 0xA4 << 16 | 0x38, Backspace = 0x08 << 16 | 0x0E;
    private const int A = 0x1E, Shift = 0xA0 << 16 | 0x2A, ShiftRight = 0xA1 << 16 | 0x36;

    [Fact] public void KeysSurviveBothWays()
    {
        for (int l = 1; l < 250; l++) if (LinuxKeys.ToWindows(l) is not 0 and var w) Assert.Equal(l, LinuxKeys.ToLinux(w));
        // As the Windows hook reports them.
        Assert.Equal(119, LinuxKeys.ToLinux(KeyCode.Make(0x45, false, 0x13))); // Pause
        Assert.Equal(69, LinuxKeys.ToLinux(KeyCode.Make(0x45, true, 0x90))); // Num Lock
        Assert.Equal(54, LinuxKeys.ToLinux(KeyCode.Make(0x36, true, 0xA1))); // right Shift
        Assert.Equal(100, LinuxKeys.ToLinux(KeyCode.Make(0x38, true, 0xA5))); // AltGr
        Assert.Equal(98, LinuxKeys.ToLinux(KeyCode.Make(0x35, true, 0x6F))); // the slash of the number block
        Assert.Equal(53, LinuxKeys.ToLinux(KeyCode.Make(0x35, false, 0xBF)));
        Assert.Equal(115, LinuxKeys.ToLinux(KeyCode.Make(0, false, 0xAF))); // volume up, from a keyboard that tells no place
        foreach (int b in new[] { 1, 2, 3, 4, 5 }) Assert.Equal(b, LinuxKeys.FromButton(LinuxKeys.Button(b)));
    }

    private static Task Until(Func<bool> f, string what, int ms = 5000) => Until(f, () => what, ms);
    private static async Task Until(Func<bool> f, Func<string> what, int ms = 5000)
    {
        for (var t = Stopwatch.StartNew(); t.ElapsedMilliseconds < ms; await Task.Delay(10)) if (f()) return;
        Assert.Fail(what());
    }

    // ---- X11 ----

    [DllImport("libXtst.so.6")] private static extern int XTestFakeRelativeMotionEvent(IntPtr d, int dx, int dy, nint delay);

    [DllImport("libX11.so.6")] private static extern int XSetInputFocus(IntPtr d, nint w, int revert, nint time);

    [Fact] public async Task X11ToX11()
    {
        var at = Environment.GetEnvironmentVariable("FLY_TEST_DISPLAYS")!.Split(' ');
        using var p = new Pair();
        await p.Connect();
        using var hand = new X11Input(at[0]); // plays the part of the user
        nint d = X.XOpenDisplay(at[0]);
        void Push(int dx, int dy) { XTestFakeRelativeMotionEvent(d, dx, dy, 0); X.XFlush(d); }
        X11Input a = new(at[0], trustPrograms: true), b = new(at[1]);
        using var la = new InputLink(p.A, a, new AppConfig { ShareInput = true });
        using var lb = new InputLink(p.B, b, new AppConfig { ShareInput = true, PeerSide = Edge.Left });
        async Task Go(int x, int y) { var (px, py) = a.Position; Push(x - px, y - py); await Until(() => a.Position == (x, y), () => $"at {a.Position}"); await Task.Delay(30); }
        await Until(() => la.Status.StartsWith("Ready") && lb.Status.StartsWith("Ready"), "ready");
        await Go(400, 300);
        Push(-300, 0);
        await Task.Delay(100);
        Assert.False(la.Source.Away);
        Assert.Equal((100, 300), a.Position);

        await Go(798, 300);
        Push(5, 0);
        await Until(() => lb.Target.Active, "crossed");
        await Until(() => b.Position.X == 0, () => $"came in on the left, at {b.Position}");
        Assert.InRange(b.Position.Y, 298, 302);
        for (int i = 0; i < 100; i++) Push(3, 1);
        await Until(() => b.Position.X == 300, () => $"moved on B, at {b.Position}");
        foreach (int k in new[] { Shift, ShiftRight, A }) { hand.Key(k, true); await Until(() => b.IsDown(k), $"key {k:X} down on B"); }
        hand.Button(1, true); await Until(() => b.IsDown(-1), "button down on B");
        hand.Button(1, false); await Until(() => !b.IsDown(-1), "button up on B");
        hand.Key(A, false); await Until(() => !b.IsDown(A), "key up on B");

        // Back over the edge, with Shift still held.
        Push(-301, 0);
        await Until(() => !la.Source.Away && !b.IsDown(Shift) && !b.IsDown(ShiftRight), "back, and Shift up on B");
        await Until(() => a.Position.X == 799, () => $"pointer back on A, at {a.Position}");
        hand.Key(Shift, false); hand.Key(ShiftRight, false);
        await Task.Delay(300);
        Push(-100, 0);
        await Until(() => a.Position.X == 699, "the mouse works on A again");

        // Like one computer: held keys come along, and the rest of a fast movement goes on.
        await Go(798, 300);
        hand.Key(Shift, true); await Task.Delay(50);
        Push(5, 0);
        await Until(() => b.IsDown(Shift), "Shift came along");
        hand.Key(Shift, false); await Until(() => !b.IsDown(Shift), "Shift up on B");
        Push(-51, 0);
        await Until(() => !la.Source.Away && a.Position.X == 749, () => $"goes on on A, at {a.Position}");

        // Caps Lock is the same on both, wherever it is pressed.
        const int Caps = 0x3A;
        void Tap(int k) { hand.Key(k, true); hand.Key(k, false); }
        Assert.Equal((false, false), a.Locks!.Value);
        Tap(Caps); await Until(() => a.Locks!.Value.Caps, "Caps Lock on A");
        Assert.False(b.Locks!.Value.Caps);
        await Go(798, 300); Push(5, 0);
        await Until(() => b.Locks!.Value.Caps, "B follows");
        Tap(Caps); await Until(() => !b.Locks!.Value.Caps && !a.Locks!.Value.Caps, () => $"off on both: {a.Locks} {b.Locks}");

        // The shortcut works both ways, and no window here sees it.
        nint w = X.XCreateSimpleWindow(d, X.XDefaultRootWindow(d), 0, 0, 200, 200, 0, 0, 0), seen = 0;
        X.XSelectInput(d, w, 1 | 2); X.XMapRaised(d, w); X.XFlush(d); await Task.Delay(100);
        XSetInputFocus(d, w, 0, 0); X.XFlush(d);
        void Shortcut() { hand.Key(Ctrl, true); hand.Key(Alt, true); Tap(Backspace); hand.Key(Alt, false); hand.Key(Ctrl, false); }
        Shortcut();
        await Until(() => !la.Source.Away, "back by the shortcut");
        await Go(300, 200); await Task.Delay(1100);
        unsafe void Count() { var e = stackalloc byte[256]; while (X.XPending(d) > 0) { X.XNextEvent(d, e); if (*(int*)e == 2 && *(uint*)(e + 84) == 22) seen++; } }
        Tap(Backspace); await Task.Delay(100); Count();
        Assert.Equal(1, seen); // an ordinary one arrives
        Shortcut();
        await Until(() => lb.Target.Active && b.Position == (400, 300), () => $"over by the shortcut, at {b.Position}");
        Assert.False(b.IsDown(Ctrl) || b.IsDown(Backspace));
        await Task.Delay(700); // held keys and the grab have settled
        Push(20, 0); await Until(() => b.Position.X == 420, "the mouse works on B");
        Tap(A); await Task.Delay(100); Count();
        Assert.Equal(1, seen);
        Shortcut();
        await Until(() => !la.Source.Away && a.Position == (300, 200), () => $"back where it was, at {a.Position}");
        await Task.Delay(1100);

        // Ends by itself when B goes away.
        await Go(798, 300); Push(5, 0);
        await Until(() => la.Source.Away, "crossed again");
        p.B.Dispose();
        await Until(() => !la.Source.Away, "back after B quit", 3500);
        X.XCloseDisplay(d);
    }

    [Fact] public async Task X11FullScreenNeedsAPush()
    {
        var at = Environment.GetEnvironmentVariable("FLY_TEST_DISPLAYS")!.Split(' ')[0];
        using var i = new X11Input(at, trustPrograms: true);
        nint d = X.XOpenDisplay(at), root = X.XDefaultRootWindow(d);
        nint w = X.XCreateSimpleWindow(d, root, 0, 0, 800, 600, 0, 0, 0);
        X.XMapRaised(d, w);
        unsafe void Put(nint on, string property, nint type, nint value) => XChangeProperty(d, on, X.XInternAtom(d, property, 0), type, 32, 0, &value, value == 0 ? 0 : 1);
        void Full(bool yes) { Put(w, "_NET_WM_STATE", 4, yes ? X.XInternAtom(d, "_NET_WM_STATE_FULLSCREEN", 0) : 0); X.XFlush(d); } // as a window manager does it
        Put(root, "_NET_ACTIVE_WINDOW", 33, w); Full(false);
        await Task.Delay(100);
        Assert.Equal(InFront.Windows, i.Front(400, 300));
        Full(true); await Until(() => i.Front(400, 300) == InFront.FullScreen, "full screen");

        var s = new InputSource(i, () => Edge.Right, () => true, _ => { }) { Rest = 0 };
        i.Listen(s);
        void Push(int dx, int dy = 0) { XTestFakeRelativeMotionEvent(d, dx, dy, 0); X.XFlush(d); }
        i.MoveTo(790, 300); await Task.Delay(50);
        for (int n = 0; n < 8; n++) { Push(5); await Task.Delay(8); }
        Assert.False(s.Away); // overshot
        await Task.Delay(300);
        var clock = Stopwatch.StartNew();
        while (!s.Away && clock.ElapsedMilliseconds < 2000) { Push(3); await Task.Delay(8); }
        Assert.InRange(clock.ElapsedMilliseconds, 150, 600);
        s.Return(); await Task.Delay(300);
        Full(false); await Until(() => i.Front(400, 300) == InFront.Windows, "a window again");
        i.MoveTo(799, 20); await Task.Delay(50);
        Push(5); await Task.Delay(100); Assert.False(s.Away); // the corner, where windows are closed
        await Task.Delay(200);
        clock.Restart();
        while (!s.Away && clock.ElapsedMilliseconds < 2000) { Push(5); await Task.Delay(8); }
        Assert.InRange(clock.ElapsedMilliseconds, 100, 400);
        s.Return(); await Task.Delay(100);
        i.MoveTo(799, 595); await Task.Delay(50); Push(5);
        await Until(() => s.Away, "crossed at once in the lower corner");
        s.Return(); await Task.Delay(100);
        XDestroyWindow(d, w); X.XFlush(d); await Task.Delay(50); // the root still names it
        Assert.Equal(InFront.Windows, i.Front(400, 300));
        X.XDeleteProperty(d, root, X.XInternAtom(d, "_NET_ACTIVE_WINDOW", 0));
        i.Listen(null);
        X.XCloseDisplay(d);
    }

    [DllImport("libX11.so.6")] private static extern unsafe int XChangeProperty(nint d, nint w, nint property, nint type, int format, int mode, nint* data, int count);
    [DllImport("libX11.so.6")] private static extern int XDestroyWindow(nint d, nint w);

    /// <summary>The plain ring, because there is nothing here that could show a see-through one.</summary>
    [Fact] public async Task X11RingSizes()
    {
        var at = Environment.GetEnvironmentVariable("FLY_TEST_DISPLAYS")!.Split(' ')[1];
        using var i = new X11Input(at);
        i.MoveTo(200, 150);
        nint d = X.XOpenDisplay(at);
        X.OwnDisplays[d] = true; // a ring may go between two questions about it
        unsafe int Size()
        {
            int found = 0;
            XQueryTree(d, X.XDefaultRootWindow(d), out _, out _, out var all, out uint n);
            for (int k = 0; k < n; k++)
                if (XGetGeometry(d, all[k], out _, out int x, out int y, out uint w, out uint h, out _, out _) != 0 && w == h && x == 200 - w / 2 && y == 150 - h / 2) found = (int)w;
            if (n > 0) X.XFree((nint)all);
            return found;
        }
        void Show(RingSize size) { i.Ring = new(size); i.ShowArrival(); }
        Show(RingSize.Off); await Task.Delay(200); Assert.Equal(0, Size());
        Show(RingSize.Small); await Until(() => Size() == 28, "small");
        Show(RingSize.Large); await Until(() => Size() == 64, "large at once, although the small one was still there", 400);
        await Until(() => Size() == 0, "gone", 1500);
        Show(RingSize.Medium); await Until(() => Size() == 40, "medium");
        await Until(() => Size() == 0, "gone again", 1500);
        X.XCloseDisplay(d);
    }

    [DllImport("libX11.so.6")] private static extern unsafe int XQueryTree(nint d, nint w, out nint root, out nint parent, out nint* children, out uint count);
    [DllImport("libX11.so.6")] private static extern int XGetGeometry(nint d, nint w, out nint root, out int x, out int y, out uint width, out uint height, out uint border, out uint depth);

    // ---- Wayland ----

    /// <summary>GNOME's own remote control, which needs no permission in a test session: stands in for a mouse and keyboard.</summary>
    private sealed class Hand(DBusConnection bus) : IDisposable
    {
        private const string Of = "org.gnome.Mutter.RemoteDesktop";
        private string _path = "";
        private delegate void Write(ref MessageWriter w);
        public async Task Start()
        {
            _path = await bus.CallMethodAsync(Make(Of, "/org/gnome/Mutter/RemoteDesktop", Of, "CreateSession", null, null), static (Message m, object? _) => m.GetBodyReader().ReadObjectPathAsString());
            await Call("Start", null, null);
        }
        private MessageBuffer Make(string to, string path, string of, string method, string? signature, Write? f)
        {
            var w = bus.GetMessageWriter();
            try { w.WriteMethodCallHeader(to, path, of, method, signature); f?.Invoke(ref w); return w.CreateMessage(); } finally { w.Dispose(); }
        }
        private Task Call(string method, string? signature, Write? f) => bus.CallMethodAsync(Make(Of, _path, Of + ".Session", method, signature, f));
        public Task Push(double dx, double dy) => Call("NotifyPointerMotionRelative", "dd", (ref MessageWriter w) => { w.WriteDouble(dx); w.WriteDouble(dy); });
        public Task Button(int b, bool down) => Call("NotifyPointerButton", "ib", (ref MessageWriter w) => { w.WriteInt32(b); w.WriteBool(down); });
        public Task Key(int k, bool down) => Call("NotifyKeyboardKeycode", "ub", (ref MessageWriter w) => { w.WriteUInt32((uint)k); w.WriteBool(down); });
        public Task Steps(int n) => Call("NotifyPointerAxisDiscrete", "ui", (ref MessageWriter w) => { w.WriteUInt32(0); w.WriteInt32(n); });
        public async Task Tap(int k) { await Key(k, true); await Task.Delay(30); await Key(k, false); await Task.Delay(120); }
        public Task<string> Eval(string js) => bus.CallMethodAsync(Make("org.gnome.Shell", "/org/gnome/Shell", "org.gnome.Shell", "Eval", "s", (ref MessageWriter w) => w.WriteString(js)),
            static (Message m, object? _) => { var r = m.GetBodyReader(); return r.ReadBool() ? r.ReadString() : throw new Exception(r.ReadString()); });
        public Task Picture(string file) => bus.CallMethodAsync(Make("org.gnome.Shell.Screenshot", "/org/gnome/Shell/Screenshot", "org.gnome.Shell.Screenshot", "Screenshot", "bbs",
            (ref MessageWriter w) => { w.WriteBool(true); w.WriteBool(false); w.WriteString(file); }));
        public async Task<int[]> Numbers(string js) => [.. (await Eval(js)).Trim('"', '[', ']').Split(',').Select(n => (int)double.Parse(n))];
        /// <summary>In a window with this title. Negative numbers count from the right and the bottom.</summary>
        public async Task Click(string title, int button, int x, int y)
        {
            var r = await Numbers($"(()=>{{let r=global.get_window_actors().map(a=>a.meta_window).find(w=>w.title=='{title}').get_frame_rect(); return [r.x,r.y,r.width,r.height]}})()");
            var p = await Numbers("global.get_pointer()");
            await Push(r[0] + x + (x < 0 ? r[2] : 0) - p[0], r[1] + y + (y < 0 ? r[3] : 0) - p[1]);
            await Task.Delay(100);
            await Button(0x110, true); await Task.Delay(300); await Button(0x110, false);
            await Task.Delay(500);
        }
        public void Dispose() { }
    }

    [Fact] public async Task Wayland()
    {
        if (Environment.GetEnvironmentVariable("FLY_TEST_WAYLAND") is not { Length: > 0 } shots) return;
        using var bus = new DBusConnection(DBusAddress.Session!);
        await bus.ConnectAsync();
        using var hand = new Hand(bus);
        await hand.Start();
        var folder = Directory.CreateDirectory(Path.Combine(shots, "settings")).FullName;
        var sent = new System.Collections.Concurrent.ConcurrentQueue<InputEvent>();
        bool ready = false;
        var how = Crossing.Edge;
        InputSource? source = null;
        WaylandInput Open() { var i = new WaylandInput(folder); i.Listen(source = new InputSource(i, () => Edge.Right, () => ready, sent.Enqueue, how: () => how) { Rest = 300 }); return i; }
        async Task<bool> Asked(string title) => (await hand.Eval("global.get_window_actors().map(a=>a.meta_window.title)")).Contains(title);
        async Task Wait(Func<Task<bool>> f, string what, int ms = 6000)
        {
            for (var t = Stopwatch.StartNew(); t.ElapsedMilliseconds < ms; await Task.Delay(30)) if (await f()) return;
            await hand.Picture($"{shots}/failed.png");
            Assert.Fail($"{what}; pointer {await hand.Eval("global.get_pointer()")}; sent {string.Join(" ", sent.TakeLast(12))}");
        }
        async Task Allow(string title, int x, int y)
        {
            await Wait(() => Asked(title), title);
            await Task.Delay(700);
            await hand.Eval("Main.overview.hide()");
            await Task.Delay(500);
            for (int i = 0; i < 2; i++) await hand.Click(title, 1, 60 + i, -40); // the first click only wakes the window
            await hand.Click(title, 1, x, y);
            await hand.Click(title, 1, -48, 23); // Share
            await Wait(async () => !await Asked(title), title + " closes");
        }
        async Task At(int x, int y, int state, string what)
        {
            int[] p = [];
            for (int i = 0; i < 60; i++) { p = await hand.Numbers("global.get_pointer()"); if (Math.Abs(p[0] - x) <= 1 && Math.Abs(p[1] - y) <= 1 && p[2] == state) return; await Task.Delay(30); }
            await Wait(() => Task.FromResult(false), $"{what}: expected {x},{y},{state}", 0);
        }

        var w = Open();
        Assert.False(w.CanPlay);
        await Allow("Remote Desktop", -85, 157);
        await Wait(() => Task.FromResult(w.CanPlay), "may play");
        await Allow("Capture Input", -69, 123);
        await Wait(() => Task.FromResult(w.Problem is null), "all allowed");
        Assert.Equal(new ScreenRect(0, 0, 1280, 800), w.Screens.Bounds);

        // Being used from the other computer, which is on the right.
        nint x = X.XOpenDisplay(null); // as Fly's panel does: XWayland starts with the first program that needs it
        Assert.NotEqual(0, x);
        var t = new InputTarget(w, () => false);
        void Play(InputKind k, int a = 0, int b = 0) => Assert.Null(t.Play(new(k, a, b)));
        Play(InputKind.Enter, 32768, (int)Edge.Left + 4);
        await Task.Delay(250);
        await hand.Picture($"{shots}/ring.png");
        await At(1279, 399, 0, "came in on the right");
        for (int i = 0; i < 100; i++) Play(InputKind.Move, -5, i % 2);
        await At(779, 449, 0, "moved");
        Play(InputKind.Key, Shift, 1);
        Play(InputKind.Key, Shift, 1); // Windows repeats it
        Play(InputKind.Button, 1, 1);
        await At(779, 449, 257, "Shift and the left button down");
        Play(InputKind.Leave);
        await At(779, 449, 0, "all released");

        Assert.Equal((false, false), w.Locks!.Value);
        foreach (bool caps in new[] { true, false })
        {
            Play(InputKind.Enter, 32768, (int)Edge.Left + new Arrival(2, (caps, false), 100, false).Pack() * 4);
            await Wait(() => Task.FromResult(w.Locks!.Value.Caps == caps), $"Caps Lock follows: {caps}");
            Play(InputKind.Move, -500, 50);
            if (caps) { await Task.Delay(100); await hand.Picture($"{shots}/ring2.png"); }
            Play(InputKind.Leave);
        }
        X.XCloseDisplay(x);

        // The other way: this mouse on the other computer.
        await hand.Push(900, -49);
        await At(1279, 400, 0, "stops at the edge while the other computer isn't there");
        Assert.Empty(sent);
        await hand.Push(-279, 0);
        ready = true;
        await Task.Delay(700);
        await hand.Push(200, 0);
        await Task.Delay(200);
        Assert.Empty(sent);
        await hand.Push(200, 0);
        await Wait(() => Task.FromResult(source!.Away), "crossed");
        Assert.True(sent.TryDequeue(out var enter) && enter.Kind == InputKind.Enter && Math.Abs(enter.A - 32768) < 200, $"entered: {enter}");
        await Task.Delay(100);
        sent.Clear();
        for (int i = 0; i < 100; i++) await hand.Push(4, -1);
        await Wait(() => Task.FromResult(sent.Sum(e => e.A) == 400 && sent.Sum(e => e.B) == -100), "movement arrives in full");
        sent.Clear();
        await hand.Key(30, true); await hand.Key(30, false); await hand.Button(0x111, true); await hand.Button(0x111, false); await hand.Steps(1);
        await Wait(() => Task.FromResult(sent.Count >= 5), "keys, buttons and wheel arrive");
        Assert.Equal([new(InputKind.Key, 0x1E, 1), new(InputKind.Key, 0x1E, 0), new(InputKind.Button, 2, 1), new(InputKind.Button, 2, 0), new InputEvent(InputKind.Wheel, -120, 0)], sent);
        sent.Clear();
        await hand.Key(31, true); await Task.Delay(900); await hand.Key(31, false);
        Assert.InRange(sent.Count(e => e is { A: 0x1F, B: 1 }), 6, 25); // held keys repeat
        source!.Return(16384); // back over the edge, further up
        await At(1279, 200, 0, "back here");
        // In the upper corner after a short push, and with the other setting only after a longer one.
        await hand.Push(-100, -190); await Task.Delay(700);
        var corner = Stopwatch.StartNew();
        while (!source.Away && corner.ElapsedMilliseconds < 3000) { await hand.Push(5, 0); await Task.Delay(8); }
        Assert.InRange(corner.ElapsedMilliseconds, 100, 800);
        await Task.Delay(100);
        source.Return(16384);
        await At(1279, 200, 0, "back after the corner");
        how = Crossing.Push;
        await hand.Push(-20, 200); await Task.Delay(500);
        for (int i = 0; i < 10; i++) { await hand.Push(5, 0); await Task.Delay(8); }
        Assert.False(source.Away); // overshot
        await Task.Delay(400);
        var push = Stopwatch.StartNew();
        while (!source.Away && push.ElapsedMilliseconds < 3000) { await hand.Push(3, 0); await Task.Delay(8); }
        Assert.InRange(push.ElapsedMilliseconds, 150, 800);
        how = Crossing.Edge;
        await Task.Delay(100);
        source.Return(16384);
        await At(1279, 200, 0, "back after the push");
        await hand.Push(-300, 0);
        await At(979, 200, 0, "the mouse works here again");
        await Task.Delay(700);
        await hand.Push(500, 0);
        await Wait(() => Task.FromResult(source!.Away), "crossed again");
        foreach (int k in new[] { 29, 56, 14 }) await hand.Key(k, true);
        await Wait(() => Task.FromResult(!source!.Away), "Ctrl+Alt+Backspace");
        foreach (int k in new[] { 14, 56, 29 }) await hand.Key(k, false);
        await hand.Push(-300, 0);
        await At(979, 200, 0, "here after the shortcut");

        // The next start asks only for the second permission.
        w.Dispose();
        ready = false;
        w = Open();
        await Wait(() => Task.FromResult(w.CanPlay), "remembered");
        await Wait(() => Asked("Capture Input"), "asks again for the second one");
        Assert.False(await Asked("Remote Desktop"));
        w.Dispose();
        await Wait(async () => !await Asked("Capture Input"), "the question goes away with Fly");
    }
}
