namespace Fly;

/// <summary>What shows where the pointer arrived.</summary>
internal enum Effect
{
    /// <summary>A fine ring that opens, like a drop on water.</summary>
    Ripple,
    /// <summary>A pool of light without a line, like a lamp that comes on and goes out.</summary>
    Glow,
    /// <summary>Three fine rings, one inside the other, each fainter than the one before.</summary>
    Echo,
    /// <summary>A ring that comes in from outside and rests around the pointer.</summary>
    Settle,
    /// <summary>A point of light draws one circle, and its trail follows.</summary>
    Comet,
    /// <summary>A blossom of five petals opens.</summary>
    Bloom,
    /// <summary>A small pane of glass, and a gleam that runs across it.</summary>
    Glass,
    /// <summary>Three fine threads swing through each other.</summary>
    Silk,
    /// <summary>A field of small tiles lights up from the middle outwards.</summary>
    Mosaic,
    /// <summary>Points of light drift apart and twinkle.</summary>
    Stardust,
    /// <summary>Four corners close in on the pointer.</summary>
    Focus,
}

internal sealed record ArrivalLook(RingSize Size = RingSize.Medium, Effect Effect = Effect.Ripple)
{
    /// <summary>Milliseconds. Those with more to see take a little longer, so that none of them hurries.</summary>
    public int Lasts => Effect switch { Effect.Ripple => 700, Effect.Settle => 800, Effect.Glow or Effect.Focus => 850, Effect.Stardust => 1100, _ => 950 };
}

/// <summary>
/// The picture that shows where the pointer arrived. White light, so that it shows on dark, in a soft veil of the user's
/// accent colour, so that it shows on light. Drawn frame by frame for Windows and Linux alike.
/// </summary>
/// <param name="colour">The accent colour, 0xRRGGBB.</param>
/// <param name="look">Size off is drawn as medium.</param>
/// <param name="calm">The user doesn't want things to move: it only fades.</param>
/// <param name="strong">For high contrast: a plain, thicker line.</param>
internal readonly partial struct Ripple(int colour, ArrivalLook look, bool calm = false, bool strong = false)
{
    private const double Room = 76, Turn = 2 * Math.PI;
    private readonly Effect _effect = strong && look.Effect == Effect.Glow ? Effect.Ripple : look.Effect; // a glow has no line
    /// <summary>The line and its veil grow less than the shape, so that it stays a fine one.</summary>
    private readonly double _wide = look.Size switch { RingSize.Small => 0.7, RingSize.Large => 1.6, _ => 1 }, _thick = look.Size switch { RingSize.Small => 0.85, RingSize.Large => 1.25, _ => 1 };

    /// <summary>Of the square picture, in pixels.</summary>
    public int Side(double scale) => (int)Math.Ceiling(Room * _wide * scale / 2) * 2;

    /// <summary>Fills in one frame.</summary>
    /// <param name="t">How far it is: 0 to 1.</param> <param name="to">Pixels as 0xAARRGGBB, with the colours already multiplied by A.</param>
    public void Draw(double t, double scale, Span<uint> to)
    {
        if (_effect >= Effect.Glass) { Scene(t, scale, to); return; }
        int side = Side(scale);
        double seen = _effect switch
        {
            Effect.Ripple => Fade(t, 0.1, 0.2),
            Effect.Glow => Fade(t, 0.3, 0.35),
            Effect.Settle => Fade(t, 0.35, 0.6),
            Effect.Comet => Fade(t, 0.1, 0.7),
            Effect.Bloom => Fade(t, 0.15, 0.4),
            _ => calm ? Fade(t, 0.1, 0.2) : 1, // each ring of an echo has its own
        };
        double at = calm ? _effect == Effect.Comet ? 0.5 : 1 / 3.0 : t, open = Glide(at), half = (strong ? 1.5 : 0.8 - 0.35 * t) * _thick;
        double radius = _effect switch { Effect.Settle => 29 - 17 * open, Effect.Comet => 18, Effect.Bloom => 7 + 20 * open, Effect.Glow => 9 + 5.5 * open, _ => 7 + 20 * open } * _wide;
        double petals = 0.45 * Smooth(at / 0.45), spin = 0.35 * open;
        double head = Turn * Smooth(at / 0.75), tail = head - Turn * Smooth((at - 0.25) / 0.75);
        Span<double> rings = stackalloc double[3], lights = stackalloc double[3];
        for (int n = 0; n < 3; n++)
        {
            double u = (t - 0.15 * n) / 0.7;
            rings[n] = (5 + (22 - 7.5 * n) * (calm ? 1 : Glide(Math.Clamp(u, 0, 1)))) * _wide;
            lights[n] = (calm ? 1 : u <= 0 ? 0 : Fade(u, 0.15, 0.25)) * (n == 0 ? 1 : n == 1 ? 0.7 : 0.45);
        }
        // Nothing to see nearer or farther than this, so most of a large picture costs nothing.
        double inner = radius, outer = radius;
        if (_effect == Effect.Bloom) (inner, outer) = (radius * (1 - petals), radius);
        if (_effect == Effect.Echo) (inner, outer) = (Math.Min(rings[0], Math.Min(rings[1], rings[2])), Math.Max(rings[0], Math.Max(rings[1], rings[2])));
        double near = _effect == Effect.Glow ? 0 : Math.Max(0, inner - 13.5 * _thick) * scale, far = (_effect == Effect.Glow ? 37 * _wide : outer + 7 * _thick) * scale;

        double r = colour >> 16 & 255, g = colour >> 8 & 255, b = colour & 255, middle = (side - 1) / 2.0;
        for (int y = 0, i = 0; y < side; y++)
            for (int x = 0; x < side; x++, i++)
            {
                double dx = x - middle, dy = y - middle, d = dx * dx + dy * dy;
                if (d < near * near || d > far * far) { to[i] = 0; continue; }
                d = Math.Sqrt(d) / scale;
                double line = 0, veil = 0;
                switch (_effect)
                {
                    case Effect.Glow:
                        double q = d / radius;
                        (veil, line) = (0.62 * Math.Exp(-q * q), 0.3 * Math.Exp(-q * q * 4));
                        break;
                    case Effect.Echo:
                        for (int n = 0; n < 3; n++)
                            if (lights[n] > 0) (line, veil) = (Math.Max(line, Line(d - rings[n], half, scale) * lights[n]), Math.Max(veil, Veil(d - rings[n], 3) * lights[n]));
                        break;
                    case Effect.Comet:
                        double behind = head - Math.Atan2(dx, -dy); // from the top, clockwise
                        behind -= Turn * Math.Floor(behind / Turn);
                        double end = Turn - behind < 0.35 ? (Turn - behind) * radius : 0; // just before the head, which is round
                        double light = end > 0 ? 0 : behind < tail ? Math.Pow(1 - behind / tail, strong ? 0 : 1.3) : 0;
                        double off = d - radius, tip = Math.Sqrt(off * off + Math.Min(end > 0 ? end : behind * radius, 99) * Math.Min(end > 0 ? end : behind * radius, 99));
                        line = Math.Max(Line(off, half, scale) * light, Line(tip, 1.7 * _thick, scale));
                        veil = Math.Max(Veil(off, 3.5) * light, 1.2 * Veil(tip, 4));
                        break;
                    case Effect.Bloom:
                        double turn = 2.5 * (Math.Atan2(dx, -dy) - spin), wave = Math.Max(Math.Abs(Math.Cos(turn)), 0.03); // round petals that meet in a point
                        double full = Math.Sqrt(wave), here = radius * (1 - petals * (1 - full)), slope = 1.25 * radius * petals * Math.Abs(Math.Sin(turn)) / full / here;
                        slope = Math.Min(slope, d > here ? 1 : 3); // or the points between the petals would throw rays
                        double from = (d - here) / Math.Sqrt(1 + slope * slope);
                        (line, veil) = (Line(from, half, scale), Veil(from, 6));
                        break;
                    default:
                        (line, veil) = (Line(d - radius, half, scale), Veil(d - radius, 5));
                        break;
                }
                if (veil == 0 && line == 0) { to[i] = 0; continue; }
                double under = veil * (1 - line), a = line + under;
                double lr = strong ? r : 255, lg = strong ? g : 255, lb = strong ? b : 255;
                to[i] = Byte(a * 255 * seen) << 24 | Byte((line * lr + under * r) * seen) << 16 | Byte((line * lg + under * g) * seen) << 8 | Byte((line * lb + under * b) * seen);
            }
    }

    private double Line(double off, double half, double scale) => Math.Clamp((half - Math.Abs(off)) * scale + 0.5, 0, 1) * (strong ? 1 : 0.82);

    /// <summary>Tight outside, longer inside, which makes it look like light in a lens.</summary>
    private double Veil(double off, double inside)
    {
        double soft = off / (off > 0 ? 2.6 : inside) / _thick;
        return strong || soft * soft > 7 ? 0 : 0.5 * Math.Exp(-soft * soft);
    }

    private static uint Byte(double v) => (uint)(v + 0.5);
    private static double Smooth(double x) { x = Math.Clamp(x, 0, 1); return x * x * (3 - 2 * x); }
    /// <summary>Fast at first, then it glides.</summary>
    private static double Glide(double x) => 1 - Math.Pow(1 - x, 4);
    private static double Fade(double t, double shown, double goes) => Smooth(t / shown) * (1 - Smooth((t - goes) / (1 - goes)));
}
