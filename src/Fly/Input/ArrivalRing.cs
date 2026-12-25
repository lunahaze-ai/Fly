using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Fly;

/// <summary>
/// The <see cref="Ripple"/> around the pointer, to show on which computer it is now. Clicks go through it, and it never
/// becomes active.
/// </summary>
internal sealed unsafe class ArrivalRing : Form
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 10 };
    private long _since;
    private ArrivalLook _look = new();
    private Ripple _ripple;
    private double _scale;
    private int _side;
    private uint* _pixels;
    private IntPtr _bitmap, _dc, _old;

    public ArrivalRing()
    {
        (FormBorderStyle, ShowInTaskbar, StartPosition, AutoScaleMode, Text) = (FormBorderStyle.None, false, FormStartPosition.Manual, AutoScaleMode.None, "Fly pointer ring");
        Bounds = new Rectangle(0, 0, 1, 1);
        _timer.Tick += (_, _) => Step();
        // Now, so that the first arrival shows at once.
        _ = Handle;
        Prepare(_look);
        _ripple.Draw(0.5, _scale, new(_pixels, _side * _side));
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams { get { var p = base.CreateParams; p.Style = unchecked((int)0x80000000); p.ExStyle |= 0x08000000 | 0x80000 | 0x80 | 0x20 | 0x8; return p; } }

    public void Start(ArrivalLook look) { if (look.Size != RingSize.Off && !OverlayWindow.FullScreenApp()) ShowNow(look); }

    internal void ShowNow(ArrivalLook look)
    {
        Prepare(_look = look);
        _since = System.Diagnostics.Stopwatch.GetTimestamp();
        Step();
        SetWindowPos(Handle, -1, 0, 0, 0, 0, 0x53); // above everything, without making it active
        _timer.Start();
    }

    private void Step()
    {
        double t = System.Diagnostics.Stopwatch.GetElapsedTime(_since).TotalMilliseconds / _look.Lasts;
        if (t >= 1) { _timer.Stop(); ShowWindow(Handle, 0); return; }
        _ripple.Draw(t, _scale, new(_pixels, _side * _side));
        GetCursorPos(out var p);
        var to = new Point(p.X - _side / 2, p.Y - _side / 2);
        var size = new Size(_side, _side);
        var from = Point.Empty;
        int blend = 255 << 16 | 1 << 24;
        UpdateLayeredWindow(Handle, 0, &to, &size, _dc, &from, 0, &blend, 2);
    }

    /// <summary>For the screen that the pointer is on, and as the user wants it now.</summary>
    private void Prepare(ArrivalLook look)
    {
        bool strong = SystemInformation.HighContrast;
        int moves = 1;
        SystemParametersInfo(0x1042, 0, &moves, 0); // "Animation effects" in the Windows settings
        _ripple = new Ripple((strong ? SystemColors.Highlight : SystemTheme.Accent(false)).ToArgb() & 0xFFFFFF, look, moves == 0, strong);
        GetCursorPos(out var at);
        double scale = GetDpiForMonitor(MonitorFromPoint(at, 2), 0, out int dpi, out _) == 0 ? dpi / 96.0 : 1;
        _scale = scale;
        int side = _ripple.Side(scale);
        if (side == _side) return;
        Free();
        _side = side;
        var head = new BitmapHead { Size = 40, Width = _side, Height = -_side, Planes = 1, Bits = 32 };
        _bitmap = CreateDIBSection(0, &head, 0, out _pixels, 0, 0);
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

    [StructLayout(LayoutKind.Sequential, Size = 40)] private struct BitmapHead { public int Size, Width, Height; public short Planes, Bits; }
    [DllImport("user32")] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screen, Point* to, Size* size, IntPtr dc, Point* from, int key, int* blend, int flags);
    [DllImport("user32")] private static extern bool ShowWindow(IntPtr window, int how);
    [DllImport("user32")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32")] private static extern bool GetCursorPos(out Point p);
    [DllImport("user32")] private static extern IntPtr MonitorFromPoint(Point p, uint flags);
    [DllImport("user32", EntryPoint = "SystemParametersInfoW")] private static extern bool SystemParametersInfo(int what, int number, int* value, int how);
    [DllImport("shcore")] private static extern int GetDpiForMonitor(IntPtr monitor, int kind, out int x, out int y);
    [DllImport("gdi32")] private static extern IntPtr CreateDIBSection(IntPtr dc, BitmapHead* head, uint use, out uint* bits, IntPtr section, uint offset);
    [DllImport("gdi32")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32")] private static extern bool DeleteObject(IntPtr o);
}

/// <summary>Draws the arrivals. A thread of its own, because the mouse waits for the thread of the hooks with every movement.</summary>
/// <param name="attach">Runs first, to move the thread to another desktop.</param>
internal sealed class RingThread(Action? attach)
{
    private SynchronizationContext? _here;
    private Thread? _thread;

    public void Start()
    {
        if (_thread is not null) return;
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() =>
        {
            attach?.Invoke();
            SynchronizationContext.SetSynchronizationContext(_here = new WindowsFormsSynchronizationContext());
            ready.Set();
            using (_ring = new ArrivalRing()) Application.Run();
            _ring = null;
        }) { IsBackground = true, Name = "Ring" };
        _thread.SetApartmentState(attach is null ? ApartmentState.STA : ApartmentState.MTA); // as for the hooks
        _thread.Start();
        ready.Wait(5000);
    }

    private ArrivalRing? _ring; // that thread only

    public void Do(Action<ArrivalRing> what) => _here?.Post(_ => { if (_ring is { } r) what(r); }, null);

    public void Stop()
    {
        _here?.Post(_ => Application.ExitThread(), null);
        _thread?.Join(2000);
        (_here, _thread) = (null, null);
    }
}
