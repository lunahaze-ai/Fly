namespace Fly;

/// <summary>
/// The picture that shows where the pointer arrived: a fine line of light that opens around it, like a drop on water, and
/// dissolves. White, so that it shows on dark, in a soft veil of the user's accent colour, so that it shows on light.
/// Drawn frame by frame for Windows and Linux alike.
/// </summary>
/// <param name="colour">The accent colour, 0xRRGGBB.</param>
/// <param name="size">Off is drawn as medium.</param>
/// <param name="calm">The user doesn't want things to move: the ring only fades.</param>
/// <param name="strong">For high contrast: a plain, thicker line.</param>
internal readonly struct Ripple(int colour, RingSize size = RingSize.Medium, bool calm = false, bool strong = false)
{
    public const int Lasts = 700; // milliseconds
    private const double Room = 76;
    /// <summary>The line and its veil grow less than the ring, so that it stays a fine one.</summary>
    private readonly double _wide = size switch { RingSize.Small => 0.7, RingSize.Large => 1.6, _ => 1 }, _thick = size switch { RingSize.Small => 0.85, RingSize.Large => 1.25, _ => 1 };

    /// <summary>Of the square picture, in pixels.</summary>
    public int Side(double scale) => (int)Math.Ceiling(Room * _wide * scale / 2) * 2;

    /// <summary>Fills in one frame.</summary>
    /// <param name="t">How far it is: 0 to 1.</param> <param name="to">Pixels as 0xAARRGGBB, with the colours already multiplied by A.</param>
    public void Draw(double t, double scale, Span<uint> to)
    {
        int side = Side(scale);
        double open = calm ? 0.8 : 1 - Math.Pow(1 - t, 4); // fast at first, then it glides
        double radius = (7 + 20 * open) * _wide, half = (strong ? 1.5 : 0.8 - 0.35 * t) * _thick;
        // Nothing to see nearer or farther than this, so most of a large picture costs nothing.
        double near = Math.Max(0, radius - 13.5 * _thick) * scale, far = (radius + 7 * _thick) * scale;
        double seen = Smooth(t / 0.1) * (1 - Smooth((t - 0.2) / 0.8));
        double r = colour >> 16 & 255, g = colour >> 8 & 255, b = colour & 255, middle = (side - 1) / 2.0;
        for (int y = 0, i = 0; y < side; y++)
            for (int x = 0; x < side; x++, i++)
            {
                double dx = x - middle, dy = y - middle, d = dx * dx + dy * dy;
                if (d < near * near || d > far * far) { to[i] = 0; continue; }
                double off = Math.Sqrt(d) / scale - radius;
                // The veil: tight outside, longer inside, which makes it look like light in a lens.
                double soft = off / (off > 0 ? 2.6 : 5) / _thick;
                double veil = strong ? 0 : soft * soft > 7 ? 0 : 0.5 * Math.Exp(-soft * soft);
                double line = Math.Clamp((half - Math.Abs(off)) * scale + 0.5, 0, 1) * (strong ? 1 : 0.82);
                if (veil == 0 && line == 0) { to[i] = 0; continue; }
                double under = veil * (1 - line), a = line + under;
                double lr = strong ? r : 255, lg = strong ? g : 255, lb = strong ? b : 255;
                to[i] = Byte(a * 255 * seen) << 24 | Byte((line * lr + under * r) * seen) << 16 | Byte((line * lg + under * g) * seen) << 8 | Byte((line * lb + under * b) * seen);
            }
    }

    private static uint Byte(double v) => (uint)(v + 0.5);
    private static double Smooth(double x) { x = Math.Clamp(x, 0, 1); return x * x * (3 - 2 * x); }
}
