using System.Runtime.InteropServices;

namespace Fly.Tests;

public sealed class PointerThemeTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyTests", Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose() => Directory.Delete(_dir, true);
    private string Icons => Path.Combine(_dir, "icons");
    private string Note => Path.Combine(_dir, "settings", "before.txt");
    private string? _theme = "Yaru";
    private PointerTheme Open() => new(Icons, Note, v => v is null ? _theme : _theme = v);

    [Fact]
    public void TheUsersOwnThemeComesBack()
    {
        using (var p = Open()) p.Show(PointerStyle.Standard);
        Assert.Equal(("Yaru", false), (_theme, Directory.Exists(Icons)));
        using (var p = Open())
        {
            p.Show(PointerStyle.Onyx); Assert.Equal("Fly-Onyx", _theme);
            p.Show(PointerStyle.Halo); Assert.Equal("Fly-Halo", _theme);
            Assert.Contains("Inherits=Yaru\n", File.ReadAllText(Path.Combine(Icons, "Fly-Halo", "index.theme")));
            Assert.Equal("left_ptr", Path.GetFileName(Directory.GetFiles(Path.Combine(Icons, "Fly-Halo", "cursors"), "left_ptr").Single()));
        }
        Assert.Equal("Yaru", _theme);
        Assert.Empty(Directory.GetDirectories(Icons));
        // Killed: the next start knows it still, and quitting that one puts it back.
        Open().Show(PointerStyle.Ember);
        using (var p = Open()) { p.Show(PointerStyle.Ember); Assert.Equal("Fly-Ember", _theme); }
        Assert.Equal("Yaru", _theme);
        // Another theme that the user chose meanwhile stays, and so do folders that aren't Fly's.
        Directory.CreateDirectory(Path.Combine(Icons, "Fly-Pearl"));
        using (var p = Open()) { p.Show(PointerStyle.Glass); _theme = "Adwaita"; }
        Assert.Equal(("Adwaita", true, false), (_theme, Directory.Exists(Path.Combine(Icons, "Fly-Pearl")), Directory.Exists(Path.Combine(Icons, "Fly-Glass"))));
        _theme = null; // not GNOME
        using (var p = Open()) p.Show(PointerStyle.Glass);
        Assert.Null(_theme);
    }

    /// <summary>The library that every Linux desktop uses reads the files and gives back the same picture.</summary>
    [Fact]
    public void LinuxReadsThemAsMeant()
    {
        using var p = Open();
        foreach (var style in Enum.GetValues<PointerStyle>()[1..])
        {
            p.Show(style);
            foreach (var (name, shape) in new[] { ("left_ptr", PointerShape.Arrow), ("hand2", PointerShape.Hand), ("xterm", PointerShape.Text), ("sb_h_double_arrow", PointerShape.Across), ("watch", PointerShape.Wait), ("left_ptr_watch", PointerShape.Working) })
            {
                var all = XcursorFilenameLoadImages(Path.Combine(Icons, $"Fly-{style}", "cursors", name), 48);
                Assert.True(all != 0, $"{style} {name}");
                int frames = Marshal.ReadInt32(all);
                Assert.Equal(PointerArt.Turns(shape) ? PointerArt.Frames : 1, frames);
                var one = Marshal.ReadIntPtr(Marshal.ReadIntPtr(all, 8), (frames - 1) * 8);
                var head = new int[7];
                Marshal.Copy(one, head, 0, 7);
                var (hx, hy) = PointerArt.Hot(style, shape);
                Assert.Equal([48, 64, 64, (int)(hx * 2), (int)(hy * 2)], head[1..6]);
                var pixels = new int[64 * 64];
                Marshal.Copy(Marshal.ReadIntPtr(one, 32), pixels, 0, pixels.Length);
                Assert.Equal(PointerArt.Draw(style, shape, 64, (double)(frames - 1) / frames), (uint[])(object)pixels);
                XcursorImagesDestroy(all);
            }
        }
    }

    [DllImport("libXcursor.so.1")] private static extern IntPtr XcursorFilenameLoadImages(string file, int size);
    [DllImport("libXcursor.so.1")] private static extern void XcursorImagesDestroy(IntPtr images);
}
