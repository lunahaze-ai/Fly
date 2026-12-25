namespace Fly;

/// <summary>The computer that is being used from the other one. Plays the events, and lets go of everything when the visit ends for any reason.</summary>
/// <param name="busy">True while this computer's own mouse is on the other one: both at once would go in circles.</param>
/// <param name="how">What takes the pointer back over the edge.</param>
/// <param name="held">Whether someone holds a key or button (negative) down on this computer itself.</param>
internal sealed class InputTarget(IInputSystem system, Func<bool> busy, Func<int, bool>? held = null, Func<Crossing>? how = null)
{
    private readonly EdgeGate _gate = new(system, how);
    internal Func<long> Clock { get; init; } = () => Environment.TickCount64;
    private readonly Lock _lock = new();
    private readonly HashSet<int> _keys = [], _buttons = [];
    private Edge _back;
    private int _visit;
    private (int Visit, int Along)? _ended;
    /// <summary>In place of the place along the edge: this computer refused, because of its lock screen or a UAC prompt, or because of an administrator's window. Older versions only see that it is negative.</summary>
    public const int Refused = -1, Locked = -2, Administrator = -3;
    /// <summary>A click or key was dropped, because the system would have kept it from the window in front. Comes on the thread that plays.</summary>
    public event Action? Dropped;
    /// <summary>The lock screen or a UAC prompt kept the other computer's mouse out. Must not wait.</summary>
    public event Action? LockedOut;
    private Arrival _arrival;
    private double _restX, _restY;
    private int _movedX, _movedY; // as the other computer counts

    /// <summary>How much of the movement this computer used until the pointer went back, for <see cref="InputSource.Return"/>. Null for older versions.</summary>
    public (int X, int Y)? Used { get; private set; }
    private readonly Dictionary<int, bool> _owed = []; // releases that aren't confirmed yet, and whether the system took them
    private Timer? _retry;

    public bool Active { get; private set; }
    public IInputSystem System => system;

    /// <returns>When the pointer went back: the visit that ended and the place along the edge, or one of <see cref="Refused"/>, <see cref="Locked"/> and <see cref="Administrator"/>.</returns>
    public (int Visit, int Along)? Play(InputEvent e)
    {
        lock (_lock)
        {
            if (e.Kind == InputKind.Enter)
            {
                Release();
                _ended = null;
                (_back, _visit) = (ScreenMap.Opposite((Edge)(e.B & 3)), e.B >> 2);
                if (busy()) return (_visit, Refused);
                if (!system.OnDesktop) return (_visit, Why());
                Active = true;
                _arrival = Arrival.Read(_visit);
                (_restX, _restY, _movedX, _movedY, Used) = (0, 0, 0, 0, null);
                var (ox, oy) = _arrival.Jump ? system.Position : default;
                var (x, y) = _arrival.Jump ? system.Screens.Middle(ox, oy) : system.Screens.At(_back, e.A);
                if (!system.MoveTo(x, y)) return Check(false);
                if (_arrival.Locks is { } want && system.Locks is { } have)
                {
                    if (want.Caps != have.Caps) Tap(KeyCode.CapsLock);
                    if (want.Num != have.Num) Tap(KeyCode.NumLock);
                }
                system.ShowArrival();
                return null;
            }
            if (!Active) return null; // still on its way when the visit ended
            // The system would say yes and do nothing. The next movement frees the pointer or ends the visit. Releases are made up for later.
            if ((e.Kind == InputKind.Wheel || e.Kind is InputKind.Button or InputKind.Key && e.B == 1) && !system.SeesKeys) { Dropped?.Invoke(); return null; }
            switch (e.Kind)
            {
                case InputKind.Leave: Release(); return null;
                case InputKind.Move:
                    var (px, py) = system.Position; // asked each time, because someone may use the mouse here too
                    (_movedX, _movedY) = (_movedX + e.A, _movedY + e.B);
                    // The hand feels the same speed on both screens, although one may have more pixels for the same size.
                    double k = _arrival.Scale == 0 ? 1 : Math.Clamp((double)system.Screens.ScaleAt(px, py) / _arrival.Scale, 0.25, 4);
                    (_restX, _restY) = (_restX + e.A * k, _restY + e.B * k);
                    int dx = (int)_restX, dy = (int)_restY;
                    (_restX, _restY) = (_restX - dx, _restY - dy);
                    if (dx == 0 && dy == 0) return null;
                    var s = system.Screens.Step(px, py, dx, dy, _back);
                    if (s.Crossed is { } along && _buttons.Count == 0 && _gate.Opens(s.X, s.Y, dx, dy, _back, Clock(), leaves: false))
                    {
                        var (lx, ly) = system.Screens.Rest(px, py, dx, dy, _back);
                        if (_arrival.Scale != 0) Used = (_movedX - (int)Math.Round(lx / k), _movedY - (int)Math.Round(ly / k));
                        Release();
                        return (_visit, along);
                    }
                    return Check(system.MoveTo(s.X, s.Y));
                case InputKind.Button:
                    if (e.B == 1) { _buttons.Add(e.A); _owed.Remove(-e.A); } else if (!_buttons.Remove(e.A)) return null;
                    if (e.B == 0) return Check(LetGo(-e.A));
                    return Check(system.Button(e.A, true));
                case InputKind.Key:
                    if (e.B == 1) { _keys.Add(e.A); _owed.Remove(e.A); } else if (!_keys.Remove(e.A)) return null;
                    if (e.B == 0) return Check(LetGo(e.A));
                    return Check(system.Key(e.A, true));
                default: return Check(system.Wheel(e.A, e.B == 1));
            }
        }
    }

    private void Tap(int code) { system.Key(code, true); system.Key(code, false); }

    private (int, int)? Check(bool ok)
    {
        if (ok) return null;
        Release();
        return (_visit, Why());
    }

    private int Why()
    {
        if (system.OnDesktop) return system.SeesKeys ? Refused : Administrator;
        LockedOut?.Invoke();
        return Locked;
    }

    /// <summary>Ends the visit and lets go of all keys and buttons.</summary>
    public void Release()
    {
        lock (_lock)
        {
            Active = false;
            if (_keys.Any(KeyCode.OpensMenu)) system.KeepMenusShut();
            foreach (int k in _keys) LetGo(k);
            foreach (int b in _buttons) LetGo(-b);
            _keys.Clear();
            _buttons.Clear();
        }
    }

    /// <summary>This computer ends the visit. The other one has to hear of it: see <see cref="TakeEnded"/>.</summary>
    public bool End()
    {
        lock (_lock)
        {
            if (!Active) return false;
            Release();
            _ended = (_visit, Why());
            return true;
        }
    }

    /// <summary>The visit that ended here, once.</summary>
    public (int Visit, int Along)? TakeEnded() { lock (_lock) { var v = _ended; _ended = null; return v; } }

    /// <summary>
    /// Releases a key or button (negative). During a UAC prompt, on the lock screen and in front of an administrator's window
    /// the system refuses that, sometimes without saying so. So this looks again later, until the key is really up.
    /// </summary>
    private bool LetGo(int k)
    {
        bool sent = k < 0 ? system.Button(-k, false) : system.Key(k, false);
        _owed[k] = sent;
        (_retry ??= new Timer(_ => Retry())).Change(RetryAfter, Timeout.Infinite);
        return sent;
    }

    private const int RetryAfter = 250;

    private void Retry()
    {
        lock (_lock)
        {
            foreach (var (k, sent) in _owed.ToArray())
                if (sent && !system.IsDown(k) || held?.Invoke(k) == true) _owed.Remove(k); // up, or someone presses it here
                else LetGo(k);
        }
    }

    /// <summary>Releases that the system hasn't confirmed.</summary>
    public int Owed { get { lock (_lock) return _owed.Count; } }
}
