using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Fly;

/// <summary>
/// The mouse and keyboard under X11. Reads the devices with XInput 2, which works whichever window is in front, and plays
/// events with XTest. While the mouse is on the other computer, a grab keeps its events from the windows here.
/// Events that a program made up are never passed on.
/// </summary>
internal sealed unsafe class X11Input : LinuxInput
{
    private readonly string? _display;
    private readonly bool _trustPrograms;
    private readonly Lock _playing = new();
    private readonly IntPtr _play; // the connection for playing and asking, used under the lock
    private readonly nint _playRoot;
    private ScreenMap? _screens;
    private long _screensUntil;
    private bool _closed; // under the lock: a late question must not reach a connection that is gone

    /// <param name="display">Another X server, for tests.</param>
    /// <param name="trustPrograms">Tests have no real mouse.</param>
    public X11Input(string? display = null, bool trustPrograms = false)
    {
        (_display, _trustPrograms) = (display, trustPrograms);
        X.KeepErrorsHarmless();
        _play = X.XOpenDisplay(display);
        if (_play == 0) throw new InvalidOperationException("Fly needs a desktop with X11 or XWayland.");
        X.OwnDisplays[_play] = true;
        _playRoot = X.XDefaultRootWindow(_play);
        _scale = ReadScale(_play);
    }

    private readonly int _scale; // X11 has one for all screens

    private static int ReadScale(IntPtr d)
    {
        foreach (var line in (Marshal.PtrToStringUTF8(XResourceManagerString(d)) ?? "").Split('\n'))
            if (line.StartsWith("Xft.dpi:") && double.TryParse(line[8..], System.Globalization.CultureInfo.InvariantCulture, out double dpi) && dpi is >= 48 and <= 768) return (int)Math.Round(dpi * 100 / 96);
        return 100;
    }

    public override void ShowArrival() => ShowRing(_display);
    public override (bool Caps, bool Num)? Locks
    {
        get { lock (_playing) { if (_closed) return null; Pointer(_play, _playRoot, out uint mask); return ((mask & 2) != 0, (mask & 16) != 0); } }
    }

    // ---- asking and playing ----

    public override ScreenMap Screens
    {
        get
        {
            lock (_playing)
            {
                if (_screens is not null && (_closed || Environment.TickCount64 < _screensUntil)) return _screens;
                if (_closed) return new([new(0, 0, 1024, 768, _scale)]);
                var list = new List<ScreenRect>();
                var m = (byte*)XRRGetMonitors(_play, _playRoot, 1, out int n);
                for (int i = 0; m != null && i < n; i++)
                {
                    var at = (int*)(m + i * 56 + 20);
                    list.Add(new(at[0], at[1], at[0] + at[2], at[1] + at[3], _scale));
                }
                if (m != null) XRRFreeMonitors(m);
                if (list.Count == 0) list.Add(new(0, 0, 1024, 768, _scale));
                _screensUntil = Environment.TickCount64 + 2000;
                return _screens = _screens is { } old && old.Same(list) ? old : new ScreenMap([.. list]);
            }
        }
    }

    public override (int X, int Y) Position { get { lock (_playing) return _closed ? default : Pointer(_play, _playRoot, out _); } }

    public override InFront Front(int x, int y)
    {
        lock (_playing)
        {
            if (_closed || Longs(_playRoot, "_NET_ACTIVE_WINDOW") is not [var w, ..] || w == 0) return InFront.Windows;
            if (!Longs(w, "_NET_WM_STATE").Contains(X.XInternAtom(_play, "_NET_WM_STATE_FULLSCREEN", 0))) return InFront.Windows;
            if (XGetGeometry(_play, w, out _, out _, out _, out uint width, out uint height, out _, out _) == 0) return InFront.Windows;
            XTranslateCoordinates(_play, w, _playRoot, (int)width / 2, (int)height / 2, out int cx, out int cy, out _);
            return Screens.Screens.Any(s => s.Has(x, y) && s.Has(cx, cy)) ? InFront.FullScreen : InFront.Windows;
        }
    }

    private nint[] Longs(nint w, string property)
    {
        if (X.XGetWindowProperty(_play, w, X.XInternAtom(_play, property, 0), 0, 64, 0, 0, out _, out int format, out nint count, out _, out nint p) != 0 || p == 0) return [];
        var all = format == 32 ? new Span<nint>((void*)p, (int)count).ToArray() : [];
        X.XFree(p);
        return all;
    }

    [DllImport(Lib)] private static extern int XGetGeometry(IntPtr d, nint w, out nint root, out int x, out int y, out uint width, out uint height, out uint border, out uint depth);
    [DllImport(Lib)] private static extern int XTranslateCoordinates(IntPtr d, nint from, nint to, int x, int y, out int toX, out int toY, out nint child);

    private static (int, int) Pointer(IntPtr d, nint root, out uint mask)
    {
        XQueryPointer(d, root, out _, out _, out int x, out int y, out _, out _, out mask);
        return (x, y);
    }

    public override bool MoveTo(int x, int y) => Play(() => XTestFakeMotionEvent(_play, -1, x, y, 0));
    protected override bool PlayKey(int linux, bool down) => Play(() => XTestFakeKeyEvent(_play, (uint)linux + 8, down ? 1 : 0, 0));
    public override bool Button(int button, bool down) => Play(() => XTestFakeButtonEvent(_play, ToX(button), down ? 1 : 0, 0));

    private bool Play(Func<int> f) { lock (_playing) { if (_closed) return false; bool ok = f() != 0; X.XFlush(_play); return ok; } }

    // X11 numbers: left 1, middle 2, right 3, wheel 4 to 7, back 8, forward 9.
    private static uint ToX(int button) => button switch { 1 => 1, 2 => 3, 3 => 2, 4 => 8, _ => 9 };
    private static int FromX(int button) => button switch { 1 => 1, 2 => 3, 3 => 2, 8 => 4, 9 => 5, _ => 0 };

    private int _wheel, _wheelSideways;
    public override bool Wheel(int amount, bool sideways)
    {
        ref int sum = ref sideways ? ref _wheelSideways : ref _wheel;
        sum += amount;
        for (; Math.Abs(sum) >= 120; sum -= Math.Sign(sum) * 120)
        {
            uint b = sideways ? sum > 0 ? 7u : 6u : sum > 0 ? 4u : 5u;
            if (!Play(() => XTestFakeButtonEvent(_play, b, 1, 0)) || !Play(() => XTestFakeButtonEvent(_play, b, 0, 0))) return false;
        }
        return true;
    }

    public override bool IsDown(int k)
    {
        lock (_playing)
        {
            if (_closed) return false;
            if (k < 0) { Pointer(_play, _playRoot, out uint mask); return ToX(-k) <= 3 && (mask & (0x80u << (int)ToX(-k))) != 0; }
            var map = stackalloc byte[32];
            XQueryKeymap(_play, map);
            int key = LinuxKeys.ToLinux(k) + 8;
            return (map[key / 8] & (1 << key % 8)) != 0;
        }
    }

    // ---- the real mouse and keyboard, on a thread and a connection of their own ----

    private readonly ConcurrentQueue<Action> _work = new();
    private readonly int[] _wake = new int[2];
    private Thread? _thread;
    private volatile bool _stop;
    private IntPtr _x, _g; // the second one holds the grab: X11 sends the raw events to every program but the one that does
    private nint _root, _hidden;
    private readonly Dictionary<int, (bool MadeUp, bool Absolute)> _kinds = [];
    private bool _grabbed, _keysOnly;
    private long _keysUntil;
    private double _restX, _restY;

    public override void Listen(InputSource? source)
    {
        Source = source;
        if (source is null)
        {
            if (_thread is null) return;
            _stop = true;
            Run(() => { });
            if (_thread.Join(2000)) { X.close(_wake[0]); X.close(_wake[1]); }
            _thread = null;
            return;
        }
        if (_thread is not null) return;
        WatchSession();
        if (X.pipe(_wake) != 0) throw new InvalidOperationException("No pipe.");
        _stop = false;
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() => Loop(ready)) { IsBackground = true, Name = "Input", Priority = ThreadPriority.Highest };
        _thread.Start();
        ready.Wait(3000);
    }

    private void Run(Action a) { _work.Enqueue(a); byte b = 0; X.write(_wake[1], &b, 1); }

    private void Loop(ManualResetEventSlim ready)
    {
        _x = X.XOpenDisplay(_display);
        if (_x == 0) { ready.Set(); return; }
        _g = X.XOpenDisplay(_display);
        X.OwnDisplays[_x] = X.OwnDisplays[_g] = true;
        _root = X.XDefaultRootWindow(_x);
        int major = 2, minor = 2;
        XIQueryVersion(_x, ref major, ref minor);
        var bits = stackalloc byte[4];
        for (int i = 13; i <= 17; i++) bits[i / 8] |= (byte)(1 << i % 8); // raw keys, buttons and motion
        var mask = new EventMask { Device = 1, Length = 4, Mask = bits };
        XISelectEvents(_x, _root, &mask, 1);
        byte empty = 0;
        nint bitmap = XCreateBitmapFromData(_g, _root, &empty, 1, 1);
        var black = stackalloc byte[16];
        _hidden = XCreatePixmapCursor(_g, bitmap, bitmap, black, black, 0, 0);
        X.XFlush(_x);
        // The window in front must not see the shortcut: it could delete a word. With and without Caps Lock and Num Lock.
        foreach (uint locks in new uint[] { 0, 2, 16, 18 }) XGrabKey(_g, 14 + 8, 4 | 8 | locks, _root, 1, 1, 1);
        X.XPending(_g);
        ready.Set();

        var e = stackalloc byte[256];
        var drain = stackalloc byte[64];
        var polled = stackalloc X.PollFd[2];
        polled[0] = new() { Fd = X.XConnectionNumber(_x), Events = 1 };
        polled[1] = new() { Fd = _wake[0], Events = 1 };
        while (!_stop)
        {
            while (_work.TryDequeue(out var a)) a();
            while (X.XPending(_x) > 0)
            {
                X.XNextEvent(_x, e);
                if (*(int*)e != 35 || XGetEventData(_x, e) == 0) continue;
                Raw(*(byte**)(e + 48));
                XFreeEventData(_x, e);
            }
            if (_keysOnly && (Source?.HoldsRemoteKeys != true || Environment.TickCount64 > _keysUntil)) { XUngrabKeyboard(_g, 0); _keysOnly = false; }
            X.XFlush(_x); X.XFlush(_g);
            while (X.XPending(_g) > 0) X.XNextEvent(_g, e); // what the grab keeps from the windows
            if (!_work.IsEmpty) continue;
            polled[0].Got = polled[1].Got = 0;
            X.poll(polled, 2, _keysOnly ? 100 : 1000);
            if (polled[1].Got != 0) X.read(_wake[0], drain, 64);
        }
        X.OwnDisplays.TryRemove(_x, out _);
        X.OwnDisplays.TryRemove(_g, out _);
        X.XCloseDisplay(_x);
        X.XCloseDisplay(_g); // ends the grabs, too
        (_grabbed, _keysOnly) = (false, false);
    }

    /// <summary>One event of a real device: XIRawEvent.</summary>
    private void Raw(byte* e)
    {
        int kind = *(int*)(e + 36), device = *(int*)(e + 52), detail = *(int*)(e + 56), flags = *(int*)(e + 60);
        if (Source is not { } s || Kind(device) is var d && d.MadeUp) return;
        switch (kind)
        {
            case 13 or 14:
                if ((flags & 0x10000) == 0) RealKey(detail - 8, kind == 13); // not a repeat
                break;
            case 15 when detail is >= 4 and <= 7: s.Wheel(detail is 4 or 7 ? 120 : -120, detail >= 6); break;
            case 15 or 16: if (FromX(detail) is not 0 and var b) s.Button(b, kind == 15); break;
            case 17 when !d.Absolute: Motion(s, *(int*)(e + 64), *(byte**)(e + 72), *(double**)(e + 80)); break;
        }
    }

    private void Motion(InputSource s, int length, byte* mask, double* values)
    {
        double dx = 0, dy = 0;
        int n = 0;
        if (length > 0 && (mask[0] & 1) != 0) dx = values[n++];
        if (length > 0 && (mask[0] & 2) != 0) dy = values[n];
        (_restX, _restY) = (_restX + dx, _restY + dy); // movements can be smaller than a pixel
        int x = (int)_restX, y = (int)_restY;
        if (x == 0 && y == 0) return;
        (_restX, _restY) = (_restX - x, _restY - y);
        if (s.Away) { s.Move(0, 0, x, y); return; }
        if (!s.CanLeave) return;
        var (px, py) = Pointer(_x, _root, out _); // where this movement ended: at the edge if it went further
        s.Move(px, py, px + Math.Sign(x), py + Math.Sign(y), s.Way is Edge.Left or Edge.Right ? Math.Abs(y) > Math.Abs(x) : Math.Abs(x) > Math.Abs(y));
    }

    /// <summary>Touch screens and pens report places instead of movements. They stay on this computer.</summary>
    private (bool MadeUp, bool Absolute) Kind(int device)
    {
        if (_kinds.TryGetValue(device, out var k)) return k;
        var i = (byte*)XIQueryDevice(_x, device, out int n);
        if (i == null) return default;
        if (n > 0)
        {
            k.MadeUp = !_trustPrograms && Marshal.PtrToStringUTF8(*(nint*)(i + 8))?.Contains("XTEST") == true;
            var classes = *(byte***)(i + 32);
            for (int c = 0; c < *(int*)(i + 28); c++)
                if (*(int*)classes[c] == 2 && *(int*)(classes[c] + 8) == 0) k.Absolute = *(int*)(classes[c] + 52) == 1; // the first valuator: left and right
        }
        XIFreeDeviceInfo(i);
        return _kinds[device] = k;
    }

    public override void Park() => Run(() =>
    {
        if (Source is not { Away: true } s || _grabbed) return;
        // Another program may hold the mouse for a moment, for example an open menu.
        for (int i = 0; ; i++)
        {
            int mouse = XGrabPointer(_g, _root, 0, 0x4C, 1, 1, 0, _hidden, 0), keys = XGrabKeyboard(_g, _root, 0, 1, 1, 0);
            if (mouse == 0 && keys == 0) { (_grabbed, _keysOnly) = (true, false); X.XFlush(_g); return; }
            XUngrabPointer(_g, 0); XUngrabKeyboard(_g, 0);
            if (i == 5) break;
            Thread.Sleep(20);
        }
        s.Return();
    });

    public override void Unpark(int x, int y) => Run(() =>
    {
        if (Source is { Away: true } || !_grabbed) return;
        XWarpPointer(_g, 0, _root, 0, 0, 0, 0, x, y);
        XUngrabPointer(_g, 0);
        // Keys that are still held would repeat in the window here. They stay out until they are released.
        (_grabbed, _keysOnly, _keysUntil) = (false, true, Environment.TickCount64 + 3000);
    });

    public override void Dispose()
    {
        Listen(null);
        base.Dispose();
        lock (_playing) { if (_closed) return; _closed = true; X.XFlush(_play); X.OwnDisplays.TryRemove(_play, out _); X.XCloseDisplay(_play); }
    }

    private struct EventMask { public int Device, Length; public byte* Mask; }
    private const string Lib = "libX11.so.6", Xi = "libXi.so.6", Test = "libXtst.so.6", Randr = "libXrandr.so.2";
    [DllImport(Test)] private static extern int XTestFakeMotionEvent(IntPtr d, int screen, int x, int y, nint delay);
    [DllImport(Test)] private static extern int XTestFakeButtonEvent(IntPtr d, uint button, int down, nint delay);
    [DllImport(Test)] private static extern int XTestFakeKeyEvent(IntPtr d, uint key, int down, nint delay);
    [DllImport(Randr)] private static extern IntPtr XRRGetMonitors(IntPtr d, nint window, int active, out int count);
    [DllImport(Randr)] private static extern void XRRFreeMonitors(byte* m);
    [DllImport(Xi)] private static extern int XIQueryVersion(IntPtr d, ref int major, ref int minor);
    [DllImport(Xi)] private static extern int XISelectEvents(IntPtr d, nint window, EventMask* masks, int count);
    [DllImport(Xi)] private static extern IntPtr XIQueryDevice(IntPtr d, int device, out int count);
    [DllImport(Xi)] private static extern void XIFreeDeviceInfo(byte* i);
    [DllImport(Lib)] private static extern nint XResourceManagerString(IntPtr d);
    [DllImport(Lib)] private static extern int XGrabKey(IntPtr d, int key, uint modifiers, nint w, int ownerEvents, int pointerMode, int keyMode);
    [DllImport(Lib)] private static extern int XGetEventData(IntPtr d, byte* cookie);
    [DllImport(Lib)] private static extern void XFreeEventData(IntPtr d, byte* cookie);
    [DllImport(Lib)] private static extern int XQueryPointer(IntPtr d, nint w, out nint root, out nint child, out int x, out int y, out int winX, out int winY, out uint mask);
    [DllImport(Lib)] private static extern int XQueryKeymap(IntPtr d, byte* keys);
    [DllImport(Lib)] private static extern int XWarpPointer(IntPtr d, nint from, nint to, int sx, int sy, uint sw, uint sh, int x, int y);
    [DllImport(Lib)] private static extern int XGrabPointer(IntPtr d, nint w, int ownerEvents, uint mask, int pointerMode, int keyMode, nint confine, nint cursor, nint time);
    [DllImport(Lib)] private static extern int XUngrabPointer(IntPtr d, nint time);
    [DllImport(Lib)] private static extern int XGrabKeyboard(IntPtr d, nint w, int ownerEvents, int pointerMode, int keyMode, nint time);
    [DllImport(Lib)] private static extern int XUngrabKeyboard(IntPtr d, nint time);
    [DllImport(Lib)] private static extern nint XCreateBitmapFromData(IntPtr d, nint w, byte* data, uint width, uint height);
    [DllImport(Lib)] private static extern nint XCreatePixmapCursor(IntPtr d, nint source, nint mask, byte* fore, byte* back, uint x, uint y);
}
