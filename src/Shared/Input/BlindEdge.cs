namespace Fly;

/// <summary>
/// Notices a push against the edge from nothing but where the pointer is, for when the system hides the mouse from the hook.
/// A push begins when the pointer arrives at the edge and lasts as long as the hand goes on. A pointer that only rests there
/// doesn't push, whatever is being typed.
/// </summary>
internal sealed class BlindEdge(IInputSystem system)
{
    private const int Pause = 150, Jitter = 3;
    private (int X, int Y)? _at;
    private bool _pushing;

    /// <summary>Before looking again after a while.</summary>
    public void Forget() => (_at, _pushing) = (null, false);

    /// <param name="idle">Milliseconds since the mouse or keyboard was last used.</param>
    /// <returns>The movement that would take the pointer over the edge, or null.</returns>
    public (int X, int Y)? Look(int x, int y, Edge way, double idle)
    {
        var (dx, dy) = _at is { } a ? (x - a.X, y - a.Y) : (0, 0);
        _at = (x, y);
        var (ox, oy) = way switch { Edge.Left => (-1, 0), Edge.Right => (1, 0), Edge.Top => (0, -1), _ => (0, 1) };
        if (system.Screens.Step(x, y, ox, oy, way).Crossed is null) { _pushing = false; return null; }
        if (dx * ox + dy * oy > 0) { _pushing = true; return (dx, dy); }
        if (idle > Pause || Math.Abs(dx) > Jitter || Math.Abs(dy) > Jitter) _pushing = false;
        return _pushing ? (ox, oy) : null;
    }
}
