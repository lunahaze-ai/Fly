using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Fly;

/// <summary>
/// Mouse and keyboard on whichever desktop is in front: the user's, the lock screen's or that of a UAC prompt. Needs the system's rights.
/// A thread sees and plays input only on the desktop it is attached to, so everything runs on one thread that follows along.
/// </summary>
internal sealed unsafe class EverywhereInput : IInputSystem
{
    private readonly WindowsInput _inner;
    private readonly BlockingCollection<Action> _work = [];
    private readonly Func<IntPtr> _open;
    private readonly System.Threading.Timer _follow;
    private readonly Lock _listening = new();
    private InputSource? _source;
    private volatile string? _hookedOn;

    /// <param name="open">Opens the desktop in front. Tests use one of their own.</param>
    public EverywhereInput(Func<IntPtr>? open = null, ShownPointer? pointer = null)
    {
        _open = open ?? (() => OpenInputDesktop(0, false, 0x10000000));
        _inner = new WindowsInput(() => _hookedOn = Attach()) { Pointer = pointer };
        new Thread(() => { foreach (var a in _work.GetConsumingEnumerable()) a(); }) { IsBackground = true, Name = "Play", Priority = ThreadPriority.Highest }.Start();
        _follow = new(_ => Follow(), null, 250, 250);
    }

    [ThreadStatic] private static IntPtr _desktop;

    /// <summary>Moves this thread to the desktop in front. Returns its name, or null when that isn't possible now.</summary>
    private string? Attach()
    {
        var d = _open();
        if (d == 0) return null;
        if (!SetThreadDesktop(d)) { CloseDesktop(d); return null; }
        if (_desktop != 0) CloseDesktop(_desktop);
        _desktop = d;
        var name = stackalloc char[128];
        return GetUserObjectInformation(d, 2, name, 254, out _) ? new string(name) : null;
    }

    private T Run<T>(Func<T> f)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try { _work.Add(() => { try { done.SetResult(f()); } catch (Exception e) { done.SetException(e); } }); }
        catch (InvalidOperationException) { return default!; } // closed
        return done.Task.GetAwaiter().GetResult();
    }

    private bool _gaveUp; // it waited once in vain, so what follows doesn't wait again. Only on the thread for made-up input

    /// <summary>
    /// While Windows changes from one desktop to the other, as after the password, nothing works for a moment. A slow computer needs
    /// longer. The other computer waits <see cref="InputLink.Patience"/> for an answer, so this has to be shorter.
    /// </summary>
    private bool Do(Func<bool> f) => Run(() =>
    {
        for (int i = 0; ; i++)
        {
            if (Attach() is not null && f()) { _gaveUp = false; return true; }
            if (_gaveUp || i == 60) { _gaveUp = true; return false; }
            Thread.Sleep(20);
        }
    });

    /// <summary>The desktop that the thread for made-up input is on.</summary>
    internal string? Desktop => Run(Attach);
    internal string? HookedOn => _hookedOn;

    private void Follow()
    {
        if (!_listening.TryEnter()) return;
        try
        {
            if (_source is null || Run(Attach) is not { } now || now == _hookedOn) return;
            _inner.Listen(null);
            _inner.Listen(_source);
        }
        finally { _listening.Exit(); }
    }

    public ScreenMap Screens => _inner.Screens;
    public (int X, int Y) Position => Run(() => { Attach(); return _inner.Position; });
    public bool MoveTo(int x, int y) => Do(() => _inner.MoveTo(x, y));
    public bool Button(int button, bool down) => Do(() => _inner.Button(button, down));
    public bool Wheel(int amount, bool sideways) => Do(() => _inner.Wheel(amount, sideways));
    public bool Key(int code, bool down) => Do(() => _inner.Key(code, down));
    public bool IsDown(int k) => Run(() => { Attach(); return _inner.IsDown(k); });
    public (bool Caps, bool Num)? Locks => Run(() => { Attach(); return _inner.Locks; });
    public void KeepMenusShut() => Do(() => { _inner.KeepMenusShut(); return true; });
    public void ShowArrival() => _inner.ShowArrival();
    public ArrivalLook Ring { set => _inner.Ring = value; }
    public void Steady(bool on) => _inner.Steady(on);
    public bool OnDesktop => Do(() => true);
    public bool SeesKeys => true;
    /// <summary>The lock screen and UAC prompts fill the screen, too, but nothing there needs the pointer to stay.</summary>
    public InFront Front(int x, int y) => Run(() => Attach() == "Default" ? _inner.Front(x, y) : InFront.Windows);
    public event Action? Interrupted { add { } remove { } } // a change of desktop is nothing special here
    public void Park() { }
    public void Unpark(int x, int y) { }
    public void Listen(InputSource? source) { lock (_listening) { _source = source; _inner.Listen(source); } }

    public void Dispose()
    {
        _follow.Dispose();
        lock (_listening) { _source = null; _inner.Dispose(); }
        _work.CompleteAdding();
    }

    [DllImport("user32")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32", SetLastError = true)] private static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32", EntryPoint = "GetUserObjectInformationW")] private static extern bool GetUserObjectInformation(IntPtr o, int what, char* into, int size, out int needed);
}
