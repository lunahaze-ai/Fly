using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace FlickFile;

internal enum TrayState { NoPeer, Connected, Busy }

/// <summary>The tray icon, its menu, and notifications (Windows shows these as toasts).</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon = new() { Visible = false };
    private readonly Dictionary<(TrayState, int), Icon> _icons = [];
    private Action? _onClick;

    public ContextMenuStrip Menu { get; } = new() { Font = new Font("Segoe UI", 9.5f), ShowImageMargin = false, ShowCheckMargin = true };

    public TrayIcon(Action open)
    {
        _icon.ContextMenuStrip = Menu;
        _icon.BalloonTipClicked += (_, _) => { var f = _onClick; _onClick = null; f?.Invoke(); };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) open(); };
        Menu.HandleCreated += (_, _) => SystemTheme.RoundCorners(Menu.Handle);
        Set(TrayState.NoPeer, 0, "FlickFile");
        _icon.Visible = true;
    }

    public void Set(TrayState state, int percent, string text)
    {
        var key = (state, state == TrayState.Busy ? percent / 10 : 0);
        if (!_icons.TryGetValue(key, out var icon)) _icons[key] = icon = Draw(state, key.Item2 / 10f, SystemInformation.SmallIconSize.Width);
        _icon.Icon = icon;
        _icon.Text = text.Length > 127 ? text[..127] : text;
    }

    public void Notify(string title, string text, Action? onClick = null, bool error = false)
    {
        _onClick = onClick;
        _icon.ShowBalloonTip(5000, title, string.IsNullOrEmpty(text) ? " " : text, error ? ToolTipIcon.Error : ToolTipIcon.None);
    }

    public void UseTheme(string theme) => Menu.Renderer = theme == "Contrast" ? new ToolStripSystemRenderer() : new MenuLook(theme == "Dark");

    /// <summary>The states differ in shape as well as colour: full dot, hollow ring, filling pie.</summary>
    internal static Bitmap Picture(TrayState s, float part, int n)
    {
        var bmp = new Bitmap(n, n);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var stream = typeof(TrayIcon).Assembly.GetManifestResourceStream("FlickFile.ico")!)
        using (var logo = new Icon(stream, n, n))
        using (var image = logo.ToBitmap()) g.DrawImage(image, 0, 0, n, n);
        float d = n * 0.56f, w = Math.Max(1.5f, n / 11f);
        var r = new RectangleF(n - d, n - d, d - 0.5f, d - 0.5f);
        using var edge = new SolidBrush(Color.FromArgb(20, 22, 27));
        g.FillEllipse(edge, r);
        r.Inflate(-n / 16f, -n / 16f);
        if (s == TrayState.Connected) { using var b = new SolidBrush(Color.FromArgb(75, 218, 140)); g.FillEllipse(b, r); }
        else if (s == TrayState.NoPeer) { r.Inflate(-w / 2, -w / 2); using var p = new Pen(Color.FromArgb(200, 205, 215), w); g.DrawEllipse(p, r); }
        else
        {
            using var low = new SolidBrush(Color.FromArgb(110, 85, 30));
            using var b = new SolidBrush(Color.FromArgb(255, 200, 60));
            g.FillEllipse(low, r);
            g.FillPie(b, r.X, r.Y, r.Width, r.Height, -90, Math.Max(36, 360 * part));
        }
        return bmp;
    }

    private static Icon Draw(TrayState s, float part, int n)
    {
        using var bmp = Picture(s, part, n);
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

    private sealed class MenuLook(bool dark) : ToolStripProfessionalRenderer(new Colors(dark)) 
    {
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = dark ? e.Item.Enabled ? Color.FromArgb(241, 243, 248) : Color.FromArgb(169, 176, 191) : e.Item.Enabled ? Color.FromArgb(20, 24, 33) : Color.FromArgb(84, 92, 109);
            // Drawn here because the default greys out disabled text too far to read.
            TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, e.TextColor, e.TextFormat);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) =>
            TextRenderer.DrawText(e.Graphics, "✓", e.Item.Font, e.ImageRectangle, dark ? Color.FromArgb(138, 166, 255) : Color.FromArgb(47, 91, 234), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

        private sealed class Colors : ProfessionalColorTable
        {
            private readonly Color _back, _hover, _line;
            public Colors(bool dark)
            {
                UseSystemColors = false;
                (_back, _hover, _line) = dark ? (Color.FromArgb(29, 32, 39), Color.FromArgb(47, 52, 63), Color.FromArgb(58, 64, 77)) : (Color.White, Color.FromArgb(236, 238, 243), Color.FromArgb(225, 228, 235));
            }
            public override Color ToolStripDropDownBackground => _back;
            public override Color ImageMarginGradientBegin => _back;
            public override Color ImageMarginGradientMiddle => _back;
            public override Color ImageMarginGradientEnd => _back;
            public override Color MenuItemSelected => _hover;
            public override Color MenuItemBorder => _hover;
            public override Color MenuBorder => _line;
            public override Color SeparatorDark => _line;
            public override Color SeparatorLight => _back;
        }
    }
}
