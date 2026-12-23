using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace FlickFile;

/// <summary>The window around <see cref="MainView"/>. Closing hides it; FlickFile stays in the tray.</summary>
internal sealed class MainWindow : Window
{
    private readonly MainView _view = new();
    private readonly AppConfig _config;
    private bool _exit;

    public MainWindow(MainViewModel vm, IHost host, AppConfig config)
    {
        _config = config;
        // Some graphics drivers take over 600 MB just to be loaded. This window is small enough to draw without them.
        System.Windows.Media.RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        _view.Host = host;
        _view.DataContext = vm;
        Content = _view;
        Title = "FlickFile";
        (Width, Height, MinWidth, MinHeight) = (480, 720, 400, 480);
        MaxHeight = Math.Max(480, SystemParameters.WorkArea.Height);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/FlickFile;component/Assets/FlickFile.ico"));
        System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(this);
        SourceInitialized += (_, _) => ApplyTheme();
        SystemEvents.UserPreferenceChanged += OnPreferences;
        ApplyTheme();
    }

    private void OnPreferences(object s, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.Accessibility) Dispatcher.BeginInvoke(ApplyTheme);
    }

    public void ApplyTheme()
    {
        var name = SystemTheme.Name(_config.Theme);
        _view.UseTheme(name);
        Background = (System.Windows.Media.Brush)_view.FindResource("Bg");
        if (new WindowInteropHelper(this).Handle is var h && h == IntPtr.Zero) return;
        SystemTheme.PaintTitleBar(h, name, ((System.Windows.Media.SolidColorBrush)Background).Color is var c ? c.R | c.G << 8 | c.B << 16 : 0);
    }

    public void Open()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public void Exit() { _exit = true; SystemEvents.UserPreferenceChanged -= OnPreferences; Close(); }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_exit) return;
        e.Cancel = true;
        Hide();
    }
}

internal static class SystemTheme
{
    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);

    public static string Name(ThemeChoice choice)
    {
        if (System.Windows.Forms.SystemInformation.HighContrast) return "Contrast";
        if (choice != ThemeChoice.System) return choice.ToString();
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return k?.GetValue("AppsUseLightTheme") is 0 ? "Dark" : "Light";
    }

    /// <summary>The native title bar in the window's own colour. Older Windows versions ignore what they don't know.</summary>
    public static void PaintTitleBar(IntPtr h, string theme, int color)
    {
        int dark = theme == "Dark" ? 1 : 0, caption = theme == "Contrast" ? -1 : color;
        DwmSetWindowAttribute(h, 20, ref dark, 4);
        DwmSetWindowAttribute(h, 35, ref caption, 4);
    }

    public static void RoundCorners(IntPtr h) { int round = 2; DwmSetWindowAttribute(h, 33, ref round, 4); }
}
