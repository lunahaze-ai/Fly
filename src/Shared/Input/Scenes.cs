namespace Fly;

/// <summary>The arrivals that aren't rings. They play with the neighbours of the accent colour too.</summary>
internal readonly partial struct Ripple
{
    /// <summary>A light with its colour, each 0 to 1. The colours are already multiplied by A.</summary>
    private readonly record struct Light(double A, double R, double G, double B)
    {
        public static Light Of(int colour, double a) => new(a, (colour >> 16 & 255) / 255.0 * a, (colour >> 8 & 255) / 255.0 * a, (colour & 255) / 255.0 * a);
        public Light Over(Light under) => new(A + under.A * (1 - A), R + under.R * (1 - A), G + under.G * (1 - A), B + under.B * (1 - A));
        public uint Pixel(double seen) => Byte(A * 255 * seen) << 24 | Byte(R * 255 * seen) << 16 | Byte(G * 255 * seen) << 8 | Byte(B * 255 * seen);
    }

    /// <summary>One point of <see cref="Effect.Stardust"/>.</summary>
    private readonly record struct Spot(double X, double Y, double Size, double Shine, int Colour);
    /// <summary>One thread of <see cref="Effect.Silk"/> in one column of pixels.</summary>
    /// <param name="Across">How much nearer the thread is than it looks from straight above, because it is steep.</param>
    private readonly record struct Strand(double Y, double Across, double Shine);

    private const int White = 0xFFFFFF, Stars = 16;

    private void Scene(double t, double scale, Span<uint> to)
    {
        int side = Side(scale), warm = Turned(42), cool = Turned(-42), plain = strong ? colour : White;
        double middle = (side - 1) / 2.0, unit = scale * _wide; // the shapes grow with the size, the lines only a little
        double at = calm ? 0.4 : t, open = Glide(Math.Min(1, at * 1.3)), half = (strong ? 1.5 : 0.65) * _thick;
        double seen = _effect switch
        {
            Effect.Glass => Fade(t, 0.14, 0.6),
            Effect.Silk => Fade(t, 0.2, 0.55),
            Effect.Focus => Fade(t, 0.14, 0.6),
            _ => calm ? Fade(t, 0.15, 0.5) : 1 - Smooth((t - 0.85) / 0.15), // each part has its own
        };

        Span<Spot> spots = stackalloc Spot[_effect == Effect.Stardust ? Stars : 0];
        for (int n = 0; n < spots.Length; n++)
        {
            double angle = n * 2.39996, far = 7 + 24 * Math.Sqrt((n + 0.5) / Stars), late = 0.22 * (n * 7 % Stars) / Stars, u = Math.Clamp((at - late) / 0.78, 0, 1);
            double shine = calm ? 0.55 + 0.45 * (n * 5 % 7) / 6.0 : Smooth(u / 0.14) * (1 - Smooth((u - 0.35) / 0.65)) * (0.8 + 0.2 * Math.Sin(18 * u + n));
            double way = far * (0.35 + 0.65 * Glide(u));
            spots[n] = new(way * Math.Cos(angle + 0.25 * u), way * Math.Sin(angle + 0.25 * u), n % 4 == 0 ? 1.5 : n % 4 == 2 ? 1 : 0.7, shine, n % 3 == 0 ? colour : n % 3 == 1 ? warm : cool);
        }

        Span<Strand> strands = stackalloc Strand[_effect == Effect.Silk ? 3 * side : 0];
        for (int n = 0; n < strands.Length; n++)
        {
            double x = (n / 3 - middle) / unit, end = x / 32, room = Math.Max(0, 1 - end * end);
            double wave = x / 9.5 + n % 3 * 1.05 - 7 * at, height = 13 * room * room * (0.45 + 0.55 * Math.Sin(Math.PI * Math.Min(1, 0.15 + at))) * (1 - 0.22 * (n % 3));
            double steep = height / 9.5 * Math.Cos(wave);
            strands[n] = new(height * Math.Sin(wave), 1 / Math.Sqrt(1 + steep * steep), Smooth(room * 2.2));
        }

        for (int y = 0, i = 0; y < side; y++)
            for (int x = 0; x < side; x++, i++)
            {
                double dx = (x - middle) / unit, dy = (y - middle) / unit, d = dx * dx + dy * dy;
                if (d > 36 * 36) { to[i] = 0; continue; }
                Light light = _effect switch
                {
                    Effect.Glass => Pane(dx, dy, at, open, half / _wide, unit, plain),
                    Effect.Silk => Threads(dy, strands.Slice(3 * x, 3), half / _wide, unit, plain, warm, cool),
                    Effect.Mosaic => Tiles(dx, dy, t, unit, plain, warm, cool),
                    Effect.Stardust => Sky(dx, dy, spots, unit, plain),
                    _ => Corners(dx, dy, open, half * 1.35 / _wide, unit, plain),
                };
                to[i] = light.A <= 0 ? 0 : light.Pixel(seen);
            }
    }

    private Light Pane(double x, double y, double at, double open, double half, double unit, int plain)
    {
        double size = 14 + 4 * open, off = Box(x, y, size, 7);
        if (off > 8) return default;
        double rim = Math.Clamp((half - Math.Abs(off + half)) * unit + 0.5, 0, 1);
        if (strong) return Light.Of(plain, rim);
        double inside = Math.Clamp(0.5 - off * unit, 0, 1), shade = off > 0 ? 0.42 * Math.Exp(-off * off / 9) : 0.42;
        double lit = 0.5 + 0.5 * Math.Clamp((-x - y) / (1.6 * size), -1, 1); // the light comes from the upper left
        double sheen = (x + 0.55 * y - (calm ? -4 : -28 + 60 * Smooth(at / 0.65))) / 5;
        double gleam = inside * (0.06 + 0.16 * lit + 0.55 * Math.Exp(-sheen * sheen));
        return Light.Of(White, rim * (0.45 + 0.5 * lit)).Over(Light.Of(White, gleam)).Over(Light.Of(colour, shade));
    }

    private Light Threads(double y, ReadOnlySpan<Strand> strands, double half, double unit, int plain, int warm, int cool)
    {
        Light light = default;
        for (int n = 0; n < 3; n++)
        {
            var (at, across, shine) = strands[n];
            double off = Math.Abs(y - at) * across, soft = off / 2.6;
            if (soft > 3 || shine == 0) continue;
            double line = Math.Clamp((half - off) * unit + 0.5, 0, 1) * shine;
            var veil = strong ? default : Light.Of(n == 0 ? colour : n == 1 ? warm : cool, 0.6 * Math.Exp(-soft * soft) * shine);
            light = Light.Of(plain, line * (strong ? 1 : 0.9)).Over(veil).Over(light);
        }
        return light;
    }

    private Light Tiles(double x, double y, double t, double unit, int plain, int warm, int cool)
    {
        const double Step = 7.5;
        double column = Math.Round(x / Step), row = Math.Round(y / Step), way = Math.Abs(column) + Math.Abs(row);
        if (way > 4) return default;
        double u = (t - 0.07 * way) / 0.6, shine = calm ? 1 - 0.16 * way : u is <= 0 or >= 1 ? 0 : Smooth(u / 0.18) * (1 - Smooth((u - 0.3) / 0.7)) * (1 - 0.08 * way);
        if (shine <= 0) return default;
        double size = 2.7 * (0.35 + 0.65 * shine), off = Box(x - column * Step, y - row * Step, size, size * 0.45);
        double tile = Math.Clamp(0.5 - off * unit, 0, 1);
        if (strong) return Light.Of(plain, tile);
        double mix = Math.Clamp((column - row) / 8 + 0.5, 0, 1);
        var tint = Mix(Light.Of(cool, 1), Math.Max(0, 1 - 2 * mix), Light.Of(colour, 1), 1 - Math.Abs(2 * mix - 1), Light.Of(warm, 1), Math.Max(0, 2 * mix - 1));
        double a = shine * Math.Max(tile * 0.95, off > 0 ? 0.35 * Math.Exp(-off * off / 1.2) * Smooth((Step / 2 - Math.Max(Math.Abs(x - column * Step), Math.Abs(y - row * Step))) / 1.2) : 0);
        return Light.Of(White, tile * 0.55 * shine).Over(new(a, tint.R * a, tint.G * a, tint.B * a));
    }

    private Light Sky(double x, double y, ReadOnlySpan<Spot> spots, double unit, int plain)
    {
        Light light = default;
        foreach (var s in spots)
        {
            double dx = Math.Abs(x - s.X), dy = Math.Abs(y - s.Y), reach = 5 * s.Size;
            if (s.Shine <= 0 || dx > reach || dy > reach) continue;
            double d = Math.Sqrt(dx * dx + dy * dy), core = Math.Clamp((s.Size * (strong ? 1.3 : 0.85) - d) * unit + 0.5, 0, 1);
            if (strong) { light = Light.Of(plain, core * (s.Shine > 0.3 ? 1 : 0)).Over(light); continue; }
            double edge = 1 - Smooth(d / reach), rays = s.Size < 1.2 ? 0 : 0.8 * Math.Exp(-6 * Math.Min(dx, dy) / s.Size) * edge * edge;
            light = Light.Of(White, Math.Max(core, rays) * s.Shine).Over(Light.Of(s.Colour, 0.95 * edge * edge * s.Shine)).Over(light);
        }
        return light;
    }

    private Light Corners(double x, double y, double open, double half, double unit, int plain)
    {
        const double Round = 6, Leg = 5;
        double size = 26 - 10 * open, ax = Math.Abs(x), ay = Math.Abs(y), ends = size - Round - Leg;
        double off = ax < ends ? Far(ax - ends, ay - size) : ay < ends ? Far(ax - size, ay - ends) : Math.Abs(Box(x, y, size, Round));
        if (off > 8.4) return default;
        double line = Math.Clamp((half - off) * unit + 0.5, 0, 1), soft = off / 2.8;
        return Light.Of(plain, line * (strong ? 1 : 0.95)).Over(strong || soft > 3 ? default : Light.Of(colour, 0.6 * Math.Exp(-soft * soft)));
        static double Far(double a, double b) => Math.Sqrt(a * a + b * b);
    }

    /// <summary>How far outside a square with round corners.</summary>
    private static double Box(double x, double y, double size, double round)
    {
        double a = Math.Abs(x) - size + round, b = Math.Abs(y) - size + round, p = Math.Max(a, 0), q = Math.Max(b, 0);
        return Math.Sqrt(p * p + q * q) + Math.Min(Math.Max(a, b), 0) - round;
    }

    private static Light Mix(Light a, double x, Light b, double y, Light c, double z) => new(1, a.R * x + b.R * y + c.R * z, a.G * x + b.G * y + c.G * z, a.B * x + b.B * y + c.B * z);

    /// <summary>The accent colour, turned on the colour wheel by so many degrees.</summary>
    private int Turned(double degrees)
    {
        double r = colour >> 16 & 255, g = colour >> 8 & 255, b = colour & 255, most = Math.Max(r, Math.Max(g, b)), span = most - Math.Min(r, Math.Min(g, b));
        if (span == 0) return colour;
        double hue = (most == r ? (g - b) / span : most == g ? 2 + (b - r) / span : 4 + (r - g) / span) + degrees / 60 + 12, light = Math.Min(255, most * 1.08);
        double Part(double n) { double k = (n + hue) % 6; return light - light * span / most * Math.Clamp(Math.Min(k, 4 - k), 0, 1); }
        return (int)Part(5) << 16 | (int)Part(3) << 8 | (int)Part(1);
    }
}
