using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

namespace Fly.Tests;

/// <summary>Needs two X servers of its own, named in FLY_TEST_DISPLAYS (":91 :92"), and xclip. tests/linux.sh starts them.</summary>
public class ClipboardTests
{
    private static readonly string[] Displays = (Environment.GetEnvironmentVariable("FLY_TEST_DISPLAYS") ?? throw new InvalidOperationException("Run tests/linux.sh")).Split(' ');

    /// <summary>One thread that runs everything posted to it, like a UI thread.</summary>
    private sealed class Ui : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback, object?)> _queue = [];
        public override void Post(SendOrPostCallback d, object? state) { if (!_queue.IsAddingCompleted) _queue.Add((d, state)); }
        public static void Run(Func<Task> test)
        {
            Exception? error = null;
            var t = new Thread(() =>
            {
                var ui = new Ui();
                SetSynchronizationContext(ui);
                async void Go() { try { await test(); } catch (Exception e) { error = e; } finally { ui._queue.CompleteAdding(); } }
                Go();
                foreach (var (d, s) in ui._queue.GetConsumingEnumerable()) d(s);
            });
            t.Start();
            Assert.True(t.Join(45_000), "timed out");
            if (error is not null) throw new Exception(error.Message, error);
        }
    }

    private static async Task Until(Func<bool> f, string what)
    {
        for (int i = 0; i < 250; i++) { if (f()) return; await Task.Delay(20); }
        Assert.Fail(what);
    }

    private static async Task<string> Paste(string display, string format)
    {
        using var p = Process.Start(new ProcessStartInfo("xclip", ["-display", display, "-selection", "clipboard", "-o", "-t", format]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var text = await p.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await p.WaitForExitAsync();
        return text;
    }

    private static async Task Copy(string display, string format, string data)
    {
        using var p = Process.Start(new ProcessStartInfo("xclip", ["-display", display, "-selection", "clipboard", "-i", "-t", format]) { RedirectStandardInput = true })!;
        await p.StandardInput.WriteAsync(data);
        p.StandardInput.Close();
        await p.WaitForExitAsync(); // it stays in the background and owns the clipboard
    }

    /// <summary>
    /// The clipboard side of Deskflow 1.26 on X11 (XWindowsClipboard, XWindowsScreen, Server::handleClipboardGrabbed):
    /// when another program takes the clipboard from it, it tells the other computer, where Deskflow takes the clipboard and offers nothing.
    /// Its window is visible while the pointer is on the other computer.
    /// </summary>
    private sealed unsafe class Deskflow : IDisposable
    {
        private readonly IntPtr _x;
        private readonly nint _window, _clipboard, _targets;
        private readonly nint[] _always, _text;
        private readonly ConcurrentQueue<Action> _work = new();
        private readonly Thread _thread;
        private volatile bool _stop;
        private string? _content;
        public Deskflow? Other;
        public int Grabs;

        public Deskflow(string display)
        {
            _x = X.XOpenDisplay(display);
            X.OwnDisplays[_x] = true;
            _window = X.XCreateSimpleWindow(_x, X.XDefaultRootWindow(_x), 0, 0, 1, 1, 0, 0, 0);
            X.XSelectInput(_x, _window, X.PropertyChangeMask);
            nint A(string n) => X.XInternAtom(_x, n, 0);
            (_clipboard, _targets) = (A("CLIPBOARD"), A("TARGETS"));
            _always = [_targets, A("MULTIPLE"), A("TIMESTAMP")];
            _text = [A("text/plain;charset=UTF-8"), A("text/plain;charset=utf-8"), A("UTF8_STRING"), A("text/plain;charset=ISO-10646-UCS-2"), A("text/unicode"), A("text/plain"), A("STRING")];
            _thread = new Thread(Loop) { IsBackground = true };
            _thread.Start();
        }

        /// <summary>The other computer's copy: its text, or nothing when it is something Deskflow can't carry.</summary>
        public void Take(string? content) => _work.Enqueue(() => { _content = content; X.XSetSelectionOwner(_x, _clipboard, _window, 0); });
        public Task PointerIsHere(bool here)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _work.Enqueue(() =>
            {
                if (here) X.XUnmapWindow(_x, _window); else X.XMapRaised(_x, _window);
                X.XGetSelectionOwner(_x, _clipboard); // waits for an answer, so the change has happened
                done.SetResult();
            });
            return done.Task;
        }

        private void Loop()
        {
            var e = stackalloc byte[256];
            while (!_stop)
            {
                while (_work.TryDequeue(out var a)) a();
                while (X.XPending(_x) > 0)
                {
                    X.XNextEvent(_x, e);
                    if (*(int*)e == 29) { Grabs++; Other?.Take(null); } // SelectionClear
                    if (*(int*)e != X.SelectionRequest) continue;
                    nint requestor = *(nint*)(e + 40), format = *(nint*)(e + 56), property = *(nint*)(e + 64), time = *(nint*)(e + 72);
                    bool ok = true;
                    nint[] all = _content is null ? _always : [.. _always, .. _text];
                    if (format == _targets) fixed (nint* p = all) X.XChangeProperty(_x, requestor, property, 4, 32, 0, (byte*)p, all.Length);
                    else if (_content is not null && _text.Contains(format)) fixed (byte* p = Encoding.UTF8.GetBytes(_content)) X.XChangeProperty(_x, requestor, property, format, 8, 0, p, _content.Length);
                    else ok = false;
                    new Span<byte>(e, 256).Clear();
                    *(int*)e = X.SelectionNotify; *(nint*)(e + 24) = _x; *(nint*)(e + 32) = requestor; *(nint*)(e + 40) = _clipboard; *(nint*)(e + 48) = format; *(nint*)(e + 56) = ok ? property : 0; *(nint*)(e + 64) = time;
                    X.XSendEvent(_x, requestor, 0, 0, e);
                }
                X.XGetSelectionOwner(_x, _clipboard); // see X11Clipboard.Loop
                Thread.Sleep(2);
            }
        }

        public void Dispose() { _stop = true; _thread.Join(); }
    }

    /// <summary>One computer: an engine, its clipboard and the sync between them.</summary>
    private sealed class Side : IDisposable
    {
        public readonly X11Clipboard Board;
        public readonly ClipboardSync Sync;
        public readonly List<string> Errors = [];
        public int Cleared, Arrived, Contents;

        public Side(TransferNode node, string staging, string display)
        {
            var ui = SynchronizationContext.Current!;
            Board = new X11Clipboard(display);
            Sync = new ClipboardSync(new AppConfig(), node, new StagingManager(staging), Board);
            Sync.Failed += Errors.Add;
            node.Received += b => ui.Post(_ => { Arrived++; Sync.OnReceived(b, Sync.LocalCopies); }, null);
            node.CopyStamp = () => Sync.LocalCopies;
            node.ContentReceived += (c, s) => ui.Post(_ => { Contents++; Sync.OnContent(c, s); }, null);
            node.ClipboardCleared += () => ui.Post(_ => { Cleared++; Sync.OnCleared(); }, null);
        }

        public void Dispose() => Sync.Dispose();
    }

    private static string Uri(string f) => FileUris.Make(f);

    [Fact]
    public void FileUrisRoundTrip()
    {
        var odd = "/home/me/ünï 文件 🎉 100% #1?.txt";
        Assert.DoesNotContain(FileUris.Make(odd), c => c is ' ' or '#' or '?' || c > 126);
        Assert.Equal([odd, "/a"], FileUris.Parse($"# comment\r\n{FileUris.Make(odd)}\r\nhttps://example.com/x\r\nfile://localhost/a\r\n"));
    }

    [Fact]
    public void CopyAndPasteWithOtherPrograms() => Ui.Run(async () =>
    {
        var d = Displays[0];
        using var p = await new Pair().Connect();
        await Until(() => p.B.Online, "B online");
        using var a = new Side(p.B, p.ClipB, d);
        var sent = new List<ReceivedBatch>();
        p.A.Received += b => { lock (sent) sent.Add(b); };
        int Sent() { lock (sent) return sent.Count; }

        // Files that arrive can be pasted in every file manager.
        var f = p.File("ünï 100% #1.txt", 500);
        await p.A.SendAsync(SendBatch.Create(BatchKind.Clipboard, [f]), default);
        await Until(() => a.Board.State.Ours, "files on the clipboard");
        var formats = (await Paste(d, "TARGETS")).Split('\n');
        Assert.Contains("text/uri-list", formats); Assert.Contains("x-special/gnome-copied-files", formats);
        Assert.DoesNotContain(formats, x => x.Contains("text/plain") || x.Contains("STRING")); // Deskflow would carry a text over
        var got = FileUris.Parse(await Paste(d, "text/uri-list")).Single();
        Assert.Equal(File.ReadAllBytes(f), File.ReadAllBytes(got));
        Assert.Equal($"copy\n{Uri(got)}", await Paste(d, "x-special/gnome-copied-files"));
        Assert.Equal("", await Paste(d, "UTF8_STRING"));

        // Text copied here goes to the other computer. The copy itself is left alone.
        string? text = null;
        p.A.ContentReceived += (c, _) => text = c.Text;
        await Copy(d, "UTF8_STRING", "hello");
        await Until(() => text == "hello", "text on the other side");
        Assert.Equal("hello", await Paste(d, "UTF8_STRING"));

        // Files copied in a file manager are sent, and Fly takes over the copy.
        var g = p.File("from linux.txt", 700);
        await Copy(d, "x-special/gnome-copied-files", $"copy\n{Uri(g)}");
        await Until(() => Sent() == 1, "sent from a GNOME copy");
        await Until(() => a.Board.State.Ours, "taken over");
        Assert.Equal([g], FileUris.Parse(await Paste(d, "text/uri-list")));
        await Copy(d, "text/uri-list", $"{Uri(g)}\r\n{Uri(f)}\r\n");
        await Until(() => Sent() == 2, "sent from a plain list");
        Assert.Equal("2 items", sent[1].Title);

        // A list too long for one X message. Files that were cut stay here.
        var many = Enumerable.Range(0, 6000).Select(i => p.File($"many/{i:D5} {new string('x', 60)}.txt", 1)).ToList();
        await Copy(d, "text/uri-list", string.Concat(many.Select(m => Uri(m) + "\r\n")));
        await Until(() => Sent() == 3, "sent a long list");
        Assert.Equal("6000 items", sent[2].Title);
        await Copy(d, "x-special/gnome-copied-files", $"cut\n{Uri(g)}");
        await Task.Delay(500);
        Assert.Equal(3, Sent());
        Assert.StartsWith("cut\n", await Paste(d, "x-special/gnome-copied-files")); // left alone, so that moving still works
        Assert.Empty(a.Errors);
    });

    [Fact]
    public void TextHtmlAndPicturesBetweenTwoComputers() => Ui.Run(async () =>
    {
        var (da, db) = (Displays[0], Displays[1]);
        using var p = await new Pair().Connect();
        await Until(() => p.B.Online, "B online");
        using Side a = new(p.A, Path.Combine(p.Dir, "clip-a"), da), b = new(p.B, p.ClipB, db);
        async Task Shows(string display, string format, string expected, string what)
        {
            for (int i = 0; i < 100; i++) { if (await Paste(display, format) == expected) return; await Task.Delay(30); }
            Assert.Fail(what);
        }

        await Copy(da, "UTF8_STRING", "ünï 文件 🎉\nzwei");
        await Shows(db, "UTF8_STRING", "ünï 文件 🎉\nzwei", "text on B");
        var formats = (await Paste(db, "TARGETS")).Split('\n');
        Assert.Contains("text/plain;charset=utf-8", formats); Assert.Contains("text/plain", formats);
        Assert.DoesNotContain("STRING", formats); Assert.DoesNotContain("text/uri-list", formats);
        Assert.False(b.Board.State.Files);
        await Copy(db, "UTF8_STRING", "back"); // and in the other direction
        await Shows(da, "UTF8_STRING", "back", "text on A");
        await Shows(da, "STRING", "back", "text for old programs");
        await Copy(da, "text/html", "<b>é</b>");
        await Shows(db, "text/html", "<b>é</b>", "HTML on B");

        // A clipboard manager puts the copy back as its own: that must not go round in circles.
        int before = a.Contents + b.Contents;
        await Copy(db, "text/html", "<b>é</b>");
        await Task.Delay(500);
        Assert.Equal(before, a.Contents + b.Contents);

        // A picture larger than one part of a slow X transfer, byte by byte the same.
        var png = new byte[6_000_000];
        new Random(3).NextBytes(png);
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 1, 0, 0, 0, 1, 0 }.CopyTo(png, 0);
        var f = Path.Combine(p.Dir, "p.png"); var g = Path.Combine(p.Dir, "q.png");
        File.WriteAllBytes(f, png);
        using (var c = Process.Start("xclip", ["-display", da, "-selection", "clipboard", "-i", "-t", "image/png", f])) await c.WaitForExitAsync();
        await Until(() => b.Contents == 3 && b.Board.State.Ours, "picture on B");
        using (var c = Process.Start("bash", ["-c", $"xclip -display {db} -selection clipboard -o -t image/png > {g}"])) await c.WaitForExitAsync();
        Assert.Equal(png, File.ReadAllBytes(g));

        // A password from A goes away on B too when A's clipboard is emptied.
        using var from = new X11Clipboard(da, "Not.Fly"); // plays the password manager
        await from.WriteContentAsync(new("hunter2", null, null, true));
        await Shows(db, "UTF8_STRING", "hunter2", "password on B");
        Assert.Equal("secret", await Paste(db, "x-kde-passwordManagerHint"));
        await from.ClearOwnAsync();
        await Shows(db, "UTF8_STRING", "", "password gone from B");
        Assert.Empty(a.Errors); Assert.Empty(b.Errors);
    });

    [Fact]
    public void TwoLinuxComputersWithDeskflowDontFightOverTheClipboard() => Ui.Run(async () =>
    {
        using var p = await new Pair().Connect();
        await Until(() => p.B.Online, "B online");
        using Deskflow da = new(Displays[0]), db = new(Displays[1]);
        (da.Other, db.Other) = (db, da);
        using Side a = new(p.A, Path.Combine(p.Dir, "clip-a"), Displays[0]), b = new(p.B, p.ClipB, Displays[1]);
        int Changes() => (int)(a.Board.Sequence + b.Board.Sequence);

        async Task Settle(string when)
        {
            int start = Changes();
            for (int i = 0; i < 5; i++)
            {
                int before = Changes();
                await Task.Delay(1000);
                if (Changes() == before) return;
            }
            Assert.Fail($"{when}: the clipboards keep changing ({Changes() - start} times in 5 seconds)");
        }
        // Deskflow leaves one screen before it enters the other, so the pointer is never on both.
        async Task GoTo(bool toB) { await (toB ? da : db).PointerIsHere(false); await (toB ? db : da).PointerIsHere(true); }

        // Deskflow owns A's clipboard at first, so that it notices the copy.
        await GoTo(false);
        da.Take("old text");
        await Settle("start");

        var f = p.File("doc.txt", 900);
        await Copy(Displays[0], "x-special/gnome-copied-files", $"copy\n{Uri(f)}");
        await Until(() => b.Arrived == 1, "sent to B");
        await Settle("after the copy");
        Assert.Equal([f], FileUris.Parse(await Paste(Displays[0], "text/uri-list"))); // still there where the pointer is

        for (int i = 0; i < 3; i++) // there and back again
        {
            await GoTo(true);
            await Until(() => b.Board.State.Ours, $"files on B, round {i}");
            Assert.Equal(File.ReadAllBytes(f), File.ReadAllBytes(FileUris.Parse(await Paste(Displays[1], "text/uri-list")).Single()));
            await Settle($"on B, round {i}");
            await GoTo(false);
            await Until(() => a.Board.State.Ours, $"files on A, round {i}");
            Assert.Equal([f], FileUris.Parse(await Paste(Displays[0], "text/uri-list")));
            await Settle($"on A, round {i}");
        }

        // Now a text on B. Deskflow brings it to A, and the old files stay away.
        await GoTo(true);
        await Until(() => b.Board.State.Ours, "files on B again");
        await Copy(Displays[1], "UTF8_STRING", "newer text");
        await Until(() => a.Contents > 0, "text sent to A");
        da.Take("newer text");
        await GoTo(false);
        await Settle("text on A");
        Assert.Equal("newer text", await Paste(Displays[0], "UTF8_STRING"));
        Assert.Empty(a.Errors); Assert.Empty(b.Errors);
    });
}
