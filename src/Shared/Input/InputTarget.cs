namespace Fly;

/// <summary>The computer that is being used from the other one. Plays the events, and lets go of everything when the visit ends for any reason.</summary>
/// <param name="busy">True while this computer's own mouse is on the other one: both at once would go in circles.</param>
internal sealed class InputTarget(IInputSystem system, Func<bool> busy)
{
    private readonly Lock _lock = new();
    private readonly HashSet<int> _keys = [], _buttons = [];
    private Edge _back;
    private int _visit;

    public bool Active { get; private set; }

    /// <returns>When the pointer went back: the visit that ended and the place along the edge, or -1 when this computer refused.</returns>
    public (int Visit, int Along)? Play(InputEvent e)
    {
        lock (_lock)
        {
            if (e.Kind == InputKind.Enter)
            {
                Release();
                (_back, _visit) = (ScreenMap.Opposite((Edge)(e.B & 3)), e.B >> 2);
                if (busy()) return (_visit, -1);
                Active = true;
                var (x, y) = system.Screens.At(_back, e.A);
                return Check(system.MoveTo(x, y));
            }
            if (!Active) return null; // still on its way when the visit ended
            switch (e.Kind)
            {
                case InputKind.Leave: Release(); return null;
                case InputKind.Move:
                    var (px, py) = system.Position; // asked each time, because someone may use the mouse here too
                    var s = system.Screens.Step(px, py, e.A, e.B, _back);
                    if (s.Crossed is { } along && _buttons.Count == 0) { Release(); return (_visit, along); }
                    return Check(system.MoveTo(s.X, s.Y));
                case InputKind.Button:
                    if (e.B == 1) _buttons.Add(e.A); else if (!_buttons.Remove(e.A)) return null;
                    return Check(system.Button(e.A, e.B == 1));
                case InputKind.Key:
                    if (e.B == 1) _keys.Add(e.A); else if (!_keys.Remove(e.A)) return null;
                    return Check(system.Key(e.A, e.B == 1));
                default: return Check(system.Wheel(e.A, e.B == 1));
            }
        }
    }

    private (int, int)? Check(bool ok)
    {
        if (ok) return null;
        Release();
        return (_visit, -1);
    }

    /// <summary>Ends the visit and lets go of all keys and buttons.</summary>
    public void Release()
    {
        lock (_lock)
        {
            Active = false;
            foreach (int k in _keys) system.Key(k, false);
            foreach (int b in _buttons) system.Button(b, false);
            _keys.Clear();
            _buttons.Clear();
        }
    }
}
