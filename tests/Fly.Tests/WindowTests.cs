using System.Diagnostics;
using System.Net;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Fly.Tests;

public class WindowTests
{
    private static MainViewModel Model(FakeHost? host = null, AppConfig? config = null) =>
        new(config ?? new AppConfig { ReceiveFolder = @"C:\Users\me\Fly" }, host ?? new(), "STUDIO-PC") { MyAddress = "192.168.1.20", Monitors = ["1 (main)", "2"] };

    private static readonly DateTime Now = DateTime.Now.Date.AddHours(15);
    private static IEnumerable<(string Name, MainViewModel Vm)> Screens()
    {
        var m = Model(); m.AskFirewall = true; yield return ("1-welcome", m);
        m = Model(); m.SetFound([new(Guid.NewGuid(), "LAPTOP-B", new(IPAddress.Parse("192.168.1.42"), 52526), Now)]); m.PairError = "No answer from 192.168.1.42. Check that Fly is open on that computer and allowed through its firewall."; yield return ("2-found", m);
        m = Model(); m.ByAddress = true; m.PairError = "Enter an address like 192.168.1.42. Fly shows it on the other computer, in this same place."; yield return ("2-address", m);
        m = Model(); m.ShowCode(new("LAPTOP-B", "847291", default)); yield return ("3-code", m);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B"); yield return ("4-home", m);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B");
        var t = new TransferItem(Guid.NewGuid(), true, "holiday video.mp4", "LAPTOP-B", () => { }); t.Update(new(t.Id, true, BatchKind.Files, "holiday video.mp4", 1_400_000_000, 1_930_000_000, 98_000_000, 0)); m.Transfers.Add(t);
        m.Transfers.Add(new TransferItem(Guid.NewGuid(), true, "Photos", "LAPTOP-B", () => { }) { Detail = "Waiting to start" });
        var f = Path.GetTempFileName(); try { m.SetPending(SendBatch.Create(BatchKind.Clipboard, [f])); } finally { File.Delete(f); }
        yield return ("5-busy", m);
        m = Model(); m.SetLink(Link.Offline, "LAPTOP-B"); m.Problem = "Files can't arrive because another program is using port 52526. Choose a different transfer port in Settings."; yield return ("6-offline", m);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B"); m.InputTrouble = "Deskflow is running. Stop it on this computer first, so that the two don't fight over the mouse."; yield return ("6-trouble", m);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B"); m.Page = 1; m.UpdateText = "0.4.0 installs when you're away"; yield return ("8-settings", m);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B"); m.Page = 4; m.UpdateText = "0.4.0 installs when you're away"; m.UpdateButton = "Install now"; yield return ("8-start", m);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B"); m.Page = 3; yield return ("8-files", m);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B"); m.Page = 2; yield return ("8-mouse-off", m);
        m = Model(config: new() { ReceiveFolder = @"C:\Users\me\Fly", ShareInput = true }); m.SetLink(Link.Connected, "LAPTOP-B"); m.Page = 2; m.InputStatus = "Ready. Ctrl+Alt+Backspace brings the mouse back.\nRound trip: 3.1 ms, 95% under 6.4 ms, worst 21 ms"; m.GuardText = "LAPTOP-B can't type there yet"; m.GuardButton = "Set up"; m.CanChangePointer = true; m.Pointer = (int)PointerStyle.Ember; yield return ("8-input", m);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B"); m.AskShare = true; yield return ("9-share", m);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B"); m.AskAccess = true; yield return ("9-access", m);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B"); m.ShowCode(new("LAPTOP-B", "847291", default, true)); yield return ("9-guard", m);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B"); m.Page = 5; m.TransferPort = "99"; m.ApplyPorts.Execute(null); yield return ("9-network", m);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B"); m.AskRemove.Execute(null); yield return ("9-unpair", m);
    }

    private static void Sta(Action f)
    {
        Exception? error = null;
        var t = new Thread(() => { try { SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext()); f(); } catch (Exception e) { error = e; } finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join();
        if (error is not null) throw new Exception(error.Message, error);
    }

    private static MainView Lay(MainViewModel vm, string theme)
    {
        var v = new MainView { DataContext = vm };
        v.UseTheme(theme);
        for (int i = 0; i < 2; i++)
        {
            v.Measure(new(300, double.PositiveInfinity)); v.Arrange(new(v.DesiredSize)); v.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        }
        return v;
    }

    private static IEnumerable<DependencyObject> Tree(DependencyObject o)
    {
        yield return o;
        if (o is UIElement { Visibility: not Visibility.Visible }) yield break;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++) foreach (var c in Tree(VisualTreeHelper.GetChild(o, i))) yield return c;
    }

    private sealed class Listener(List<string> to) : TraceListener { public override void Write(string? m) { } public override void WriteLine(string? m) => to.Add(m!); }

    [Fact, Trait("Category", "Window")]
    public void EveryScreenRendersAndIsAccessible() => Sta(() =>
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyTests", "ui")).FullName;
        var bindingErrors = new List<string>();
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
        PresentationTraceSources.DataBindingSource.Listeners.Add(new Listener(bindingErrors));
        var problems = new List<string>();
        foreach (var theme in new[] { "Light", "Dark", "Contrast" })
        {
            var shots = Screens().Select(s => (s.Name, View: Lay(s.Vm, theme))).ToList();
            foreach (var (name, v) in shots)
            {
                if (v.ActualHeight > 530) problems.Add($"{name} is {v.ActualHeight:0} px tall: too much for a tray panel");
                if (v.SettingsScroll.ScrollableHeight > 0) problems.Add($"{name} has to be scrolled");
                foreach (var c in Tree(v).OfType<Control>().Where(c => c.IsEnabled && c is Button or TextBox or CheckBox or ComboBox or ProgressBar && c.Visibility == Visibility.Visible))
                {
                    if (c is Button { Focusable: false } or RepeatButton) continue;
                    if (string.IsNullOrWhiteSpace(UIElementAutomationPeer.CreatePeerForElement(c)?.GetName())) problems.Add($"{name}: {c.GetType().Name} has no accessible name");
                    if (c is Button or CheckBox or ComboBox && (c.ActualHeight < 28 || c.ActualWidth < 28)) problems.Add($"{name}: {c} is only {c.ActualWidth:0}x{c.ActualHeight:0}");
                }
            }
            // One sheet per theme, at 150% so that small text can be judged.
            var draw = new DrawingVisual();
            double x = 10, y = 10, row = 0, bottom = 0;
            using (var dc = draw.RenderOpen())
            {
                dc.DrawRectangle(Brushes.Gray, null, new(0, 0, 1330, 1700));
                foreach (var (_, v) in shots)
                {
                    if (x > 1000) { x = 10; y += row + 10; row = 0; }
                    dc.DrawRectangle(new VisualBrush(v) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new(x, y, v.ActualWidth, v.ActualHeight));
                    x += 330; row = Math.Max(row, v.ActualHeight); bottom = y + row + 10;
                }
            }
            var bmp = new RenderTargetBitmap(1330 * 3 / 2, (int)(bottom * 1.5), 144, 144, PixelFormats.Pbgra32);
            bmp.Render(draw);
            var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bmp));
            using var o = File.Create(Path.Combine(dir, $"{theme}.png")); png.Save(o);
        }
        Assert.Empty(problems.Distinct());
        Assert.Empty(bindingErrors.Distinct());
    });

    /// <summary>Also when Windows never gave it the focus. On a desktop that nobody sees.</summary>
    [Fact] public void ThePanelIsEasyToClose()
    {
        var d = CreateDesktop("FlyPanel" + Guid.NewGuid().ToString("N")[..8], 0, 0, 0, 0x10000000, 0);
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try
            {
                Assert.True(SetThreadDesktop(d));
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                (IntPtr Front, bool Ours, bool Clicked) now = (5, false, false);
                var m = Model();
                var w = new MainWindow(m, new FakeHost()) { Look = () => now };
                void Wait(int ms) { var f = new DispatcherFrame(); var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) }; t.Tick += (_, _) => { t.Stop(); f.Continue = false; }; t.Start(); Dispatcher.PushFrame(f); }
                w.Open(false);
                now.Clicked = true; Wait(300); Assert.True(w.IsVisible); // setup stays while the user looks at the other screen
                now.Clicked = false; m.SetLink(Link.Connected, "B"); Wait(300); Assert.True(w.IsVisible); // paired, and nobody has clicked yet
                now.Clicked = true; Wait(300); Assert.False(w.IsVisible);
                now.Clicked = false; w.Open(false); Wait(300); Assert.True(w.IsVisible);
                now.Front = 6; Wait(300); Assert.False(w.IsVisible); // another window, as with Alt+Tab
                now.Ours = true; now.Clicked = true; w.Open(false); Wait(300); Assert.True(w.IsVisible); // its own lists and dialogs
                now = (6, false, false);
                w.Press(); w.HidePanel(); Wait(600); w.Toggle(); Assert.False(w.IsVisible); // a slow click on the tray icon, whose first half closed it
                w.Press(); w.Toggle(); Assert.True(w.IsVisible);
                w.Press(); w.Toggle(); Assert.False(w.IsVisible);
                w.Exit();
            }
            catch (Exception e) { failed = e; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
        CloseDesktop(d);
        Assert.Null(failed);
    }

    [System.Runtime.InteropServices.DllImport("user32", EntryPoint = "CreateDesktopW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, int flags, uint access, IntPtr attributes);
    [System.Runtime.InteropServices.DllImport("user32")] private static extern bool SetThreadDesktop(IntPtr d);
    [System.Runtime.InteropServices.DllImport("user32")] private static extern bool CloseDesktop(IntPtr d);

    [Theory, InlineData("Light"), InlineData("Dark")]
    public void ColoursMeetWcagAa(string theme) => Sta(() =>
    {
        var r = Lay(Model(), theme).Resources.MergedDictionaries[0];
        double Ratio(string a, string b) => MainView.Contrast(((SolidColorBrush)r[a]).Color, ((SolidColorBrush)r[b]).Color);
        var low = new List<string>();
        foreach (var (fg, bgs, min) in new (string, string[], double)[]
        {
            ("Text", ["Bg", "Surface"], 7), ("Text2", ["Bg", "Surface"], 4.5), ("AccentText", ["Bg"], 4.5), ("OnAccent", ["Accent"], 4.5), ("Danger", ["Bg"], 4.5),
            ("BorderStrong", ["Bg"], 3), ("Accent", ["Bg", "Surface"], 3),
        })
            foreach (var bg in bgs) if (Ratio(fg, bg) < min) low.Add($"{fg} on {bg}: {Ratio(fg, bg):0.00} < {min}");
        Assert.Empty(low);
    });

    [Fact]
    public async Task ModelBehaviour()
    {
        var host = new FakeHost();
        var c = new AppConfig { ClipboardAutoLimitMb = 250 };
        var m = Model(host, c);
        Assert.Equal(["25 MB", "100 MB", "250 MB", "500 MB", "1 GB"], m.LimitNames);
        m.Limit = 4; Assert.Equal(1024, c.ClipboardAutoLimitMb);
        m.Address = "nonsense"; m.PairByAddress.Execute(null); Assert.NotNull(m.PairError); Assert.DoesNotContain(host.Calls, x => x.StartsWith("Pair"));
        m.Address = "42"; m.PairByAddress.Execute(null); Assert.DoesNotContain(host.Calls, x => x.StartsWith("Pair"));
        m.Address = " 192.168.1.42 "; m.PairByAddress.Execute(null); Assert.Contains("Pair 192.168.1.42:52526", host.Calls);
        m.TransferPort = "80"; m.ApplyPorts.Execute(null); Assert.NotNull(m.PortError); Assert.DoesNotContain("Restart", host.Calls);
        m.TransferPort = "50000"; m.ApplyPorts.Execute(null); Assert.Equal(50000, c.TransferPort); Assert.Contains("Restart", host.Calls);

       
        // Back goes one step, and the overview says what is behind each part.
        m.OpenSettings.Execute(null); Assert.Equal(("Settings", "Off", "Not paired"), (m.PageTitle, m.MouseSummary, m.ConnectionSummary));
        m.OpenMouse.Execute(null); Assert.Equal("Mouse and keyboard", m.PageTitle); m.Back.Execute(null); Assert.Equal(1, m.Page); m.Back.Execute(null); Assert.Equal(0, m.Page);
        // The size stays while the effect is off.
        Assert.Equal(["Off", "Ripple", "Glow", "Echo", "Settle", "Comet", "Bloom", "Glass", "Silk", "Mosaic", "Stardust", "Focus"], m.Effects);
        m.EffectSize = 2; m.Effect = 5; Assert.Equal((RingSize.Large, Effect.Comet), (c.ArrivalRing, c.ArrivalEffect));
        m.Effect = 0; Assert.Equal((RingSize.Off, false, 2), (c.ArrivalRing, m.HasEffect, m.EffectSize)); m.EffectSize = 0; Assert.Equal(RingSize.Off, c.ArrivalRing);
        m.Effect = 1; Assert.Equal((RingSize.Small, Effect.Ripple), (c.ArrivalRing, c.ArrivalEffect));

        Assert.Equal(["Standard", "Onyx", "Pearl", "Glass", "Ember", "Halo", "Contour", "Fold", "Vertex", "Aurum", "Eclipse"], m.Pointers);
        m.Pointer = 4; m.Pointer = -1; Assert.Equal((PointerStyle.Ember, 4), (c.Pointer, m.Pointer));

        // Only setup keeps the panel open when the user clicks elsewhere.
        Assert.True(m.Stays); m.SetLink(Link.Connected, "B"); Assert.False(m.Stays);

        // Esc never confirms.
        var answer = m.ShowCode(new("B", "123456", default)); Assert.True(m.Dialog); m.Reset(); Assert.True(m.Dialog && m.Stays); m.Dismiss(); Assert.False(await answer); Assert.False(m.Dialog);
        m.AskRemove.Execute(null); m.Reset(); Assert.False(m.Dialog); Assert.DoesNotContain("RemovePeer", host.Calls);
    }

    [Fact]
    public void SettingsAndKeysOfTheOldNameCarryOver()
    {
        var dir = Path.Combine(Path.GetTempPath(), "FlyTests", Guid.NewGuid().ToString("N"));
        var id = Guid.NewGuid();
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(CryptoService.KeySize);
        const string Profile = "unittestimport";
        var old = new CredentialStore(Profile);
        try
        {
            var before = new Store(Path.Combine(dir, "old"));
            before.SaveConfig(new AppConfig { ReceiveFolder = @"C:\kept", DeviceId = id });
            before.SavePeer(new(id, "LAPTOP-B", "192.168.1.42", 52526, Now, Now));
            var now = new Store(Path.Combine(dir, "new"));
            now.ImportFrom(before.Folder);
            Assert.Equal((id, @"C:\kept"), (now.LoadConfig().DeviceId, now.LoadConfig().ReceiveFolder));
            Assert.Equal("LAPTOP-B", now.LoadPeer()!.MachineName);
            now.SavePeer(null); now.ImportFrom(before.Folder); Assert.Null(now.LoadPeer()); // only once

            old.SaveAs($"FlickFile/{Profile}/{id:N}", key);
            Assert.Equal(key, old.Load(id)!);
        }
        finally { old.Delete(id); Directory.Delete(dir, true); }
        Assert.Null(old.Load(id));
    }
}
