namespace Fly;

/// <summary>What is in front where the pointer is.</summary>
internal enum InFront
{
    Windows,
    /// <summary>One program fills the screen: a video, a presentation, a game.</summary>
    FullScreen,
    /// <summary>And it keeps the pointer for itself, as games do.</summary>
    Game,
}

/// <summary>
/// Decides whether a pointer that hit the edge really wants to go over, so that it doesn't leave by accident.
/// Never in a corner, where close buttons and the desktop's own corners are. With a program in full screen, or if the user
/// wants it so, only after a push: the hand keeps pushing for a moment, while one that only aims at something stops.
/// </summary>
internal sealed class EdgeGate(IInputSystem system, Func<Crossing>? how)
{
    /// <summary>Milliseconds. A quick movement overshoots the edge for a shorter time than this.</summary>
    public const int Push = 200;
    private const int Pause = 150; // longer than this between two movements, and it is a new push
    private long _since, _last;

    /// <param name="x">Where the pointer ends up at the edge.</param> <param name="dx">The movement that would cross.</param>
    /// <param name="slides">The movement goes more along the edge than against it.</param>
    /// <param name="leaves">False: the pointer only visits here, so a game here can't need this computer's mouse.</param>
    public bool Opens(int x, int y, int dx, int dy, Edge way, long now, bool slides = false, bool leaves = true)
    {
        var how1 = how?.Invoke() ?? Crossing.Edge;
        if (how1 == Crossing.Shortcut || system.Screens.InCorner(x, y, way)) return false;
        var front = system.Front(x, y);
        if (front == InFront.Game && leaves) return false;
        if (how1 == Crossing.Edge && front == InFront.Windows) return true;
        if (slides || (way is Edge.Left or Edge.Right ? Math.Abs(dy) > Math.Abs(dx) : Math.Abs(dx) > Math.Abs(dy))) return false;
        if (now - _last > Pause) _since = now;
        _last = now;
        if (now - _since < Push) return false;
        _last = long.MinValue / 2;
        return true;
    }
}
