using System.Runtime.InteropServices;

namespace Fly;

/// <summary>
/// One connection to the desktop's input service through libei, which Wayland desktops use for this.
/// A sender plays events; a receiver gets the real ones while the desktop hands them over.
/// </summary>
internal sealed unsafe class Ei : IDisposable
{
    [Flags] public enum Can { Motion = 1, Absolute = 2, Keyboard = 4, Scroll = 16, Button = 32 }

    private sealed class Device { public nint Handle; public Can Can; public bool Ready; public List<ScreenRect> Regions = []; }

    private readonly Lock _lock = new();
    private readonly bool _sender;
    private readonly nint _ei;
    private readonly int[] _wake = new int[2];
    private readonly Thread _thread;
    private readonly List<Device> _devices = [];
    private uint _sequence;
    private volatile bool _stop;
    private volatile bool _gone;

    public event Action? Changed, Closed;
    public Action<double, double>? Motion;
    public Action<int, bool>? Key, Button; // Linux numbers
    public Action<int, bool>? Wheel; // as on Windows: 120 is one step, up and right are positive

    /// <param name="fd">From the desktop's permission service. Belongs to this object from now on.</param>
    public Ei(int fd, bool sender)
    {
        _sender = sender;
        _ei = sender ? ei_new_sender(0) : ei_new_receiver(0);
        if (_ei == 0) throw new InvalidOperationException("libei couldn't start.");
        ei_configure_name(_ei, "Fly");
        if (ei_setup_backend_fd(_ei, fd) != 0) { ei_unref(_ei); throw new InvalidOperationException("The desktop's input service didn't answer."); }
        if (X.pipe(_wake) != 0) throw new InvalidOperationException("No pipe.");
        _thread = new Thread(Loop) { IsBackground = true, Name = sender ? "Input out" : "Input in", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    public static bool Installed { get; } = NativeLibrary.TryLoad("libei.so.1", out _);

    private void Loop()
    {
        var polled = stackalloc X.PollFd[2];
        polled[0] = new() { Fd = ei_get_fd(_ei), Events = 1 };
        polled[1] = new() { Fd = _wake[0], Events = 1 };
        var events = new List<Action>();
        while (!_stop && !_gone)
        {
            bool changed = false;
            lock (_lock)
            {
                ei_dispatch(_ei);
                for (nint e; (e = ei_get_event(_ei)) != 0; ei_event_unref(e)) changed |= Handle(e, events);
            }
            // Outside the lock: whoever listens may want to play something.
            foreach (var a in events) a();
            events.Clear();
            if (changed) Changed?.Invoke();
            if (_gone) break;
            polled[0].Got = polled[1].Got = 0;
            X.poll(polled, 2, -1);
        }
        lock (_lock)
        {
            _gone = true;
            foreach (var d in _devices) ei_device_unref(d.Handle);
            _devices.Clear();
            ei_unref(_ei);
        }
        X.close(_wake[0]); X.close(_wake[1]);
        if (!_stop) Closed?.Invoke();
    }

    private volatile int _locked = -1;
    /// <summary>Null until the desktop has said it.</summary>
    public (bool Caps, bool Num)? Locks => _locked is >= 0 and var m ? ((m & 2) != 0, (m & 16) != 0) : null;

    private double _smoothX, _smoothY;
    private int _stepsX, _stepsY;

    private bool Handle(nint e, List<Action> events)
    {
        switch (ei_event_get_type(e))
        {
            case 2: _gone = true; return true;
            case 3: // a seat: ask for everything
                ei_seat_bind_capabilities(ei_event_get_seat(e), (nint)Can.Motion, (nint)Can.Absolute, (nint)Can.Keyboard, (nint)Can.Scroll, (nint)Can.Button, 0);
                return false;
            case 5:
                var h = ei_event_get_device(e);
                var d = new Device { Handle = ei_device_ref(h) };
                foreach (var c in Enum.GetValues<Can>()) if (ei_device_has_capability(h, (int)c)) d.Can |= c;
                for (nuint i = 0; ei_device_get_region(h, i) is not 0 and var r; i++)
                {
                    int x = (int)ei_region_get_x(r), y = (int)ei_region_get_y(r);
                    d.Regions.Add(new(x, y, x + (int)ei_region_get_width(r), y + (int)ei_region_get_height(r), Math.Max(25, (int)Math.Round(ei_region_get_physical_scale(r) * 100))));
                }
                _devices.Add(d);
                return true;
            case 6:
                if (Find(e) is { } old) { _devices.Remove(old); ei_device_unref(old.Handle); }
                return true;
            case 7: if (Find(e) is { } paused) paused.Ready = false; return true;
            case 8:
                if (Find(e) is { } resumed) { resumed.Ready = true; if (_sender) ei_device_start_emulating(resumed.Handle, ++_sequence); }
                return true;
            case 9: _locked = (int)ei_event_keyboard_get_xkb_mods_locked(e); return false;
            case 300:
                double dx = ei_event_pointer_get_dx(e), dy = ei_event_pointer_get_dy(e);
                events.Add(() => Motion?.Invoke(dx, dy));
                return false;
            case 500:
                int b = (int)ei_event_button_get_button(e); bool pressed = ei_event_button_get_is_press(e);
                events.Add(() => Button?.Invoke(b, pressed));
                return false;
            case 700:
                int k = (int)ei_event_keyboard_get_key(e); bool down = ei_event_keyboard_get_key_is_press(e);
                events.Add(() => Key?.Invoke(k, down));
                return false;
            case 600: _smoothX += ei_event_scroll_get_dx(e); _smoothY += ei_event_scroll_get_dy(e); return false;
            case 603: _stepsX += ei_event_scroll_get_discrete_dx(e); _stepsY += ei_event_scroll_get_discrete_dy(e); return false;
            case 100:
                // A wheel reports steps, and the same movement in pixels. A touchpad reports pixels only: 15 are about one step.
                if ((_stepsX | _stepsY) != 0) (_smoothX, _smoothY) = (0, 0);
                else { _stepsX = (int)(_smoothX * 8); _stepsY = (int)(_smoothY * 8); _smoothX -= _stepsX / 8.0; _smoothY -= _stepsY / 8.0; }
                int sx = _stepsX, sy = _stepsY;
                (_stepsX, _stepsY) = (0, 0);
                if (sy != 0) events.Add(() => Wheel?.Invoke(-sy, false));
                if (sx != 0) events.Add(() => Wheel?.Invoke(sx, true));
                return false;
            default: return false;
        }
    }

    private Device? Find(nint e) => ei_event_get_device(e) is var h ? _devices.Find(d => d.Handle == h) : null;

    // ---- playing ----

    /// <summary>The desktop's screens, as this connection may use them.</summary>
    public List<ScreenRect> Regions { get { lock (_lock) return [.. _devices.Where(d => (d.Can & Can.Absolute) != 0).SelectMany(d => d.Regions).Distinct()]; } }
    public bool Has(Can c) { lock (_lock) return !_gone && _devices.Any(d => d.Ready && (d.Can & c) != 0); }

    public bool PlayMove(int x, int y) => Play(Can.Absolute, d => ei_device_pointer_motion_absolute(d, x + 0.5, y + 0.5), x, y);
    public bool PlayButton(int button, bool down) => Play(Can.Button, d => ei_device_button_button(d, (uint)button, down));
    public bool PlayKey(int key, bool down) => Play(Can.Keyboard, d => ei_device_keyboard_key(d, (uint)key, down));
    public bool PlayWheel(int amount, bool sideways) => Play(Can.Scroll, d => ei_device_scroll_discrete(d, sideways ? amount : 0, sideways ? 0 : -amount));

    private bool Play(Can what, Action<nint> f, int? x = null, int y = 0)
    {
        lock (_lock)
        {
            if (_gone) return false;
            // Some desktops make one pointer device for each screen.
            var d = _devices.Find(d => d.Ready && (d.Can & what) != 0 && (x is not { } px || d.Regions.Any(r => r.Has(px, y))));
            if (d is null) return false;
            f(d.Handle);
            ei_device_frame(d.Handle, ei_now(_ei));
            return true;
        }
    }

    public void Dispose()
    {
        if (_stop) return;
        _stop = true;
        byte b = 0;
        if (!_gone) X.write(_wake[1], &b, 1);
        if (Thread.CurrentThread != _thread) _thread.Join(2000);
    }

    private const string Lib = "libei.so.1";
    [DllImport(Lib)] private static extern nint ei_new_sender(nint user);
    [DllImport(Lib)] private static extern nint ei_new_receiver(nint user);
    [DllImport(Lib)] private static extern nint ei_unref(nint ei);
    [DllImport(Lib)] private static extern void ei_configure_name(nint ei, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Lib)] private static extern int ei_setup_backend_fd(nint ei, int fd);
    [DllImport(Lib)] private static extern int ei_get_fd(nint ei);
    [DllImport(Lib)] private static extern void ei_dispatch(nint ei);
    [DllImport(Lib)] private static extern ulong ei_now(nint ei);
    [DllImport(Lib)] private static extern nint ei_get_event(nint ei);
    [DllImport(Lib)] private static extern nint ei_event_unref(nint e);
    [DllImport(Lib)] private static extern int ei_event_get_type(nint e);
    [DllImport(Lib)] private static extern nint ei_event_get_seat(nint e);
    [DllImport(Lib)] private static extern nint ei_event_get_device(nint e);
    [DllImport(Lib)] private static extern void ei_seat_bind_capabilities(nint seat, nint a, nint b, nint c, nint d, nint e, nint end); // takes any number, up to a zero
    [DllImport(Lib)] private static extern nint ei_device_ref(nint d);
    [DllImport(Lib)] private static extern nint ei_device_unref(nint d);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] private static extern bool ei_device_has_capability(nint d, int cap);
    [DllImport(Lib)] private static extern nint ei_device_get_region(nint d, nuint index);
    [DllImport(Lib)] private static extern double ei_region_get_physical_scale(nint r);
    [DllImport(Lib)] private static extern uint ei_event_keyboard_get_xkb_mods_locked(nint e);
    [DllImport(Lib)] private static extern uint ei_region_get_x(nint r);
    [DllImport(Lib)] private static extern uint ei_region_get_y(nint r);
    [DllImport(Lib)] private static extern uint ei_region_get_width(nint r);
    [DllImport(Lib)] private static extern uint ei_region_get_height(nint r);
    [DllImport(Lib)] private static extern void ei_device_start_emulating(nint d, uint sequence);
    [DllImport(Lib)] private static extern void ei_device_frame(nint d, ulong time);
    [DllImport(Lib)] private static extern void ei_device_pointer_motion_absolute(nint d, double x, double y);
    [DllImport(Lib)] private static extern void ei_device_button_button(nint d, uint button, [MarshalAs(UnmanagedType.U1)] bool down);
    [DllImport(Lib)] private static extern void ei_device_keyboard_key(nint d, uint key, [MarshalAs(UnmanagedType.U1)] bool down);
    [DllImport(Lib)] private static extern void ei_device_scroll_discrete(nint d, int x, int y);
    [DllImport(Lib)] private static extern double ei_event_pointer_get_dx(nint e);
    [DllImport(Lib)] private static extern double ei_event_pointer_get_dy(nint e);
    [DllImport(Lib)] private static extern uint ei_event_button_get_button(nint e);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] private static extern bool ei_event_button_get_is_press(nint e);
    [DllImport(Lib)] private static extern uint ei_event_keyboard_get_key(nint e);
    [DllImport(Lib)] [return: MarshalAs(UnmanagedType.U1)] private static extern bool ei_event_keyboard_get_key_is_press(nint e);
    [DllImport(Lib)] private static extern double ei_event_scroll_get_dx(nint e);
    [DllImport(Lib)] private static extern double ei_event_scroll_get_dy(nint e);
    [DllImport(Lib)] private static extern int ei_event_scroll_get_discrete_dx(nint e);
    [DllImport(Lib)] private static extern int ei_event_scroll_get_discrete_dy(nint e);
}
