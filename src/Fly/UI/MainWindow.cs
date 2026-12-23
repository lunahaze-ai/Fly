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

    public MainWindow(MainViewModel vm, IHost host)
    {
        _vm = vm;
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
        ApplyTheme();
    }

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

    /// <summary>A click on the tray icon. The same click has just closed an open panel, so it must not open it again.</summary>
    public void Toggle()
    {
        if (IsVisible) HidePanel();
        else if (Environment.TickCount64 - _hiddenAt > 300) Open(true);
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

    /// <summary>The taskbar has its own light or dark setting.</summary>
    public static bool LightTaskbar()
    {
        using var k = Registry.CurrentUser.OpenSubKey(Personalize);
        return k?.GetValue("SystemUsesLightTheme") is 1;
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
