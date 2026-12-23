using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace FlickFile;

/// <summary>
/// A slim tab at the screen edge. It opens when the pointer or a drag reaches it, and fills up during a transfer.
/// Plain WinForms, so that the app stays small while the main window is closed.
/// </summary>
internal sealed class OverlayWindow : Form
{
    private static readonly Color Back = Color.FromArgb(29, 32, 39), Accent = Color.FromArgb(138, 166, 255), Quiet = Color.FromArgb(176, 183, 198), Off = Color.FromArgb(123, 131, 148);
    private readonly AppConfig _config;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };
    private readonly Font _big = new("Segoe UI Semibold", 10.5f), _small = new("Segoe UI", 9f), _icons = new(IconFont(), 15f);
    private string _peer = "";
    private Link _link;
    private TransferStatus? _status;
    private bool _open, _drag;
    private double _t; // 0 = tab, 1 = open

    public event Action<string[]>? FilesDropped;
    public event Action? Clicked;
    public event Action? HideRequested;

    public OverlayWindow(AppConfig config)
    {
        _config = config;
        Text = "FlickFile drop area";
        AccessibleName = "FlickFile drop area";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Back;
        DoubleBuffered = true;
        AllowDrop = true;
        Cursor = Cursors.Hand;
        _timer.Tick += (_, _) => Step();
        ContextMenuStrip = new ContextMenuStrip();
        ContextMenuStrip.Items.Add("Open FlickFile", null, (_, _) => Clicked?.Invoke());
        ContextMenuStrip.Items.Add("Hide drop area", null, (_, _) => HideRequested?.Invoke());
        Place();
    }

    private static string IconFont()
    {
        using var f = new Font("Segoe Fluent Icons", 10);
        return f.Name == "Segoe Fluent Icons" ? f.Name : "Segoe MDL2 Assets";
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= 0x08000000 | 0x80 | 0x8; // no activate, tool window, topmost
            return p;
        }
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); SystemTheme.RoundCorners(Handle); }

    private bool Vertical => _config.OverlayEdge is Edge.Left or Edge.Right;

    /// <summary>Shows a fixed state without the animation.</summary>
    internal void Snap(bool open) { _open = open; _t = open ? 1 : 0; Place(); Invalidate(); }

    public void Place()
    {
        var screens = Screen.AllScreens;
        var a = screens[Math.Clamp(_config.OverlayMonitor, 0, screens.Length - 1)].WorkingArea;
        double k = DeviceDpi / 96.0, ease = 1 - Math.Pow(1 - _t, 3);
        int deep = (int)(k * (10 + ((Vertical ? 240 : 116) - 10) * ease)), wide = (int)(k * (120 + ((Vertical ? 116 : 240) - 120) * ease));
        var size = Vertical ? new Size(deep, wide) : new Size(wide, deep);
        var at = _config.OverlayEdge switch
        {
            Edge.Left => new Point(a.Left, a.Top + (a.Height - size.Height) / 2),
            Edge.Top => new Point(a.Left + (a.Width - size.Width) / 2, a.Top),
            Edge.Bottom => new Point(a.Left + (a.Width - size.Width) / 2, a.Bottom - size.Height),
            _ => new Point(a.Right - size.Width, a.Top + (a.Height - size.Height) / 2),
        };
        Bounds = new Rectangle(at, size);
        double rest = _status is not null ? 0.95 : _link == Link.Connected ? 0.6 : 0.35;
        Opacity = rest + (0.97 - rest) * ease;
    }

    public void SetPeer(Link link, string peer) { (_link, _peer) = (link, peer); if (_t == 0) Place(); Invalidate(); }
    public void SetStatus(TransferStatus? s) { bool changed = _status is null != s is null; _status = s; if (changed) Place(); Invalidate(); }

    private void Open(bool on, bool drag = false)
    {
        (_open, _drag) = (on, drag);
        Invalidate();
        if (SystemInformation.IsMenuAnimationEnabled) _timer.Start(); else Snap(on);
    }

    private void Step()
    {
        _t = Math.Clamp(_t + (_open ? 0.13 : -0.13), 0, 1);
        Place();
        Invalidate();
        if (_t is 0 or 1) _timer.Stop();
    }

    protected override void OnMouseEnter(EventArgs e) => Open(true);
    protected override void OnMouseLeave(EventArgs e) => Open(false);
    protected override void OnMouseClick(MouseEventArgs e) { if (e.Button == MouseButtons.Left) Clicked?.Invoke(); }
    protected override void OnDragLeave(EventArgs e) => Open(false);

    protected override void OnDragEnter(DragEventArgs e)
    {
        bool files = e.Data?.GetDataPresent(DataFormats.FileDrop) == true;
        if (files && _link == Link.Connected) e.Effect = DragDropEffects.Copy;
        Open(true, files);
    }

    protected override void OnDragDrop(DragEventArgs e)
    {
        Open(false);
        if (e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) FilesDropped?.Invoke(files);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float k = DeviceDpi / 96f;
        if (_t < 0.6)
        {
            // The tab: a grip, or the progress so far.
            var r = ClientRectangle;
            using var line = new SolidBrush(_link == Link.Connected ? Accent : Off);
            if (_status is { } p)
            {
                using var fill = new SolidBrush(Accent);
                g.FillRectangle(fill, Vertical ? new RectangleF(0, r.Height * (100 - p.Percent) / 100f, r.Width, r.Height * p.Percent / 100f) : new RectangleF(0, 0, r.Width * p.Percent / 100f, r.Height));
            }
            else
            {
                float w = Vertical ? 3 * k : 36 * k, h = Vertical ? 36 * k : 3 * k;
                g.FillRectangle(line, (r.Width - w) / 2, (r.Height - h) / 2, w, h);
            }
            return;
        }

        const TextFormatFlags Flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        var box = Rectangle.Inflate(ClientRectangle, (int)(-14 * k), (int)(-12 * k));
        int row = box.Height / 3;
        bool ready = _link == Link.Connected;
        if (_drag && ready)
            using (var pen = new Pen(Accent, 2 * k) { DashStyle = DashStyle.Dash })
                g.DrawRectangle(pen, Rectangle.Inflate(ClientRectangle, (int)(-6 * k), (int)(-6 * k)));
        if (_status is { } s && !_drag)
        {
            TextRenderer.DrawText(g, $"{(s.Sending ? "Sending" : "Receiving")} {s.Title}", _big, box with { Height = row }, Color.White, Flags);
            float h = 6 * k, y = box.Y + row * 1.5f - h / 2;
            using var track = new SolidBrush(Color.FromArgb(60, 66, 80));
            using var fill = new SolidBrush(Accent);
            g.FillRectangle(track, box.X, y, box.Width, h);
            g.FillRectangle(fill, box.X, y, box.Width * s.Percent / 100f, h);
            TextRenderer.DrawText(g, $"{s.Percent}%  ·  {Format.Bytes(s.BytesPerSecond)}/s", _small, new Rectangle(box.X, box.Y + 2 * row, box.Width, row), Quiet, Flags);
            return;
        }
        TextRenderer.DrawText(g, ready ? "\uE898" : "\uE7BA", _icons, box with { Height = row }, ready ? Accent : Quiet, Flags);
        TextRenderer.DrawText(g, ready ? _drag ? "Drop to send" : "Drag files here" : "Can't send now", _big, new Rectangle(box.X, box.Y + row, box.Width, row), Color.White, Flags);
        TextRenderer.DrawText(g, ready ? $"to {_peer}" : $"{_peer} is out of reach", _small, new Rectangle(box.X, box.Y + 2 * row, box.Width, row), Quiet, Flags);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _timer.Dispose(); _big.Dispose(); _small.Dispose(); _icons.Dispose(); ContextMenuStrip?.Dispose(); }
        base.Dispose(disposing);
    }
}
