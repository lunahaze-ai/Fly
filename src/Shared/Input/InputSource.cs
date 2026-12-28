namespace Fly;

/// <summary>
/// The computer whose mouse and keyboard are in use. Decides for each event whether it stays here or goes to the other computer.
/// Called by the system's input hook, which has to answer at once: nothing here waits.
/// A key belongs to the computer where it was pressed until it is released, so no key can get stuck on either side.
/// Shift, Ctrl, Alt and the Windows key come along with the mouse, and Caps Lock and Num Lock are the same on both sides.
/// </summary>
/// <param name="how">What takes the pointer over the edge.</param>
/// <param name="stop">The shortcut was pressed while the mouse is here. Must not wait for anything.</param>
internal sealed class InputSource(IInputSystem system, Func<Edge> edge, Func<bool> ready, Action<InputEvent> send, Func<bool>? stop = null, Func<Crossing>? how = null)
{
    private readonly EdgeGate _gate = new(system, how);
    private const int Backspace = 0x08;
    private readonly Lock _lock = new();
    private readonly HashSet<int> _localKeys = [], _localButtons = [], _remoteButtons = [];
    private readonly Dictionary<int, long> _remoteKeys = []; // when each was last heard of
    private (int X, int Y) _left;
    private Edge _way;
    private long _restUntil;
    private int _count, _movedX, _movedY; // of this visit

    /// <summary>After a visit was cut short, the pointer stays here this long, or it would be gone again with the next movement.</summary>
    public int Rest { get; init; } = 1000;
    internal Func<long> Clock { get; init; } = () => Environment.TickCount64;
    /// <summary>The edge that leads to the other computer.</summary>
    public Edge Way => edge();
    /// <summary>The pointer could cross now.</summary>
    public bool CanLeave => !Away && ready() && Environment.TickCount64 >= _restUntil;
    /// <summary>Keys pressed on the other computer are still held.</summary>
    public bool HoldsRemoteKeys { get { lock (_lock) return _remoteKeys.Count > 0; } }
    /// <summary>The pointer couldn't leave, because of the window in front.</summary>
    public bool Blocked { get; private set; }
    /// <summary>It wanted to leave and couldn't, see <see cref="Blocked"/>. Called in the hook, so it must not wait.</summary>
    public event Action? Held;

    /// <summary>Windows+L was pressed for the other computer. Windows doesn't take that from a program, so it has to be asked for. Called in the hook.</summary>
    public event Action? LockAsked;

    /// <summary>The mouse and keyboard work on the other computer now.</summary>
    public bool Away { get; private set; }
    /// <summary>A visit was just cut short, perhaps by someone who pressed the shortcut on the other keyboard.</summary>
    public bool JustBack => Environment.TickCount64 < Interlocked.Read(ref _restUntil);
    /// <summary>Different for each visit, so that a late answer to an earlier one is recognized. See <see cref="Arrival"/>.</summary>
    public int Visit { get; private set; }

    /// <param name="x">Where the pointer is.</param> <param name="tx">Where the movement would take it.</param>
    /// <param name="slides">For systems that don't tell the whole movement at the edge: it went more along the edge than against it.</param>
    /// <returns>True: this computer must not see the event.</returns>
    public bool Move(int x, int y, int tx, int ty, bool slides = false)
    {
        lock (_lock)
        {
            if (Away)
            {
                Send(tx - x, ty - y);
                return true;
            }
            if (_localButtons.Count > 0) return false; // dragging something
            var way = edge();
            var step = system.Screens.Step(x, y, tx - x, ty - y, way);
            if (step.Crossed is not { } along || !ready() || Environment.TickCount64 < _restUntil) return false;
            if (!_gate.Opens(step.X, step.Y, tx - x, ty - y, way, Clock(), slides)) return false;
            Blocked = !system.SeesKeys;
            if (Blocked) Held?.Invoke();
            if (Blocked || !system.OnDesktop) return false;
            Cross(x, y, tx - x, ty - y, way, along);
        }
        system.Park();
        return true;
    }

    /// <summary>Under the lock.</summary>
    private void Cross(int x, int y, int dx, int dy, Edge way, int along)
    {
        Enter(x, y, way, along, false);
        foreach (int k in _localKeys) if (KeyCode.IsModifier(k)) send(new(InputKind.Key, k, 1));
        var (rx, ry) = system.Screens.Rest(x, y, dx, dy, way);
        Send(rx, ry);
    }

    /// <summary>For a pointer that the hook can't see, because of the window in front: this movement would cross. See <see cref="BlindEdge"/>.</summary>
    public bool Wants(int x, int y, int dx, int dy)
    {
        lock (_lock)
        {
            if (!CanLeave || !system.OnDesktop) return false;
            var step = system.Screens.Step(x, y, dx, dy, edge());
            return step.Crossed is not null && _gate.Opens(step.X, step.Y, dx, dy, edge(), Clock());
        }
    }

    /// <summary>Follows <see cref="Wants"/>, once the window in front is out of the way.</summary>
    /// <param name="held">The modifier keys that are down. Whatever else was seen before that window came is out of date.</param>
    public bool Go(int x, int y, int dx, int dy, IEnumerable<int> held)
    {
        lock (_lock)
        {
            if (!CanLeave || system.Screens.Step(x, y, dx, dy, edge()).Crossed is not { } along) return false;
            _localButtons.Clear(); _localKeys.Clear();
            foreach (int k in held) _localKeys.Add(k);
            Cross(x, y, dx, dy, edge(), along);
        }
        system.Park();
        return true;
    }

    /// <summary>Follows <see cref="Wants"/>, when the window in front stays in the way.</summary>
    public void Stay()
    {
        lock (_lock) { if (Away) return; Blocked = true; }
        Held?.Invoke();
    }

    private void Enter(int x, int y, Edge way, int along, bool jump)
    {
        (Away, Blocked, _left, _way, _movedX, _movedY) = (true, false, (x, y), way, 0, 0);
        Visit = new Arrival(++_count, system.Locks, system.Screens.ScaleAt(x, y), jump).Pack();
        send(new(InputKind.Enter, along, (int)way + Visit * 4));
    }

    private void Send(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        (_movedX, _movedY) = (_movedX + dx, _movedY + dy);
        send(new(InputKind.Move, dx, dy));
    }

    /// <summary>The shortcut takes the mouse over without its touching the edge. Under the lock.</summary>
    private bool Jump()
    {
        if (!ready() || _localButtons.Count > 0 || !system.OnDesktop) return false;
        var (x, y) = system.Position;
        Enter(x, y, edge(), 32768, true);
        return true;
    }

    public bool Button(int button, bool down)
    {
        lock (_lock)
        {
            if (!Away)
            {
                if (!down && _remoteButtons.Remove(button)) return true;
                if (down) _localButtons.Add(button); else _localButtons.Remove(button);
                return false;
            }
            if (!down && _localButtons.Remove(button)) return false;
            if (down) _remoteButtons.Add(button); else _remoteButtons.Remove(button);
            send(new(InputKind.Button, button, down ? 1 : 0));
            return true;
        }
    }

    public bool Wheel(int amount, bool sideways)
    {
        lock (_lock)
        {
            if (Away) send(new(InputKind.Wheel, amount, sideways ? 1 : 0));
            return Away;
        }
    }

    public bool Key(int code, bool down, long now)
    {
        lock (_lock)
        {
            bool Held(int a, int b, int c) => _remoteKeys.Keys.Concat(_localKeys).Any(k => KeyCode.Vk(k) is var v && (v == a || v == b || v == c));
            bool jumped = false, shortcut = down && KeyCode.Vk(code) == Backspace && Held(0x11, 0xA2, 0xA3) && Held(0x12, 0xA4, 0xA5);
            if (!Away)
            {
                if (_remoteKeys.TryGetValue(code, out long seen))
                {
                    // Still held since it was away: its repeats stay out. After a pause it is a new press whose release got lost.
                    if (down && now - seen < 1100) { _remoteKeys[code] = now; return true; }
                    _remoteKeys.Remove(code);
                    if (!down) return true;
                }
                if (shortcut && (stop?.Invoke() == true || (jumped = Jump()))) _remoteKeys[code] = now;
                if (jumped) goto Over;
                if (_remoteKeys.ContainsKey(code)) return true;
                if (down) _localKeys.Add(code); else _localKeys.Remove(code);
                return false;
            }
            if (KeyCode.IsLock(code))
            {
                // Both computers get it, so that the light on the keyboard is right wherever the mouse is.
                if (down) _localKeys.Add(code); else _localKeys.Remove(code);
                send(new(InputKind.Key, code, down ? 1 : 0));
                return false;
            }
            if (_localKeys.Contains(code))
            {
                if (down) return false;
                _localKeys.Remove(code);
                if (KeyCode.IsModifier(code)) send(new(InputKind.Key, code, 0));
                return false;
            }
            // Still held since it brought the mouse here: its repeats don't send it back.
            if (shortcut && _remoteKeys.TryGetValue(code, out long before) && now - before < 1100) { _remoteKeys[code] = now; return true; }
            bool again = _remoteKeys.ContainsKey(code);
            if (down) _remoteKeys[code] = now; else _remoteKeys.Remove(code);
            if (!shortcut)
            {
                if (down && !again && KeyCode.Vk(code) == 0x4C && Held(0x5B, 0x5C, 0x5B) && !Held(0x10, 0xA0, 0xA1) && !Held(0x11, 0xA2, 0xA3) && !Held(0x12, 0xA4, 0xA5)) LockAsked?.Invoke();
                send(new(InputKind.Key, code, down ? 1 : 0));
                return true;
            }
        }
        Return(); // Ctrl+Alt+Backspace always brings the mouse and keyboard back
        return true;
    Over:
        system.Park();
        return true;
    }

    /// <summary>The mouse and keyboard were out of sight for a while, so what is held down is no longer known.</summary>
    public void Interrupt()
    {
        Return();
        lock (_lock) { _localKeys.Clear(); _localButtons.Clear(); }
    }

    /// <summary>Someone holds this key or button (negative) down on this computer itself.</summary>
    public bool Holds(int k)
    {
        lock (_lock) return k < 0 ? _localButtons.Contains(-k) : _localKeys.Any(l => (l & 0x1FF) == (k & 0x1FF) && (KeyCode.Scan(k) != 0 || l == k));
    }

    /// <summary>Back to this computer: through the edge at a place, or to where the pointer was.</summary>
    /// <param name="used">How much of the movement the other computer needed. The rest, which was still on its way, goes on here.</param>
    public void Return(int? along = null, int? visit = null, (int X, int Y)? used = null)
    {
        (int X, int Y) to;
        List<int> held = [];
        lock (_lock)
        {
            if (!Away || visit is { } v && v != Visit) return;
            Away = false;
            if (along is null) Interlocked.Exchange(ref _restUntil, Environment.TickCount64 + Rest);
            send(new(InputKind.Leave));
            to = _left;
            if (along is { } a)
            {
                to = system.Screens.At(_way, a);
                if (used is { } u) to = system.Screens.Nearest(to.X + Math.Clamp(_movedX - u.X, -3000, 3000), to.Y + Math.Clamp(_movedY - u.Y, -3000, 3000));
                held = [.. _remoteKeys.Keys.Where(KeyCode.IsModifier)];
                foreach (int k in held) { _remoteKeys.Remove(k); _localKeys.Add(k); }
            }
        }
        system.Unpark(to.X, to.Y);
        // Not under the lock: the system may ask the hook first, and that may be waiting for the lock.
        foreach (int k in held)
        {
            system.Adopt(k, true);
            bool still;
            lock (_lock) still = _localKeys.Contains(k);
            if (!still) system.Adopt(k, false); // released just now
        }
        system.ShowArrival();
    }
}
