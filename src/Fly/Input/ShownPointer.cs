using System.Runtime.InteropServices;

namespace Fly;

/// <summary>What <see cref="ShownPointer"/> needs from Windows.</summary>
internal interface IPointerSettings
{
    /// <summary>False when Windows draws no pointer, because it knows of no mouse.</summary>
    bool Shown { get; }
    bool RealMouse { get; }
    bool NumLock { get; }
    /// <summary>The flags of Mouse Keys now, or null when Windows doesn't tell. Setting them lasts until the user signs out at most.</summary>
    int? Keys { get; set; }
    /// <summary>Whether the user has Mouse Keys on in the Windows settings.</summary>
    bool Wanted { get; }
}

/// <summary>
/// Windows hides the pointer of a computer without a mouse, also while the other computer moves it. It shows it while Mouse Keys, which
/// moves the pointer with the number pad, is on. When the last mouse goes, the pointer goes too, and only switching Mouse Keys off
/// and on again brings it back. All of this ends with a real mouse, or with Fly.
/// </summary>
internal sealed class ShownPointer(IPointerSettings windows) : IDisposable
{
    private const int On = 1, Available = 2, Sign = 0x20, WithNumLock = 0x80, Settable = 0xFF;
    private const int Again = 5000;
    private readonly Lock _lock = new();
    private int? _was; // not null: it is on because of Fly
    private long _next;

    /// <summary>The other computer moves the pointer now. Quick when there is nothing to do.</summary>
    public void Moves(long now)
    {
        if (windows.Shown || !_lock.TryEnter()) return;
        try
        {
            if (now < _next || windows.Keys is not { } keys) return;
            _next = now + Again;
            keys &= Settable;
            if (_was is null && ((keys & On) == 0 || !windows.Wanted)) _was = keys & ~On;
            if ((keys & On) != 0) windows.Keys = keys & ~On;
            windows.Keys = _was is null ? keys : Quiet(keys);
        }
        finally { _lock.Exit(); }
    }

    /// <summary>From time to time.</summary>
    public void Check()
    {
        lock (_lock)
        {
            if (windows.RealMouse) { Restore(); return; }
            if (windows.Keys is not { } keys || (keys & On) == 0) return;
            keys &= Settable;
            if (_was is null && !windows.Wanted) _was = keys & ~On; // left on by a program that ended
            if (_was is not null && Quiet(keys) is var want && want != keys) windows.Keys = want;
        }
    }

    /// <summary>On, but the number pad goes on typing: it would move the pointer only in the state of Num Lock that isn't the present one.</summary>
    private int Quiet(int keys) => keys & ~(Sign | WithNumLock) | On | Available | (windows.NumLock ? 0 : WithNumLock);

    private void Restore()
    {
        if (_was is not { } was) return;
        _was = null;
        windows.Keys = was;
    }

    public void Dispose() { lock (_lock) Restore(); }
}

/// <param name="wanted">Takes the place of the user's own setting, for a program that runs as someone else.</param>
internal sealed unsafe class PointerSettings(bool? wanted = null) : IPointerSettings
{
    public bool Shown => GetSystemMetrics(19) != 0;
    public bool NumLock => (GetKeyState(0x90) & 1) != 0;
    public bool Wanted => wanted ?? Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Accessibility\MouseKeys", "Flags", null) is string s && int.TryParse(s, out int f) && (f & 1) != 0;

    public bool RealMouse
    {
        get
        {
            var all = stackalloc Device[64];
            int room = 64, n = GetRawInputDeviceList(all, &room, sizeof(Device));
            for (int i = 0; i < n; i++) if (all[i].Type == 0) return true;
            return n < 0; // can't tell, so leave everything as it is
        }
    }

    public int? Keys
    {
        get { var k = new MouseKeys { Size = sizeof(MouseKeys) }; return SystemParametersInfo(0x36, k.Size, &k, 0) ? k.Flags : null; }
        set
        {
            var k = new MouseKeys { Size = sizeof(MouseKeys) };
            if (value is not { } flags || !SystemParametersInfo(0x36, k.Size, &k, 0)) return;
            k.Flags = flags;
            SystemParametersInfo(0x37, k.Size, &k, 0); // 0: not saved
        }
    }

    private readonly record struct Device(IntPtr Handle, int Type);
    private struct MouseKeys { public int Size, Flags, MaxSpeed, TimeToMaxSpeed, CtrlSpeed, Reserved1, Reserved2; }
    [DllImport("user32")] private static extern int GetSystemMetrics(int what);
    [DllImport("user32")] private static extern short GetKeyState(int vk);
    [DllImport("user32")] private static extern int GetRawInputDeviceList(Device* list, int* count, int size);
    [DllImport("user32", EntryPoint = "SystemParametersInfoW")] private static extern bool SystemParametersInfo(int what, int size, MouseKeys* value, int how);
}
