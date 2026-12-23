using System.Drawing.Drawing2D;

namespace FlickFile;

internal enum TrayState { NoPeer, Connected, Busy }

/// <summary>The tray icon, its menu, and notifications (Windows shows these as toasts).</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon = new() { Visible = false };
    private readonly Dictionary<TrayState, Icon> _icons = [];
    private Action? _onClick;

    public ContextMenuStrip Menu { get; } = new();

    public TrayIcon(Action open)
    {
        foreach (var s in Enum.GetValues<TrayState>()) _icons[s] = Draw(s);
        _icon.ContextMenuStrip = Menu;
        _icon.BalloonTipClicked += (_, _) => { var f = _onClick; _onClick = null; f?.Invoke(); };
        _icon.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) open(); };
        Set(TrayState.NoPeer, "FlickFile");
        _icon.Visible = true;
    }

    public void Set(TrayState state, string text)
    {
        _icon.Icon = _icons[state];
        _icon.Text = text.Length > 127 ? text[..127] : text;
    }

    public void Notify(string title, string text, Action? onClick = null, bool error = false)
    {
        _onClick = onClick;
        _icon.ShowBalloonTip(5000, title, string.IsNullOrEmpty(text) ? " " : text, error ? ToolTipIcon.Error : ToolTipIcon.None);
    }

    private static Icon Draw(TrayState s)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var body = new SolidBrush(Color.FromArgb(45, 125, 220));
            g.FillPolygon(body, [new Point(2, 15), new Point(30, 2), new Point(20, 29), new Point(14, 19)]);
            using var fold = new Pen(Color.White, 2);
            g.DrawLine(fold, 14, 19, 29, 3);
            using var dot = new SolidBrush(s switch
            {
                TrayState.Connected => Color.FromArgb(40, 190, 80),
                TrayState.Busy => Color.FromArgb(250, 190, 20),
                _ => Color.Gray,
            });
            g.FillEllipse(Brushes.White, 0, 16, 16, 16);
            g.FillEllipse(dot, 2, 18, 12, 12);
        }
        var h = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(h).Clone(); }
        finally { NativeMethods.DestroyIcon(h); }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        Menu.Dispose();
        foreach (var i in _icons.Values) i.Dispose();
    }
}
