using System.Windows.Forms;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Fly;

/// <summary>Hidden window that hears clipboard changes, and raw access to what is on it. UI thread only.</summary>
internal sealed class ClipboardWatcher : NativeWindow, IClipboard
{
    private static readonly uint Origin = NativeMethods.RegisterClipboardFormat("Fly.Origin");
    private static readonly uint Deskflow = NativeMethods.RegisterClipboardFormat("Deskflow Ownership");
    private static readonly uint DropEffect = NativeMethods.RegisterClipboardFormat("Preferred DropEffect");
    private static readonly uint Html = NativeMethods.RegisterClipboardFormat("HTML Format");
    private static readonly uint Png = NativeMethods.RegisterClipboardFormat("PNG");
    // What password managers set, so that clipboard histories leave a password alone.
    private static readonly uint NoMonitors = NativeMethods.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint InHistory = NativeMethods.RegisterClipboardFormat("CanIncludeInClipboardHistory");
    private static readonly uint InCloud = NativeMethods.RegisterClipboardFormat("CanUploadToCloudClipboard");
    private const int MaxRaw = 512 << 20;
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

    uint IClipboard.Sequence => Sequence;
    ClipboardState IClipboard.State => State();
    public bool TakesOverCopies => false;
    public static uint Sequence => NativeMethods.GetClipboardSequenceNumber();

    public static ClipboardState State() => new(
        Has(Origin), Has(Deskflow), Has(NativeMethods.CF_HDROP),
        Has(NativeMethods.CF_UNICODETEXT) || Has(NativeMethods.CF_DIB) || Has(NativeMethods.CF_BITMAP) || Has(Html) || Has(Png));

    private static bool Has(uint format) => NativeMethods.IsClipboardFormatAvailable(format);

    /// <summary>The copied files, or null for a cut or when something else is there by now.</summary>
    public async Task<List<string>?> ReadFilesAsync()
    {
        if (!await OpenAsync()) return null;
        try
        {
            if (Get(DropEffect) is { Length: >= 4 } effect && (effect[0] & (int)DragDropEffects.Move) != 0) return null;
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
    public Task<bool> WriteFilesAsync(IReadOnlyList<string> files, uint? onlyIfSequence = null)
    {
        // DROPFILES: header size, point (0,0), fNC=0, fWide=1, then a double-null-terminated list.
        byte[] head = [20, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0];
        return WriteAsync(onlyIfSequence,
        [
            (NativeMethods.CF_HDROP, [.. head, .. Encoding.Unicode.GetBytes(string.Join('\0', files) + "\0\0")]),
            (DropEffect, [(byte)DragDropEffects.Copy, 0, 0, 0]),
        ]);
    }

    public async Task<ClipContent?> ReadContentAsync()
    {
        if (!await OpenAsync()) return null;
        byte[]? text, html, png = null, dib = null;
        bool secret;
        try
        {
            if (Has(NativeMethods.CF_HDROP)) return null; // changed meanwhile
            (text, html) = (Get(NativeMethods.CF_UNICODETEXT), Get(Html));
            // Excel offers a picture of the cells next to the text. Nobody pastes that, and drawing it takes time.
            if (text is null && (png = Get(Png)) is null) dib = Get(NativeMethods.CF_DIB);
            secret = Has(NoMonitors) || Get(InHistory) is [0, 0, 0, 0, ..];
        }
        finally { NativeMethods.CloseClipboard(); }
        return await Task.Run(() =>
        {
            var s = text is null ? null : Encoding.Unicode.GetString(text);
            if (s?.IndexOf('\0') is >= 0 and var end) s = s[..end];
            if (png is not null && !ClipContent.IsPng(png)) png = null;
            if (dib is not null && Pictures.DibToPng(dib) is { } made && ClipContent.IsPng(made)) png = made;
            var c = new ClipContent(s, html is null ? null : HtmlFormat.Parse(html), png, secret);
            return c.Empty ? null : c;
        });
    }

    public async Task<bool> WriteContentAsync(ClipContent c, uint? onlyIfSequence = null)
    {
        var formats = await Task.Run(() =>
        {
            var f = new List<(uint, byte[])>();
            if (c.Html is not null) f.Add((Html, HtmlFormat.Make(c.Html)));
            if (c.WindowsText is { } t) f.Add((NativeMethods.CF_UNICODETEXT, Encoding.Unicode.GetBytes(t + "\0")));
            if (c.Png is not null)
            {
                f.Add((Png, c.Png));
                if (Pictures.PngToDib(c.Png) is { } dib) f.Add((NativeMethods.CF_DIB, dib));
            }
            if (c.Secret) f.AddRange([(NoMonitors, [1]), (InHistory, new byte[4]), (InCloud, new byte[4])]);
            return f;
        });
        return await WriteAsync(onlyIfSequence, formats);
    }

    public async Task ClearOwnAsync() { if (Has(Origin)) await WriteAsync(Sequence, []); }

    private async Task<bool> WriteAsync(uint? onlyIfSequence, List<(uint Format, byte[] Data)> formats)
    {
        if (!await OpenAsync()) return false;
        try
        {
            if (onlyIfSequence is { } s && s != Sequence) return false;
            if (!NativeMethods.EmptyClipboard()) return false;
            bool ok = true;
            foreach (var (format, data) in formats) ok &= Put(format, data);
            Put(Origin, [1]);
            Put(Deskflow, [1]);
            return ok;
        }
        finally { NativeMethods.CloseClipboard(); }
    }

    /// <summary>A copy of the data. The clipboard must be open.</summary>
    private static byte[]? Get(uint format)
    {
        if (!Has(format)) return null;
        var mem = NativeMethods.GetClipboardData(format);
        nuint size = mem == IntPtr.Zero ? 0 : NativeMethods.GlobalSize(mem);
        if (size == 0) return null;
        if (size > MaxRaw) throw new TransferException("It is too large to paste on the other computer. Save it as a file and copy that.");
        var p = NativeMethods.GlobalLock(mem);
        if (p == IntPtr.Zero) return null;
        var data = new byte[size];
        Marshal.Copy(p, data, 0, data.Length);
        NativeMethods.GlobalUnlock(mem);
        return data;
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
