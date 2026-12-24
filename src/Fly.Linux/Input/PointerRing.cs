using System.Runtime.InteropServices;

namespace Fly;

/// <summary>
/// A ring around the pointer for half a second, to show on which computer it is now. Clicks go through it.
/// Under Wayland it goes through XWayland, and only when that has the same pixels as the desktop.
/// </summary>
internal sealed unsafe class PointerRing(string? display, Func<((int X, int Y) At, ScreenMap Screens)> where)
{
    private const int Lasts = 500;
    private long _until;
    private int _shown;

    public void Start()
    {
        Interlocked.Exchange(ref _until, Environment.TickCount64 + Lasts);
        if (Interlocked.Exchange(ref _shown, 1) == 0) new Thread(() => { try { Show(); } catch (DllNotFoundException) { } finally { _shown = 0; } }) { IsBackground = true, Name = "Ring" }.Start();
    }

    private void Show()
    {
        var d = X.XOpenDisplay(display);
        if (d == 0) return;
        X.OwnDisplays[d] = true;
        try
        {
            var root = X.XDefaultRootWindow(d);
            var (at, screens) = where();
            int number = XDefaultScreen(d);
            if (XDisplayWidth(d, number) != screens.Bounds.Right || XDisplayHeight(d, number) != screens.Bounds.Bottom) return;
            int side = 44 * screens.ScaleAt(at.X, at.Y) / 100;
            var w = X.XCreateSimpleWindow(d, root, at.X - side / 2, at.Y - side / 2, (uint)side, (uint)side, 0, 0, 0x3B82F6);
            var a = stackalloc byte[112]; // XSetWindowAttributes; override_redirect at 88
            *(int*)(a + 88) = 1;
            XChangeWindowAttributes(d, w, 1 << 9, a);
            // Blue between two white lines, so that it shows on light and on dark.
            nint shape, colours;
            fixed (byte* b = Bits(side, 0.25)) colours = XCreatePixmapFromBitmapData(d, w, b, (uint)side, (uint)side, 0x3B82F6, 0xFFFFFF, (uint)XDefaultDepth(d, number));
            XSetWindowBackgroundPixmap(d, w, colours);
            fixed (byte* b = Bits(side, 0)) shape = XCreateBitmapFromData(d, w, b, (uint)side, (uint)side);
            XShapeCombineMask(d, w, 0, 0, 0, shape, 0);
            XShapeCombineRectangles(d, w, 2, 0, 0, null, 0, 0, 0); // no place for clicks
            nint opacity = X.XInternAtom(d, "_NET_WM_WINDOW_OPACITY", 0);
            nint seen = unchecked((nint)(0xFFFFFFFFu * 0.6));
            X.XChangeProperty(d, w, opacity, 6, 32, 0, (byte*)&seen, 1);
            X.XMapRaised(d, w);
            while (Environment.TickCount64 < Interlocked.Read(ref _until))
            {
                (at, _) = where();
                XMoveWindow(d, w, at.X - side / 2, at.Y - side / 2);
                X.XFlush(d);
                Thread.Sleep(15);
            }
        }
        finally { X.OwnDisplays.TryRemove(d, out _); X.XCloseDisplay(d); } // takes the window along
    }

    /// <summary>A circle, one bit for each pixel, rows filled up to whole bytes.</summary>
    /// <param name="less">How much of the line is left out at each of its sides.</param>
    internal static byte[] Bits(int side, double less)
    {
        int line = (side + 7) / 8;
        var bits = new byte[line * side];
        double middle = (side - 1) / 2.0, thick = side / 9.0, outer = side / 2.0 - thick * less, inner = side / 2.0 - thick * (1 - less);
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
                if (Math.Sqrt((x - middle) * (x - middle) + (y - middle) * (y - middle)) is var r && r <= outer && r >= inner) bits[y * line + x / 8] |= (byte)(1 << x % 8);
        return bits;
    }

    private const string Lib = "libX11.so.6", Ext = "libXext.so.6";
    [DllImport(Lib)] private static extern int XDefaultScreen(IntPtr d);
    [DllImport(Lib)] private static extern int XDisplayWidth(IntPtr d, int screen);
    [DllImport(Lib)] private static extern int XDisplayHeight(IntPtr d, int screen);
    [DllImport(Lib)] private static extern int XMoveWindow(IntPtr d, nint w, int x, int y);
    [DllImport(Lib)] private static extern int XChangeWindowAttributes(IntPtr d, nint w, nint mask, byte* a);
    [DllImport(Lib)] private static extern nint XCreateBitmapFromData(IntPtr d, nint w, byte* data, uint width, uint height);
    [DllImport(Lib)] private static extern nint XCreatePixmapFromBitmapData(IntPtr d, nint w, byte* data, uint width, uint height, nint on, nint off, uint depth);
    [DllImport(Lib)] private static extern int XSetWindowBackgroundPixmap(IntPtr d, nint w, nint pixmap);
    [DllImport(Lib)] private static extern int XDefaultDepth(IntPtr d, int screen);
    [DllImport(Ext)] private static extern void XShapeCombineMask(IntPtr d, nint w, int kind, int x, int y, nint bitmap, int how);
    [DllImport(Ext)] private static extern void XShapeCombineRectangles(IntPtr d, nint w, int kind, int x, int y, void* rectangles, int count, int how, int order);
}
