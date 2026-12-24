namespace Fly;

/// <summary>
/// The computer whose mouse and keyboard are in use. Decides for each event whether it stays here or goes to the other computer.
/// Called by the system's input hook, which has to answer at once: nothing here waits.
/// A key belongs to the computer where it was pressed until it is released, so no key can get stuck on either side.
/// </summary>
internal sealed class InputSource(IInputSystem system, Func<Edge> edge, Func<bool> ready, Action<InputEvent> send)
{
    private const int Backspace = 0x08;
    private readonly Lock _lock = new();
    private readonly HashSet<int> _localKeys = [], _localButtons = [], _remoteButtons = [];
    private readonly Dictionary<int, long> _remoteKeys = []; // when each was last heard of
    private (int X, int Y) _left;
    private Edge _way;

    /// <summary>The mouse and keyboard work on the other computer now.</summary>
    public bool Away { get; private set; }
    /// <summary>Counts the visits, so that a late answer to an earlier one is recognized.</summary>
    public int Visit { get; private set; }

    /// <param name="x">Where the pointer is.</param> <param name="tx">Where the movement would take it.</param>
    /// <returns>True: this computer must not see the event.</returns>
    public bool Move(int x, int y, int tx, int ty)
    {
        lock (_lock)
        {
            if (Away)
            {
                if (tx != x || ty != y) send(new(InputKind.Move, tx - x, ty - y));
                return true;
            }
            if (_localButtons.Count > 0) return false; // dragging something
            var way = edge();
            if (system.Screens.Step(x, y, tx - x, ty - y, way).Crossed is not { } along || !ready()) return false;
            (Away, _left, _way, Visit) = (true, (x, y), way, (Visit + 1) & 0xFFFFFF);
            send(new(InputKind.Enter, along, (int)way + Visit * 4));
        }
        system.Park();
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
            if (!Away)
            {
                if (_remoteKeys.TryGetValue(code, out long seen))
                {
                    // Still held since it was away: its repeats stay out. After a pause it is a new press whose release got lost.
                    if (down && now - seen < 1100) { _remoteKeys[code] = now; return true; }
                    _remoteKeys.Remove(code);
                    if (!down) return true;
                }
                if (down) _localKeys.Add(code); else _localKeys.Remove(code);
                return false;
            }
            if (_localKeys.Contains(code)) { if (!down) _localKeys.Remove(code); return false; }
            if (down) _remoteKeys[code] = now; else _remoteKeys.Remove(code);
            bool Held(int a, int b, int c) => _remoteKeys.Keys.Concat(_localKeys).Any(k => KeyCode.Vk(k) is var v && (v == a || v == b || v == c));
            if (!(down && KeyCode.Vk(code) == Backspace && Held(0x11, 0xA2, 0xA3) && Held(0x12, 0xA4, 0xA5)))
            {
                send(new(InputKind.Key, code, down ? 1 : 0));
                return true;
            }
        }
        Return(); // Ctrl+Alt+Backspace always brings the mouse and keyboard back
        return true;
    }

    /// <summary>Back to this computer: through the edge at a place, or to where the pointer was.</summary>
    public void Return(int? along = null, int? visit = null)
    {
        (int X, int Y) to;
        lock (_lock)
        {
            if (!Away || visit is { } v && v != Visit) return;
            Away = false;
            send(new(InputKind.Leave));
            to = along is { } a ? system.Screens.At(_way, a) : _left;
        }
        system.Unpark(to.X, to.Y);
    }
}
