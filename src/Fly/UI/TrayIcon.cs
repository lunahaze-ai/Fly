using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Fly;

/// <summary>The tray icon (the same picture as the app icon), its menu, and silent notifications.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon = new() { Visible = false };
    private readonly Dictionary<int, Icon> _icons = []; // by progress in tenths, or -1 without a transfer
    private Action? _onClick;

    public ContextMenuStrip Menu { get; } = new() { Font = new Font("Segoe UI", 9f), ShowImageMargin = false, ShowCheckMargin = true };

    public TrayIcon(Action press, Action click)
    {
        _icon.ContextMenuStrip = Menu;
        _icon.BalloonTipClicked += (_, _) => { var f = _onClick; _onClick = null; f?.Invoke(); };
        _icon.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) press(); };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) click(); };
        Menu.HandleCreated += (_, _) => SystemTheme.RoundCorners(Menu.Handle);
        UseTheme();
        Set(TrayState.NoPeer, 0, "Fly");
        _icon.Visible = true;
    }

    public void Set(TrayState state, int percent, string text)
    {
        int key = state == TrayState.Busy ? percent / 10 : -1;
        if (!_icons.TryGetValue(key, out var icon)) _icons[key] = icon = Draw(key < 0 ? null : key / 10f, SystemInformation.SmallIconSize.Width);
        if (_icon.Icon != icon) _icon.Icon = icon;
        text = text.Length > 127 ? text[..127] : text;
        if (_icon.Text != text) _icon.Text = text;
    }

    public void UseTheme()
    {
        var theme = SystemTheme.Name();
        Menu.Renderer = theme == "Contrast" ? new ToolStripSystemRenderer() : new MenuLook(theme == "Dark");
    }

    // ---- notifications ----

    public void Notify(string title, string text, Action? onClick = null)
    {
        _onClick = onClick;
        if (!NotifySilently(title, text)) _icon.ShowBalloonTip(5000, title, string.IsNullOrEmpty(text) ? " " : text, ToolTipIcon.None);
    }

    /// <summary>NotifyIcon can't leave out the sound, so this sends the same message to Windows with the "no sound" flag.</summary>
    internal bool NotifySilently(string title, string text)
    {
        const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        if (typeof(NotifyIcon).GetField("_window", Private)?.GetValue(_icon) is not NativeWindow w || typeof(NotifyIcon).GetField("_id", Private)?.GetValue(_icon) is not uint id) return false;
        var d = new Data { Size = Marshal.SizeOf<Data>(), Window = w.Handle, Id = id, Flags = 0x10, Info = Cut(text, 255), Title = Cut(title, 63), InfoFlags = 0x10 | 0x80 }; // no sound, respect quiet time
        return Shell_NotifyIcon(1, ref d);
        static string Cut(string s, int n) => s.Length == 0 ? " " : s.Length > n ? s[..(n - 1)] + "…" : s;
    }

    [DllImport("shell32", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")] private static extern bool Shell_NotifyIcon(int message, ref Data data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Data
    {
        public int Size; public IntPtr Window; public uint Id, Flags, Callback; public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        public uint InfoFlags; public Guid Item; public IntPtr BalloonIcon;
    }

    // ---- drawing ----

    /// <summary>The app icon. During a transfer, a line at its lower edge fills up.</summary>
    internal static Bitmap Picture(float? part, int n)
    {
        using var file = typeof(TrayIcon).Assembly.GetManifestResourceStream("Fly.ico")!;
        using var app = new Icon(file, n, n);
        var bmp = app.ToBitmap();
        if (bmp.Width != n) // a size that the file doesn't have
        {
            using var other = bmp;
            bmp = new Bitmap(n, n);
            using var scale = Graphics.FromImage(bmp);
            scale.InterpolationMode = InterpolationMode.HighQualityBicubic;
            scale.PixelOffsetMode = PixelOffsetMode.HighQuality;
            scale.DrawImage(other, new Rectangle(0, 0, n, n));
        }
        if (part is not { } p) return bmp;
        using var g = Graphics.FromImage(bmp);
        int h = Math.Max(2, n / 8), y = n - h, gap = Math.Max(1, n / 16);
        g.CompositingMode = CompositingMode.SourceCopy; // the picture ends a little above the line
        g.FillRectangle(Brushes.Transparent, 0, y - gap, n, h + gap);
        using var rail = new SolidBrush(Color.FromArgb(255, 74, 16, 48));
        using var done = new SolidBrush(Color.FromArgb(255, 255, 196, 77));
        g.FillRectangle(rail, 0, y, n, h);
        g.FillRectangle(done, 0, y, n * Math.Max(0.1f, p), h);
        return bmp;
    }

    private static Icon Draw(float? part, int n)
    {
        using var bmp = Picture(part, n);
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
        private readonly Color _text = dark ? Color.White : Color.FromArgb(27, 27, 27), _quiet = dark ? Color.FromArgb(200, 200, 200) : Color.FromArgb(92, 92, 92);

        // Drawn here because the default greys out disabled text too far to read.
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) =>
            TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, e.Item.Enabled ? _text : _quiet, e.TextFormat);

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) =>
            TextRenderer.DrawText(e.Graphics, "✓", e.Item.Font, e.ImageRectangle, _text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

        private sealed class Colors : ProfessionalColorTable
        {
            private readonly Color _back, _hover, _line;
            public Colors(bool dark)
            {
                UseSystemColors = false;
                (_back, _hover, _line) = dark ? (Color.FromArgb(44, 44, 44), Color.FromArgb(56, 56, 56), Color.FromArgb(69, 69, 69)) : (Color.FromArgb(249, 249, 249), Color.FromArgb(238, 238, 238), Color.FromArgb(223, 223, 223));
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
