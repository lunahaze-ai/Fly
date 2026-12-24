using System.Buffers.Binary;

namespace Fly;

internal enum InputKind : byte { Enter = 1, Leave, Move, Button, Wheel, Key }

/// <summary>
/// One mouse or keyboard event on its way to the other computer: 9 bytes.
/// Enter: A = where along the edge (0 to 65535), B = the edge it left through + visit number * 4. Move: A, B = pixels.
/// Button: A = 1 left, 2 right, 3 middle, 4 and 5 the extra ones. Wheel: A = amount, B = 1 when sideways.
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
            InputKind.Key => e.A is > 0 and <= 0xFFFFFF && e.B is 0 or 1,
            _ => false,
        };
        return ok ? e : throw new ProtocolException("Bad input event.");
    }
}

/// <summary>A key by its place on the keyboard, so that each computer applies its own layout, and by its Windows number for keys that have no place.</summary>
internal static class KeyCode
{
    /// <summary>Windows marks the right Shift key as extended, but no keyboard sends it that way, and playing it like that does nothing.</summary>
    public static int Make(int scan, bool extended, int vk) => scan & 0xFF | (extended && vk != 0xA1 ? 0x100 : 0) | (vk & 0xFF) << 16;
    public static int Scan(int code) => code & 0xFF;
    public static bool Extended(int code) => (code & 0x100) != 0;
    public static int Vk(int code) => code >> 16 & 0xFF;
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
    /// <summary>False while a window is in front whose keys the system hides from this program: they would be typed on the wrong computer.</summary>
    bool SeesKeys { get; }
    /// <summary>The system took the mouse and keyboard away, for example for the lock screen. Releases may have been missed.</summary>
    event Action? Interrupted;
    /// <summary>Hides the pointer while it is on the other computer.</summary>
    void Park();
    void Unpark(int x, int y);
    /// <summary>Passes the real mouse and keyboard to the source from now on; null stops it.</summary>
    void Listen(InputSource? source);
    /// <summary>What is missing before this works, for the settings page, or null.</summary>
    string? Problem => null;
    /// <summary>Whether the system lets this program move the pointer and type.</summary>
    bool CanPlay => true;
    /// <summary>Another program that does the same thing, or null.</summary>
    string? Rival() => Rivals.Find();
}
