using System.Windows.Forms;

namespace Fly.Tests;

public class OverlayTests
{
    private static void Sta(Action f)
    {
        Exception? error = null;
        var t = new Thread(() => { try { f(); } catch (Exception e) { error = e; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join();
        Assert.Null(error);
    }

    /// <summary>Shows the drop area on the normal desktop for a moment; it never takes the focus.</summary>
    [Fact, Trait("Category", "Overlay")]
    public void OpensClosesAndStaysOnItsEdge() => Sta(() =>
    {
        foreach (var edge in Enum.GetValues<Edge>())
        {
            using var o = new OverlayWindow(new AppConfig { OverlayEdge = edge });
            o.SetPeer(Link.Connected, "LAPTOP-B");
            o.Show();
            var area = Screen.AllScreens[0].WorkingArea;
            foreach (var open in new[] { false, true, false })
            {
                o.Snap(open);
                Application.DoEvents();
                Assert.True(area.Contains(o.Bounds), $"{edge} {o.Bounds}");
                Assert.InRange(Math.Min(o.Width, o.Height) * 96.0 / o.DeviceDpi, open ? 30 : 3, open ? 60 : 4.5);
                Assert.True(edge switch { Edge.Left => o.Left == area.Left, Edge.Top => o.Top == area.Top, Edge.Bottom => o.Bottom == area.Bottom, _ => o.Right == area.Right });
            }
        }
    });

    /// <summary>The silent message uses private fields of NotifyIcon, so a new .NET version could break it.</summary>
    [Fact, Trait("Category", "Overlay")]
    public void NotificationsCanBeSilent()
    {
        const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        Assert.True(typeof(NativeWindow).IsAssignableFrom(typeof(NotifyIcon).GetField("_window", Private)?.FieldType));
        Assert.Equal(typeof(uint), typeof(NotifyIcon).GetField("_id", Private)?.FieldType);
    }

    [Fact, Trait("Category", "Overlay")]
    public void DrawsEveryState() => Sta(() =>
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyTests", "ui")).FullName;
        using var sheet = new System.Drawing.Bitmap(900, 330);
        using var g = System.Drawing.Graphics.FromImage(sheet);
        g.Clear(System.Drawing.Color.SlateGray);
        int x = 10;
        foreach (var (link, busy) in new[] { (Link.Connected, false), (Link.Connected, true), (Link.Offline, false) })
        {
            int y = 10;
            foreach (var open in new[] { true, false })
            {
                using var o = new OverlayWindow(new AppConfig());
                o.SetPeer(link, "LAPTOP-B");
                if (busy) o.SetStatus(new TransferStatus(default, true, BatchKind.Files, "holiday video.mp4", 73, 100, 98_000_000, 0));
                o.Snap(open);
                using var b = new System.Drawing.Bitmap(o.Width, o.Height);
                o.DrawToBitmap(b, new(0, 0, o.Width, o.Height));
                g.DrawImageUnscaled(b, x, y);
                y += b.Height + 10;
            }
            x += 300;
        }
        x = 60;
        foreach (float? p in new float?[] { null, .3f, .8f })
            foreach (int n in new[] { 16, 20, 24, 32, 48 }) { using var b = TrayIcon.Picture(p, n); g.DrawImage(b, x, 200, n * 1.0f, n * 1.0f); x += n + 14; }
        sheet.Save(Path.Combine(dir, "overlay.png"));
    });

    [Fact]
    public void TrayIconIsTheAppIcon()
    {
        foreach (int n in new[] { 16, 20, 24, 32 })
        {
            using var file = typeof(TrayIcon).Assembly.GetManifestResourceStream("Fly.ico")!;
            using var icon = new System.Drawing.Icon(file, n, n);
            using var app = icon.ToBitmap();
            using var tray = TrayIcon.Picture(null, n);
            for (int y = 0; y < n; y++) for (int x = 0; x < n; x++) Assert.Equal(app.GetPixel(x, y), tray.GetPixel(x, y));
        }
    }
}
