using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FlickFile.Tests;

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
        using var sync = new ClipboardFileSync(new AppConfig { ClipboardAutoLimitMb = 1 }, p.B, new StagingManager(p.ClipB));
        var ui = SynchronizationContext.Current!;
        var errors = new List<string>();
        sync.Failed += errors.Add;
        p.B.Received += b => ui.Post(_ => sync.OnReceived(b, sync.LocalCopies), null);
        p.B.ClipboardCleared += () => ui.Post(_ => sync.OnCleared(), null);
        var sentBack = new List<ReceivedBatch>();
        p.A.Received += b => ui.Post(_ => sentBack.Add(b), null);
        bool cleared = false;
        p.A.ClipboardCleared += () => cleared = true;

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

        // Text copied on B: A is told, and Deskflow emptying the clipboard no longer brings the files back.
        await Put(Text("new text on B"));
        await Until(() => cleared, "A told about the newer copy");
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

    [Fact, Trait("Category", "Clipboard")]
    public void WindowsRender() => Isolated(async () =>
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlickFileTests", "ui")).FullName;
        using var p = await new Pair().Connect();
        using var overlay = new OverlayWindow(new AppConfig());
        overlay.SetStatus(new TransferStatus(true, BatchKind.Files, "holiday video.mp4", 730, 1000, 98_000_000, 0));
        foreach (var (name, f) in new (string, Form)[]
        {
            ("overlay", overlay), ("peers", new PeersForm(p.A)), ("settings", new SettingsForm(new AppConfig { ReceiveFolder = @"C:\Users\me\FlickFile" }, _ => { })),
            ("pairing", new PairingForm(new PairingPrompt("LAPTOP-B", "847291", default))),
            ("history", new HistoryForm([new HistoryEntry(DateTime.Now, true, "LAPTOP-B", "report.docx", 123456, null)])),
        })
        {
            f.Show();
            await Task.Delay(150);
            using var bmp = new System.Drawing.Bitmap(f.Width, f.Height);
            f.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, f.Width, f.Height));
            bmp.Save(Path.Combine(dir, name + ".png"));
            f.Close();
        }
    });

    private static IEnumerable<Control> All(Control c) => c.Controls.Cast<Control>().SelectMany(All).Prepend(c);
    private static void Click(Form f, string text) => All(f).OfType<Button>().Single(b => b.Text == text).PerformClick();

    [Fact, Trait("Category", "App")]
    public void SettingsShowAndKeepTheirValues() => Isolated(async () =>
    {
        var c = new AppConfig { ReceiveFolder = Path.Combine(Path.GetTempPath(), "FlickFileTests", "set"), OverlayEdge = Edge.Top, ClipboardAutoLimitMb = 250, Sounds = false };
        bool? ports = null;
        using var f = new SettingsForm(c, x => ports = x);
        f.Show();
        await Task.Delay(100);
        Assert.Equal(c.ReceiveFolder, All(f).OfType<TextBox>().First(t => t.Parent is FlowLayoutPanel).Text);
        Assert.Contains(All(f).OfType<NumericUpDown>(), n => n.Text == "250");
        Assert.Equal("Top", All(f).OfType<ComboBox>().Single().Text);
        Click(f, "Save");
        Assert.False(ports);
        Assert.Equal((Edge.Top, 250, 52526, 0, false), (c.OverlayEdge, c.ClipboardAutoLimitMb, c.TransferPort, c.OverlayMonitor, c.Sounds));
    });

    /// <summary>The real App object with its windows, paired with a plain engine.</summary>
    [Fact, Trait("Category", "App")]
    public void WholeAppPairsReceivesAndSends() => Isolated(async () =>
    {
        const string Profile = "unittestapp";
        var cfg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FlickFile-" + Profile);
        if (Directory.Exists(cfg)) Directory.Delete(cfg, true);
        using var p = new Pair();
        var inbox = Path.Combine(p.Dir, "app-inbox");
        int port = Random.Shared.Next(20000, 60000);
        new Store(cfg).SaveConfig(new AppConfig { ReceiveFolder = inbox, TransferPort = port, DiscoveryPort = port, Sounds = false, ShowOverlay = false });
        var app = new App(Profile);
        try
        {
            var pairing = Task.Run(() => p.A.PairAsync(new(System.Net.IPAddress.Loopback, port), default));
            await Until(() => Application.OpenForms.OfType<PairingForm>().Any(), "pairing dialog");
            Click(Application.OpenForms.OfType<PairingForm>().Single(), "Codes match");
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

            // Files copied by the user -> staged at the engine, through the app's clipboard wiring.
            var staged = new TaskCompletionSource<ReceivedBatch>();
            p.A.Received += b => { if (b.Kind == BatchKind.Clipboard) staged.TrySetResult(b); };
            await Put(Files(g));
            Assert.Equal("from app.bin", (await staged.Task.WaitAsync(TimeSpan.FromSeconds(5))).Title);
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
