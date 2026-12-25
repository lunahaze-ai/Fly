using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;
using Results = System.Collections.Generic.Dictionary<string, Tmds.DBus.Protocol.VariantValue>;

namespace Fly;

/// <summary>
/// The mouse and keyboard under Wayland, where a program has to ask the desktop. Two permissions of its portal are used:
/// "Remote Desktop" to play events here, and "Input Capture" to get the real ones after the pointer hit the edge.
/// The user is asked for each. The desktop remembers the first; the second it asks for after every start.
/// GNOME has both since version 45, KDE Plasma since 6.1.
/// </summary>
internal sealed class WaylandInput(string folder) : LinuxInput
{
    private const string Desk = "org.freedesktop.portal.Desktop", Root = "/org/freedesktop/portal/desktop";
    private const string Remote = "org.freedesktop.portal.RemoteDesktop", Capture = "org.freedesktop.portal.InputCapture", Session = "org.freedesktop.portal.Session";
    private static readonly ScreenMap None = new([new(0, 0, 1, 1)]);

    private readonly Lock _lock = new();
    private CancellationTokenSource? _on;
    private volatile Ei? _out, _in;
    private volatile ScreenMap _screens = None;
    private volatile string? _outProblem, _inProblem;
    private (int X, int Y) _at;

    private string TokenFile => Path.Combine(folder, "remote-desktop-permission");

    public override ScreenMap Screens => _screens;
    public override (int X, int Y) Position => _at;
    public override bool SeesPointer => false; // only where it was when this program moved it last
    public override bool CanPlay => _out is { } o && o.Has(Ei.Can.Absolute) && o.Has(Ei.Can.Keyboard);
    public override string? Problem => _outProblem ?? _inProblem;

    public override bool HearsShortcut => false; // the desktop hands over the keyboard only with the mouse
    public override (bool Caps, bool Num)? Locks => _in?.Locks ?? _out?.Locks;
    public override void ShowArrival() => ShowRing(null); // through XWayland

    // ---- playing ----

    public override bool MoveTo(int x, int y) { _at = (x, y); return _out?.PlayMove(x, y) == true; }
    public override bool Wheel(int amount, bool sideways) => _out?.PlayWheel(amount, sideways) == true;
    // Without a connection nothing is held down: the desktop lets go of everything when it ends.
    protected override bool PlayKey(int linux, bool down) => _out is { } o ? o.PlayKey(linux, down) || !down : !down;
    public override bool Button(int button, bool down) => _out is { } o ? o.PlayButton(LinuxKeys.Button(button), down) || !down : !down;
    public override bool IsDown(int codeOrButton) => false; // Wayland doesn't tell

    // ---- on and off ----

    public override void Listen(InputSource? source)
    {
        lock (_lock)
        {
            Source = source;
            if (source is null) { _on?.Cancel(); _on = null; return; }
            if (_on is not null) return;
            _on = new CancellationTokenSource();
            var ct = _on.Token;
            WatchSession();
            _ = Task.Run(() => RunAsync(ct));
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        const string Needs = "This desktop can't share the mouse under Wayland. That needs GNOME 45 or Plasma 6.1, or log in with X11.";
        if (!Ei.Installed) { _outProblem = Needs; return; }
        // One question after the other.
        (_outProblem, _inProblem) = ("Your desktop asks for permission. Turn on \"Allow Remote Interaction\" there, then choose Share.", null);
        var play = Part(PlayAsync, p => _outProblem = p, "This computer can't be used from the other one, because the permission was declined or ended. Turn the switch off and on to ask again.");
        while (!play.IsCompleted && !CanPlay) await Task.Delay(100, CancellationToken.None);
        if (ct.IsCancellationRequested) return;
        await Task.WhenAll(play, Part(CaptureAsync, p => _inProblem = p, "The mouse can't leave this computer, because the permission was declined or ended. Turn the switch off and on to ask again."));

        async Task Part(Func<DBusConnection, CancellationToken, Task> f, Action<string?> say, string refused)
        {
            string? problem = null;
            try
            {
                using var bus = new DBusConnection(DBusAddress.Session ?? throw new InvalidOperationException());
                await bus.ConnectAsync();
                await SayName(bus);
                await f(bus, ct);
                problem = refused;
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Refused) { problem = refused; }
            catch (Exception e) when (e is DBusExceptionBase or InvalidOperationException or IOException or System.Net.Sockets.SocketException) { problem = Needs; }
            if (!ct.IsCancellationRequested) { say(problem); Interrupt(); }
        }
    }

    private async Task PlayAsync(DBusConnection bus, CancellationToken ct)
    {
        var session = await Create(bus, Remote, "a{sv}", null, ct);
        var options = new Results { ["types"] = 3u, ["persist_mode"] = 2u }; // keyboard and pointer; remember it until revoked
        if (File.Exists(TokenFile)) options["restore_token"] = File.ReadAllText(TokenFile);
        await Ask(bus, Remote, "SelectDevices", "oa{sv}", options, (ref MessageWriter w) => w.WriteObjectPath(session), null, ct);
        var given = await Ask(bus, Remote, "Start", "osa{sv}", [], (ref MessageWriter w) => { w.WriteObjectPath(session); w.WriteString(""); }, null, ct);
        if (given.TryGetValue("restore_token", out var token)) SaveToken(token.GetString());
        if (!given.TryGetValue("devices", out var devices) || (devices.GetUInt32() & 3) != 3) throw new Refused();
        using var ended = await Ended(bus, session, ct);
        using var ei = new Ei(await Connect(bus, Remote, session), true);
        ei.Changed += () =>
        {
            if (ei.Regions is { Count: > 0 } r && !_screens.Same(r)) _screens = new ScreenMap(r);
            if (ei.Has(Ei.Can.Absolute) && ei.Has(Ei.Can.Keyboard)) _outProblem = null;
        };
        ei.Closed += ended.Cancel;
        _out = ei;
        try { await Task.Delay(Timeout.Infinite, ended.Token).ContinueWith(_ => { }, CancellationToken.None); }
        finally { _out = null; await Close(bus, session); }
    }

    private void SaveToken(string token)
    {
        Directory.CreateDirectory(folder);
        var o = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite };
        using var f = new StreamWriter(TokenFile, o);
        f.Write(token);
    }

    // ---- the real mouse and keyboard ----

    private readonly record struct Hit(uint Id, double X, double Y);
    private Action<int, int>? _release;

    private async Task CaptureAsync(DBusConnection bus, CancellationToken ct)
    {
        _inProblem = "Your desktop has one more question. Turn on \"Allow Remote Input Capturing\" there, then choose Share.";
        var session = await Create(bus, Capture, "sa{sv}", "", ct);
        using var ended = await Ended(bus, session, ct);
        var token = ended.Token;
        uint active = 0;
        bool enabled = false, moved = true;
        double restX = 0, restY = 0;
        using var again = new SemaphoreSlim(0);

        await On("Activated", static r => r.TryGetValue("activation_id", out var id) ? new Hit(id.GetUInt32(), Part(r, 0), Part(r, 1)) : default, Enter);
        await On("Deactivated", static r => r.TryGetValue("activation_id", out var id) ? id.GetUInt32() : 0, id => { if (id == active || id == 0) Lost(); });
        await On("Disabled", static _ => true, _ => { enabled = false; Lost(); }); // for example by the lock screen
        await On("ZonesChanged", static _ => true, _ => { moved = true; enabled = false; Lost(); again.Release(); });

        using var ei = new Ei(await Connect(bus, Capture, session), false);
        ei.Closed += ended.Cancel;
        ei.Motion = (dx, dy) =>
        {
            if (Source is not { Away: true } s) return;
            (restX, restY) = (restX + dx, restY + dy);
            int x = (int)restX, y = (int)restY;
            (restX, restY) = (restX - x, restY - y);
            if (x != 0 || y != 0) s.Move(0, 0, x, y);
        };
        ei.Button = (b, down) => { if (Source is { Away: true } s && LinuxKeys.FromButton(b) is not 0 and var n) s.Button(n, down); };
        ei.Wheel = (amount, sideways) => { if (Source is { Away: true } s) s.Wheel(amount, sideways); };
        ei.Key = RealKey;
        _in = ei;
        _release = (x, y) => _ = Release(active, x + 0.5, y + 0.5);
        _inProblem = null;
        try
        {
            // The desktop watches the edge only while the pointer could cross. Otherwise it would catch the mouse for nothing.
            Edge? way = null;
            while (!token.IsCancellationRequested)
            {
                if (Source is not { } s) break;
                if (s.Away) { await Wait(); continue; }
                bool want = s.CanLeave;
                if (want && (moved || way != s.Way))
                {
                    (moved, way) = (false, s.Way);
                    if (enabled) await Call("Disable");
                    enabled = false;
                    await SetEdge(s.Way);
                }
                if (want != enabled) { enabled = want; await Call(want ? "Enable" : "Disable"); }
                await Wait();
            }
        }
        finally
        {
            (_in, _release) = (null, null);
            Lost();
            await Close(bus, session);
        }

        async Task Wait() { try { await again.WaitAsync(300, token); } catch (OperationCanceledException) { } }

        static double Part(Results r, int i) => r.TryGetValue("cursor_position", out var p) ? p.GetItem(i).GetDouble() : 0;

        async Task On<T>(string signal, Func<Results, T> read, Action<T> f) =>
            await bus.AddMatchAsync(new MatchRule { Type = MessageType.Signal, Path = Root, Interface = Capture, Member = signal },
                (Message m, object? _) => { var r = m.GetBodyReader(); return (r.ReadObjectPathAsString(), read(r.ReadDictionaryOfStringToVariantValue())); },
                n => { if (n.HasValue && n.Value.Item1 == session) f(n.Value.Item2); }, false);

        void Enter(Hit h)
        {
            active = h.Id;
            (restX, restY) = (0, 0);
            if (Source is { } s)
            {
                var (x, y) = _screens.Nearest((int)h.X, (int)h.Y);
                var (dx, dy) = s.Way switch { Edge.Left => (-1, 0), Edge.Right => (1, 0), Edge.Top => (0, -1), _ => (0, 1) };
                if (s.Move(x, y, x + dx, y + dy)) return;
                // Not now after all. Back a little, or the pointer would be caught again at once.
                _ = Release(h.Id, x - dx * 3, y - dy * 3);
            }
            else _ = Release(h.Id, h.X, h.Y);
        }

        void Lost() => Source?.Interrupt();

        async Task Release(uint id, double x, double y)
        {
            try
            {
                await bus.CallMethodAsync(Make(bus, Capture, "Release", "oa{sv}", (ref MessageWriter w) => w.WriteObjectPath(session),
                    new Results { ["activation_id"] = id, ["cursor_position"] = VariantValue.Struct(VariantValue.Double(x), VariantValue.Double(y)) }));
            }
            catch (Exception e) when (e is DBusExceptionBase or IOException or ObjectDisposedException) { } // it had ended already
        }

        Task Call(string what) => bus.CallMethodAsync(Make(bus, Capture, what, "oa{sv}", (ref MessageWriter w) => w.WriteObjectPath(session), []));

        async Task SetEdge(Edge side)
        {
            var z = await Ask(bus, Capture, "GetZones", "oa{sv}", [], (ref MessageWriter w) => w.WriteObjectPath(session), null, token);
            var zones = new List<ScreenRect>();
            var list = z["zones"];
            for (int i = 0; i < list.Count; i++)
            {
                var q = list.GetItem(i);
                int w = (int)q.GetItem(0).GetUInt32(), h = (int)q.GetItem(1).GetUInt32(), x = q.GetItem(2).GetInt32(), y = q.GetItem(3).GetInt32();
                zones.Add(new(x, y, x + w, y + h));
            }
            if (zones.Count == 0) return;
            // Only the other permission tells the scale.
            for (int i = 0; i < zones.Count; i++) if (_screens.Screens.FirstOrDefault(s => s with { Scale = 100 } == zones[i]) is { Scale: > 0 } known) zones[i] = known;
            if (!_screens.Same(zones)) _screens = new ScreenMap(zones);
            var lines = _screens.Borders(side).ToList();
            uint set = z["zone_set"].GetUInt32();
            await Ask(bus, Capture, "SetPointerBarriers", "oa{sv}aa{sv}u", [], (ref MessageWriter w) => w.WriteObjectPath(session), (ref MessageWriter w) =>
            {
                var a = w.WriteArrayStart(DBusType.Array);
                uint n = 0;
                foreach (var l in lines)
                    w.WriteDictionary(new Results { ["barrier_id"] = ++n, ["position"] = VariantValue.Struct(VariantValue.Int32(l.X1), VariantValue.Int32(l.Y1), VariantValue.Int32(l.X2), VariantValue.Int32(l.Y2)) });
                w.WriteArrayEnd(a);
                w.WriteUInt32(set);
            }, token);
        }
    }

    public override void Park() { } // the desktop did that already
    public override void Unpark(int x, int y) => _release?.Invoke(x, y);

    // ---- talking to the portal ----

    private sealed class Refused : Exception;
    private delegate void Write(ref MessageWriter w);

    private static MessageBuffer Make(DBusConnection bus, string of, string method, string signature, Write? first, Results options, Write? last = null)
    {
        var w = bus.GetMessageWriter();
        try
        {
            w.WriteMethodCallHeader(Desk, Root, of, method, signature);
            first?.Invoke(ref w);
            w.WriteDictionary(options);
            last?.Invoke(ref w);
            return w.CreateMessage();
        }
        finally { w.Dispose(); }
    }

    /// <summary>Calls a method whose answer comes later, as a signal, because the user may be asked first.</summary>
    private static async Task<Results> Ask(DBusConnection bus, string of, string method, string signature, Results options, Write? first, Write? last, CancellationToken ct)
    {
        var token = "fly" + Guid.NewGuid().ToString("N");
        options["handle_token"] = token;
        var path = $"{Root}/request/{bus.UniqueName![1..].Replace('.', '_')}/{token}";
        var answer = new TaskCompletionSource<(uint, Results)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var match = await bus.AddMatchAsync(new MatchRule { Type = MessageType.Signal, Path = path, Interface = "org.freedesktop.portal.Request", Member = "Response" },
            static (Message m, object? _) => { var r = m.GetBodyReader(); return (r.ReadUInt32(), r.ReadDictionaryOfStringToVariantValue()); },
            n => { if (n.HasValue) answer.TrySetResult(n.Value); else answer.TrySetException(new IOException("The desktop's permission service ended.")); }, false);
        await bus.CallMethodAsync(Make(bus, of, method, signature, first, options, last));
        var (code, results) = await answer.Task.WaitAsync(ct);
        return code == 0 ? results : throw new Refused();
    }

    /// <summary>So that the desktop's question can name Fly. Older desktops don't know this.</summary>
    private static async Task SayName(DBusConnection bus)
    {
        try { await bus.CallMethodAsync(Make(bus, "org.freedesktop.host.portal.Registry", "Register", "sa{sv}", (ref MessageWriter w) => w.WriteString("fly"), [])); }
        catch (DBusExceptionBase) { }
    }

    private static async Task<string> Create(DBusConnection bus, string of, string signature, string? window, CancellationToken ct)
    {
        var options = new Results { ["session_handle_token"] = "fly" + Guid.NewGuid().ToString("N") };
        if (of == Capture) options["capabilities"] = 3u; // keyboard and pointer
        var r = await Ask(bus, of, "CreateSession", signature, options, window is null ? null : (ref MessageWriter w) => w.WriteString(window), null, ct);
        var h = r["session_handle"];
        return h.Type == VariantValueType.ObjectPath ? h.GetObjectPathAsString() : h.GetString();
    }

    private static Task<int> Connect(DBusConnection bus, string of, string session) =>
        bus.CallMethodAsync(Make(bus, of, "ConnectToEIS", "oa{sv}", (ref MessageWriter w) => w.WriteObjectPath(session), []),
            static (Message m, object? _) =>
            {
                using var h = m.GetBodyReader().ReadHandle<SafeFileHandle>() ?? throw new IOException("No connection.");
                int fd = (int)h.DangerousGetHandle();
                h.SetHandleAsInvalid(); // libei closes it
                return fd;
            });

    /// <summary>Cancelled when the user stops the sharing in the desktop's own menu.</summary>
    private static async Task<CancellationTokenSource> Ended(DBusConnection bus, string session, CancellationToken ct)
    {
        var end = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await bus.AddMatchAsync(new MatchRule { Type = MessageType.Signal, Path = session, Interface = Session, Member = "Closed" }, static (Message m, object? _) => true, _ => end.Cancel(), false);
        return end;
    }

    private static async Task Close(DBusConnection bus, string session)
    {
        try
        {
            await bus.CallMethodAsync(Bye());
        }
        catch (Exception e) when (e is DBusExceptionBase or IOException or ObjectDisposedException) { }

        MessageBuffer Bye()
        {
            using var w = bus.GetMessageWriter();
            w.WriteMethodCallHeader(Desk, session, Session, "Close");
            return w.CreateMessage();
        }
    }

    public override void Dispose()
    {
        Listen(null);
        base.Dispose();
    }
}
