using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Fly;

/// <summary>What <see cref="PointerSet"/> needs of Windows. Tests have their own, because these are the same for every program.</summary>
internal interface ISystemPointers
{
    /// <summary>In pixels, as the user chose it for the main screen.</summary>
    int Side { get; }
    /// <summary>In high contrast the user's own pointers stay.</summary>
    bool HighContrast { get; }
    /// <summary>Until <see cref="Restore"/> or the end of the session.</summary>
    /// <param name="files">The numbers that Windows has for the pointers, and .cur or .ani files.</param>
    void Set(IReadOnlyList<(int Id, byte[] File)> files);
    /// <summary>Those of the user's Windows settings, which never changed.</summary>
    void Restore();
}

/// <summary>
/// Shows the pointers of a <see cref="PointerStyle"/> in all programs. Nothing is written into the Windows settings: they come back when
/// Fly ends, and at the latest when the user signs out.
/// </summary>
internal sealed class PointerSet : IPointers
{
    private static readonly (int Id, PointerShape Shape)[] Shapes =
    [
        (32512, PointerShape.Arrow), (32513, PointerShape.Text), (32514, PointerShape.Wait), (32515, PointerShape.Cross), (32516, PointerShape.Up), (32642, PointerShape.Falling), (32643, PointerShape.Rising),
        (32644, PointerShape.Across), (32645, PointerShape.Upright), (32646, PointerShape.Everywhere), (32648, PointerShape.Forbidden), (32649, PointerShape.Hand), (32650, PointerShape.Working), (32651, PointerShape.Help),
    ];

    private readonly ISystemPointers _system;
    private readonly Lock _lock = new();
    private PointerStyle _wanted;
    private (PointerStyle Style, int Side) _shown; // standard: the user's own
    private List<(int, byte[])>? _files; // of what is shown
    private bool _ended;
    private int _asked;

    public PointerSet(ISystemPointers system)
    {
        _system = system;
        AppDomain.CurrentDomain.ProcessExit += OnEnd;
        AppDomain.CurrentDomain.UnhandledException += OnEnd;
    }

    public void Use(PointerStyle style) { if (style != _wanted) { _wanted = style; Soon(0, false); } }

    /// <summary>Windows may have loaded its own again: the user changed something, the screens changed, or this computer was locked.</summary>
    public void Again() { if (_wanted != PointerStyle.Standard) Soon(400, true); }

    /// <summary>Not on the thread of the panel, because drawing takes a moment. Of many wishes the last one counts.</summary>
    private void Soon(int wait, bool again)
    {
        int asked = Interlocked.Increment(ref _asked);
        _ = Task.Run(async () =>
        {
            if (wait > 0) await Task.Delay(wait);
            if (asked == Volatile.Read(ref _asked)) Show(again);
        });
    }

    internal void Show(bool again)
    {
        lock (_lock)
        {
            if (_ended) return;
            var want = _system.HighContrast ? PointerStyle.Standard : _wanted;
            var next = (want, want == PointerStyle.Standard ? 0 : _system.Side);
            if (next == _shown && !(again && want != PointerStyle.Standard)) return;
            if (want == PointerStyle.Standard) { _files = null; _system.Restore(); }
            else
            {
                if (next != _shown || _files is null) _files = [.. Shapes.Select(s => (s.Id, File(want, s.Shape, next.Item2)))];
                _system.Set(_files);
            }
            _shown = next;
        }
    }

    private void OnEnd(object? s, EventArgs e) => End();
    private void End()
    {
        lock (_lock)
        {
            if (_ended) return;
            _ended = true;
            if (_shown.Style != PointerStyle.Standard) _system.Restore();
        }
    }

    public void Dispose()
    {
        End();
        AppDomain.CurrentDomain.ProcessExit -= OnEnd;
        AppDomain.CurrentDomain.UnhandledException -= OnEnd;
    }

    // ---- files, as Windows reads them ----

    internal static byte[] File(PointerStyle style, PointerShape shape, int side)
    {
        if (!PointerArt.Turns(shape)) return Still(style, shape, side, 0);
        var m = new MemoryStream();
        var w = new BinaryWriter(m);
        w.Write("RIFF"u8); w.Write(0); w.Write("ACON"u8);
        w.Write("anih"u8); w.Write(36);
        foreach (int n in new[] { 36, PointerArt.Frames, PointerArt.Frames, 0, 0, 0, 0, 3, 1 }) w.Write(n); // each for 3/60 of a second
        w.Write("LIST"u8);
        long at = m.Position;
        w.Write(0); w.Write("fram"u8);
        for (int i = 0; i < PointerArt.Frames; i++)
        {
            var one = Still(style, shape, side, (double)i / PointerArt.Frames);
            w.Write("icon"u8); w.Write(one.Length); w.Write(one);
            if (one.Length % 2 == 1) w.Write((byte)0);
        }
        m.Position = 4; w.Write((int)m.Length - 8);
        m.Position = at; w.Write((int)(m.Length - at - 4));
        return m.ToArray();
    }

    private static byte[] Still(PointerStyle style, PointerShape shape, int side, double turn)
    {
        var pixels = PointerArt.Draw(style, shape, side, turn);
        var (hx, hy) = PointerArt.Hot(style, shape);
        int line = (side + 31) / 32 * 4, size = 40 + side * side * 4 + side * line;
        var m = new MemoryStream(22 + size);
        var w = new BinaryWriter(m);
        w.Write((short)0); w.Write((short)2); w.Write((short)1);
        w.Write((byte)side); w.Write((byte)side); w.Write((short)0); // 256 is written as 0
        w.Write((short)(hx * side / 32)); w.Write((short)(hy * side / 32));
        w.Write(size); w.Write(22);
        w.Write(40); w.Write(side); w.Write(side * 2); w.Write((short)1); w.Write((short)32);
        for (int i = 0; i < 6; i++) w.Write(0);
        for (int y = side - 1; y >= 0; y--)
            for (int x = 0; x < side; x++)
            {
                uint p = pixels[y * side + x], a = p >> 24;
                uint Full(int s) => a == 0 ? 0 : Math.Min(255, ((p >> s & 255) * 255 + a / 2) / a) << s; // here the colours aren't multiplied
                w.Write(a << 24 | Full(16) | Full(8) | Full(0));
            }
        var mask = new byte[line];
        for (int y = side - 1; y >= 0; y--)
        {
            Array.Clear(mask);
            for (int x = 0; x < side; x++) if (pixels[y * side + x] >> 24 == 0) mask[x / 8] |= (byte)(0x80 >> x % 8);
            w.Write(mask);
        }
        return m.ToArray();
    }
}

/// <summary>The pointers of this Windows session.</summary>
internal sealed class SystemPointers : ISystemPointers
{
    public int Side
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Control Panel\Cursors");
            int chosen = k?.GetValue("CursorBaseSize") is int n ? Math.Clamp(n, 32, 256) : 32;
            double scale = GetDpiForMonitor(MonitorFromPoint(default, 1), 0, out int dpi, out _) == 0 ? dpi / 96.0 : 1;
            return Math.Min(256, (int)Math.Round(chosen * scale / 2) * 2);
        }
    }

    public bool HighContrast => SystemInformation.HighContrast;

    public void Set(IReadOnlyList<(int Id, byte[] File)> files)
    {
        foreach (var (id, file) in files)
            if (Load(file) is var c and not 0 && !SetSystemCursor(c, id)) DestroyCursor(c); // Windows keeps what it takes
    }

    public void Restore() => SystemParametersInfo(0x57, 0, 0, 0); // without a word to other programs, and nothing is saved

    /// <summary>Through a file, because Windows reads pointers that move from nowhere else.</summary>
    internal static IntPtr Load(byte[] file)
    {
        var path = Path.Combine(Path.GetTempPath(), $"Fly-{Guid.NewGuid():N}.ani");
        try
        {
            File.WriteAllBytes(path, file);
            return LoadImage(0, path, 2, 0, 0, 0x10);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
        finally { try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    [DllImport("user32", CharSet = CharSet.Unicode, EntryPoint = "LoadImageW")] private static extern IntPtr LoadImage(IntPtr from, string name, int kind, int w, int h, int how);
    [DllImport("user32")] private static extern bool SetSystemCursor(IntPtr cursor, int id);
    [DllImport("user32")] internal static extern bool DestroyCursor(IntPtr cursor);
    [DllImport("user32", EntryPoint = "SystemParametersInfoW")] private static extern bool SystemParametersInfo(int what, int number, nint value, int how);
    [DllImport("user32")] private static extern IntPtr MonitorFromPoint(System.Drawing.Point p, int flags);
    [DllImport("shcore")] private static extern int GetDpiForMonitor(IntPtr monitor, int kind, out int x, out int y);
}
