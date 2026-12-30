using System.Runtime.InteropServices;

namespace Fly.Tests;

public class PointerSetTests
{
    private sealed class Fake : ISystemPointers
    {
        public int Side { get; set; } = 40;
        public bool HighContrast { get; set; }
        public readonly List<string> Log = [];
        public IReadOnlyList<(int Id, byte[] File)> Files = [];
        public void Set(IReadOnlyList<(int Id, byte[] File)> files) { Files = files; Log.Add($"set {files[0].File[6]}"); }
        public void Restore() => Log.Add("restore");
    }

    /// <summary>All of them change, they follow the settings, and the user's own always come back.</summary>
    [Fact] public async Task TheUsersOwnPointersComeBack()
    {
        var w = new Fake();
        using (var p = new PointerSet(w))
        {
            p.Use(PointerStyle.Standard); p.Again(); await Task.Delay(500);
            Assert.Empty(w.Log); // nothing chosen, nothing touched
            foreach (var s in new[] { PointerStyle.Pearl, PointerStyle.Glass, PointerStyle.Onyx }) p.Use(s); // quickly through the list
            for (int i = 0; i < 300 && (w.Log.Count == 0 || !w.Files.Any(f => f.File.SequenceEqual(PointerSet.File(PointerStyle.Onyx, PointerShape.Arrow, 40)))); i++) await Task.Delay(10);
            Assert.Equal(14, w.Files.Select(f => f.Id).Distinct().Count());
            w.Log.Clear();
            p.Show(false); Assert.Empty(w.Log);
            p.Show(true); Assert.Equal(["set 40"], w.Log); // Windows loaded its own again
            w.Side = 64; p.Show(true); Assert.Equal("set 64", w.Log[^1]);
            w.HighContrast = true; p.Show(true); p.Show(true); Assert.Equal(["set 40", "set 64", "restore"], w.Log);
            w.HighContrast = false; p.Show(true); Assert.Equal("set 64", w.Log[^1]);
            w.Log.Clear();
        }
        Assert.Equal(["restore"], w.Log);
        w.Log.Clear();
        using (var p = new PointerSet(w)) { p.Use(PointerStyle.Halo); p.Dispose(); p.Show(true); }
        Assert.DoesNotContain(w.Log, l => l.StartsWith("set") && w.Log[^1] != "restore");
    }

    /// <summary>Windows reads the files, and draws what was meant, at every size. These pointers belong to the test alone.</summary>
    [Fact] public void WindowsDrawsThemAsMeant()
    {
        foreach (var style in Enum.GetValues<PointerStyle>()[1..])
            foreach (var shape in Enum.GetValues<PointerShape>())
                foreach (int side in new[] { 32, 40, 96, 256 })
                {
                    if (side > 40 && shape is not (PointerShape.Arrow or PointerShape.Hand)) continue;
                    var c = SystemPointers.Load(PointerSet.File(style, shape, side));
                    Assert.True(c != 0, $"{style} {shape} {side} can't be read");
                    try
                    {
                        Assert.True(GetIconInfo(c, out var info));
                        DeleteObject(info.Mask); DeleteObject(info.Colours);
                        var (hx, hy) = PointerArt.Hot(style, shape);
                        Assert.Equal((0, (int)(hx * side / 32), (int)(hy * side / 32)), (info.IsIcon, info.X, info.Y));
                        foreach (int step in PointerArt.Turns(shape) ? new[] { 0, 7 } : [0])
                        {
                            var meant = PointerArt.Draw(style, shape, side, (double)step / PointerArt.Frames);
                            Assert.True(meant.Max(p => p >> 24) > 200);
                            var seen = On(c, side, step);
                            for (int i = 0; i < meant.Length; i++)
                            {
                                uint a = meant[i] >> 24;
                                for (int s = 0; s < 24; s += 8)
                                {
                                    int want = (int)((meant[i] >> s & 255) + 200 * (255 - a) / 255), got = (int)(seen[i] >> s & 255);
                                    if (Math.Abs(want - got) > 4) Assert.Fail($"{style} {shape} {side} step {step}: pixel {i % side},{i / side} is {got}, not {want}");
                                }
                            }
                            for (int e = 0; e < side; e++) Assert.True((meant[e] | meant[e * side] | meant[e * side + side - 1] | meant[(side - 1) * side + e]) >> 24 < 24, $"{style} {shape} is cut off at the edge");
                        }
                    }
                    finally { SystemPointers.DestroyCursor(c); }
                }
    }

    /// <summary>What a click means is where the picture points.</summary>
    [Fact] public void ThePlaceThatClicksIsOnThePointer()
    {
        foreach (var style in Enum.GetValues<PointerStyle>()[1..])
            foreach (var shape in new[] { PointerShape.Arrow, PointerShape.Hand, PointerShape.Working, PointerShape.Help })
            {
                const int Side = 256;
                var p = PointerArt.Draw(style, shape, Side);
                var (hx, hy) = PointerArt.Hot(style, shape);
                int x = (int)(hx * 8), y = (int)(hy * 8);
                Assert.True(p[y * Side + x] >> 24 > 100, $"{style} {shape} clicks beside itself");
                if (style == PointerStyle.Halo) continue;
                int top = Enumerable.Range(0, Side).First(r => Enumerable.Range(0, Side).Any(q => p[r * Side + q] >> 24 > 200));
                Assert.InRange(y - top, 0, 14); // of 256: less than two pixels at the usual size
            }
    }

    private static uint[] On(IntPtr cursor, int side, int step)
    {
        var head = new Head { Size = 40, Width = side, Height = -side, Planes = 1, Bits = 32 };
        var dc = CreateCompatibleDC(0);
        var map = CreateDIBSection(dc, ref head, 0, out var bits, 0, 0);
        var old = SelectObject(dc, map);
        var got = new int[side * side];
        Array.Fill(got, unchecked((int)0xFFC8C8C8));
        Marshal.Copy(got, 0, bits, got.Length);
        Assert.True(DrawIconEx(dc, 0, 0, cursor, side, side, step, 0, 3));
        GdiFlush();
        Marshal.Copy(bits, got, 0, got.Length);
        SelectObject(dc, old); DeleteObject(map); DeleteDC(dc);
        return (uint[])(object)got;
    }

    [StructLayout(LayoutKind.Sequential)] private readonly record struct IconInfo(int IsIcon, int X, int Y, IntPtr Mask, IntPtr Colours);
    [StructLayout(LayoutKind.Sequential, Size = 40)] private struct Head { public int Size, Width, Height; public short Planes, Bits; }
    [DllImport("user32")] private static extern bool GetIconInfo(IntPtr c, out IconInfo info);
    [DllImport("user32")] private static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr c, int w, int h, int step, IntPtr brush, int how);
    [DllImport("gdi32")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref Head head, uint use, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32")] private static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32")] private static extern bool GdiFlush();
}
