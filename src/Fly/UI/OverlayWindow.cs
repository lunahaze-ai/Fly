using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Fly;

/// <summary>
/// A thin line at the screen edge. Only dragged files make it open, to a small label. During a transfer it fills up.
/// Plain WinForms, so that the app stays small while the panel is closed.
/// </summary>
internal sealed class OverlayWindow : Form
{
    private const int Line = 4, Length = 56;
    private readonly AppConfig _config;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 15 };
    private readonly Font _font = new("Segoe UI", 9f);
    private Color _text, _rail, _accent;
    private string _peer = "";
    private Link _link;
    private TransferStatus? _status;
    private bool _open, _hover;
    private double _t; // 0 = line, 1 = label

    public event Action<string[]>? FilesDropped;
    public event Action? Clicked;
    public event Action? HideRequested;

    public OverlayWindow(AppConfig config)
    {
        _config = config;
        Text = AccessibleName = "Fly drop area";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        AllowDrop = true;
        _timer.Tick += (_, _) => Step();
        ContextMenuStrip = new ContextMenuStrip();
        ContextMenuStrip.Items.Add("Open Fly", null, (_, _) => Clicked?.Invoke());
        ContextMenuStrip.Items.Add("Hide", null, (_, _) => HideRequested?.Invoke());
        UseTheme();
        Place();
    }

    public void UseTheme()
    {
        var theme = SystemTheme.Name();
        (BackColor, _text, _rail) = theme switch
        {
            "Contrast" => (SystemColors.Window, SystemColors.WindowText, SystemColors.WindowText),
            "Dark" => (Color.FromArgb(44, 44, 44), Color.White, Color.FromArgb(158, 158, 158)),
            _ => (Color.FromArgb(243, 243, 243), Color.FromArgb(27, 27, 27), Color.FromArgb(134, 134, 134)),
        };
        _accent = theme == "Contrast" ? SystemColors.Highlight : SystemTheme.Accent(theme == "Dark");
        Invalidate();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.Style |= unchecked((int)0x80000000); // popup: Windows makes other windows at least 18 px wide
            p.ExStyle |= 0x08000000 | 0x80 | 0x8; // no activate, tool window, topmost
            return p;
        }
    }

    [DllImport("shell32")] private static extern int SHQueryUserNotificationState(out int state);
    /// <summary>A full-screen video, game or presentation is on, where even a thin line is too much.</summary>
    public static bool FullScreenApp() => SHQueryUserNotificationState(out int s) == 0 && s is 2 or 3 or 4;

    private bool Vertical => _config.OverlayEdge is Edge.Left or Edge.Right;

    /// <summary>Shows a fixed state without the animation.</summary>
    internal void Snap(bool open) { _open = open; _t = open ? 1 : 0; Place(); Invalidate(); }

    public void Place()
    {
        var screens = Screen.AllScreens;
        var a = screens[Math.Clamp(_config.OverlayMonitor, 0, screens.Length - 1)].WorkingArea;
        double k = DeviceDpi / 96.0, ease = 1 - Math.Pow(1 - _t, 3);
        // At the sides the label is as tall as the line, so a drag that reached the line is still over the label.
        int deep = (int)(k * (Line + ((Vertical ? 184 : 36) - Line) * ease)), along = (int)(k * (Length + ((Vertical ? Length : 184) - Length) * ease));
        var size = Vertical ? new Size(deep, along) : new Size(along, deep);
        var at = _config.OverlayEdge switch
        {
            Edge.Left => new Point(a.Left, a.Top + (a.Height - size.Height) / 2),
            Edge.Top => new Point(a.Left + (a.Width - size.Width) / 2, a.Top),
            Edge.Bottom => new Point(a.Left + (a.Width - size.Width) / 2, a.Bottom - size.Height),
            _ => new Point(a.Right - size.Width, a.Top + (a.Height - size.Height) / 2),
        };
        Bounds = new Rectangle(at, size);
        double rest = _status is not null || _hover ? 0.9 : 0.35;
        Opacity = rest + (1 - rest) * ease;
    }

    public void SetPeer(Link link, string peer) { if ((_link, _peer) == (link, peer)) return; (_link, _peer) = (link, peer); Invalidate(); }
    public void SetStatus(TransferStatus? s) { bool changed = _status is null != s is null; _status = s; if (changed) Place(); Invalidate(); }

    private void Open(bool on)
    {
        _open = on;
        if (SystemInformation.IsMenuAnimationEnabled) _timer.Start(); else Snap(on);
    }

    private void Step()
    {
        _t = Math.Clamp(_t + (_open ? 0.13 : -0.13), 0, 1);
        Place();
        Invalidate();
        if (_t is 0 or 1) _timer.Stop();
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Place(); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Place(); }
    protected override void OnMouseClick(MouseEventArgs e) { if (e.Button == MouseButtons.Left) Clicked?.Invoke(); }
    protected override void OnDragLeave(EventArgs e) => Open(false);

    protected override void OnDragEnter(DragEventArgs e)
    {
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) != true) return;
        if (_link == Link.Connected) e.Effect = DragDropEffects.Copy;
        Open(true);
    }

    protected override void OnDragDrop(DragEventArgs e)
    {
        Open(false);
        if (e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) FilesDropped?.Invoke(files);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var r = ClientRectangle;
        if (_t < 0.6)
        {
            using var rail = new SolidBrush(_rail);
            g.FillRectangle(rail, r);
            if (_status is not { } s) return;
            using var fill = new SolidBrush(_accent);
            float p = s.Percent / 100f;
            g.FillRectangle(fill, Vertical ? new RectangleF(0, r.Height * (1 - p), r.Width, r.Height * p) : new RectangleF(0, 0, r.Width * p, r.Height));
            return;
        }
        bool ready = _link == Link.Connected;
        using var edge = new Pen(ready ? _accent : _rail);
        g.DrawRectangle(edge, 0, 0, r.Width - 1, r.Height - 1);
        TextRenderer.DrawText(g, ready ? $"Send to {_peer}" : $"{_peer} isn't in reach", _font, Rectangle.Inflate(r, -10, 0), _text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _timer.Dispose(); _font.Dispose(); ContextMenuStrip?.Dispose(); }
        base.Dispose(disposing);
    }
}
