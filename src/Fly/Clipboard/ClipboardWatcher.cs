using System.Windows.Forms;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Fly;

/// <summary>Hidden window that hears clipboard changes, and raw access to file lists. UI thread only.</summary>
internal sealed class ClipboardWatcher : NativeWindow, IFileClipboard
{
    private static readonly uint Origin = NativeMethods.RegisterClipboardFormat("Fly.Origin");
    private static readonly uint Deskflow = NativeMethods.RegisterClipboardFormat("Deskflow Ownership");
    private static readonly uint DropEffect = NativeMethods.RegisterClipboardFormat("Preferred DropEffect");
    private static readonly uint Html = NativeMethods.RegisterClipboardFormat("HTML Format");
    private uint _lastSequence = NativeMethods.GetClipboardSequenceNumber();

    public event Action? Changed;

    public ClipboardWatcher()
    {
        CreateHandle(new CreateParams { Caption = "Fly clipboard" });
        if (!NativeMethods.AddClipboardFormatListener(Handle)) throw new Win32Exception();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WM_CLIPBOARDUPDATE)
        {
            uint seq = NativeMethods.GetClipboardSequenceNumber();
            if (seq != _lastSequence) { _lastSequence = seq; Changed?.Invoke(); }
        }
        base.WndProc(ref m);
    }

    uint IFileClipboard.Sequence => Sequence;
    ClipboardState IFileClipboard.State => State();
    public bool TakesOverCopies => false;
    public static uint Sequence => NativeMethods.GetClipboardSequenceNumber();

    public static ClipboardState State() => new(
        Has(Origin), Has(Deskflow), Has(NativeMethods.CF_HDROP),
        Has(NativeMethods.CF_UNICODETEXT) || Has(NativeMethods.CF_DIB) || Has(NativeMethods.CF_BITMAP) || Has(Html));

    private static bool Has(uint format) => NativeMethods.IsClipboardFormatAvailable(format);

    /// <summary>The copied files, or null for a cut or when something else is there by now.</summary>
    public async Task<List<string>?> ReadFilesAsync()
    {
        if (!await OpenAsync()) return null;
        try
        {
            var effect = NativeMethods.GetClipboardData(DropEffect);
            if (effect != IntPtr.Zero && NativeMethods.GlobalSize(effect) >= 4)
            {
                var p = NativeMethods.GlobalLock(effect);
                int value = p == IntPtr.Zero ? 0 : Marshal.ReadInt32(p);
                NativeMethods.GlobalUnlock(effect);
                if ((value & (int)DragDropEffects.Move) != 0) return null;
            }
            var drop = NativeMethods.GetClipboardData(NativeMethods.CF_HDROP);
            if (drop == IntPtr.Zero) return null;
            uint count = NativeMethods.DragQueryFile(drop, uint.MaxValue, null, 0);
            var files = new List<string>((int)count);
            for (uint i = 0; i < count; i++)
            {
                var buf = new char[NativeMethods.DragQueryFile(drop, i, null, 0) + 1];
                files.Add(new string(buf, 0, (int)NativeMethods.DragQueryFile(drop, i, buf, (uint)buf.Length)));
            }
            return files;
        }
        finally { NativeMethods.CloseClipboard(); }
    }

    /// <summary>Puts files on the clipboard, unless it changes first (when a sequence number is given).</summary>
    public async Task<bool> WriteFilesAsync(IReadOnlyList<string> files, uint? onlyIfSequence = null)
    {
        if (!await OpenAsync()) return false;
        try
        {
            if (onlyIfSequence is { } s && s != Sequence) return false;
            if (!NativeMethods.EmptyClipboard()) return false;
            // DROPFILES: header size, point (0,0), fNC=0, fWide=1, then a double-null-terminated list.
            byte[] head = [20, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0];
            bool ok = Put(NativeMethods.CF_HDROP, [.. head, .. System.Text.Encoding.Unicode.GetBytes(string.Join('\0', files) + "\0\0")]);
            Put(DropEffect, [(byte)DragDropEffects.Copy, 0, 0, 0]);
            Put(Origin, [1]);
            Put(Deskflow, [1]);
            return ok;
        }
        finally { NativeMethods.CloseClipboard(); }
    }

    private static bool Put(uint format, byte[] data)
    {
        var mem = NativeMethods.GlobalAlloc(0x42, (nuint)data.Length); // GMEM_MOVEABLE | GMEM_ZEROINIT
        if (mem == IntPtr.Zero) return false;
        Marshal.Copy(data, 0, NativeMethods.GlobalLock(mem), data.Length);
        NativeMethods.GlobalUnlock(mem);
        if (NativeMethods.SetClipboardData(format, mem) != IntPtr.Zero) return true; // the system owns it now
        NativeMethods.GlobalFree(mem);
        return false;
    }

    private async Task<bool> OpenAsync()
    {
        for (int i = 0; i < 30; i++)
        {
            if (Handle == IntPtr.Zero) return false;
            if (NativeMethods.OpenClipboard(Handle)) return true;
            await Task.Delay(30);
        }
        return false;
    }

    public void Dispose()
    {
        NativeMethods.RemoveClipboardFormatListener(Handle);
        DestroyHandle();
    }
}
