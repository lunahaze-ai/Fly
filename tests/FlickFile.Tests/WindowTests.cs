using System.Diagnostics;
using System.Net;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace FlickFile.Tests;

internal sealed class FakeHost : IHost
{
    public List<string> Calls { get; } = [];
    private void Log([System.Runtime.CompilerServices.CallerMemberName] string? n = null) => Calls.Add(n!);
    public void PickFiles() => Log(); public void PickFolder() => Log(); public void Send(IReadOnlyList<string> p) => Calls.Add("Send " + string.Join(",", p));
    public void Cancel(Guid t) => Log(); public void Pair(IPEndPoint a) => Calls.Add($"Pair {a}"); public void RemovePeer() => Log();
    public void AllowFirewall() => Log(); public void SkipFirewall() => Log(); public void SendPending() => Log(); public void DismissPending() => Log();
    public void OpenReceiveFolder() => Log(); public void PickReceiveFolder() => Log(); public void Reveal(string p) => Calls.Add("Reveal " + p); public void CopyText(string t) => Log();
    public void ConfigChanged() => Log(); public void Restart() => Log(); public void ClearHistory() => Log();
}

public class WindowTests
{
    private static MainViewModel Model(FakeHost? host = null, AppConfig? config = null) =>
        new(config ?? new AppConfig { ReceiveFolder = @"C:\Users\me\FlickFile" }, host ?? new(), "STUDIO-PC") { MyAddress = "192.168.1.20", Monitors = ["1 (main)", "2"] };

    private static readonly DateTime Now = DateTime.Now.Date.AddHours(15);
    private static List<HistoryEntry> History() =>
    [
        new(Now, true, "LAPTOP-B", "Quarterly report.pdf", 2_400_000, null, BatchKind.Files, [@"C:\a"]),
        new(Now.AddMinutes(-12), false, "LAPTOP-B", "A very long file name that keeps going so we can see how it is cut off at the end.mp4", 1_930_000_000, null, BatchKind.Files, [@"C:\b"]),
        new(Now.AddMinutes(-40), true, "LAPTOP-B", "Photos", 640_000_000, "The connection was lost. Send the same files again to resume.", BatchKind.Files, [@"C:\c"]),
        new(Now.AddDays(-1), false, "LAPTOP-B", "3 items", 88_000, null), new(Now.AddDays(-4), true, "LAPTOP-B", "backup.zip", 9_000_000_000, "Cancelled"),
    ];

    private static IEnumerable<(string Name, MainViewModel Vm, int Height)> Screens()
    {
        var m = Model(); m.AskFirewall = true; yield return ("1-welcome", m, 860);
        m = Model(); m.SetFound([new(Guid.NewGuid(), "LAPTOP-B", new(IPAddress.Parse("192.168.1.42"), 52526), Now)]); m.PairError = "No answer from 192.168.1.42. Check that FlickFile is open on that computer and allowed through its firewall."; yield return ("2-found", m, 720);
        m = Model(); m.ShowCode(new("LAPTOP-B", "847291", default)); yield return ("3-code", m, 720);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B"); m.SetHistory(History()); yield return ("4-home", m, 760);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B");
        var t = new TransferItem(Guid.NewGuid(), true, "holiday video.mp4", "LAPTOP-B", () => { }); t.Update(new(t.Id, true, BatchKind.Files, "holiday video.mp4", 1_400_000_000, 1_930_000_000, 98_000_000, 0)); m.Transfers.Add(t);
        m.Transfers.Add(new TransferItem(Guid.NewGuid(), true, "Photos", "LAPTOP-B", () => { }) { Detail = "Waiting to start" });
        var f = Path.GetTempFileName(); try { m.SetPending(SendBatch.Create(BatchKind.Clipboard, [f])); } finally { File.Delete(f); }
        yield return ("5-busy", m, 900);
        m = Model(); m.SetLink(Link.Offline, "LAPTOP-B"); m.Problem = "Files can't arrive because another program is using port 52526. Choose a different transfer port in Settings."; m.SetHistory(History()); yield return ("6-offline", m, 760);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B"); m.SetHistory(History()); m.Page = 1; yield return ("7-activity", m, 720);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B"); m.Page = 1; yield return ("8-empty", m, 480);
        m = Model(); m.SetLink(Link.Connected, "LAPTOP-B"); m.Page = 2; m.TransferPort = "99"; m.ApplyPorts.Execute(null); yield return ("9-settings", m, 1480);
    }

    private static void Sta(Action f)
    {
        Exception? error = null;
        var t = new Thread(() => { try { SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext()); f(); } catch (Exception e) { error = e; } finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join();
        if (error is not null) throw new Exception(error.Message, error);
    }

    private static MainView Lay(MainViewModel vm, string theme, int height, int width = 464)
    {
        var v = new MainView { DataContext = vm };
        v.UseTheme(theme);
        for (int i = 0; i < 2; i++)
        {
            v.Measure(new(width, height)); v.Arrange(new(0, 0, width, height)); v.UpdateLayout();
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
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlickFileTests", "ui")).FullName;
        var bindingErrors = new List<string>();
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
        PresentationTraceSources.DataBindingSource.Listeners.Add(new Listener(bindingErrors));
        var problems = new List<string>();
        foreach (var theme in new[] { "Light", "Dark", "Contrast" })
        {
            var shots = Screens().Select(s => (s.Name, View: Lay(s.Vm, theme, s.Height), s.Height)).ToList();
            foreach (var (name, v, _) in shots)
                foreach (var c in Tree(v).OfType<Control>().Where(c => c.IsEnabled && c is Button or TextBox or CheckBox or ListBox or ListBoxItem or ProgressBar && c.Visibility == Visibility.Visible))
                {
                    if (c is Button { Focusable: false } or RepeatButton) continue;
                    if (string.IsNullOrWhiteSpace(UIElementAutomationPeer.CreatePeerForElement(c)?.GetName())) problems.Add($"{name}: {c.GetType().Name} has no accessible name");
                    if (c is Button or CheckBox or ListBoxItem && (c.ActualHeight < 32 || c.ActualWidth < 32)) problems.Add($"{name}: {c} is only {c.ActualWidth:0}x{c.ActualHeight:0}");
                }
            // One sheet per row of screens.
            foreach (var (part, set) in new[] { ("a", shots.Take(3)), ("b", shots.Skip(3).Take(3)), ("c", shots.Skip(6)) })
            {
                var draw = new DrawingVisual();
                int x = 10, h = set.Max(s => s.Height) + 20;
                using (var dc = draw.RenderOpen())
                {
                    dc.DrawRectangle(Brushes.Gray, null, new(0, 0, set.Count() * 474 + 10, h));
                    foreach (var s in set) { dc.DrawRectangle(new VisualBrush(s.View) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new(0, 0, 464, s.Height) }, null, new(x, 10, 464, s.Height)); x += 474; }
                }
                var bmp = new RenderTargetBitmap(x, h, 96, 96, PixelFormats.Pbgra32);
                bmp.Render(draw);
                var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bmp));
                using var o = File.Create(Path.Combine(dir, $"{theme}-{part}.png")); png.Save(o);
            }
        }
        Assert.Empty(problems.Distinct());
        Assert.Empty(bindingErrors.Distinct());
    });

    [Theory, InlineData("Light"), InlineData("Dark")]
    public void ColoursMeetWcagAa(string theme) => Sta(() =>
    {
        var r = Lay(Model(), theme, 700).Resources.MergedDictionaries[0];
        double Lum(string k) { var c = ((SolidColorBrush)r[k]).Color; double F(byte b) { double x = b / 255.0; return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); } return 0.2126 * F(c.R) + 0.7152 * F(c.G) + 0.0722 * F(c.B); }
        double Ratio(string a, string b) { double x = Lum(a), y = Lum(b); return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05); }
        var low = new List<string>();
        foreach (var (fg, bgs, min) in new (string, string[], double)[]
        {
            ("Text", ["Bg", "Surface", "Surface2", "AccentSoft", "DangerSoft"], 7), ("Text2", ["Bg", "Surface", "Surface2"], 4.5), ("AccentText", ["Bg", "Surface", "AccentSoft"], 4.5),
            ("OnAccent", ["Accent", "AccentHover"], 4.5), ("Danger", ["Bg", "Surface", "DangerSoft"], 4.5), ("Success", ["SuccessSoft"], 3), ("Warn", ["WarnSoft"], 3),
            ("BorderStrong", ["Bg", "Surface"], 3), ("Accent", ["Bg", "Surface", "Surface2"], 3),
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

        m.SetHistory(History()); m.Filter = 3;
        Assert.True(m.Activity.Single().CanRetry); m.Activity.Single().Retry.Execute(null); Assert.Contains(@"Send C:\c", host.Calls);
        m.Filter = 2; Assert.All(m.Activity, a => Assert.StartsWith("From", a.Detail));

        // Esc never confirms.
        var answer = m.ShowCode(new("B", "123456", default)); Assert.True(m.Dialog); m.Dismiss(); Assert.False(await answer); Assert.False(m.Dialog);
        m.AskRemove.Execute(null); m.Dismiss(); Assert.DoesNotContain("RemovePeer", host.Calls);
    }
}
