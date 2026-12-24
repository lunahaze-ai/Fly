using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace Fly;

/// <summary>
/// The Linux clipboard, over X11. On Wayland the desktop keeps the X11 and the Wayland clipboard in step.
///
/// It has its own X connection and thread, because other programs ask for the copy whenever they like.
///
/// Deskflow owns the clipboard of the computer that isn't in use. Taking it back there would make Deskflow empty the
/// clipboard on the computer in use, whose Fly would take that back, and so on without end. So Fly leaves the clipboard
/// alone until the pointer is here. Deskflow shows that itself: its window is visible while the pointer is elsewhere.
/// </summary>
internal sealed unsafe partial class X11Clipboard : IClipboard
{
    /// <summary>What Deskflow offers, always after TARGETS, MULTIPLE and TIMESTAMP in this order.</summary>
    private static readonly HashSet<string> DeskflowFormats =
    [
        "text/html", "application/x-moz-nativehtml", "image/bmp", "text/plain;charset=UTF-8", "text/plain;charset=utf-8", "UTF8_STRING",
        "text/plain;charset=ISO-10646-UCS-2", "text/unicode", "text/plain", "STRING",
    ];
    private static readonly ClipboardState Empty = new(false, true, false, false), Leave = new(false, true, false, true);

    private sealed class Request { public required TaskCompletionSource<byte[]?> Answer; public long Until; public MemoryStream? Parts; }

    private readonly IntPtr _x;
    private readonly nint _window, _clipboard, _targets, _timestamp, _incr, _uriList, _gnomeFiles, _kdeCut, _origin, _clock, _html, _png, _secret;
    private readonly int _fixesEvent;
    private readonly int[] _wake = new int[2];
    private readonly Thread _thread;
    private readonly SynchronizationContext _ui;
    private readonly ConcurrentQueue<Action> _work = new();
    private readonly Dictionary<nint, Request> _requests = [];
    private Dictionary<nint, byte[]> _offered = [];
    private readonly ManualResetEventSlim _started = new();
    private volatile bool _stop;
    private int _sequence, _nextProperty;
    private nint _ownedSince, _deskflow; // Deskflow's window while it owns the clipboard
    private bool _away;
    private Dictionary<nint, byte[]>? _later; // what to offer once the pointer is here
    private HashSet<string> _formats = [];

    public event Action? Changed;
    public uint Sequence => (uint)Volatile.Read(ref _sequence);
    public ClipboardState State { get; private set; } = Empty;
    public bool TakesOverCopies => true;

    /// <param name="display">Another X server, for tests.</param>
    /// <param name="mark">The format that tells Fly its own offers, for tests.</param>
    public X11Clipboard(string? display = null, string mark = "Fly.Origin")
    {
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();
        X.KeepErrorsHarmless();
        _x = X.XOpenDisplay(display);
        if (_x == 0) throw new InvalidOperationException("Fly needs a desktop with X11 or XWayland.");
        X.OwnDisplays[_x] = true;
        _window = X.XCreateSimpleWindow(_x, X.XDefaultRootWindow(_x), -10, -10, 1, 1, 0, 0, 0);
        X.XSelectInput(_x, _window, X.PropertyChangeMask);
        (_clipboard, _targets, _timestamp, _incr) = (Atom("CLIPBOARD"), Atom("TARGETS"), Atom("TIMESTAMP"), Atom("INCR"));
        (_uriList, _gnomeFiles, _kdeCut, _origin, _clock) = (Atom("text/uri-list"), Atom("x-special/gnome-copied-files"), Atom("application/x-kde-cutselection"), Atom(mark), Atom("FLY_CLOCK"));
        (_html, _png, _secret) = (Atom("text/html"), Atom("image/png"), Atom("x-kde-passwordManagerHint"));
        if (X.XFixesQueryExtension(_x, out _fixesEvent, out _) == 0) throw new InvalidOperationException("This X server can't report clipboard changes.");
        X.XFixesSelectSelectionInput(_x, _window, _clipboard, 7);
        if (X.pipe(_wake) != 0) throw new InvalidOperationException("No pipe.");
        _thread = new Thread(Loop) { IsBackground = true, Name = "Clipboard" };
        _thread.Start();
        Run(() => OnOwner(X.XGetSelectionOwner(_x, _clipboard), true));
        _started.Wait(1500); // the caller asks for the state right away
    }

    private nint Atom(string name) => X.XInternAtom(_x, name, 0);

    // ---- thread ----

    private void Run(Action a) { _work.Enqueue(a); byte b = 0; X.write(_wake[1], &b, 1); }

    private Task<T> Run<T>(Func<T> f)
    {
        var t = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Run(() => { try { t.SetResult(f()); } catch (Exception e) { t.SetException(e); } });
        return t.Task;
    }

    private void Loop()
    {
        var e = stackalloc byte[256];
        var drain = stackalloc byte[64];
        var polled = stackalloc X.PollFd[2];
        polled[0] = new() { Fd = X.XConnectionNumber(_x), Events = 1 };
        polled[1] = new() { Fd = _wake[0], Events = 1 };
        while (!_stop)
        {
            while (_work.TryDequeue(out var a)) a();
            while (X.XPending(_x) > 0) { X.XNextEvent(_x, e); Handle(e); }
            foreach (var (p, r) in _requests.ToArray()) if (Environment.TickCount64 > r.Until) Finish(p, null);
            X.XFlush(_x);
            if (!_work.IsEmpty) continue;
            polled[0].Got = polled[1].Got = 0;
            // The X library sometimes holds back an event that it has already read, until the next question to the
            // server. Without the question here, copied files could stay away until something else happened.
            if (X.poll(polled, 2, _requests.Count > 0 ? 200 : 500) == 0) X.XGetSelectionOwner(_x, _clipboard);
            if (polled[1].Got != 0) X.read(_wake[0], drain, 64);
        }
        foreach (var p in _requests.Keys.ToArray()) Finish(p, null);
        X.OwnDisplays.TryRemove(_x, out _);
        X.XCloseDisplay(_x);
        X.close(_wake[0]); X.close(_wake[1]);
    }

    private void Handle(byte* e)
    {
        nint L(int offset) => *(nint*)(e + offset);
        int type = *(int*)e;
        if (type == _fixesEvent) OnOwner(L(48), false);
        else if (type == X.SelectionRequest) Answer(L(40), L(48), L(56), L(64), L(72));
        else if (type == X.SelectionNotify) OnData(L(48), L(56));
        else if (type == X.PropertyNotify && L(32) == _window && *(int*)(e + 56) == 0 && _requests.TryGetValue(L(40), out var r) && r.Parts is not null) OnPart(L(40), r);
        else if (type is X.MapNotify or X.UnmapNotify && L(40) == _deskflow) OnPointer(type == X.MapNotify);
    }

    // ---- who has the clipboard ----

    private void OnOwner(nint owner, bool first)
    {
        int now = Interlocked.Increment(ref _sequence);
        (_deskflow, _away, _later) = (0, false, null);
        if (owner == _window) Publish(now, new(true, true, _offered.ContainsKey(_uriList), !_offered.ContainsKey(_uriList)), first);
        else if (owner == 0) Publish(now, Empty, first);
        else Ask(_targets, 1000).ContinueWith(t => Run(() =>
        {
            if (now != _sequence) return;
            var names = Names(t.Result ?? []);
            _formats = [.. names];
            if (names is not ["TARGETS", "MULTIPLE", "TIMESTAMP", ..] || !names.Skip(3).All(DeskflowFormats.Contains))
            {
                Publish(now, new(_formats.Contains("Fly.Origin"), false, _formats.Contains("text/uri-list") || _formats.Contains("x-special/gnome-copied-files"), true), first);
                return;
            }
            _deskflow = owner;
            X.XSelectInput(_x, owner, X.StructureNotifyMask);
            var a = stackalloc byte[256];
            _away = X.XGetWindowAttributes(_x, owner, a) != 0 && *(int*)(a + 92) != 0;
            Publish(now, names.Length > 3 || _away ? Leave : Empty, first);
        }));
    }

    private void OnPointer(bool away)
    {
        if (_away == away) return;
        _away = away;
        if (away) return;
        if (_later is { } offer) { _later = null; Own(offer); }
        else if (_formats.Count == 3) Publish(Interlocked.Increment(ref _sequence), Empty, false); // now the held copy can go back
    }

    private void Publish(int sequence, ClipboardState s, bool first)
    {
        if (first) { State = s; _started.Set(); return; }
        _ui.Post(_ => { if (sequence != Volatile.Read(ref _sequence) || _stop) return; State = s; Changed?.Invoke(); }, null);
    }

    private string[] Names(byte[] atoms)
    {
        var list = new string[atoms.Length / 8]; // the X library uses 8 bytes for each 4-byte value
        for (int i = 0; i < list.Length; i++)
        {
            var p = X.XGetAtomName(_x, (nint)BitConverter.ToInt64(atoms, i * 8));
            list[i] = Marshal.PtrToStringUTF8(p) ?? "";
            if (p != 0) X.XFree(p);
        }
        return list;
    }

    // ---- reading ----

    /// <summary>X thread only. Null: the owner has no such data, or doesn't answer.</summary>
    private Task<byte[]?> Ask(nint format, int patience)
    {
        var property = Atom($"FLY_DATA_{_nextProperty++ % 16}");
        Finish(property, null);
        var r = _requests[property] = new Request { Answer = new(TaskCreationOptions.RunContinuationsAsynchronously), Until = Environment.TickCount64 + patience };
        X.XDeleteProperty(_x, _window, property);
        X.XConvertSelection(_x, _clipboard, format, property, _window, 0);
        return r.Answer.Task;
    }

    private void Finish(nint property, byte[]? data) { if (_requests.Remove(property, out var r)) r.Answer.TrySetResult(data); }

    private void OnData(nint format, nint property)
    {
        if (property == 0) // refused; the answer doesn't say which request, but they are answered in order
        {
            if (_requests.Count > 0) Finish(_requests.MinBy(r => r.Value.Until).Key, null);
            return;
        }
        if (!_requests.TryGetValue(property, out var q)) return;
        var data = Take(property, out var type);
        if (type != _incr) { Finish(property, data); return; }
        q.Parts = new MemoryStream(); // a long list comes in parts, each after the one before it is deleted
        q.Until = Environment.TickCount64 + 5000;
    }

    private void OnPart(nint property, Request r)
    {
        var data = Take(property, out _);
        if (data.Length == 0) Finish(property, r.Parts!.ToArray());
        else if (r.Parts!.Length + data.Length > 64 << 20) Finish(property, null);
        else { r.Parts.Write(data); r.Until = Environment.TickCount64 + 5000; }
    }

    private byte[] Take(nint property, out nint type)
    {
        if (X.XGetWindowProperty(_x, _window, property, 0, 1 << 26, 1, 0, out type, out int format, out nint count, out _, out nint p) != 0 || p == 0) return [];
        var data = new byte[count * (format == 32 ? 8 : format / 8)];
        Marshal.Copy(p, data, 0, data.Length);
        X.XFree(p);
        return data;
    }

    // ---- writing ----

    public Task<bool> WriteFilesAsync(IReadOnlyList<string> files, uint? onlyIfSequence = null)
    {
        var uris = files.Select(FileUris.Make).ToList();
        return Run(() => Offer(onlyIfSequence, new()
        {
            [_uriList] = Encoding.ASCII.GetBytes(string.Concat(uris.Select(u => u + "\r\n"))),
            [_gnomeFiles] = Encoding.ASCII.GetBytes("copy\n" + string.Join('\n', uris)),
            [_kdeCut] = "0"u8.ToArray(),
        }));
    }

    public Task<bool> WriteContentAsync(ClipContent c, uint? onlyIfSequence = null) => Run(() =>
    {
        var offer = new Dictionary<nint, byte[]>();
        if (c.UnixText is { } t)
        {
            var utf8 = Encoding.UTF8.GetBytes(t);
            foreach (var name in new[] { "UTF8_STRING", "text/plain;charset=utf-8", "text/plain" }) offer[Atom(name)] = utf8;
            if (t.All(ch => ch < 256)) offer[Atom("STRING")] = Encoding.Latin1.GetBytes(t); // by definition it can't carry more
        }
        if (c.Html is not null) offer[_html] = Encoding.UTF8.GetBytes(c.Html);
        if (c.Png is not null) offer[_png] = c.Png;
        if (c.Secret) offer[_secret] = "secret"u8.ToArray();
        return Offer(onlyIfSequence, offer);
    });

    public Task ClearOwnAsync() => Run(() =>
    {
        _later = null;
        if (X.XGetSelectionOwner(_x, _clipboard) == _window) X.XSetSelectionOwner(_x, _clipboard, 0, _ownedSince);
        return true;
    });

    private bool Offer(uint? onlyIfSequence, Dictionary<nint, byte[]> offer)
    {
        offer[_origin] = "1"u8.ToArray();
        if (onlyIfSequence is { } s && s != Sequence) return false;
        if (_away) { _later = offer; return true; }
        return Own(offer);
    }

    private bool Own(Dictionary<nint, byte[]> offer)
    {
        _offered = offer;
        _ownedSince = ServerTime();
        X.XSetSelectionOwner(_x, _clipboard, _window, _ownedSince);
        return X.XGetSelectionOwner(_x, _clipboard) == _window;
    }

    /// <summary>The X server's clock: any change to a window of ours is reported with the time.</summary>
    private nint ServerTime()
    {
        byte none = 0;
        X.XChangeProperty(_x, _window, _clock, _clock, 8, 2, &none, 0);
        var e = stackalloc byte[256];
        while (true)
        {
            X.XWindowEvent(_x, _window, X.PropertyChangeMask, e);
            if (*(nint*)(e + 40) == _clock) return *(nint*)(e + 48);
            Handle(e);
        }
    }

    private void Answer(nint requestor, nint selection, nint format, nint property, nint time)
    {
        if (property == 0) property = format;
        bool ok = true;
        if (selection != _clipboard) ok = false;
        else if (format == _targets)
        {
            nint[] all = [_targets, _timestamp, .. _offered.Keys];
            fixed (nint* p = all) X.XChangeProperty(_x, requestor, property, 4 /* ATOM */, 32, 0, (byte*)p, all.Length);
        }
        else if (format == _timestamp) { nint t = _ownedSince; X.XChangeProperty(_x, requestor, property, 19 /* INTEGER */, 32, 0, (byte*)&t, 1); }
        else if (_offered.TryGetValue(format, out var data) && data.Length < (long)X.XExtendedMaxRequestSize(_x) * 4 - 100)
            fixed (byte* p = data) X.XChangeProperty(_x, requestor, property, format, 8, 0, p, data.Length);
        else ok = false;

        var e = stackalloc byte[256];
        new Span<byte>(e, 256).Clear();
        *(int*)e = X.SelectionNotify;
        *(nint*)(e + 24) = _x; *(nint*)(e + 32) = requestor; *(nint*)(e + 40) = selection; *(nint*)(e + 48) = format;
        *(nint*)(e + 56) = ok ? property : 0; *(nint*)(e + 64) = time;
        X.XSendEvent(_x, requestor, 0, 0, e);
    }

    public void Dispose()
    {
        if (_stop) return;
        _stop = true;
        Run(() => { });
        _thread.Join(1000);
    }
}

// A part of its own, because code that waits can't be "unsafe".
internal sealed partial class X11Clipboard
{
    public async Task<List<string>?> ReadFilesAsync()
    {
        if (State.Ours) return null;
        var formats = await Run(() => _formats);
        async Task<string?> Text(nint format) => await await Run(() => Ask(format, 3000)) is { } b ? Encoding.UTF8.GetString(b).TrimEnd('\0') : null;
        if (formats.Contains("x-special/gnome-copied-files") && await Text(_gnomeFiles) is { Length: > 0 } g)
            return g.StartsWith("cut") ? null : FileUris.Parse(g[(g.IndexOf('\n') + 1)..]);
        if (formats.Contains("application/x-kde-cutselection") && await Text(_kdeCut) == "1") return null;
        return await Text(_uriList) is { } u ? FileUris.Parse(u) : null;
    }

    public async Task<ClipContent?> ReadContentAsync()
    {
        if (State.Ours) return null;
        var formats = await Run(() => _formats);
        async Task<byte[]?> Get(params string[] names) =>
            names.FirstOrDefault(formats.Contains) is { } n && await await Run(() => Ask(Atom(n), 3000)) is { Length: > 0 } b ? b : null;
        var text = await Get("text/plain;charset=utf-8", "text/plain;charset=UTF-8", "UTF8_STRING", "text/plain", "STRING") is { } t ? Decode(t).TrimEnd('\0') : null;
        var html = await Get("text/html") is { } h ? Decode(h).TrimEnd('\0') : null;
        // Office programs offer a picture of the text next to it. Nobody pastes that.
        var png = string.IsNullOrEmpty(text) ? await Get("image/png") : null;
        if (png is not null && !ClipContent.IsPng(png)) png = null;
        bool secret = await Get("x-kde-passwordManagerHint") is { } s && Decode(s).StartsWith("secret");
        var c = new ClipContent(text, html, png, secret, true);
        return c.Empty ? null : c;
    }

    /// <summary>UTF-8 nearly always. Some programs still offer HTML as UTF-16, or old text as Latin-1.</summary>
    internal static string Decode(byte[] b)
    {
        if (b is [0xFF, 0xFE, ..]) return Encoding.Unicode.GetString(b, 2, b.Length - 2);
        if (b is [0xFE, 0xFF, ..]) return Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2);
        try { return new UTF8Encoding(false, true).GetString(b).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(b); }
    }
}

/// <summary>file:///home/me/a%20file.txt</summary>
internal static class FileUris
{
    public static string Make(string path)
    {
        var s = new StringBuilder("file://");
        foreach (byte b in Encoding.UTF8.GetBytes(path))
            if (char.IsAsciiLetterOrDigit((char)b) || "/-_.~".Contains((char)b)) s.Append((char)b); else s.Append('%').Append(b.ToString("X2"));
        return s.ToString();
    }

    public static List<string> Parse(string list) =>
        [.. list.Split('\n').Select(l => l.Trim('\r')).Where(l => l.StartsWith("file://") && l.IndexOf('/', 7) >= 0).Select(l => Uri.UnescapeDataString(l[l.IndexOf('/', 7)..])).Where(p => p.Length > 1)];
}

/// <summary>The parts of the X library that Fly uses. Offsets and sizes are those of 64-bit systems.</summary>
internal static unsafe class X
{
    public const int UnmapNotify = 18, MapNotify = 19, PropertyNotify = 28, SelectionRequest = 30, SelectionNotify = 31;
    public const nint StructureNotifyMask = 1 << 17, PropertyChangeMask = 1 << 22;
    private const string Lib = "libX11.so.6", Fixes = "libXfixes.so.3";

    [DllImport(Lib)] public static extern IntPtr XOpenDisplay([MarshalAs(UnmanagedType.LPUTF8Str)] string? name);
    [DllImport(Lib)] public static extern int XCloseDisplay(IntPtr d);
    [DllImport(Lib)] public static extern nint XDefaultRootWindow(IntPtr d);
    [DllImport(Lib)] public static extern nint XCreateSimpleWindow(IntPtr d, nint parent, int x, int y, uint w, uint h, uint border, nint borderColor, nint background);
    [DllImport(Lib)] public static extern int XMapRaised(IntPtr d, nint w);
    [DllImport(Lib)] public static extern int XUnmapWindow(IntPtr d, nint w);
    [DllImport(Lib)] public static extern int XSelectInput(IntPtr d, nint w, nint mask);
    [DllImport(Lib)] public static extern nint XInternAtom(IntPtr d, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int onlyIfExists);
    [DllImport(Lib)] public static extern nint XGetAtomName(IntPtr d, nint atom);
    [DllImport(Lib)] public static extern int XFree(nint p);
    [DllImport(Lib)] public static extern int XPending(IntPtr d);
    [DllImport(Lib)] public static extern int XFlush(IntPtr d);
    [DllImport(Lib)] public static extern int XNextEvent(IntPtr d, byte* e);
    [DllImport(Lib)] public static extern int XWindowEvent(IntPtr d, nint w, nint mask, byte* e);
    [DllImport(Lib)] public static extern int XSendEvent(IntPtr d, nint w, int propagate, nint mask, byte* e);
    [DllImport(Lib)] public static extern int XConnectionNumber(IntPtr d);
    [DllImport(Lib)] public static extern nint XGetSelectionOwner(IntPtr d, nint selection);
    [DllImport(Lib)] public static extern int XSetSelectionOwner(IntPtr d, nint selection, nint owner, nint time);
    [DllImport(Lib)] public static extern int XConvertSelection(IntPtr d, nint selection, nint target, nint property, nint requestor, nint time);
    [DllImport(Lib)] public static extern int XDeleteProperty(IntPtr d, nint w, nint property);
    [DllImport(Lib)] public static extern int XChangeProperty(IntPtr d, nint w, nint property, nint type, int format, int mode, byte* data, int count);
    [DllImport(Lib)] public static extern int XGetWindowProperty(IntPtr d, nint w, nint property, nint offset, nint length, int delete, nint type, out nint actual, out int format, out nint count, out nint left, out nint data);
    [DllImport(Lib)] public static extern int XGetWindowAttributes(IntPtr d, nint w, byte* a);
    [DllImport(Lib)] public static extern nint XExtendedMaxRequestSize(IntPtr d);
    [DllImport(Lib)] private static extern IntPtr XSetErrorHandler(IntPtr f);
    [DllImport(Fixes)] public static extern int XFixesQueryExtension(IntPtr d, out int firstEvent, out int firstError);
    [DllImport(Fixes)] public static extern void XFixesSelectSelectionInput(IntPtr d, nint w, nint selection, nint mask);

    [StructLayout(LayoutKind.Sequential)] public struct PollFd { public int Fd; public short Events, Got; }
    [DllImport("libc")] public static extern int poll(PollFd* fds, nuint count, int timeout);
    [DllImport("libc")] public static extern int pipe(int[] fds);
    [DllImport("libc")] public static extern nint read(int fd, byte* b, nuint n);
    [DllImport("libc")] public static extern nint write(int fd, byte* b, nuint n);
    [DllImport("libc")] public static extern int close(int fd);

    // The X library ends the program on any error, such as a window that closed a moment ago. Avalonia has its own handler, which stays.
    public static readonly ConcurrentDictionary<IntPtr, bool> OwnDisplays = new();
    private static IntPtr _before;
    private static int _set;

    public static void KeepErrorsHarmless()
    {
        if (Interlocked.Exchange(ref _set, 1) == 0) _before = XSetErrorHandler((IntPtr)(delegate* unmanaged<IntPtr, IntPtr, int>)&OnError);
    }

    [UnmanagedCallersOnly]
    private static int OnError(IntPtr display, IntPtr error) =>
        OwnDisplays.ContainsKey(display) || _before == 0 ? 0 : ((delegate* unmanaged<IntPtr, IntPtr, int>)_before)(display, error);
}
