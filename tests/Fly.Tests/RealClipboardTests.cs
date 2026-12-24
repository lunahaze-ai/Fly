using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Fly.Tests;

/// <summary>
/// Uses the real Windows clipboard API inside a private window station, which has its own clipboard,
/// so the user's clipboard (and Deskflow) are never touched.
/// </summary>
public class RealClipboardTests
{
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateWindowStation(string? n, int f, uint a, IntPtr s);
    [DllImport("user32", SetLastError = true)] static extern bool SetProcessWindowStation(IntPtr h);
    [DllImport("user32")] static extern IntPtr GetProcessWindowStation();
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateDesktop(string n, IntPtr d, IntPtr m, int f, uint a, IntPtr s);
    [DllImport("user32", SetLastError = true)] static extern bool SetThreadDesktop(IntPtr h);

    private static void Isolated(Func<Task> test)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            var old = GetProcessWindowStation();
            try
            {
                var ws = CreateWindowStation(null, 0, 0x37F, IntPtr.Zero);
                if (ws == IntPtr.Zero || ws == old || !SetProcessWindowStation(ws)) throw new Win32Exception();
                var d = CreateDesktop("t", IntPtr.Zero, IntPtr.Zero, 0, 0x1FF, IntPtr.Zero);
                if (d == IntPtr.Zero || !SetThreadDesktop(d)) throw new Win32Exception();
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                var ctx = new ApplicationContext();
                async void Go() { try { await test(); } catch (Exception e) { error = e; } finally { ctx.ExitThread(); } }
                SynchronizationContext.Current!.Post(_ => Go(), null);
                Application.Run(ctx);
            }
            catch (Exception e) { error = e; }
            finally { SetProcessWindowStation(old); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        Assert.True(t.Join(40_000), "timed out");
        if (error is not null) throw new Exception(error.Message, error);
    }

    /// <summary>What another program does: empty the clipboard, then add formats.</summary>
    private static async Task Put(params (uint Format, byte[] Data)[] formats)
    {
        while (!NativeMethods.OpenClipboard(IntPtr.Zero)) await Task.Delay(5);
        NativeMethods.EmptyClipboard();
        foreach (var (f, data) in formats)
        {
            var m = NativeMethods.GlobalAlloc(0x42, (nuint)data.Length);
            Marshal.Copy(data, 0, NativeMethods.GlobalLock(m), data.Length);
            NativeMethods.GlobalUnlock(m);
            NativeMethods.SetClipboardData(f, m);
        }
        NativeMethods.CloseClipboard();
    }

    private static readonly uint Mark = NativeMethods.RegisterClipboardFormat("Deskflow Ownership"), Effect = NativeMethods.RegisterClipboardFormat("Preferred DropEffect");
    private static (uint, byte[]) Text(string s) => (NativeMethods.CF_UNICODETEXT, System.Text.Encoding.Unicode.GetBytes(s + "\0"));
    private static (uint, byte[]) Files(string f) => (NativeMethods.CF_HDROP, [20, .. new byte[15], 1, 0, 0, 0, .. System.Text.Encoding.Unicode.GetBytes(f + "\0\0")]);

    private static async Task Until(Func<bool> f, string what)
    {
        for (int i = 0; i < 250; i++) { if (f()) return; await Task.Delay(20); }
        Assert.Fail(what);
    }

    [Fact, Trait("Category", "Clipboard")]
    public void CopyPasteRoundTripWithDeskflowBehaviour() => Isolated(async () =>
    {
        using var p = await new Pair().Connect();
        await Until(() => p.B.Online, "B online");
        using var reader = new ClipboardWatcher();
        using var sync = new ClipboardSync(new AppConfig { ClipboardAutoLimitMb = 1 }, p.B, new StagingManager(p.ClipB), new ClipboardWatcher());
        var ui = SynchronizationContext.Current!;
        var errors = new List<string>();
        sync.Failed += errors.Add;
        p.B.Received += b => ui.Post(_ => sync.OnReceived(b, sync.LocalCopies), null);
        p.B.ClipboardCleared += () => ui.Post(_ => sync.OnCleared(), null);
        var sentBack = new List<ReceivedBatch>();
        p.A.Received += b => ui.Post(_ => sentBack.Add(b), null);
        string? text = null;
        p.A.ContentReceived += (c, _) => text = c.Text;

        // Files copied on A reach B's clipboard.
        await p.A.SendAsync(SendBatch.Create(BatchKind.Clipboard, [p.File("from a.txt", 500)]), default);
        await Until(() => ClipboardWatcher.State().Ours, "files on the clipboard");
        var got = await reader.ReadFilesAsync();
        Assert.Equal(500, new FileInfo(got!.Single()).Length);
        Assert.Equal(new ClipboardState(true, true, true, false), ClipboardWatcher.State());

        // Screen switch: Deskflow briefly shows old text, then empties the clipboard. The files must come back.
        for (int i = 0; i < 3; i++)
        {
            await Put((Mark, [1]), Text("old"));
            await Task.Delay(60);
            await Put((Mark, [1]));
            await Until(() => ClipboardWatcher.State().Ours, "files restored after a switch");
            Assert.Equal(got, await reader.ReadFilesAsync());
        }

        // Text copied on B goes to A, and Deskflow emptying the clipboard no longer brings the files back.
        await Put(Text("new text on B"));
        await Until(() => text == "new text on B", "text at A");
        await Put((Mark, [1]));
        await Task.Delay(200);
        Assert.False(ClipboardWatcher.State().Files);

        // Files copied on B go to A.
        await Put(Files(p.File("from b.txt", 700)));
        await Until(() => sentBack.Count == 1, "files sent to A");
        Assert.Equal("from b.txt", sentBack[0].Title);

        // Cut files stay local, and large copies wait for a click.
        await Put(Files(p.File("cut.txt", 10)), (Effect, [2, 0, 0, 0]));
        await Task.Delay(500);
        Assert.Single(sentBack);
        await Put(Files(p.File("large.bin", 2_000_000)));
        await Until(() => sync.Pending is not null, "large copy waits");
        sync.SendPending();
        await Until(() => sentBack.Count == 2, "large copy sent after the click");
        Assert.Empty(errors);
    });

    /// <summary>Two computers whose clipboard is the same one here, so one side is an engine and the other the real thing.</summary>
    [Fact, Trait("Category", "Clipboard")]
    public void TextHtmlAndPicturesGoBothWays() => Isolated(async () =>
    {
        using var p = await new Pair().Connect();
        await Until(() => p.B.Online, "B online");
        using var reader = new ClipboardWatcher();
        using var sync = new ClipboardSync(new AppConfig(), p.B, new StagingManager(p.ClipB), new ClipboardWatcher());
        var ui = SynchronizationContext.Current!;
        var errors = new List<string>();
        sync.Failed += errors.Add;
        p.B.CopyStamp = () => sync.LocalCopies;
        p.B.ContentReceived += (c, s) => ui.Post(_ => sync.OnContent(c, s), null);
        p.B.ClipboardCleared += () => ui.Post(_ => sync.OnCleared(), null);
        var atA = new List<ClipContent>();
        int cleared = 0;
        p.A.ContentReceived += (c, _) => ui.Post(_ => atA.Add(c), null);
        p.A.ClipboardCleared += () => Interlocked.Increment(ref cleared);
        uint Html = NativeMethods.RegisterClipboardFormat("HTML Format"), Png = NativeMethods.RegisterClipboardFormat("PNG"), NoHistory = NativeMethods.RegisterClipboardFormat("CanIncludeInClipboardHistory");
        bool Has(uint f) => NativeMethods.IsClipboardFormatAvailable(f);
        async Task Arrive(ClipContent c)
        {
            uint before = ClipboardWatcher.Sequence;
            Assert.True(await p.A.SendContentAsync(c, default));
            await Until(() => ClipboardWatcher.Sequence != before && ClipboardWatcher.State().Ours, "content on the clipboard");
        }

        // From A: text with HTML, as another Windows program reads it.
        await Arrive(new("ünï 文件 🎉\nzwei", "<b>ünï</b> 文件", null, false, true));
        var c = await reader.ReadContentAsync();
        Assert.Equal("ünï 文件 🎉\r\nzwei", c!.Text);
        Assert.Contains("<!--StartFragment--><b>ünï</b> 文件<!--EndFragment-->", c.Html);
        Assert.False(ClipboardWatcher.State().Files);
        Assert.Equal("ünï 文件 🎉\r\nzwei", Clipboard.GetText());

        // A picture with a see-through corner. Old programs get it on white.
        using var bmp = new System.Drawing.Bitmap(3, 2);
        bmp.SetPixel(0, 0, System.Drawing.Color.FromArgb(255, 200, 10, 20)); bmp.SetPixel(2, 1, System.Drawing.Color.FromArgb(255, 1, 2, 3));
        var ms = new MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        var png = ms.ToArray();
        await Arrive(new(null, null, png));
        Assert.Equal(png, (await reader.ReadContentAsync())!.Png);
        Assert.True(Has(NativeMethods.CF_DIB) && Has(NativeMethods.CF_BITMAP));
        void Check(System.Drawing.Bitmap b)
        {
            Assert.Equal((3, 2), (b.Width, b.Height));
            Assert.Equal([unchecked((int)0xFFC80A14), -1, unchecked((int)0xFF010203)], new[] { b.GetPixel(0, 0), b.GetPixel(1, 0), b.GetPixel(2, 1) }.Select(x => x.ToArgb()));
        }
        var dib = Pictures.PngToDib(png)!;
        Check(new(new MemoryStream(Pictures.DibToPng(dib)!)));

        // Deskflow empties the clipboard: the picture comes back. A text it brings itself stays.
        await Put((Mark, [1]));
        await Until(() => ClipboardWatcher.State().Ours && Has(Png), "picture restored");
        await Put((Mark, [1]), Text("from Deskflow"));
        await Task.Delay(300);
        Assert.False(ClipboardWatcher.State().Ours);
        Assert.Empty(atA); // nothing Fly or Deskflow wrote is taken for a copy

        // From B: text; then a screenshot, which offers no PNG; then Excel, where the picture stays out.
        await Put(Text("copied on B"), (Html, HtmlFormat.Make("<i>copied</i>")));
        await Until(() => atA.Count == 1, "text at A");
        Assert.Equal("copied on B", atA[0].Text);
        Assert.Contains("<i>copied</i>", atA[0].Html);
        Assert.False(atA[0].Secret);
        await Put((NativeMethods.CF_DIB, dib));
        await Until(() => atA.Count == 2, "picture at A");
        Check(new(new MemoryStream(atA[1].Png!)));
        await Put(Text("1\t2"), (NativeMethods.CF_DIB, dib));
        await Until(() => atA.Count == 3, "cells at A");
        Assert.Null(atA[2].Png);

        // Something that can't be shared: A is told. A copy in steps is sent once, and a copy put back by a clipboard manager isn't sent again.
        await Put((NativeMethods.RegisterClipboardFormat("Unknown"), [1]));
        await Until(() => cleared == 1, "A told about the newer copy");
        await Put(Text("st")); await Put(Text("step"));
        await Until(() => atA.Count == 4, "last step at A");
        await Task.Delay(100);
        await Put(Text("step"));
        await Task.Delay(400);
        Assert.Equal("step", atA[3].Text);
        Assert.Equal(4, atA.Count);

        // A password: marked on both sides, and gone from A once it is cleared here.
        await Put(Text("secret"), (NoHistory, new byte[4]));
        await Until(() => atA.Count == 5, "password at A");
        Assert.True(atA[4].Secret);
        await Put();
        await Until(() => cleared == 2, "A told that the password is gone");
        await Arrive(new("hidden", null, null, true));
        Assert.True((await reader.ReadContentAsync())!.Secret);
        await p.A.ClearPeerClipboardAsync();
        await Until(() => !Has(NativeMethods.CF_UNICODETEXT), "password removed");

        // The same without a password: it stays. A newer copy here wins over one still on its way.
        await Arrive(new("plain", null, null));
        await p.A.ClearPeerClipboardAsync();
        await Task.Delay(200);
        Assert.True(Has(NativeMethods.CF_UNICODETEXT));
        sync.OnContent(new("late", null, null), sync.LocalCopies - 1);
        await Task.Delay(200);
        Assert.Equal("plain", (await reader.ReadContentAsync())!.Text);
        Assert.Empty(errors);
    });

    [Fact, Trait("Category", "Clipboard")]
    public void HtmlFormatFindsTheCopiedPart()
    {
        foreach (var html in new[] { "ü <b>x</b>", "<html><head><style>b{}</style></head><body class=a>ü<b>x</b></body></html>", "<body><!--StartFragment-->é<!--EndFragment--></body>", "<!--StartFragment-->broken" })
        {
            var made = HtmlFormat.Make(html);
            var page = HtmlFormat.Parse(made)!;
            Assert.StartsWith("<", page);
            Assert.Equal(made, HtmlFormat.Make(page)); // nothing is added on the way back
            var text = System.Text.Encoding.UTF8.GetString(made);
            int At(string n) => int.Parse(text.Split(n + ":")[1][..10]);
            var part = System.Text.Encoding.UTF8.GetString(made, At("StartFragment"), At("EndFragment") - At("StartFragment"));
            Assert.Contains($"<!--StartFragment-->{part}<!--EndFragment-->", page);
        }
        Assert.Equal("ab", HtmlFormat.Parse("Version:0.9\r\nStartHTML:-1\r\nEndHTML:-1\r\nStartFragment:76\r\nEndFragment:78\r\n...ab"u8.ToArray()));
        Assert.Null(HtmlFormat.Parse("StartFragment:5\r\nEndFragment:9999\r\n"u8.ToArray()));
    }

    /// <summary>The real App object with its windows, paired with a plain engine.</summary>
    [Fact, Trait("Category", "App")]
    public void WholeAppPairsReceivesAndSends() => Isolated(async () =>
    {
        const string Profile = "unittestapp";
        var cfg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Fly-" + Profile);
        if (Directory.Exists(cfg)) Directory.Delete(cfg, true);
        using var p = new Pair();
        var inbox = Path.Combine(p.Dir, "app-inbox");
        int port = Pair.FreePort();
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(cfg).FullName, "history.json"), "[]");
        new Store(cfg).SaveConfig(new AppConfig { ReceiveFolder = inbox, TransferPort = port, DiscoveryPort = port, ShowOverlay = false });
        var app = new App(Profile, true);
        try
        {
            Assert.Null(app.Model.Problem);
            // While the panel is closed, a request is refused and shows nothing.
            var refused = await Assert.ThrowsAsync<TransferException>(() => Task.Run(() => p.A.PairAsync(new(System.Net.IPAddress.Loopback, port), default)));
            Assert.StartsWith("Open Fly on the other computer", refused.Message);
            await Task.Delay(200);
            Assert.Null(app.Model.Code);
            Assert.Null(typeof(App).GetField("_window", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(app));

            app.PostOpen();
            await Task.Delay(1000);
            var pairing = Task.Run(() => p.A.PairAsync(new(System.Net.IPAddress.Loopback, port), default));
            await Until(() => app.Model.Code is not null, "pairing code");
            app.Model.CodesMatch.Execute(null);
            await pairing;

            var f = p.File("to app.bin", 100_000);
            await Task.Run(() => p.Send(f));
            Assert.Equal(File.ReadAllBytes(f), File.ReadAllBytes(Path.Combine(inbox, "to app.bin")));

            // Dropped on the overlay -> arrives at the engine.
            var overlay = (OverlayWindow)typeof(App).GetField("_overlay", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(app)!; // hidden: fading needs a display, see OverlayTests
            var g = p.File("from app.bin", 100_000, 2);
            var drop = new DragEventArgs(new DataObject(DataFormats.FileDrop, new[] { g }), 0, 0, 0, DragDropEffects.Copy, DragDropEffects.Copy);
            typeof(OverlayWindow).GetMethod("OnDragDrop", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(overlay, [drop]);
            var got = Path.Combine(p.Dir, "inbox-a", "from app.bin");
            await Until(() => File.Exists(got), "file sent from the app");
            Assert.Equal(File.ReadAllBytes(g), File.ReadAllBytes(got));

            await Until(() => app.Model is { Link: Link.Connected, Peer: "A", Busy: false }, "window shows the link and no transfer");

            Assert.Equal(["config.json", "peers.json"], Directory.GetFiles(cfg).Select(Path.GetFileName).Order()); // no record of transfers, and the old one is gone

            // Files copied by the user -> staged at the engine, through the app's clipboard wiring.
            var staged = new TaskCompletionSource<ReceivedBatch>();
            p.A.Received += b => { if (b.Kind == BatchKind.Clipboard) staged.TrySetResult(b); };
            await Put(Files(g));
            Assert.Equal("from app.bin", (await staged.Task.WaitAsync(TimeSpan.FromSeconds(5))).Title);

            // The same for text, both ways.
            var text = new TaskCompletionSource<string?>();
            p.A.ContentReceived += (c, _) => text.TrySetResult(c.Text);
            await Put(Text("from app"));
            Assert.Equal("from app", await text.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(await p.A.SendContentAsync(new("to app", null, null), default));
            await Until(() => ClipboardWatcher.State().Ours && Clipboard.GetText() == "to app", "text from the engine");
        }
        finally
        {
            app.ExitThread();
            new CredentialStore(Profile).Delete(p.A.Me.DeviceId);
            await Task.Delay(200);
            Directory.Delete(cfg, true);
        }
    });
}
