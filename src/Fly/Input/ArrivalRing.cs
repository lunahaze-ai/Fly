using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Fly;

/// <summary>
/// A faint ring around the pointer that fades within half a second, to show on which computer it is now.
/// Clicks go through it, and it never becomes active. Lives on the thread of the input hook, so it draws only once.
/// </summary>
internal sealed unsafe class ArrivalRing : Form
{
    private const int Lasts = 500, Strength = 170;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };
    private long _since;
    private int _dpi, _side;
    private IntPtr _bitmap, _dc, _old;

    public ArrivalRing()
    {
        (FormBorderStyle, ShowInTaskbar, StartPosition, AutoScaleMode, Text) = (FormBorderStyle.None, false, FormStartPosition.Manual, AutoScaleMode.None, "Fly pointer ring");
        Bounds = new Rectangle(0, 0, 1, 1);
        _timer.Tick += (_, _) => Step();
        // Now, because the first arrival, and with it the mouse, shouldn't wait for it.
        _ = Handle;
        GetCursorPos(out var at);
        Draw(DpiAt(at));
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams { get { var p = base.CreateParams; p.Style = unchecked((int)0x80000000); p.ExStyle |= 0x08000000 | 0x80000 | 0x80 | 0x20 | 0x8; return p; } }

    public void Start() { if (!OverlayWindow.FullScreenApp()) ShowNow(); }

    internal void ShowNow()
    {
        _since = Environment.TickCount64;
        GetCursorPos(out var at);
        Draw(DpiAt(at));
        Step();
        ShowWindow(Handle, 8); // without making it active
        _timer.Start();
    }

    private static int DpiAt(Point p) => GetDpiForMonitor(MonitorFromPoint(p, 2), 0, out int dpi, out _) == 0 ? dpi : 96;

    private void Step()
    {
        double t = (Environment.TickCount64 - _since) / (double)Lasts;
        if (t >= 1) { _timer.Stop(); ShowWindow(Handle, 0); return; }
        GetCursorPos(out var p);
        var to = new Point(p.X - _side / 2, p.Y - _side / 2);
        var size = new Size(_side, _side);
        var from = Point.Empty;
        int blend = (int)(Strength * (1 - t * t)) << 16 | 1 << 24;
        UpdateLayeredWindow(Handle, 0, &to, &size, _dc, &from, 0, &blend, 2);
    }

    internal static Bitmap Picture(int dpi)
    {
        float k = dpi / 96f;
        int side = (int)(44 * k);
        var b = new Bitmap(side, side, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(b);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        // Two colours, so that it shows on light and on dark.
        using var white = new Pen(Color.White, 5 * k);
        using var blue = new Pen(SystemTheme.Accent(false), 2.5f * k);
        var r = new RectangleF(4 * k, 4 * k, side - 8 * k, side - 8 * k);
        g.DrawEllipse(white, r);
        g.DrawEllipse(blue, r);
        return b;
    }

    private void Draw(int dpi)
    {
        if (dpi == _dpi) return;
        Free();
        using var b = Picture(dpi);
        (_dpi, _side) = (dpi, b.Width);
        _bitmap = b.GetHbitmap(Color.FromArgb(0));
        _dc = CreateCompatibleDC(0);
        _old = SelectObject(_dc, _bitmap);
    }

    private void Free()
    {
        if (_dc == 0) return;
        SelectObject(_dc, _old);
        DeleteDC(_dc);
        DeleteObject(_bitmap);
        _dc = 0;
    }

    protected override void Dispose(bool all) { if (all) _timer.Dispose(); base.Dispose(all); Free(); }

    [DllImport("user32")] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screen, Point* to, Size* size, IntPtr dc, Point* from, int key, int* blend, int flags);
    [DllImport("user32")] private static extern bool ShowWindow(IntPtr window, int how);
    [DllImport("user32")] private static extern bool GetCursorPos(out Point p);
    [DllImport("user32")] private static extern IntPtr MonitorFromPoint(Point p, uint flags);
    [DllImport("shcore")] private static extern int GetDpiForMonitor(IntPtr monitor, int kind, out int x, out int y);
    [DllImport("gdi32")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32")] private static extern bool DeleteObject(IntPtr o);
}
