namespace FlickFile;

/// <summary>Drop target at the screen edge. Nearly invisible until the pointer or a drag reaches it.</summary>
internal sealed class OverlayWindow : Form
{
    private readonly AppConfig _config;
    private string _title = "No computer paired";
    private TransferStatus? _status;
    private bool _hover;

    public event Action<string[]>? FilesDropped;
    public event Action? HideRequested;

    public OverlayWindow(AppConfig config)
    {
        _config = config;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.FromArgb(32, 36, 44);
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 9f);
        DoubleBuffered = true;
        AllowDrop = true;
        Opacity = 0.1;
        Place();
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

    public void Place()
    {
        var screens = Screen.AllScreens;
        var a = screens[Math.Clamp(_config.OverlayMonitor, 0, screens.Length - 1)].WorkingArea;
        float k = DeviceDpi / 96f;
        Size = new Size((int)(200 * k), (int)(100 * k));
        Location = _config.OverlayEdge switch
        {
            Edge.Left => new Point(a.Left, a.Top + (a.Height - Height) / 2),
            Edge.Top => new Point(a.Left + (a.Width - Width) / 2, a.Top),
            Edge.Bottom => new Point(a.Left + (a.Width - Width) / 2, a.Bottom - Height),
            _ => new Point(a.Right - Width, a.Top + (a.Height - Height) / 2),
        };
    }

    public void SetPeer(string title) { _title = title; Invalidate(); }
    public void SetStatus(TransferStatus? s) { _status = s; Fade(); Invalidate(); }
    private void Hover(bool on) { _hover = on; Fade(); }
    private void Fade() => Opacity = _hover || _status is not null ? 0.8 : 0.1;

    protected override void OnMouseEnter(EventArgs e) => Hover(true);
    protected override void OnMouseLeave(EventArgs e) => Hover(false);
    protected override void OnDragLeave(EventArgs e) => Hover(false);
    protected override void OnMouseDoubleClick(MouseEventArgs e) => HideRequested?.Invoke();

    protected override void OnDragEnter(DragEventArgs e)
    {
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) != true) return;
        e.Effect = DragDropEffects.Copy;
        Hover(true);
    }

    protected override void OnDragDrop(DragEventArgs e)
    {
        Hover(false);
        if (e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) FilesDropped?.Invoke(files);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        const TextFormatFlags Center = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        var g = e.Graphics;
        var r = Rectangle.Inflate(ClientRectangle, -10, -8);
        if (_status is not { } s)
        {
            TextRenderer.DrawText(g, _title, Font, r, ForeColor, Center);
            return;
        }
        int third = r.Height / 3;
        TextRenderer.DrawText(g, (s.Sending ? "Sending " : "Receiving ") + s.Title, Font, new Rectangle(r.X, r.Y, r.Width, third), ForeColor, Center);
        var bar = new Rectangle(r.X, r.Y + third + third / 3, r.Width, third / 3);
        g.FillRectangle(Brushes.DimGray, bar);
        g.FillRectangle(Brushes.DodgerBlue, bar with { Width = bar.Width * s.Percent / 100 });
        TextRenderer.DrawText(g, $"{s.Percent}%  ·  {Format.Bytes(s.BytesPerSecond)}/s", Font, new Rectangle(r.X, r.Y + 2 * third, r.Width, third), ForeColor, Center);
    }
}
