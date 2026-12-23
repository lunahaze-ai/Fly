using System.Runtime.InteropServices;

namespace FlickFile;

internal static class NativeMethods
{
    public const int WM_CLIPBOARDUPDATE = 0x031D;
    public const uint CF_BITMAP = 2, CF_DIB = 8, CF_UNICODETEXT = 13, CF_HDROP = 15;

    [DllImport("user32", SetLastError = true)] public static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32")] public static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32")] public static extern uint GetClipboardSequenceNumber();
    [DllImport("user32")] public static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32", SetLastError = true)] public static extern bool OpenClipboard(IntPtr hwnd);
    [DllImport("user32")] public static extern bool CloseClipboard();
    [DllImport("user32", SetLastError = true)] public static extern bool EmptyClipboard();
    [DllImport("user32")] public static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32", SetLastError = true)] public static extern IntPtr SetClipboardData(uint format, IntPtr mem);
    [DllImport("shell32", CharSet = CharSet.Unicode)] public static extern uint DragQueryFile(IntPtr drop, uint index, char[]? buffer, uint size);
    [DllImport("kernel32", SetLastError = true)] public static extern IntPtr GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32")] public static extern IntPtr GlobalFree(IntPtr mem);
    [DllImport("kernel32")] public static extern IntPtr GlobalLock(IntPtr mem);
    [DllImport("kernel32")] public static extern bool GlobalUnlock(IntPtr mem);
    [DllImport("kernel32")] public static extern nuint GlobalSize(IntPtr mem);
    [DllImport("user32")] public static extern bool DestroyIcon(IntPtr icon);
}
