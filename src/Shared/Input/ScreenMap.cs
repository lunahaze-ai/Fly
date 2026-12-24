namespace Fly;

/// <summary>Right and bottom are the first pixels outside.</summary>
/// <param name="Scale">The size of text and windows there, in percent of the pixels.</param>
internal readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom, int Scale = 100)
{
    public bool Has(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
}

/// <summary>Where the pointer can go on one computer, and where it leaves for the other one.</summary>
internal sealed class ScreenMap(IReadOnlyList<ScreenRect> screens)
{
    public ScreenRect Bounds { get; } = new(screens.Min(s => s.Left), screens.Min(s => s.Top), screens.Max(s => s.Right), screens.Max(s => s.Bottom));

    public IReadOnlyList<ScreenRect> Screens => screens;
    public bool Same(IReadOnlyList<ScreenRect> other) => screens.SequenceEqual(other);

    public int ScaleAt(int x, int y)
    {
        for (int i = 0; i < screens.Count; i++) if (screens[i].Has(x, y)) return screens[i].Scale;
        return screens[0].Scale;
    }

    /// <summary>The middle of the screen at this place.</summary>
    public (int X, int Y) Middle(int x, int y)
    {
        var (nx, ny) = Nearest(x, y);
        var s = screens.First(s => s.Has(nx, ny));
        return ((s.Left + s.Right) / 2, (s.Top + s.Bottom) / 2);
    }

    public static Edge Opposite(Edge e) => e switch { Edge.Left => Edge.Right, Edge.Right => Edge.Left, Edge.Top => Edge.Bottom, _ => Edge.Top };

    /// <summary>
    /// Moves the pointer. Crossed: it went out through that edge, at this place along it (0 to 65535).
    /// Only the outermost screen counts, so moving between the screens of one computer stays as it is.
    /// </summary>
    public (int X, int Y, int? Crossed) Step(int x, int y, int dx, int dy, Edge way)
    {
        // Nearly every movement ends here, so this part makes no garbage.
        for (int i = 0; i < screens.Count; i++) if (screens[i].Has(x + dx, y + dy)) return (x + dx, y + dy, null);
        return Leave(x, y, x + dx, y + dy, way);
    }

    private (int, int, int?) Leave(int x, int y, int nx, int ny, Edge way)
    {
        bool sideways = way is Edge.Left or Edge.Right;
        var line = screens.Where(s => sideways ? y >= s.Top && y < s.Bottom : x >= s.Left && x < s.Right).ToList();
        bool outside = line.Count > 0 && way switch
        {
            Edge.Left => nx < line.Min(s => s.Left),
            Edge.Right => nx >= line.Max(s => s.Right),
            Edge.Top => ny < line.Min(s => s.Top),
            _ => ny >= line.Max(s => s.Bottom),
        };
        var (cx, cy) = Nearest(nx, ny);
        if (!outside) return (cx, cy, null);
        double part = Part(x, y, nx - x, ny - y, way);
        return (cx, cy, Along(x + (int)Math.Round((nx - x) * part), y + (int)Math.Round((ny - y) * part), sideways));
    }

    /// <summary>How much of a movement that crosses is used up at the first pixel outside: 0 to 1.</summary>
    private double Part(int x, int y, int dx, int dy, Edge way)
    {
        bool sideways = way is Edge.Left or Edge.Right;
        var line = screens.Where(s => sideways ? y >= s.Top && y < s.Bottom : x >= s.Left && x < s.Right);
        double to = way switch
        {
            Edge.Left => line.Min(s => s.Left) - 1 - x,
            Edge.Right => line.Max(s => s.Right) - x,
            Edge.Top => line.Min(s => s.Top) - 1 - y,
            _ => line.Max(s => s.Bottom) - y,
        };
        return Math.Clamp(to / (sideways ? dx : dy), 0, 1);
    }

    /// <summary>What is left of a movement that crosses, once it arrived on the other side.</summary>
    public (int X, int Y) Rest(int x, int y, int dx, int dy, Edge way)
    {
        double left = 1 - Part(x, y, dx, dy, way);
        return ((int)Math.Round(dx * left), (int)Math.Round(dy * left));
    }

    private int Along(int x, int y, bool sideways)
    {
        var (from, size) = sideways ? (y - Bounds.Top, Bounds.Bottom - Bounds.Top) : (x - Bounds.Left, Bounds.Right - Bounds.Left);
        return (int)Math.Clamp((long)from * 65535 / Math.Max(1, size - 1), 0, 65535);
    }

    /// <summary>The point just inside an edge.</summary>
    public (int X, int Y) At(Edge edge, int along)
    {
        var b = Bounds;
        int px = b.Left + (int)((long)along * (b.Right - b.Left - 1) / 65535), py = b.Top + (int)((long)along * (b.Bottom - b.Top - 1) / 65535);
        var row = screens.Where(s => py >= s.Top && py < s.Bottom).ToList();
        var column = screens.Where(s => px >= s.Left && px < s.Right).ToList();
        return edge switch
        {
            Edge.Left => Nearest(row.Count > 0 ? row.Min(s => s.Left) : b.Left, py),
            Edge.Right => Nearest(row.Count > 0 ? row.Max(s => s.Right) - 1 : b.Right - 1, py),
            Edge.Top => Nearest(px, column.Count > 0 ? column.Min(s => s.Top) : b.Top),
            _ => Nearest(px, column.Count > 0 ? column.Max(s => s.Bottom) - 1 : b.Bottom - 1),
        };
    }

    public (int X, int Y) Nearest(int x, int y) =>
        screens.Select(s => (X: Math.Clamp(x, s.Left, s.Right - 1), Y: Math.Clamp(y, s.Top, s.Bottom - 1)))
            .MinBy(p => Math.Pow(p.X - x, 2) + Math.Pow(p.Y - y, 2));

    /// <summary>Close to the end of that edge, where nothing goes on.</summary>
    public bool InCorner(int x, int y, Edge way)
    {
        foreach (var s in screens)
        {
            if (!s.Has(x, y)) continue;
            int r = Corner * s.Scale / 100;
            return way is Edge.Left or Edge.Right
                ? y < s.Top + r && !Any(x, s.Top - 1) || y >= s.Bottom - r && !Any(x, s.Bottom)
                : x < s.Left + r && !Any(s.Left - 1, y) || x >= s.Right - r && !Any(s.Right, y);
        }
        return false;
    }

    private const int Corner = 32; // as high as a close button
    private bool Any(int x, int y) { foreach (var s in screens) if (s.Has(x, y)) return true; return false; }

    /// <summary>The <see cref="Borders"/> without the corners.</summary>
    public IEnumerable<(int X1, int Y1, int X2, int Y2)> Gates(Edge way)
    {
        var (ix, iy) = way switch { Edge.Right => (-1, 0), Edge.Bottom => (0, -1), _ => (0, 0) }; // from the line to the last pixel inside
        var (sx, sy) = way is Edge.Left or Edge.Right ? (0, 1) : (1, 0);
        foreach (var (x1, y1, x2, y2) in Borders(way))
        {
            int length = Math.Max(x2 - x1, y2 - y1), from = 0, to = length;
            while (from <= to && InCorner(x1 + ix + sx * from, y1 + iy + sy * from, way)) from++;
            while (to >= from && InCorner(x1 + ix + sx * to, y1 + iy + sy * to, way)) to--;
            if (to >= from) yield return (x1 + sx * from, y1 + sy * from, x1 + sx * to, y1 + sy * to);
        }
    }

    /// <summary>The parts of an outer edge that lead nowhere else, as lines from (x1, y1) to (x2, y2). Right and bottom are the first pixels outside.</summary>
    public IEnumerable<(int X1, int Y1, int X2, int Y2)> Borders(Edge way)
    {
        bool sideways = way is Edge.Left or Edge.Right;
        foreach (var s in screens)
        {
            int at = way switch { Edge.Left => s.Left, Edge.Right => s.Right, Edge.Top => s.Top, _ => s.Bottom };
            var (from, to) = sideways ? (s.Top, s.Bottom) : (s.Left, s.Right);
            var blocked = screens.Where(o => way switch { Edge.Left => o.Left < s.Left, Edge.Right => o.Right > s.Right, Edge.Top => o.Top < s.Top, _ => o.Bottom > s.Bottom })
                .Select(o => sideways ? (From: o.Top, To: o.Bottom) : (From: o.Left, To: o.Right)).OrderBy(o => o.From);
            foreach (var b in blocked.Append((From: to, To: to)))
            {
                if (Math.Min(b.From, to) > from) yield return sideways ? (at, from, at, Math.Min(b.From, to) - 1) : (from, at, Math.Min(b.From, to) - 1, at);
                from = Math.Max(from, b.To);
                if (from >= to) break;
            }
        }
    }
}
