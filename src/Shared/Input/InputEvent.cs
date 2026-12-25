using System.Buffers.Binary;

namespace Fly;

internal enum InputKind : byte { Enter = 1, Leave, Move, Button, Wheel, Key, SumX, SumY }

/// <summary>
/// One mouse or keyboard event on its way to the other computer: 9 bytes.
/// Enter: A = where along the edge (0 to 65535), B = the edge it left through + visit * 4, see <see cref="Arrival"/>. Move: A, B = pixels there.
/// Button: A = 1 left, 2 right, 3 middle, 4 and 5 the extra ones. Wheel: A = amount, B = 1 when sideways.
/// SumX and SumY, only next to an <see cref="InputLane"/>: A = movements since the last other event, B = all of them together.
/// Key: A = <see cref="KeyCode"/>. Button and Key: B = 1 when pressed.
/// </summary>
internal readonly record struct InputEvent(InputKind Kind, int A = 0, int B = 0)
{
    public const int Size = 9, MaxBatch = 128;

    public void Write(Span<byte> to)
    {
        to[0] = (byte)Kind;
        BinaryPrimitives.WriteInt32BigEndian(to[1..], A);
        BinaryPrimitives.WriteInt32BigEndian(to[5..], B);
    }

    /// <summary>Checked, because the numbers go straight to the system.</summary>
    public static InputEvent Read(ReadOnlySpan<byte> from)
    {
        var e = new InputEvent((InputKind)from[0], BinaryPrimitives.ReadInt32BigEndian(from[1..]), BinaryPrimitives.ReadInt32BigEndian(from[5..]));
        bool ok = e.Kind switch
        {
            InputKind.Enter => e.A is >= 0 and <= 65535 && e.B >= 0,
            InputKind.Leave => true,
            InputKind.Move => e.A is > -100_000 and < 100_000 && e.B is > -100_000 and < 100_000,
            InputKind.Button => e.A is >= 1 and <= 5 && e.B is 0 or 1,
            InputKind.Wheel => e.A is > -100_000 and < 100_000 && e.B is 0 or 1,
            InputKind.SumX or InputKind.SumY => e.A > 0 && e.B is > -1_000_000_000 and < 1_000_000_000,
            InputKind.Key => e.A is > 0 and <= 0xFFFFFF && e.B is 0 or 1,
            _ => false,
        };
        return ok ? e : throw new ProtocolException("Bad input event.");
    }
}

/// <summary>
/// What the other computer has to know when the mouse arrives, packed into the number of the visit. Versions before 0.6
/// send only the count, so everything else is zero then, and they return the number as it is.
/// </summary>
/// <param name="Locks">Caps Lock and Num Lock, or null when the system doesn't tell.</param>
/// <param name="Scale">Of the screen that the mouse left, in percent. 0: unknown.</param>
/// <param name="Jump">By the shortcut, not through the edge.</param>
internal readonly record struct Arrival(int Count, (bool Caps, bool Num)? Locks, int Scale, bool Jump)
{
    private const int Step = 25; // percent

    public int Pack() => Count & 0xFFFFF | (Locks is { } l ? 1 << 20 | (l.Caps ? 1 << 21 : 0) | (l.Num ? 1 << 22 : 0) : 0)
        | Math.Clamp((Scale + Step / 2) / Step, 1, 31) << 23 | (Jump ? 1 << 28 : 0);

    public static Arrival Read(int visit) => new(visit & 0xFFFFF, (visit & 1 << 20) != 0 ? ((visit & 1 << 21) != 0, (visit & 1 << 22) != 0) : null, (visit >> 23 & 31) * Step, (visit & 1 << 28) != 0);
}

/// <summary>A key by its place on the keyboard, so that each computer applies its own layout, and by its Windows number for keys that have no place.</summary>
internal static class KeyCode
{
    /// <summary>Windows marks the right Shift key as extended, but no keyboard sends it that way, and playing it like that does nothing.</summary>
    public static int Make(int scan, bool extended, int vk) => scan & 0xFF | (extended && vk != 0xA1 ? 0x100 : 0) | (vk & 0xFF) << 16;
    public static int Scan(int code) => code & 0xFF;
    public static bool Extended(int code) => (code & 0x100) != 0;
    public static int Vk(int code) => code >> 16 & 0xFF;

    public static readonly int CapsLock = Make(0x3A, false, 0x14), NumLock = Make(0x45, true, 0x90);
    public static bool IsLock(int code) => Vk(code) is 0x14 or 0x90 || Vk(code) == 0 && (code & 0x1FF) == 0x3A;
    /// <summary>Alt and the Windows key open a menu when they are released and nothing else was pressed.</summary>
    public static bool OpensMenu(int code) => Vk(code) is 0x12 or 0xA4 or 0xA5 or 0x5B or 0x5C;
    /// <summary>Shift, Ctrl, Alt and the Windows key: they are held while the mouse does something.</summary>
    public static bool IsModifier(int code) => Vk(code) is 0x10 or 0x11 or >= 0xA0 and <= 0xA3 || OpensMenu(code);
}

/// <summary>Why the mouse or keyboard doesn't do what the user expects.</summary>
internal enum InputNotice
{
    /// <summary>The mouse can't leave this computer, because an administrator's window is in front.</summary>
    AdministratorHere,
    /// <summary>The other computer's mouse is here, but Windows lets it neither click nor type.</summary>
    CantType,
    /// <summary>The mouse came back, because the other computer is locked or shows a UAC prompt.</summary>
    PeerLocked,
    /// <summary>The mouse came back, because an administrator's window is in front there.</summary>
    PeerAdministrator,
    /// <summary>The other computer's mouse was here and had to go, because this computer is locked or shows a UAC prompt.</summary>
    LockedHere,
}

/// <summary>What the system has to offer for sharing the mouse and keyboard.</summary>
internal interface IInputSystem : IDisposable
{
    ScreenMap Screens { get; }
    (int X, int Y) Position { get; }
    // Each returns false when the system refuses, for example on the lock screen.
    bool MoveTo(int x, int y);
    bool Button(int button, bool down);
    bool Wheel(int amount, bool sideways);
    bool Key(int code, bool down);
    /// <summary>What the system says about a key now. Buttons are negative.</summary>
    bool IsDown(int codeOrButton);
    /// <summary>False while the lock screen or an administrator prompt (UAC) is up.</summary>
    bool OnDesktop { get; }
    /// <summary>
    /// False while a window is in front that belongs to an administrator's program. The system hides its keys from this program, so they
    /// would be typed on the wrong computer, and made-up keys and clicks do nothing there, without any error.
    /// </summary>
    bool SeesKeys { get; }
    /// <summary>The system took the mouse and keyboard away, for example for the lock screen. Releases may have been missed.</summary>
    event Action? Interrupted;
    /// <summary>Hides the pointer while it is on the other computer.</summary>
    void Park();
    void Unpark(int x, int y);
    /// <summary>Passes the real mouse and keyboard to the source from now on; null stops it.</summary>
    void Listen(InputSource? source);
    /// <summary>Whether Caps Lock and Num Lock are on, or null when the system doesn't tell.</summary>
    (bool Caps, bool Num)? Locks => null;
    /// <summary>A key that was pressed while the mouse was away came back with it, still held. Only Windows has to be told.</summary>
    void Adopt(int code, bool down) { }
    /// <summary>Alt or the Windows key is about to be released on this computer and must not open a menu.</summary>
    void KeepMenusShut() { }
    /// <summary>Shows for a moment where the pointer is. Doesn't wait.</summary>
    void ShowArrival() { }
    /// <summary>How <see cref="ShowArrival"/> does it.</summary>
    ArrivalLook Ring { set { } }
    /// <summary>Knows where the pointer is even when it hasn't come from the other computer.</summary>
    bool SeesPointer => true;
    /// <summary>What is in front on the screen at this place. Asked by the hook, so it must be quick.</summary>
    InFront Front(int x, int y) => InFront.Windows;
    /// <summary>The keyboard can be heard while the mouse is here, so the shortcut also works from here.</summary>
    bool HearsShortcut => true;
    /// <summary>The mouse goes between the computers now, so the system should save no power at the cost of delays. May take a moment.</summary>
    void Steady(bool on) { }
    /// <summary>What is missing before this works, for the settings page, or null.</summary>
    string? Problem => null;
    /// <summary>Whether the system lets this program move the pointer and type.</summary>
    bool CanPlay => true;
    /// <summary>Another program that does the same thing, or null.</summary>
    string? Rival() => Rivals.Find();
}
