using Tmds.DBus.Protocol;

namespace Fly;

/// <summary>What the X11 and the Wayland way of sharing the mouse and keyboard have in common.</summary>
internal abstract class LinuxInput : IInputSystem
{
    private readonly Lock _keys = new();
    private readonly HashSet<int> _down = []; // what this program holds down here
    private readonly Timer _repeat;
    private int _repeats;
    private DBusConnection? _session, _system;

    protected volatile InputSource? Source;

    protected LinuxInput() => _repeat = new Timer(_ => Repeat());

    /// <param name="folder">For the desktop's permission, so that it asks only once.</param>
    public static IInputSystem? Open(string folder)
    {
        bool wayland = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 } || Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland";
        return wayland ? new WaylandInput(folder) : new X11Input();
    }

    public abstract ScreenMap Screens { get; }
    public abstract (int X, int Y) Position { get; }
    public abstract bool MoveTo(int x, int y);
    public abstract bool Button(int button, bool down);
    public abstract bool Wheel(int amount, bool sideways);
    public abstract bool IsDown(int codeOrButton);
    public virtual (bool Caps, bool Num)? Locks => null;
    public virtual bool HearsShortcut => true;
    public abstract void Park();
    public abstract void Unpark(int x, int y);
    public abstract void Listen(InputSource? source);
    public virtual string? Problem => null;
    public virtual bool CanPlay => true;
    public bool OnDesktop => true; // a visit ends when the screen locks, but the lock screen itself can be used
    public bool SeesKeys => true;
    public event Action? Interrupted;
    protected void Interrupt() => Interrupted?.Invoke();

    // ---- keys ----

    protected abstract bool PlayKey(int linux, bool down);

    /// <summary>Windows repeats a held key by itself, and so does Linux. Only the first press counts here.</summary>
    public bool Key(int code, bool down)
    {
        int k = LinuxKeys.ToLinux(code);
        if (k == 0) return true; // no such key on Linux
        lock (_down)
        {
            if (down ? !_down.Add(k) : !_down.Remove(k)) return true;
            if (PlayKey(k, down)) return true;
            if (down) _down.Remove(k); else _down.Add(k);
            return false;
        }
    }

    /// <summary>A real key. Windows doesn't repeat keys that a program holds down, so the repeats are made here.</summary>
    protected void RealKey(int linux, bool down)
    {
        if (Source is not { } s || LinuxKeys.ToWindows(linux) is not (not 0 and var code)) return;
        lock (_keys)
        {
            s.Key(code, down, Environment.TickCount64);
            if (down && s.Away && !LinuxKeys.IsModifier(linux)) { _repeats = code; _repeat.Change(500, 33); }
            else if (_repeats == code) StopRepeat();
        }
    }

    private void StopRepeat() { _repeats = 0; _repeat.Change(Timeout.Infinite, Timeout.Infinite); }

    private void Repeat()
    {
        lock (_keys)
        {
            if (_repeats == 0) return;
            if (Source is { Away: true } s) s.Key(_repeats, true, Environment.TickCount64); else StopRepeat();
        }
    }

    private PointerRing? _ring;
    /// <param name="display">The X server to draw on.</param>
    protected void ShowRing(string? display) { if (Ring != RingSize.Off) (_ring ??= new PointerRing(display, () => (Position, Screens))).Start(Ring); }
    public RingSize Ring { get; set; } = RingSize.Medium;
    public virtual bool SeesPointer => true;
    public virtual InFront Front(int x, int y) => InFront.Windows; // Wayland doesn't tell
    public abstract void ShowArrival();

    // ---- lock screen and sleep ----

    private bool _watching;

    /// <summary>The desktop says when the screen gets locked, and the system when it goes to sleep.</summary>
    protected async void WatchSession()
    {
        if (_watching) return;
        _watching = true;
        try
        {
            _session = new DBusConnection(DBusAddress.Session!);
            await _session.ConnectAsync();
            foreach (var name in new[] { "org.gnome.ScreenSaver", "org.freedesktop.ScreenSaver", "org.cinnamon.ScreenSaver" })
                await Watch(_session, name, "ActiveChanged");
            _system = new DBusConnection(DBusAddress.System!);
            await _system.ConnectAsync();
            await Watch(_system, "org.freedesktop.login1.Manager", "PrepareForSleep");
        }
        catch (Exception e) when (e is DBusExceptionBase or IOException or System.Net.Sockets.SocketException or ArgumentNullException or InvalidOperationException) { } // a desktop without them

        async Task Watch(DBusConnection bus, string of, string signal) =>
            await bus.AddMatchAsync(new MatchRule { Type = MessageType.Signal, Interface = of, Member = signal },
                static (Message m, object? _) => m.GetBodyReader().ReadBool(), n => { if (n.HasValue && n.Value) Interrupt(); }, false);
    }

    public virtual void Dispose()
    {
        _repeat.Dispose();
        _session?.Dispose();
        _system?.Dispose();
    }
}
