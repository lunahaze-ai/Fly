namespace Fly;

/// <summary>Right and bottom are the first pixels outside.</summary>
internal readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom)
{
    public bool Has(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
}

/// <summary>Where the pointer can go on one computer, and where it leaves for the other one.</summary>
internal sealed class ScreenMap(IReadOnlyList<ScreenRect> screens)
{
    public ScreenRect Bounds { get; } = new(screens.Min(s => s.Left), screens.Min(s => s.Top), screens.Max(s => s.Right), screens.Max(s => s.Bottom));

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
        return (cx, cy, outside ? Along(x, y, sideways) : null);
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

    private (int, int) Nearest(int x, int y) =>
        screens.Select(s => (X: Math.Clamp(x, s.Left, s.Right - 1), Y: Math.Clamp(y, s.Top, s.Bottom - 1)))
            .MinBy(p => Math.Pow(p.X - x, 2) + Math.Pow(p.Y - y, 2));
}
