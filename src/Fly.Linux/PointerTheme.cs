using System.Diagnostics;

namespace Fly;

/// <summary>
/// The pointers of a <see cref="PointerStyle"/> as a theme for GNOME, under ~/.icons, the only place of the user's own where Ubuntu's libXcursor looks. The theme that the user had is noted in a
/// file before anything changes, so that it comes back even when Fly was killed.
/// </summary>
/// <param name="setting">Reads GNOME's setting, or changes it when there is a value. Null: this isn't GNOME.</param>
internal sealed class PointerTheme(string icons, string note, Func<string?, string?> setting) : IPointers
{
    private const string Prefix = "Fly-";
    private readonly Lock _lock = new();
    private PointerStyle _wanted;
    private bool _ended;
    private int _asked;

    /// <summary>Null where the desktop has no such setting.</summary>
    public static PointerTheme? Open(string folder)
    {
        if (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP")?.Contains("GNOME", StringComparison.OrdinalIgnoreCase) != true || Setting(null) is not { Length: > 0 }) return null;
        return new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".icons"), Path.Combine(folder, "pointer-before.txt"), Setting);
    }

    /// <summary>The names that programs ask for, old and new.</summary>
    private static readonly (PointerShape Shape, string[] Names)[] Shapes =
    [
        (PointerShape.Arrow, ["default", "left_ptr", "arrow", "top_left_arrow"]),
        (PointerShape.Hand, ["pointer", "hand1", "hand2", "pointing_hand"]),
        (PointerShape.Text, ["text", "xterm", "ibeam"]),
        (PointerShape.Cross, ["crosshair", "cross", "tcross"]),
        (PointerShape.Up, ["up-arrow", "sb_up_arrow"]),
        (PointerShape.Across, ["ew-resize", "col-resize", "e-resize", "w-resize", "sb_h_double_arrow", "h_double_arrow", "left_side", "right_side", "size_hor", "split_h"]),
        (PointerShape.Upright, ["ns-resize", "row-resize", "n-resize", "s-resize", "sb_v_double_arrow", "v_double_arrow", "top_side", "bottom_side", "size_ver", "split_v"]),
        (PointerShape.Falling, ["nwse-resize", "nw-resize", "se-resize", "top_left_corner", "bottom_right_corner", "size_fdiag"]),
        (PointerShape.Rising, ["nesw-resize", "ne-resize", "sw-resize", "top_right_corner", "bottom_left_corner", "size_bdiag"]),
        (PointerShape.Everywhere, ["move", "all-scroll", "fleur", "size_all"]),
        (PointerShape.Forbidden, ["not-allowed", "no-drop", "crossed_circle", "forbidden"]),
        (PointerShape.Help, ["help", "question_arrow", "whats_this"]),
        (PointerShape.Wait, ["wait", "watch"]),
        (PointerShape.Working, ["progress", "left_ptr_watch", "half-busy"]),
    ];

    private bool _used;
    public void Use(PointerStyle style)
    {
        if (_used && style == _wanted) return;
        (_used, _wanted) = (true, style);
        int asked = Interlocked.Increment(ref _asked);
        _ = Task.Run(() => { if (asked == Volatile.Read(ref _asked)) Show(style); });
    }
    public void Again() { } // the desktop keeps the theme by itself

    internal void Show(PointerStyle style)
    {
        lock (_lock)
        {
            if (_ended) return;
            try
            {
                if (style == PointerStyle.Standard) { Restore(); return; }
                var now = setting(null);
                if (now is null) return;
                if (!now.StartsWith(Prefix) || !File.Exists(note)) { Directory.CreateDirectory(Path.GetDirectoryName(note)!); File.WriteAllText(note, now.StartsWith(Prefix) ? "Adwaita" : now); }
                Write(style, File.ReadAllText(note));
                setting(Prefix + style);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // the pointer stays as it is
        }
    }

    private void Restore()
    {
        if (!File.Exists(note)) return;
        if (setting(null)?.StartsWith(Prefix) == true) setting(File.ReadAllText(note)); // or the user chose another one meanwhile
        File.Delete(note);
        foreach (var s in Enum.GetNames<PointerStyle>())
            if (Path.Combine(icons, Prefix + s) is var old && File.Exists(Path.Combine(old, "fly"))) Directory.Delete(old, true);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_ended) return;
            _ended = true;
            try { Restore(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    // ---- files, as libXcursor reads them ----

    private void Write(PointerStyle style, string before)
    {
        var folder = Path.Combine(icons, Prefix + style);
        var done = Path.Combine(folder, "fly"); // written last
        if (File.Exists(done) && File.ReadAllText(done) == Version) return;
        var cursors = Directory.CreateDirectory(Path.Combine(folder, "cursors")).FullName;
        File.Delete(done);
        File.WriteAllText(Path.Combine(folder, "index.theme"), $"[Icon Theme]\nName=Fly {style}\nComment=Made by Fly. It is removed when Fly ends.\nInherits={before}\n");
        foreach (var (shape, names) in Shapes)
        {
            File.WriteAllBytes(Path.Combine(cursors, names[0]), Pointer(style, shape));
            foreach (var n in names[1..])
            {
                var link = Path.Combine(cursors, n);
                File.Delete(link);
                File.CreateSymbolicLink(link, names[0]);
            }
        }
        File.WriteAllText(done, Version);
    }

    private static string Version => typeof(PointerTheme).Assembly.GetName().Version!.ToString();

    internal static byte[] Pointer(PointerStyle style, PointerShape shape)
    {
        int[] sizes = [24, 32, 48, 64, 96];
        int frames = PointerArt.Turns(shape) ? PointerArt.Frames : 1, all = sizes.Length * frames, at = 16 + 12 * all;
        var (hx, hy) = PointerArt.Hot(style, shape);
        var m = new MemoryStream();
        var w = new BinaryWriter(m);
        w.Write("Xcur"u8); w.Write(16); w.Write(0x10000); w.Write(all);
        foreach (int size in sizes)
            for (int i = 0; i < frames; i++) { w.Write(0xFFFD0002); w.Write(size); w.Write(at); at += 36 + Side(size) * Side(size) * 4; }
        foreach (int size in sizes)
            for (int i = 0; i < frames; i++)
            {
                int side = Side(size);
                w.Write(36); w.Write(0xFFFD0002); w.Write(size); w.Write(1); w.Write(side); w.Write(side);
                w.Write((int)(hx * side / 32)); w.Write((int)(hy * side / 32)); w.Write(frames > 1 ? 50 : 0);
                foreach (uint p in PointerArt.Draw(style, shape, side, (double)i / frames)) w.Write(p);
            }
        return m.ToArray();
        static int Side(int size) => size * 4 / 3; // there a size means the arrow with little around it
    }

    private static string? Setting(string? value)
    {
        try
        {
            string[] args = value is null ? ["get", "org.gnome.desktop.interface", "cursor-theme"] : ["set", "org.gnome.desktop.interface", "cursor-theme", value];
            using var p = Process.Start(new ProcessStartInfo("gsettings", args) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            var said = p.StandardOutput.ReadToEnd().Trim().Trim('\'');
            p.WaitForExit();
            return p.ExitCode == 0 ? said : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { return null; }
    }
}
