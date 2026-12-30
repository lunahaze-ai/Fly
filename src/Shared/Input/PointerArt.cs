namespace Fly;

/// <summary>How the mouse pointer looks on this computer.</summary>
internal enum PointerStyle
{
    /// <summary>The pointer that the system has.</summary>
    Standard,
    /// <summary>Black, with a fine white rim.</summary>
    Onyx,
    /// <summary>White and full, with a soft shadow.</summary>
    Pearl,
    /// <summary>Clear, with a bright edge. What is below shines through.</summary>
    Glass,
    /// <summary>Amber, coral and magenta, the colours of Fly.</summary>
    Ember,
    /// <summary>A ring around a point, without an arrow.</summary>
    Halo,
    /// <summary>One fine line in wine red, with a breath of frost inside.</summary>
    Contour,
    /// <summary>Folded paper in petrol: one side in the light, one in the shade.</summary>
    Fold,
    /// <summary>An open arrow in cobalt: two strokes that meet.</summary>
    Vertex,
    /// <summary>A drop of liquid champagne gold.</summary>
    Aurum,
    /// <summary>Deep plum, with light on its edge alone.</summary>
    Eclipse,
}

/// <summary>What the pointer says. A style draws all of them, so that nothing changes its look on the way.</summary>
internal enum PointerShape { Arrow, Hand, Text, Cross, Up, Across, Upright, Falling, Rising, Everywhere, Forbidden, Help, Wait, Working }

/// <summary>Draws the pointers, in any size. All measures are for a square of 32.</summary>
internal static class PointerArt
{
    /// <summary>Of <see cref="PointerShape.Wait"/> and <see cref="PointerShape.Working"/>, for one turn.</summary>
    public const int Frames = 24;
    public static bool Turns(PointerShape s) => s is PointerShape.Wait or PointerShape.Working;

    private readonly record struct Point(double X, double Y);
    /// <summary>Two forms: the pointer itself, and a paler one below it. Distances to their edges, negative inside.</summary>
    /// <param name="Side">Which side of the fold: negative is in the light.</param>
    private readonly record struct Form(double Main, double Pale = 99, double Detail = 99, double Side = 0);

    /// <summary>The place that clicks.</summary>
    public static (double X, double Y) Hot(PointerStyle style, PointerShape shape) => shape switch
    {
        PointerShape.Arrow or PointerShape.Help or PointerShape.Working when style != PointerStyle.Halo => style switch
        {
            PointerStyle.Pearl => (5.4, 4.8), PointerStyle.Glass => (5.6, 4.2), PointerStyle.Contour => (5.6, 4.6), PointerStyle.Vertex => (5.4, 4.6), PointerStyle.Aurum => (5.4, 4), PointerStyle.Eclipse => (5.4, 4), _ => (4.8, 3.8),
        },
        PointerShape.Hand when style != PointerStyle.Halo => (13, 4.5),
        PointerShape.Up => (16, 4),
        _ => (16, 16),
    };

    /// <summary>Pixels as 0xAARRGGBB, with the colours already multiplied by A.</summary>
    /// <param name="turn">For those that turn: 0 to 1.</param>
    public static uint[] Draw(PointerStyle style, PointerShape shape, int side, double turn = 0)
    {
        var to = new uint[side * side];
        double unit = side / 32.0;
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
            {
                double px = (x + 0.5) / unit, py = (y + 0.5) / unit;
                var form = Outline(style, shape, px, py, turn);
                var below = Outline(style, shape, px, py - 1.3, turn); // the shadow falls a little down
                double nx = 0, ny = 0; // where the edge is: the direction that the surface leans to
                if (style >= PointerStyle.Aurum && form.Main < 4)
                {
                    const double E = 0.35; // wide enough to round the ridges off
                    nx = (Outline(style, shape, px + E, py, turn).Main - Outline(style, shape, px - E, py, turn).Main) / (2 * E);
                    ny = (Outline(style, shape, px, py + E, turn).Main - Outline(style, shape, px, py - E, turn).Main) / (2 * E);
                }
                to[y * side + x] = Paint(style, form, Math.Min(below.Main, below.Pale), px, py, nx, ny, unit).Pixel();
            }
        return to;
    }

    // ---- forms ----

    // All lean like the arrow that everybody knows, with an upright left side. More than that is uncomfortable to aim with.
    private static readonly Point[] Slim = [new(6, 5.4), new(6, 21.2), new(10.3, 17.3), new(16.9, 16.7)];
    private static readonly Point[] Full = [new(7, 6.8), new(8.4, 21), new(12.4, 18), new(18.2, 15.2)];
    private static readonly Point[] Clear = [new(6.5, 5.4), new(6.5, 22.4), new(10.9, 16), new(18.3, 17.2)];
    private static readonly Point[] Swift = [new(5.9, 4.8), new(6.2, 22.8), new(11, 17.8), new(17.9, 18.2)];
    private static readonly Point[] Fine = [new(6.2, 5.6), new(6.2, 22.2), new(10.6, 17.2), new(17.6, 17)];
    private static readonly Point[] Paper = [new(5.6, 4.4), new(5.6, 23.4), new(10.6, 16.6), new(19, 17.8)];
    private static readonly Point[] Night = [new(6.4, 5.6), new(6.4, 22.4), new(10.2, 14.6), new(18.2, 17.4)];
    private static readonly Point[] Ahead = [new(16, 6), new(9.6, 22), new(16, 18.4), new(22.4, 22)];
    private static readonly Point[] Head = [new(16, 5.4), new(12.6, 9.4), new(19.4, 9.4)];

    private static double Arrow(PointerStyle style, double x, double y) => style switch
    {
        PointerStyle.Pearl => Polygon(Full, x, y) - 2.2,
        PointerStyle.Glass => Polygon(Clear, x, y) - 1.7,
        PointerStyle.Ember => Polygon(Swift, x, y) - 1,
        PointerStyle.Contour => Polygon(Fine, x, y) - 1.3,
        PointerStyle.Fold => Polygon(Paper, x, y) - 0.5,
        PointerStyle.Vertex => Math.Min(Line(x, y, 6.3, 5.7, 6.3, 20.5), Line(x, y, 6.3, 5.7, 16.8, 16.2)) - 1.5,
        PointerStyle.Aurum => Drop(x, y),
        PointerStyle.Eclipse => Polygon(Night, x, y) - 1.4,
        _ => Polygon(Slim, x, y) - 1.2,
    };

    private static Form Outline(PointerStyle style, PointerShape shape, double x, double y, double turn)
    {
        bool halo = style == PointerStyle.Halo;
        double dx = x - 16, dy = y - 16, far = Math.Sqrt(dx * dx + dy * dy), dot = far - 1.7;
        const double Slope = 0.70710678;
        switch (shape)
        {
            case PointerShape.Arrow: return halo ? new(Math.Min(dot, Math.Abs(far - 8) - 0.75), far - 8) : new(Arrow(style, x, y), Side: Lee(x, y));
            case PointerShape.Hand: return halo ? new(Math.Min(far - 3, Math.Abs(far - 10) - 0.9), far - 10) : Hand(x, y);
            case PointerShape.Text:
                double ty = Math.Abs(dy), tx = Math.Abs(dx);
                return new(Math.Min(Line(tx, ty, 0, 0, 0, 8), Line(tx, ty, 0, 8, 2.7, 9.4)) - 0.8, Side: 1);
            case PointerShape.Cross:
                double cx = Math.Abs(dx), cy = Math.Abs(dy);
                return halo ? new(Math.Min(far - 1.3, Math.Min(Line(cx, cy, 5, 0, 10, 0), Line(cx, cy, 0, 5, 0, 10)) - 0.75)) : new(Math.Min(Line(cx, cy, 0, 0, 9.5, 0), Line(cx, cy, 0, 0, 0, 9.5)) - 0.8, Side: 1);
            case PointerShape.Up when style == PointerStyle.Vertex: return new(Math.Min(Line(Math.Abs(dx), y, 0, 6, 6, 12), Line(x, y, 16, 6, 16, 24)) - 1.2);
            case PointerShape.Up: return new(Polygon(Ahead, x, y) - 1.2, Side: dx);
            case PointerShape.Across: return Stretch(dy, dx);
            case PointerShape.Upright: return Stretch(dx, dy);
            case PointerShape.Falling: return Stretch((dx - dy) * Slope, (dx + dy) * Slope);
            case PointerShape.Rising: return Stretch((dx + dy) * Slope, (dx - dy) * Slope);
            case PointerShape.Everywhere: return Stretch(dx, dy) is var u && Stretch(dy, dx) is var v && u.Main < v.Main ? u : v;
            case PointerShape.Forbidden:
                double off = Math.Abs((dx - dy) * Slope), way = Math.Abs((dx + dy) * Slope);
                return new(Math.Min(Math.Abs(far - 8) - 1.25, Math.Max(off - 1.25, way - 8)), Side: 1);
            case PointerShape.Help:
                if (halo) return new(Math.Min(Math.Abs(far - 10) - 0.75, Question(x, y, 16, 14.2)), far - 10);
                return new(Math.Min(Arrow(style, x, y), Question(x, y, 24.6, 20.4)), Side: x > 19.5 ? 1 : Lee(x, y));
            case PointerShape.Wait: return new(Arc(dx, dy, 8, turn) - 1.3, Math.Abs(far - 8) - 1.3, Side: 1);
            default:
                if (halo) return new(Math.Min(dot, Arc(dx, dy, 8, turn) - 0.95), Math.Abs(far - 8) - 0.95);
                double wx = x - 24, wy = y - 23.5, w = Math.Sqrt(wx * wx + wy * wy);
                return new(Math.Min(Arrow(style, x, y), Arc(wx, wy, 4, turn) - 1), Math.Abs(w - 4) - 1, Side: w < 6 ? 1 : Lee(x, y));
        }

        Form Stretch(double across, double along)
        {
            along = 16 - Math.Abs(along); across += 16;
            if (style == PointerStyle.Vertex) return new(Math.Min(far - 1.6, Line(Math.Abs(across - 16), along, 0, 5.8, 3.8, 9.6) - 1.2));
            return halo ? new(Math.Min(dot, Polygon(Head, across, along) - 1)) : new(Math.Min(Polygon(Head, across, along) - 1, Line(across, along, 16, 9, 16, 16) - 0.9), Side: across - 16);
        }
    }

    /// <summary>The side of the line from the tip to the notch of <see cref="Paper"/>.</summary>
    private static double Lee(double x, double y) => (x - 5.6) * 0.925 - (y - 4.4) * 0.379;

    /// <summary>Round below, and with straight sides up to its tip.</summary>
    private static double Drop(double x, double y)
    {
        const double Big = 5.5, Tip = 0.9, Long = 12.6, B = (Big - Tip) / Long;
        double a = Math.Sqrt(1 - B * B), ux = -0.3746, uy = -0.9272, dx = x - 10.7, dy = y - 16.8; // u: from the round end to the tip
        double along = dx * ux + dy * uy, across = Math.Abs(dx * uy - dy * ux), k = along * a - across * B;
        return k < 0 ? Far(across, along) - Big : k > a * Long ? Far(across, along - Long) - Tip : across * a + along * B - Big;
    }

    private static Form Hand(double x, double y)
    {
        double fingers = Math.Min(Math.Min(Line(x, y, 13, 6.4, 13, 18) - 1.85, Line(x, y, 16.6, 13.4, 16.6, 19) - 1.85), Math.Min(Line(x, y, 20.1, 14, 20.1, 19) - 1.8, Line(x, y, 23.3, 15.3, 23.3, 20) - 1.6));
        double a = Math.Abs(x - 18) - 2.6, b = Math.Abs(y - 21) - 1.4, p = Math.Max(a, 0), q = Math.Max(b, 0);
        double palm = Math.Sqrt(p * p + q * q) + Math.Min(Math.Max(a, b), 0) - 4.3, thumb = Line(x, y, 8.6, 17.4, 13.6, 22.4) - 1.8;
        double folds = Math.Min(Line(x, y, 14.8, 13.8, 14.8, 17.4), Math.Min(Line(x, y, 18.35, 14.2, 18.35, 17.4), Line(x, y, 21.8, 15.2, 21.8, 17.4))) - 0.3;
        return new(Soft(Soft(fingers, palm), thumb), Detail: folds, Side: -1);
        static double Soft(double a, double b) { double h = Math.Max(1.2 - Math.Abs(a - b), 0) / 1.2; return Math.Min(a, b) - h * h * 0.3; }
    }

    private static double Question(double x, double y, double cx, double cy)
    {
        double dx = x - cx, dy = y - cy, angle = Math.Atan2(dy, dx), ring; // open at the lower left
        ring = angle is > 1.57 or < -3.0 ? Math.Min(Far(dx + 2.7, dy + 0.4), Far(dx, dy - 2.7)) : Math.Abs(Far(dx, dy) - 2.7);
        return Math.Min(Math.Min(ring, Line(dx, dy, 0, 2.7, 0, 3.8)) - 0.85, Far(dx, dy - 6.7) - 1.05);
    }

    /// <summary>A third of a circle, that turns.</summary>
    private static double Arc(double dx, double dy, double radius, double turn)
    {
        double angle = Math.Atan2(dx, -dy) - 2 * Math.PI * turn;
        angle -= 2 * Math.PI * Math.Round(angle / (2 * Math.PI));
        if (Math.Abs(angle) < 1.05) return Math.Abs(Far(dx, dy) - radius);
        double end = 2 * Math.PI * turn + Math.Sign(angle) * 1.05;
        return Far(dx - radius * Math.Sin(end), dy + radius * Math.Cos(end));
    }

    private static double Far(double x, double y) => Math.Sqrt(x * x + y * y);

    private static double Line(double x, double y, double ax, double ay, double bx, double by)
    {
        double wx = bx - ax, wy = by - ay, k = Math.Clamp(((x - ax) * wx + (y - ay) * wy) / (wx * wx + wy * wy), 0, 1);
        return Far(x - ax - k * wx, y - ay - k * wy);
    }

    private static double Polygon(Point[] p, double x, double y)
    {
        double near = 1e9;
        bool inside = false;
        for (int i = 0, j = p.Length - 1; i < p.Length; j = i++)
        {
            near = Math.Min(near, Line(x, y, p[i].X, p[i].Y, p[j].X, p[j].Y));
            if (p[i].Y > y != p[j].Y > y && x < (p[j].X - p[i].X) * (y - p[i].Y) / (p[j].Y - p[i].Y) + p[i].X) inside = !inside;
        }
        return inside ? -near : near;
    }

    // ---- materials ----

    private readonly record struct Paint4(double A, double R, double G, double B)
    {
        public static Paint4 Of(int c, double a) => new(a, (c >> 16 & 255) * a, (c >> 8 & 255) * a, (c & 255) * a);
        public Paint4 Over(Paint4 u) => new(A + u.A * (1 - A), R + u.R * (1 - A), G + u.G * (1 - A), B + u.B * (1 - A));
        public uint Pixel() => (uint)(A * 255 + 0.5) << 24 | (uint)(R + 0.5) << 16 | (uint)(G + 0.5) << 8 | (uint)(B + 0.5);
    }

    private static Paint4 Paint(PointerStyle style, Form f, double below, double x, double y, double nx, double ny, double unit)
    {
        double In(double off) => Math.Clamp(0.5 - off * unit, 0, 1); // how much of the pixel is inside
        double Shade(double soft) { double k = Math.Clamp((soft - below) / (2 * soft), 0, 1); return k * k * (3 - 2 * k); }
        static double Smooth(double k) { k = Math.Clamp(k, 0, 1); return k * k * (3 - 2 * k); }
        double down = Math.Clamp((y - 4) / 20, 0, 1), slant = Math.Clamp((x + y - 9) / 28, 0, 1), d = f.Main;
        double fold = In(f.Detail) * In(d + 0.4);
        switch (style)
        {
            case PointerStyle.Onyx:
            {
                var ink = Paint4.Of(Mix(0x3A3A40, 0x08080A, down), In(d));
                var gloss = Paint4.Of(0xFFFFFF, 0.14 * In(d + 0.35) * (1 - In(d + 1.1)) * (1 - down));
                return Paint4.Of(0xFFFFFF, 0.85 * fold).Over(gloss).Over(ink).Over(Paint4.Of(0xFFFFFF, In(d - 1.05))).Over(Track(0xFFFFFF, 0.55)).Over(Paint4.Of(0, 0.34 * Shade(2.6)));
            }
            case PointerStyle.Pearl:
            {
                var body = Paint4.Of(Mix(0xFFFFFF, 0xDDE1EA, slant), In(d));
                return Paint4.Of(0x6B7280, 0.8 * fold).Over(body).Over(Paint4.Of(0x1F2937, 0.68 * In(d - 0.6))).Over(Track(0xFFFFFF, 0.4)).Over(Paint4.Of(0x0B1220, 0.42 * Shade(3.2)));
            }
            case PointerStyle.Glass:
            {
                double edge = In(d) * (1 - In(d + 0.95)), sheen = Math.Exp(-Math.Pow((x - y * 0.55 - 5.5) / 1.6, 2));
                var body = Paint4.Of(Mix(0xF4FAFF, 0x7FB2F0, slant), In(d) * (0.46 - 0.12 * slant + 0.22 * sheen));
                double hollow = 1 - In(d + 0.4); // no shadow inside, or the glass would look dirty
                return Paint4.Of(0xFFFFFF, Math.Max(edge * (0.98 - 0.15 * slant), 0.5 * fold)).Over(body).Over(Paint4.Of(0x12233F, 0.78 * In(d - 0.65) * (1 - In(d)))).Over(Track(0xFFFFFF, 0.3)).Over(Paint4.Of(0x0B1B33, 0.34 * Shade(2.8) * hollow));
            }
            case PointerStyle.Ember:
            {
                int colour = slant < 0.45 ? Mix(0xFFB340, 0xFF5A3C, slant / 0.45) : Mix(0xFF5A3C, 0xC4186F, (slant - 0.45) / 0.55);
                return Paint4.Of(0xFFFFFF, 0.9 * fold).Over(Paint4.Of(colour, In(d))).Over(Paint4.Of(0xFFFFFF, In(d - 1.05))).Over(Track(0xFFFFFF, 0.55)).Over(Paint4.Of(0x3A0A24, 0.4 * Shade(2.8)));
            }
            case PointerStyle.Contour:
            {
                double line = Math.Max(In(d) * (1 - In(d + 1.15)), 0.8 * In(f.Detail - 0.1) * In(d + 0.4));
                return Paint4.Of(Mix(0x9C2348, 0x6B1230, down), line).Over(Paint4.Of(0xFFFFFF, 0.95 * In(d - 0.9) * (1 - In(d)))).Over(Paint4.Of(0xFFE9EE, 0.78 * In(d + 0.6))).Over(Track(0xFFFFFF, 0.5)).Over(Paint4.Of(0x2A0713, 0.34 * Shade(2.4) * (1 - In(d + 0.4))));
            }
            case PointerStyle.Fold:
            {
                double lee = Math.Clamp(0.5 + f.Side * unit, 0, 1);
                var body = Paint4.Of(Mix(Mix(0xD9F3F0, 0x8FD0CB, down), Mix(0x1F7F80, 0x07403F, slant), lee), In(d));
                return Paint4.Of(0x07403F, 0.85 * fold).Over(body).Over(Paint4.Of(0x063433, 0.9 * In(d - 0.6))).Over(Paint4.Of(0xFFFFFF, 0.95 * In(d - 1.25))).Over(Track(0xFFFFFF, 0.5)).Over(Paint4.Of(0, 0.36 * Shade(2.8)));
            }
            case PointerStyle.Vertex:
                return Paint4.Of(0xFFFFFF, 0.9 * fold).Over(Paint4.Of(Mix(0x3D6BFF, 0x1B3FCB, down), In(d))).Over(Paint4.Of(0xFFFFFF, In(d - 0.95))).Over(Track(0xFFFFFF, 0.5)).Over(Paint4.Of(0x0A1645, 0.4 * Shade(2.8)));
            case PointerStyle.Aurum:
            {
                double tone;
                if (d == Drop(x, y)) // a round mirror sees the sky, the horizon and the ground
                {
                    double bend = Math.Clamp(1 + d / 4.6, 0, 1), up = -(ny * 0.95 + nx * 0.25) * bend;
                    tone = up > 0.05 ? 0.86 + 0.14 * Math.Min(1, up * 2) : up > -0.42 ? 0.86 - 0.8 * Smooth((0.05 - up) / 0.36) : 0.06 + 0.86 * Smooth((-0.42 - up) / 0.42);
                }
                else tone = 0.96 - 0.3 * down - 0.22 * (nx * 0.5 + ny * 0.85) * Math.Clamp(1 + d / 1.3, 0, 1); // small shapes would only flicker with it
                tone = Math.Clamp(tone, 0, 1);
                int gold = tone < 0.6 ? Mix(0x47330F, 0xCDA24A, tone / 0.6) : Mix(0xCDA24A, 0xFFF9E3, (tone - 0.6) / 0.4);
                return Paint4.Of(0x47330F, 0.8 * fold).Over(Paint4.Of(gold, In(d))).Over(Paint4.Of(0x38280B, 0.88 * In(d - 0.6))).Over(Track(0xFFFFFF, 0.5)).Over(Paint4.Of(0, 0.4 * Shade(3)));
            }
            case PointerStyle.Eclipse:
            {
                double facing = Math.Clamp(0.5 - 0.5 * (nx * 0.57 + ny * 0.82), 0, 1), lit = 0.55 + 0.45 * facing * facing;
                double line = f.Side == 1 ? In(d + 0.1) : In(d) * (1 - In(d + 0.45 + 0.45 * facing)) /* thin shapes are all light */, glow = Math.Exp(-Math.Max(d - 0.7, 0) / 1.6) * (1 - In(d - 0.7)) * Smooth((3.8 - d) / 2.6) * Smooth(Math.Min(Math.Min(x, y), 32 - Math.Max(x, y)) / 2); // ends before the picture does
                return Paint4.Of(0xE9DBFF, Math.Max(line * lit, 0.75 * fold)).Over(Paint4.Of(Mix(0x46215F, 0x1C0B2B, down), In(d - 0.75))).Over(Paint4.Of(0xC9A6FF, 0.75 * glow * lit)).Over(Track(0xFFFFFF, 0.4)).Over(Paint4.Of(0, 0.42 * Shade(3)));
            }
            default:
            {
                double within = In(f.Pale); // the disc is grey, which shows on white and on black, so the ring needs no line on its inner side
                return Paint4.Of(0xFFFFFF, In(d)).Over(Paint4.Of(0x0F172A, (0.75 - 0.5 * within) * In(d - 0.7))).Over(Paint4.Of(0x6B7686, 0.42 * within)).Over(Paint4.Of(0x0B1220, 0.22 * Shade(2.4) * (1 - In(f.Pale))));
            }
        }

        Paint4 Track(int colour, double a) => f.Pale > 50 ? default : Paint4.Of(colour, a * In(f.Pale)).Over(Paint4.Of(0x1F2937, 0.3 * In(f.Pale - 0.6)));
    }

    private static int Mix(int a, int b, double k)
    {
        int Part(int s) => (int)((a >> s & 255) * (1 - k) + (b >> s & 255) * k + 0.5) << s;
        return Part(16) | Part(8) | Part(0);
    }
}
