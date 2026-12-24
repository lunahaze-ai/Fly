using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Fly;

/// <summary>
/// The <see cref="Ripple"/> around the pointer, to show on which computer it is now. Clicks go through it.
/// Under Wayland it goes through XWayland, and only when that has the same pixels as the desktop.
/// Desktops that can't show see-through windows get a plain ring instead.
/// </summary>
internal sealed unsafe class PointerRing(string? display, Func<((int X, int Y) At, ScreenMap Screens)> where)
{
    private long _since;
    private int _shown;
    private volatile ArrivalLook _arrival = new();
    private readonly Task<(int Colour, bool Calm)> _look = Task.Run(Look);

    public void Start(ArrivalLook look)
    {
        _arrival = look;
        Interlocked.Exchange(ref _since, Stopwatch.GetTimestamp());
        if (Interlocked.Exchange(ref _shown, 1) == 0) new Thread(() => { try { do Show(); while (Time < 1 && _again); } catch (DllNotFoundException) { } finally { _shown = 0; } }) { IsBackground = true, Name = "Ring" }.Start();
    }

    private bool _again; // as something else, chosen just now
    private double Time => Stopwatch.GetElapsedTime(Interlocked.Read(ref _since)).TotalMilliseconds / _arrival.Lasts;

    private void Show()
    {
        _again = false;
        var arrival = _arrival;
        var d = X.XOpenDisplay(display);
        if (d == 0) return;
        X.OwnDisplays[d] = true;
        try
        {
            var (at, screens) = where();
            int number = XDefaultScreen(d);
            if (XDisplayWidth(d, number) != screens.Bounds.Right || XDisplayHeight(d, number) != screens.Bounds.Bottom) return;
            double scale = screens.ScaleAt(at.X, at.Y) / 100.0;
            var visual = stackalloc byte[64]; // XVisualInfo, which starts with the visual itself
            bool clear = X.XGetSelectionOwner(d, X.XInternAtom(d, $"_NET_WM_CM_S{number}", 0)) != 0 && XMatchVisualInfo(d, number, 32, 4, visual) != 0;
            var (colour, calm) = _look.Wait(150) ? _look.Result : (Blue, false);
            if (clear) Soft(d, *(nint*)visual, new(colour, arrival, calm), arrival, scale); else Plain(d, number, arrival, scale);
        }
        finally { X.OwnDisplays.TryRemove(d, out _); X.XCloseDisplay(d); } // takes the window along
    }

    private void Soft(IntPtr d, nint visual, Ripple ripple, ArrivalLook arrival, double scale)
    {
        int side = ripple.Side(scale);
        var w = Window(d, side, 32, visual);
        var pixels = new uint[side * side];
        fixed (uint* p = pixels)
        {
            var gc = XCreateGC(d, w, 0, 0);
            var image = XCreateImage(d, visual, 32, 2, 0, p, (uint)side, (uint)side, 32, 0);
            Follow(d, w, side, arrival, () =>
            {
                ripple.Draw(Math.Min(1, Time), scale, pixels);
                XPutImage(d, w, gc, image, 0, 0, 0, 0, (uint)side, (uint)side);
            });
            X.XFree(image); // only its head: the pixels are ours
        }
    }

    private void Plain(IntPtr d, int number, ArrivalLook arrival, double scale)
    {
        int side = (int)(arrival.Size switch { RingSize.Small => 28, RingSize.Large => 64, _ => 40 } * scale);
        var w = Window(d, side, XDefaultDepth(d, number), XDefaultVisual(d, number));
        // Blue between two white lines, so that it shows on light and on dark.
        nint shape, colours;
        fixed (byte* b = Bits(side, 0.25)) colours = XCreatePixmapFromBitmapData(d, w, b, (uint)side, (uint)side, Blue, 0xFFFFFF, (uint)XDefaultDepth(d, number));
        XSetWindowBackgroundPixmap(d, w, colours);
        fixed (byte* b = Bits(side, 0)) shape = XCreateBitmapFromData(d, w, b, (uint)side, (uint)side);
        XShapeCombineMask(d, w, 0, 0, 0, shape, 0);
        Follow(d, w, side, arrival, () => { });
    }

    private nint Window(IntPtr d, int side, int depth, nint visual)
    {
        var root = X.XDefaultRootWindow(d);
        var a = stackalloc byte[112]; // XSetWindowAttributes: all zero is a see-through background and border
        *(int*)(a + 88) = 1; // no window manager
        *(nint*)(a + 96) = XCreateColormap(d, root, visual, 0);
        var (at, _) = where();
        var w = XCreateWindow(d, root, at.X - side / 2, at.Y - side / 2, (uint)side, (uint)side, 0, depth, 1, visual, 1 << 1 | 1 << 3 | 1 << 9 | 1 << 13, a);
        XShapeCombineRectangles(d, w, 2, 0, 0, null, 0, 0, 0); // no place for clicks
        return w;
    }

    private void Follow(IntPtr d, nint w, int side, ArrivalLook arrival, Action draw)
    {
        X.XMapRaised(d, w);
        while (Time < 1)
        {
            if (_arrival != arrival) { _again = true; return; }
            var (at, _) = where();
            XMoveWindow(d, w, at.X - side / 2, at.Y - side / 2);
            draw();
            X.XFlush(d);
            Thread.Sleep(12);
        }
    }

    // ---- as the user wants it ----

    private const int Blue = 0x3584E4;

    /// <summary>GNOME's accent colour, which it has since version 47, and whether things may move.</summary>
    private static (int, bool) Look() => (Read("accent-color") switch
    {
        "teal" => 0x2190A4, "green" => 0x3A944A, "yellow" => 0xC88800, "orange" => 0xED5B00, "pink" => 0xD56199, "red" => 0xE62D42, "purple" => 0x9141AC, "slate" => 0x6F8396, _ => Blue,
    }, Read("enable-animations") == "false");

    private static string? Read(string key)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("gsettings", ["get", "org.gnome.desktop.interface", key]) { RedirectStandardOutput = true, RedirectStandardError = true });
            return p?.StandardOutput.ReadToEnd().Trim().Trim('\'');
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { return null; } // not GNOME
    }

    /// <summary>A circle, one bit for each pixel, rows filled up to whole bytes.</summary>
    /// <param name="less">How much of the line is left out at each of its sides.</param>
    internal static byte[] Bits(int side, double less)
    {
        int line = (side + 7) / 8;
        var bits = new byte[line * side];
        double middle = (side - 1) / 2.0, thick = side / 10.0, outer = side / 2.0 - thick * less, inner = side / 2.0 - thick * (1 - less);
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
                if (Math.Sqrt((x - middle) * (x - middle) + (y - middle) * (y - middle)) is var r && r <= outer && r >= inner) bits[y * line + x / 8] |= (byte)(1 << x % 8);
        return bits;
    }

    private const string Lib = "libX11.so.6", Ext = "libXext.so.6";
    [DllImport(Lib)] private static extern int XDefaultScreen(IntPtr d);
    [DllImport(Lib)] private static extern int XDisplayWidth(IntPtr d, int screen);
    [DllImport(Lib)] private static extern int XDisplayHeight(IntPtr d, int screen);
    [DllImport(Lib)] private static extern int XDefaultDepth(IntPtr d, int screen);
    [DllImport(Lib)] private static extern nint XDefaultVisual(IntPtr d, int screen);
    [DllImport(Lib)] private static extern int XMatchVisualInfo(IntPtr d, int screen, int depth, int kind, byte* found);
    [DllImport(Lib)] private static extern nint XCreateColormap(IntPtr d, nint w, nint visual, int all);
    [DllImport(Lib)] private static extern nint XCreateWindow(IntPtr d, nint parent, int x, int y, uint w, uint h, uint border, int depth, uint kind, nint visual, nint which, byte* attributes);
    [DllImport(Lib)] private static extern nint XCreateGC(IntPtr d, nint w, nint which, nint values);
    [DllImport(Lib)] private static extern nint XCreateImage(IntPtr d, nint visual, uint depth, int format, int offset, uint* data, uint w, uint h, int pad, int line);
    [DllImport(Lib)] private static extern int XPutImage(IntPtr d, nint w, nint gc, nint image, int fromX, int fromY, int x, int y, uint width, uint height);
    [DllImport(Lib)] private static extern int XMoveWindow(IntPtr d, nint w, int x, int y);
    [DllImport(Lib)] private static extern nint XCreateBitmapFromData(IntPtr d, nint w, byte* data, uint width, uint height);
    [DllImport(Lib)] private static extern nint XCreatePixmapFromBitmapData(IntPtr d, nint w, byte* data, uint width, uint height, nint on, nint off, uint depth);
    [DllImport(Lib)] private static extern int XSetWindowBackgroundPixmap(IntPtr d, nint w, nint pixmap);
    [DllImport(Ext)] private static extern void XShapeCombineMask(IntPtr d, nint w, int kind, int x, int y, nint bitmap, int how);
    [DllImport(Ext)] private static extern void XShapeCombineRectangles(IntPtr d, nint w, int kind, int x, int y, void* rectangles, int count, int how, int order);
}
