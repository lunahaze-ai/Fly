using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Fly;

/// <summary>
/// The real mouse and keyboard, through low-level hooks, and made-up input through SendInput.
/// The hooks exist only while sharing is on. They have a thread of their own, because every movement on this computer
/// waits for their answer. Made-up input from any program is never passed on, so two computers can't go in circles.
/// Windows keeps programs like this one away from the lock screen, UAC prompts and windows that run as administrator.
/// </summary>
internal sealed unsafe class WindowsInput : IInputSystem
{
    private readonly Lock _lock = new();
    private volatile InputSource? _source;
    private volatile ScreenMap? _screens;
    private SynchronizationContext? _hooks; // posts to the hook thread
    private Thread? _thread;

    private readonly Action? _attach;

    /// <param name="attach">Runs first on the hook thread, to move it to another desktop.</param>
    public WindowsInput(Action? attach = null)
    {
        _attach = attach;
        _rings = new(attach);
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnScreens;
    }
    /// <summary>Changes a setting of Windows, so tests leave it out.</summary>
    public ShownPointer? Pointer { get; init; }
    private (int, int) _seen;

    private void OnScreens(object? s, EventArgs e) { _screens = null; _source?.Return(); }

    public ScreenMap Screens => _screens ??= new([.. Screen.AllScreens.Select(s => s.Bounds).Select(b => new ScreenRect(b.Left, b.Top, b.Right, b.Bottom, Scale(b)))]);
    private static int Scale(Rectangle b) => GetDpiForMonitor(MonitorFromPoint(new(b.Left + b.Width / 2, b.Top + b.Height / 2), 2), 0, out int dpi, out _) == 0 ? dpi * 100 / 96 : 100;
    public (int X, int Y) Position => GetCursorPos(out var p) ? (p.X, p.Y) : (0, 0);

    // ---- the real mouse and keyboard ----

    public void Listen(InputSource? source)
    {
        lock (_lock)
        {
            _source = source;
            if (source is null)
            {
                _hooks?.Post(_ => Application.ExitThread(), null);
                _thread?.Join(2000);
                _rings.Stop();
                if (_attach is null) Pointer?.Dispose(); // the service only goes to another desktop
                (_hooks, _thread) = (null, null);
                return;
            }
            if (_thread is not null) return;
            using var ready = new ManualResetEventSlim();
            _thread = new Thread(() => Hook(ready)) { IsBackground = true, Name = "Input", Priority = ThreadPriority.Highest };
            _thread.SetApartmentState(_attach is null ? ApartmentState.STA : ApartmentState.MTA); // STA makes a window, which ties the thread to its desktop
            _thread.Start();
            ready.Wait(5000);
            _rings.Start();
        }
    }

    private Blank? _blank; // hook thread only
    private readonly RingThread _rings;
    private IntPtr _mouse, _keyboard;
    private long _heard;
    private HookProc? _onMouse, _onKey; // kept, or the garbage collector would take them from under Windows

    private void Hook(ManualResetEventSlim ready)
    {
        _attach?.Invoke();
        SynchronizationContext.SetSynchronizationContext(_hooks = new WindowsFormsSynchronizationContext());
        (_onMouse, _onKey) = (OnMouse, OnKey);
        SetHooks();
        // Tells when the lock screen, Ctrl+Alt+Del or a UAC prompt comes up. The hooks see nothing there, not even a release.
        WinEventProc onSwitch = (_, _, _, _, _, _, _) => Interrupted?.Invoke();
        var switches = SetWinEventHook(0x0020, 0x0020, 0, onSwitch, 0, 0, 0);
        using var watch = new System.Windows.Forms.Timer { Interval = 1000 };
        watch.Tick += (_, _) => { CheckHooks(); LookForEdge(); LookForPointer(); };
        watch.Start();
        // While an administrator's window is in front, the hooks hear nothing, but Windows still tells where the pointer is.
        _blind = new() { Interval = 15 };
        _blind.Tick += (_, _) => Blind();
        WinEventProc onFront = (_, _, _, _, _, _, _) => LookForEdge();
        var fronts = SetWinEventHook(0x0003, 0x0003, 0, onFront, 0, 0, 0);
        LookForEdge();
        ready.Set();
        Application.Run();
        UnhookWinEvent(switches);
        UnhookWinEvent(fronts);
        GC.KeepAlive(onSwitch);
        GC.KeepAlive(onFront);
        _blind.Dispose();
        Unhook();
        _blank?.Dispose();
        _focus?.Dispose();
        (_blank, _focus) = (null, null);
    }

    /// <summary>Also sees the movements that the service for the lock screen makes.</summary>
    private void LookForPointer()
    {
        if (Pointer is null) return;
        Pointer.Check();
        var at = Position;
        if (at != _seen && _seen != default && _source is { Away: false }) Pointer.Moves(Environment.TickCount64);
        _seen = at;
    }

    private void SetHooks()
    {
        var module = GetModuleHandle(null);
        _mouse = SetWindowsHookEx(14, _onMouse!, module, 0);
        _keyboard = SetWindowsHookEx(13, _onKey!, module, 0);
        _heard = Environment.TickCount64;
        Hooked = _mouse != 0 && _keyboard != 0;
    }

    // ---- an administrator's window in front, here. All of it on the hook thread. ----

    private System.Windows.Forms.Timer? _blind;
    private BlindEdge? _edge;
    private (int X, int Y, int Dx, int Dy, long Until)? _going; // waits for the focus
    private IntPtr _before; // had the focus before the pointer went over

    private void LookForEdge()
    {
        bool blind = _attach is null && _source is { Away: false } && !SeesKeys;
        if (blind == _blind!.Enabled || _going is not null) return;
        (_edge ??= new(this)).Forget();
        _blind.Enabled = blind;
    }

    private void Blind()
    {
        long now = Environment.TickCount64;
        if (_source is not { Away: false } s) { (_blind!.Enabled, _going) = (false, null); return; }
        if (_going is { } g)
        {
            if (Free) _going = null;
            else if (now < g.Until) return;
            else { (_going, _refused) = (null, now + 1000); _focus?.Hide(); s.Stay(); return; }
            _blind!.Enabled = false;
            int[] buttons = [1, 2, 4, 5, 6];
            if (!buttons.Any(Down)) s.Go(g.X, g.Y, g.Dx, g.Dy, Modifiers.Where(k => Down(KeyCode.Vk(k))));
            return;
        }
        var (x, y) = Position;
        if (_edge!.Look(x, y, s.Way, SystemSetup.Idle().TotalMilliseconds) is not { } push || now < _refused) return;
        if (SeesKeys) { _blind!.Enabled = false; return; }
        if (Dragging || !s.Wants(x, y, push.X, push.Y)) return;
        _before = GetForegroundWindow();
        _going = (x, y, push.X, push.Y, now + 200);
        ComeToFront();
        Blind(); // mostly it is done by now
    }

    private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;
    private static readonly int[] Modifiers =
    [
        KeyCode.Make(0x2A, false, 0xA0), KeyCode.Make(0x36, false, 0xA1), KeyCode.Make(0x1D, false, 0xA2), KeyCode.Make(0x1D, true, 0xA3),
        KeyCode.Make(0x38, false, 0xA4), KeyCode.Make(0x38, true, 0xA5), KeyCode.Make(0x5B, true, 0x5B), KeyCode.Make(0x5C, true, 0x5C),
    ];

    /// <summary>The window in front is being moved, marks text or shows a menu. Windows doesn't tell about the button itself.</summary>
    private static bool Dragging
    {
        get
        {
            var i = new ThreadInfo { Size = sizeof(ThreadInfo) };
            return GetGUIThreadInfo(0, ref i) && (i.Capture != 0 || (i.Flags & 0x16) != 0);
        }
    }

    /// <summary>The mouse is back: whoever typed in that window can go on.</summary>
    private void GiveBack()
    {
        if (_before == 0) return;
        var t = new System.Windows.Forms.Timer { Interval = 150 }; // Windows must have moved the pointer and got the held keys before, see Unpark and Adopt
        t.Tick += (_, _) =>
        {
            t.Dispose();
            if (_source is { Away: true } || _before == 0) return;
            if (_focus is { Visible: true } && GetForegroundWindow() == _focus.Handle) { SetForegroundWindow(_before); _focus.Hide(); }
            _before = 0;
        };
        t.Start();
    }

    private struct ThreadInfo { public int Size, Flags; public IntPtr Active, Focus, Capture, Menu, Moving, Caret; public Area CaretAt; }
    [DllImport("user32")] private static extern bool GetGUIThreadInfo(uint thread, ref ThreadInfo info);

    internal bool Hooked { get; private set; }

    private void Unhook() { UnhookWindowsHookEx(_mouse); UnhookWindowsHookEx(_keyboard); }

    /// <summary>Windows drops a hook without a word when it once answers too late. Then input is seen by Windows, but not here.</summary>
    private void CheckHooks()
    {
        if (_source is { Away: true } && Environment.TickCount64 - _heard < 2000) KeepAwake();
        if (_source is { Away: true } && (!OnDesktop || !SeesKeys)) { Interrupted?.Invoke(); return; }
        var idle = SystemSetup.Idle().TotalMilliseconds;
        if (Environment.TickCount64 - idle < _heard + 1500) return;
        _source?.Return();
        Unhook();
        SetHooks();
    }

    private IntPtr OnMouse(int code, IntPtr message, IntPtr data)
    {
        if (code == 0)
        {
            _heard = Environment.TickCount64;
            var m = (MouseData*)data;
            if ((m->Flags & 3) == 0 && _source is { } s && Mouse(s, (int)message, m)) return 1;
        }
        return CallNextHookEx(0, code, message, data);
    }

    private static bool Mouse(InputSource s, int message, MouseData* m)
    {
        int high = m->Data >> 16;
        switch (message)
        {
            case 0x200: return GetCursorPos(out var p) && s.Move(p.X, p.Y, m->X, m->Y);
            case 0x201 or 0x202: return s.Button(1, message == 0x201);
            case 0x204 or 0x205: return s.Button(2, message == 0x204);
            case 0x207 or 0x208: return s.Button(3, message == 0x207);
            case 0x20B or 0x20C: return s.Button(high == 2 ? 5 : 4, message == 0x20B);
            case 0x20A: return s.Wheel(high, false);
            case 0x20E: return s.Wheel(high, true);
            default: return false;
        }
    }

    private IntPtr OnKey(int code, IntPtr message, IntPtr data)
    {
        if (code == 0)
        {
            _heard = Environment.TickCount64;
            var k = (KeyData*)data;
            if ((k->Flags & 0x12) == 0 && _source is { } s)
            {
                // Windows makes up an extra Ctrl for AltGr. The other computer makes its own, if its layout has AltGr.
                bool madeUp = (k->Scan & 0x200) != 0;
                if (madeUp ? s.Away : s.Key(KeyCode.Make(k->Scan, (k->Flags & 1) != 0, k->Vk), (k->Flags & 0x80) == 0, _heard)) return 1;
            }
        }
        return CallNextHookEx(0, code, message, data);
    }

    // The pointer waits in the middle of the main screen, where it can move in all directions, under a window that hides it.
    public void Park() => _hooks?.Post(_ =>
    {
        if (_source is not { Away: true }) return;
        if (new[] { 0x12, 0x5B, 0x5C }.Any(k => (GetAsyncKeyState(k) & 0x8000) != 0)) KeepMenusShut(); // its release will be seen here
        var b = Screen.PrimaryScreen!.Bounds;
        (_blank ??= new Blank()).ShowAt(b.Left + b.Width / 2, b.Top + b.Height / 2);
        SetCursorPos(b.Left + b.Width / 2, b.Top + b.Height / 2);
    }, null);

    public void Unpark(int x, int y) => _hooks?.Post(_ =>
    {
        if (_source is { Away: true }) return; // already gone again
        _blank?.Hide();
        SetCursorPos(x, y);
        GiveBack();
    }, null);

    public void ShowArrival() => _rings.Do(r => r.Start(Ring));
    public void Steady(bool on) => Steadiness.Use(on);
    public ArrivalLook Ring { get; set; } = new();
    internal void ShowEffectNow() => _rings.Do(r => r.ShowNow(Ring)); // also over a full-screen program, for tests
    internal void OnHookThread(Action a) => _hooks?.Post(_ => a(), null);

    /// <summary>A small window that can't be seen and shows no pointer. Clicks never reach it: they are on the other computer.</summary>
    private sealed class Blank : Form
    {
        private const int Side = 32;
        private readonly IntPtr _none;
        public Blank()
        {
            (FormBorderStyle, ShowInTaskbar, TopMost, StartPosition, Opacity, Text) = (FormBorderStyle.None, false, true, FormStartPosition.Manual, 0.01, "Fly pointer cover");
            AutoScaleMode = AutoScaleMode.None;
            var and = new byte[128]; Array.Fill(and, (byte)0xFF);
            Cursor = new Cursor(_none = CreateCursor(0, 0, 0, 32, 32, and, new byte[128]));
        }
        public void ShowAt(int x, int y) { Bounds = new Rectangle(x - Side / 2, y - Side / 2, Side, Side); Show(); }
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x08000080; return p; } } // never active, not in Alt+Tab
        protected override void Dispose(bool all) { base.Dispose(all); DestroyCursor(_none); }
    }

    public event Action? Interrupted;

    public bool OnDesktop
    {
        get
        {
            var d = OpenInputDesktop(0, false, 0x0100); // refused for the desktop of the lock screen and UAC
            if (d == 0) return false;
            CloseDesktop(d);
            return true;
        }
    }

    /// <summary>Windows hides keys that go to a program with more rights than this one.</summary>
    public bool SeesKeys
    {
        get
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out int id);
            return id == 0 || id == Environment.ProcessId || SeesKeysOf(id);
        }
    }

    public InFront Front(int x, int y) => Front(GetForegroundWindow(), x, y);

    internal static InFront Front(IntPtr w, int x, int y)
    {
        var m = new MonitorInfo { Size = sizeof(MonitorInfo) };
        if (w == 0 || !GetMonitorInfo(MonitorFromPoint(new Point(x, y), 2), ref m) || !GetWindowRect(w, out var r)) return InFront.Windows;
        if (r.Left > m.All.Left || r.Top > m.All.Top || r.Right < m.All.Right || r.Bottom < m.All.Bottom) return InFront.Windows;
        const int Caption = 0xC00000;
        if (IsZoomed(w) && (GetWindowLong(w, -16) & Caption) == Caption) return InFront.Windows; // only large, with the taskbar hidden
        var name = stackalloc char[16];
        if (new string(name, 0, GetClassName(w, name, 16)) is "Progman" or "WorkerW") return InFront.Windows; // the desktop itself
        var c = new CursorInfo { Size = sizeof(CursorInfo) };
        bool hidden = GetCursorInfo(ref c) && c.Flags == 0;
        var all = SystemInformation.VirtualScreen;
        bool held = GetClipCursor(out var clip) && (clip.Left > all.Left || clip.Top > all.Top || clip.Right < all.Right || clip.Bottom < all.Bottom);
        return hidden || held ? InFront.Game : InFront.FullScreen;
    }

    private struct Area { public int Left, Top, Right, Bottom; }
    private struct MonitorInfo { public int Size; public Area All, Work; public int Flags; }
    private struct CursorInfo { public int Size, Flags; public IntPtr Cursor; public int X, Y; }
    [DllImport("user32", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32")] private static extern bool GetWindowRect(IntPtr window, out Area r);
    [DllImport("user32")] private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32", EntryPoint = "GetClassNameW")] private static extern int GetClassName(IntPtr window, char* name, int size);
    [DllImport("user32")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32")] private static extern bool GetClipCursor(out Area r);

    internal static bool SeesKeysOf(int process)
    {
        var p = OpenProcess(0x1000, false, process);
        if (p == 0) return Marshal.GetLastPInvokeError() != 5;
        try { return Level(p) is not { } level || level <= (_ownLevel ??= Level(-1) ?? int.MaxValue); }
        finally { CloseHandle(p); }
    }
    private static int? _ownLevel;

    /// <summary>A process's integrity level: 0x2000 for normal programs, 0x3000 for administrators. The highest if Windows won't tell.</summary>
    internal static int? Level(IntPtr process)
    {
        if (!OpenProcessToken(process, 8, out var token)) return Marshal.GetLastPInvokeError() == 5 ? int.MaxValue : null;
        try
        {
            var b = stackalloc byte[128];
            if (!GetTokenInformation(token, 25, b, 128, out _)) return null;
            byte* sid = *(byte**)b;
            return *(int*)(sid + 8 + 4 * (sid[1] - 1));
        }
        finally { CloseHandle(token); }
    }

    // ---- made-up input ----

    /// <summary>As .NET's Console.CapsLock does it.</summary>
    public (bool Caps, bool Num)? Locks => ((GetKeyState(0x14) & 1) != 0, (GetKeyState(0x90) & 1) != 0);

    /// <summary>The hook kept the press from Windows, so Windows gets one now. The release will be the real one.</summary>
    public void Adopt(int code, bool down) => Key(code, down);

    /// <summary>A key that no program knows, pressed in between. AutoHotkey does the same.</summary>
    public void KeepMenusShut()
    {
        Send(new Input { Type = 1, KeyVk = 0xE8 });
        Send(new Input { Type = 1, KeyVk = 0xE8, KeyFlags = 0x0002 });
    }

    public bool IsDown(int k) => (GetAsyncKeyState(k < 0 ? -k switch { 1 => 1, 2 => 2, 3 => 4, 4 => 5, _ => 6 } : Here(k)) & 0x8000) != 0;

    /// <summary>The number of the key at this place in this computer's layout, which may differ from the other one's.</summary>
    private static int Here(int code) =>
        KeyCode.Scan(code) != 0 && MapVirtualKey((uint)(KeyCode.Scan(code) | (KeyCode.Extended(code) ? 0xE000 : 0)), 3) is not 0 and var vk ? (int)vk : KeyCode.Vk(code);

    private long _awake;

    /// <summary>
    /// Counts as use for the screen's and the computer's own timers. Made-up input doesn't turn a dark screen on, and input
    /// that goes to the other computer may not keep this one awake.
    /// </summary>
    private void KeepAwake()
    {
        long now = Environment.TickCount64;
        if (now - _awake < 5000 && _awake != 0) return;
        _awake = now;
        SetThreadExecutionState(3);
    }

    public bool MoveTo(int x, int y)
    {
        KeepAwake();
        Pointer?.Moves(Environment.TickCount64);
        var before = Position;
        var (nx, ny) = Absolute(x, y, Screens.Bounds);
        if (!Send(new Input { Type = 0, X = nx, Y = ny, MouseFlags = 0x0001 | 0x4000 | 0x8000 })) return false;
        if (before == (x, y) || Position != before) return _stuck.Moved();
        // In front of an administrator's window Windows says yes and does nothing, whichever way the pointer is moved.
        if (!SeesKeys)
        {
            if (!TakeFocus()) return false;
            Send(new Input { Type = 0, X = nx, Y = ny, MouseFlags = 0x0001 | 0x4000 | 0x8000 });
            return Position != before;
        }
        return Clipped(x, y) ? _stuck.Moved() : _stuck.Still(Environment.TickCount64);
    }

    private Focus? _focus; // hook thread only
    private long _refused;

    /// <summary>
    /// Brings a window of this program to the front, so that an administrator's window no longer is and the pointer lives again.
    /// Windows doesn't always allow that.
    /// </summary>
    private bool TakeFocus()
    {
        if (_attach is not null || Environment.TickCount64 < _refused || _hooks is not { } hooks) return false;
        hooks.Post(_ => ComeToFront(), null);
        for (int i = 0; i < 20; i++)
        {
            Thread.Sleep(10);
            if (Free) return true;
        }
        _refused = Environment.TickCount64 + 1000;
        hooks.Post(_ => _focus?.Hide(), null);
        return false;
    }

    private void ComeToFront()
    {
        _focus ??= new Focus();
        _focus.Show();
        SetForegroundWindow(_focus.Handle);
    }

    /// <summary>While Windows changes the window in front, there is none for a moment.</summary>
    private bool Free => GetForegroundWindow() != 0 && SeesKeys;

    /// <summary>Nobody sees it, and it goes as soon as another window is used.</summary>
    private sealed class Focus : Form
    {
        public Focus()
        {
            (FormBorderStyle, ShowInTaskbar, StartPosition, Opacity, Text) = (FormBorderStyle.None, false, FormStartPosition.Manual, 0.01, "Fly");
            AutoScaleMode = AutoScaleMode.None;
            Bounds = new Rectangle(Screen.PrimaryScreen!.Bounds.Location, new Size(1, 1));
        }
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x80; return p; } } // not in Alt+Tab
        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); Hide(); }
    }

    private readonly Stuck _stuck = new();

    /// <summary>A program, such as a game, holds the pointer in a part of the screen that this place is not in.</summary>
    private static bool Clipped(int x, int y) => GetClipCursor(out var r) && (x < r.Left || y < r.Top || x >= r.Right || y >= r.Bottom);

    /// <summary>
    /// Notices a pointer that doesn't move whatever Windows says, so that the mouse goes home and doesn't seem dead.
    /// Not at the first time: a program may just have put the pointer back.
    /// </summary>
    internal sealed class Stuck
    {
        private const int Times = 10, After = 400;
        private int _times;
        private long _since;
        public bool Moved() { _times = 0; return true; }
        /// <returns>False: give up.</returns>
        public bool Still(long now)
        {
            if (_times++ == 0) _since = now;
            return _times < Times || now - _since < After;
        }
    }

    /// <summary>Windows wants 0 to 65535 across all screens and rounds down. This rounds up, which gives back the exact pixel.</summary>
    internal static (int, int) Absolute(int x, int y, ScreenRect b)
    {
        static int Part(int at, int size) => (int)((at * 65536L + size - 1) / size);
        return (Part(x - b.Left, b.Right - b.Left), Part(y - b.Top, b.Bottom - b.Top));
    }

    public bool Button(int button, bool down) => Send(button switch
    {
        1 => new Input { MouseFlags = down ? 0x0002 : 0x0004 },
        2 => new Input { MouseFlags = down ? 0x0008 : 0x0010 },
        3 => new Input { MouseFlags = down ? 0x0020 : 0x0040 },
        _ => new Input { MouseFlags = down ? 0x0080 : 0x0100, MouseValue = button - 3 },
    });

    public bool Wheel(int amount, bool sideways) => Send(new Input { MouseFlags = sideways ? 0x1000 : 0x0800, MouseValue = amount });

    public bool Key(int code, bool down)
    {
        int vk = KeyCode.Vk(code), scan = KeyCode.Scan(code);
        // Keys whose place is missing or shared with another key: Pause, Print Screen, Num Lock, volume and browser keys.
        bool byNumber = scan == 0 || vk is 0x13 or 0x2C or 0x90 or >= 0xA6 and <= 0xB7;
        return Send(new Input
        {
            Type = 1,
            KeyVk = (ushort)(byNumber ? vk : 0),
            KeyScan = (ushort)scan,
            KeyFlags = (byNumber ? 0 : 0x0008) | (KeyCode.Extended(code) ? 0x0001 : 0) | (down ? 0 : 0x0002),
        });
    }

    private static bool Send(Input i) => SendInput(1, &i, sizeof(Input)) == 1;

    public void Dispose()
    {
        Listen(null);
        Pointer?.Dispose();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnScreens;
    }

    // Offsets for 64-bit Windows: the mouse and the keyboard share the bytes after the type.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(8)] public int X;
        [FieldOffset(12)] public int Y;
        [FieldOffset(16)] public int MouseValue;
        [FieldOffset(20)] public int MouseFlags;
        [FieldOffset(8)] public ushort KeyVk;
        [FieldOffset(10)] public ushort KeyScan;
        [FieldOffset(12)] public int KeyFlags;
    }
    private readonly record struct MouseData(int X, int Y, int Data, int Flags, int Time, nint Extra);
    private readonly record struct KeyData(int Vk, int Scan, int Flags, int Time, nint Extra);
    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);

    [DllImport("user32", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int type, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32", SetLastError = true)] private static extern uint SendInput(uint count, Input* inputs, int size);
    private delegate void WinEventProc(IntPtr hook, uint what, IntPtr window, int id, int child, uint thread, uint time);
    [DllImport("user32")] private static extern IntPtr SetWinEventHook(uint from, uint to, IntPtr module, WinEventProc proc, uint process, uint thread, uint flags);
    [DllImport("user32")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32")] private static extern uint MapVirtualKey(uint code, uint kind);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32")] private static extern short GetKeyState(int vk);
    [DllImport("user32")] private static extern IntPtr MonitorFromPoint(Point p, uint flags);
    [DllImport("shcore")] private static extern int GetDpiForMonitor(IntPtr monitor, int kind, out int x, out int y);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("kernel32", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32", SetLastError = true)] private static extern bool GetTokenInformation(IntPtr token, int kind, byte* data, int size, out int needed);
    [DllImport("kernel32")] private static extern uint SetThreadExecutionState(uint what);
    [DllImport("user32")] private static extern bool GetCursorPos(out Point p);
    [DllImport("user32")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] private static extern IntPtr CreateCursor(IntPtr module, int hotX, int hotY, int width, int height, byte[] and, byte[] xor);
    [DllImport("user32")] private static extern bool DestroyCursor(IntPtr cursor);
}
