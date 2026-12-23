using System.Drawing;
using System.Drawing.Drawing2D;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Fly;

internal enum TrayState { NoPeer, Connected, Busy }

/// <summary>The tray icon, drawn in one colour like the Windows ones, its menu, and silent notifications.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon = new() { Visible = false };
    private readonly Dictionary<(TrayState, int), Icon> _icons = [];
    private Action? _onClick;
    private Color _ink = Color.White;
    private (TrayState State, int Percent, string Text) _now = (TrayState.NoPeer, 0, "Fly");

    public ContextMenuStrip Menu { get; } = new() { Font = new Font("Segoe UI", 9f), ShowImageMargin = false, ShowCheckMargin = true };

    public TrayIcon(Action click)
    {
        _icon.ContextMenuStrip = Menu;
        _icon.BalloonTipClicked += (_, _) => { var f = _onClick; _onClick = null; f?.Invoke(); };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) click(); };
        Menu.HandleCreated += (_, _) => SystemTheme.RoundCorners(Menu.Handle);
        UseTheme();
        _icon.Visible = true;
    }

    public void Set(TrayState state, int percent, string text)
    {
        _now = (state, percent, text);
        var key = (state, state == TrayState.Busy ? percent / 10 : 0);
        if (!_icons.TryGetValue(key, out var icon)) _icons[key] = icon = Draw(state, key.Item2 / 10f, SystemInformation.SmallIconSize.Width, _ink);
        if (_icon.Icon != icon) _icon.Icon = icon;
        text = text.Length > 127 ? text[..127] : text;
        if (_icon.Text != text) _icon.Text = text;
    }

    public void UseTheme()
    {
        var theme = SystemTheme.Name();
        Menu.Renderer = theme == "Contrast" ? new ToolStripSystemRenderer() : new MenuLook(theme == "Dark");
        var ink = theme == "Contrast" ? SystemColors.WindowText : SystemTheme.LightTaskbar() ? Color.FromArgb(27, 27, 27) : Color.White;
        if (ink != _ink || _icon.Icon is null)
        {
            var old = _icons.Values.ToList();
            _icons.Clear();
            _ink = ink;
            Set(_now.State, _now.Percent, _now.Text);
            foreach (var i in old) i.Dispose();
        }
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

    /// <summary>Connected: a solid plane. Not connected: its outline. Busy: a plane above a line that fills.</summary>
    internal static Bitmap Picture(TrayState s, float part, int n, Color ink)
    {
        var bmp = new Bitmap(n, n);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        float line = Math.Max(1, n / 16f), k = s == TrayState.Busy ? n * 0.78f : n, x = (n - k) / 2;
        PointF P(float a, float b) => new(x + a * k, b * k);
        PointF nose = P(.95f, .06f), left = P(.05f, .42f), fold = P(.42f, .58f), tail = P(.60f, .95f);
        using var brush = new SolidBrush(ink);
        using var pen = new Pen(ink, line * 1.15f) { LineJoin = LineJoin.Round };
        if (s == TrayState.NoPeer) g.DrawPolygon(pen, [P(.88f, .12f), P(.12f, .43f), fold, P(.59f, .87f)]);
        else
        {
            g.FillPolygon(brush, [nose, left, fold, tail]);
            g.CompositingMode = CompositingMode.SourceCopy; // the fold is cut out, so the taskbar shows through
            using var cut = new Pen(Color.Transparent, line);
            g.DrawLine(cut, fold, P(.72f, .28f));
            g.CompositingMode = CompositingMode.SourceOver;
        }
        if (s == TrayState.Busy)
        {
            float h = 2 * line;
            using var rail = new SolidBrush(Color.FromArgb(90, ink));
            g.FillRectangle(rail, 0, n - h, n, h);
            g.FillRectangle(brush, 0, n - h, n * Math.Max(0.08f, part), h);
        }
        return bmp;
    }

    private static Icon Draw(TrayState s, float part, int n, Color ink)
    {
        using var bmp = Picture(s, part, n, ink);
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
