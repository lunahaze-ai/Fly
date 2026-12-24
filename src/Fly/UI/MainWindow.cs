using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace Fly;

/// <summary>
/// The panel above the tray, like the Windows volume or Wi-Fi panel: no title bar, no taskbar button,
/// as tall as its content, and gone after a click elsewhere.
/// </summary>
internal sealed class MainWindow : Window
{
    private const double Gap = 12;
    private readonly MainView _view = new();
    private readonly MainViewModel _vm;
    private bool _exit, _picking;
    private long _hiddenAt = -1000;
    private bool _closes; // the click on the tray icon that is under way began with the panel open
    private readonly System.Windows.Threading.DispatcherTimer _watch = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private IntPtr _front;

    public MainWindow(MainViewModel vm, IHost host)
    {
        _vm = vm;
        Look = LookAround;
        // Some graphics drivers take over 600 MB just to be loaded. This panel is small enough to draw without them.
        System.Windows.Media.RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        _view.Host = host;
        _view.DataContext = vm;
        Content = _view;
        Title = "Fly";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(this);
        SourceInitialized += (_, _) => ApplyTheme();
        SizeChanged += (_, _) => Place();
        Deactivated += (_, _) => { if (!_vm.Stays && !_picking) HidePanel(); };
        _watch.Tick += (_, _) => Watch();
        IsVisibleChanged += (_, _) => { _watch.IsEnabled = IsVisible; _front = -1; Look(); };
        ApplyTheme();
    }

    /// <summary>The window in front, whether that is one of Fly's, and whether a mouse button went down outside the panel since the last look.</summary>
    internal Func<(IntPtr Front, bool Ours, bool Clicked)> Look { get; init; } = null!;

    /// <summary>
    /// Windows only tells that the panel lost the focus if it ever had it. It may not get it when it opens by itself, and it has
    /// lost it before pairing is done. So this looks for a click elsewhere, too.
    /// </summary>
    private void Watch()
    {
        var (front, ours, clicked) = Look();
        if (_vm.Stays || _picking || ours) { _front = -1; return; }
        if (clicked || _front != -1 && front != 0 && front != _front) HidePanel();
        _front = front;
    }

    private (IntPtr, bool, bool) LookAround()
    {
        var front = GetForegroundWindow();
        GetWindowThreadProcessId(front, out int process);
        bool down = false;
        foreach (int button in (int[])[1, 2, 4]) down |= GetAsyncKeyState(button) != 0; // also one that is up again
        bool outside = GetCursorPos(out var p) && GetWindowRect(new WindowInteropHelper(this).Handle, out var r) && (p.X < r.Left || p.Y < r.Top || p.X >= r.Right || p.Y >= r.Bottom);
        return (front, process == Environment.ProcessId, down && outside);
    }

    private struct Area { public int Left, Top, Right, Bottom; }
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern int GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern bool GetCursorPos(out System.Drawing.Point p);
    [DllImport("user32")] private static extern bool GetWindowRect(IntPtr window, out Area r);

    public void ApplyTheme()
    {
        var name = SystemTheme.Name();
        _view.UseTheme(name);
        Background = (System.Windows.Media.Brush)_view.FindResource("Bg");
        if (new WindowInteropHelper(this).Handle is var h && h != IntPtr.Zero)
            SystemTheme.DressPanel(h, ((System.Windows.Media.SolidColorBrush)_view.FindResource("BorderStrong")).Color, name == "Contrast");
    }

    /// <summary>Next to the taskbar, on whichever side it is.</summary>
    private void Place()
    {
        var a = SystemParameters.WorkArea;
        bool left = a.Left > 0, top = a.Top > 0;
        Left = left ? a.Left + Gap : a.Right - ActualWidth - Gap;
        Top = top ? a.Top + Gap : a.Bottom - ActualHeight - Gap;
    }

    /// <summary>The button goes down on the tray icon. That alone may close an open panel, and then the click must not open it again, however long it takes.</summary>
    public void Press() => _closes = IsVisible || Environment.TickCount64 - _hiddenAt < 300;

    public void Toggle()
    {
        if (_closes) HidePanel(); else Open(true);
        _closes = false;
    }

    public void Open(bool activate)
    {
        if (!IsVisible)
        {
            _vm.Reset();
            ShowActivated = activate;
            Show();
            UpdateLayout();
            Place();
            if (SystemParameters.ClientAreaAnimation)
                _view.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
        }
        if (activate) Activate();
    }

    public void HidePanel() { if (!IsVisible) return; _hiddenAt = Environment.TickCount64; Hide(); }

    /// <summary>Keeps the panel while a Windows file dialog has the focus.</summary>
    public T During<T>(Func<System.Windows.Forms.IWin32Window, T> dialog)
    {
        _picking = true;
        try { return dialog(new DialogOwner(new WindowInteropHelper(this).Handle)); }
        finally { _picking = false; if (IsVisible) Activate(); }
    }

    private sealed record DialogOwner(IntPtr Handle) : System.Windows.Forms.IWin32Window;

    public void Exit() { _exit = true; Close(); }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_exit) return;
        e.Cancel = true;
        HidePanel();
    }
}

internal static class SystemTheme
{
    private const string Personalize = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);

    /// <summary>The Windows app theme.</summary>
    public static string Name()
    {
        if (System.Windows.Forms.SystemInformation.HighContrast) return "Contrast";
        using var k = Registry.CurrentUser.OpenSubKey(Personalize);
        return k?.GetValue("AppsUseLightTheme") is 0 ? "Dark" : "Light";
    }

    /// <summary>The user's accent colour, in the lighter or darker shade that Windows uses for this theme.</summary>
    public static System.Drawing.Color Accent(bool dark)
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
        int i = dark ? 4 : 16; // RGBA entries from lightest to darkest, the accent itself is the fourth
        return k?.GetValue("AccentPalette") is byte[] { Length: >= 28 } p ? System.Drawing.Color.FromArgb(p[i], p[i + 1], p[i + 2])
            : dark ? System.Drawing.Color.FromArgb(96, 205, 255) : System.Drawing.Color.FromArgb(0, 95, 184);
    }

    /// <summary>Windows 11 corners, shadow and border. Older versions ignore this.</summary>
    public static void DressPanel(IntPtr h, System.Windows.Media.Color border, bool contrast)
    {
        RoundCorners(h);
        int dark = Name() == "Dark" ? 1 : 0, line = contrast ? border.R | border.G << 8 | border.B << 16 : -1;
        DwmSetWindowAttribute(h, 20, ref dark, 4);
        DwmSetWindowAttribute(h, 34, ref line, 4);
    }

    public static void RoundCorners(IntPtr h) { int round = 2; DwmSetWindowAttribute(h, 33, ref round, 4); }
}
