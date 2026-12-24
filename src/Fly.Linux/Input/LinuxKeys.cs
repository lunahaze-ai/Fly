namespace Fly;

/// <summary>
/// Linux and Windows both number keys by their place on the keyboard. The numbers of the first 83 keys are the same;
/// the others are in this table. With places, each computer applies its own layout.
/// </summary>
internal static class LinuxKeys
{
    // Linux number, Windows place (0x100: extended), Windows key number where the place isn't enough.
    private static readonly (int Linux, int Place, int Vk)[] Table =
    [
        (14, 0x0E, 0x08), (29, 0x1D, 0xA2), (42, 0x2A, 0xA0), (54, 0x36, 0xA1), (56, 0x38, 0xA4), (69, 0x45, 0x90),
        (86, 0x56, 0), (87, 0x57, 0), (88, 0x58, 0), (89, 0x73, 0), (92, 0x79, 0), (93, 0x70, 0), (94, 0x7B, 0), (96, 0x11C, 0), (97, 0x11D, 0xA3),
        (98, 0x135, 0), (99, 0x137, 0x2C), (100, 0x138, 0xA5), (102, 0x147, 0), (103, 0x148, 0), (104, 0x149, 0), (105, 0x14B, 0), (106, 0x14D, 0),
        (107, 0x14F, 0), (108, 0x150, 0), (109, 0x151, 0), (110, 0x152, 0), (111, 0x153, 0), (113, 0x120, 0xAD), (114, 0x12E, 0xAE), (115, 0x130, 0xAF),
        (117, 0x59, 0), (119, 0x45, 0x13), (121, 0x7E, 0), (122, 0x72, 0x15), (123, 0x71, 0x19), (124, 0x7D, 0), (125, 0x15B, 0x5B), (126, 0x15C, 0x5C), (127, 0x15D, 0x5D),
        (158, 0x16A, 0xA6), (159, 0x169, 0xA7), (163, 0x119, 0xB0), (164, 0x122, 0xB3), (165, 0x110, 0xB1), (166, 0x124, 0xB2), (172, 0x132, 0xAC), (155, 0x16C, 0xB4), (140, 0x121, 0xB7),
        (183, 0x64, 0), (184, 0x65, 0), (185, 0x66, 0), (186, 0x67, 0), (187, 0x68, 0), (188, 0x69, 0), (189, 0x6A, 0), (190, 0x6B, 0), (191, 0x6C, 0), (192, 0x6D, 0), (193, 0x6E, 0), (194, 0x76, 0),
    ];
    private static readonly Dictionary<int, int> ToCode = Table.ToDictionary(t => t.Linux, t => KeyCode.Make(t.Place & 0xFF, t.Place > 0xFF, t.Vk));
    private static readonly Dictionary<int, int> ByPlace = Table.Where(t => t.Vk is not (0x13 or 0x90)).ToDictionary(t => t.Place, t => t.Linux);
    private static readonly Dictionary<int, int> ByVk = Table.Where(t => t.Vk is 0x13 or 0x90 or 0x2C or 0xA1 or 0x15 or 0x19 or >= 0xA6 and <= 0xB7).ToDictionary(t => t.Vk, t => t.Linux);

    /// <summary>0 for keys that Windows doesn't know.</summary>
    public static int ToWindows(int linux) => ToCode.TryGetValue(linux, out int c) ? c : linux is >= 1 and <= 83 ? linux : 0;

    /// <summary>0 for keys that Linux doesn't know.</summary>
    public static int ToLinux(int code)
    {
        if (ByVk.TryGetValue(KeyCode.Vk(code), out int l) || ByPlace.TryGetValue(code & 0x1FF, out l)) return l;
        return !KeyCode.Extended(code) && KeyCode.Scan(code) is >= 1 and <= 83 and var s ? s : 0;
    }

    public static bool IsModifier(int linux) => linux is 29 or 42 or 54 or 56 or 58 or 69 or 70 or 97 or 100 or 125 or 126;

    // Mouse buttons: left, right, middle, back, forward.
    private static readonly int[] Buttons = [0x110, 0x111, 0x112, 0x113, 0x114];
    public static int Button(int windows) => Buttons[windows - 1];
    public static int FromButton(int linux) => linux is 0x116 ? 4 : linux is 0x115 ? 5 : Array.IndexOf(Buttons, linux) + 1;
}
