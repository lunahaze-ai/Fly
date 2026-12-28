using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace Fly;

/// <summary>True when there is a text to show; with a parameter, when the value equals it.</summary>
internal sealed class ShowWhen : IValueConverter
{
    public object Convert(object? v, Type t, object? p, CultureInfo c) => p is string s ? v?.ToString() == s : v is string { Length: > 0 };
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>The small panel near the tray: no title bar, as tall as its content, and gone after a click elsewhere.</summary>
internal sealed partial class MainWindow : Window
{
    private const int Gap = 8;
    private readonly MainViewModel _vm = null!;
    private readonly IHost _host = null!;
    private bool _exit, _picking;
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _alone, _from;

    public MainWindow() => InitializeComponent(); // for the XAML loader

    public MainWindow(MainViewModel vm, IHost host) : this()
    {
        (_vm, _host) = (vm, host);
        DataContext = vm;
        SizeChanged += (_, _) => Place();
        Deactivated += (_, _) => { if (!_vm.Stays && !_picking) HidePanel(); };
        // It only loses the focus if it ever had it. It may not get it when it opens by itself, and it has lost it before pairing is done.
        _watch.Tick += (_, _) => { if (!IsVisible || IsActive || IsPointerOver || _vm.Stays || _picking) _alone = 0; else if (++_alone >= 8) HidePanel(); };
        _watch.Start();
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.Page))
            {
                SettingsScroll.ScrollToHome();
                var row = vm.Page == 1 && _from > 1 ? Parts.Children[_from - 2] : vm.Inner ? BackButton : SettingsButton;
                _from = vm.Page;
                if (IsActive) Later(() => row.Focus());
            }
            // For a pairing code the first button is "match", so nothing gets focus that Enter could confirm by accident.
            else if (e.PropertyName == nameof(vm.Dialog) && vm.Dialog) Later(() => (vm.Code is null ? (Control)(vm.AskShare ? ShareButton : KeepButton) : DialogLayer).Focus());
            else if (e.PropertyName == nameof(vm.ByAddress)) Later(() => AddressBox.Focus());
        };
        void Later(Action a) => Dispatcher.UIThread.Post(a, DispatcherPriority.Input);
    }

    /// <summary>Below a top bar with the tray, as in GNOME. Otherwise above a bar at the bottom.</summary>
    private void Place()
    {
        if ((Screens.Primary ?? Screens.All.FirstOrDefault()) is not { } s) return;
        var a = s.WorkingArea;
        var size = PixelSize.FromSize(ClientSize, RenderScaling);
        bool bottom = a.Y <= s.Bounds.Y && a.Bottom < s.Bounds.Bottom;
        Position = new PixelPoint(a.Right - size.Width - Gap, bottom ? a.Bottom - size.Height - Gap : a.Y + Gap);
    }

    public void Open(bool activate)
    {
        if (!IsVisible)
        {
            _vm.Reset();
            ShowActivated = activate;
            Place();
            Show();
            Place();
        }
        if (activate) Activate();
    }

    public void HidePanel() { if (IsVisible) Hide(); }

    /// <summary>Keeps the panel while a file dialog has the focus.</summary>
    public async Task<T> During<T>(Func<IStorageProvider, Task<T>> dialog)
    {
        _picking = true;
        try { return await dialog(StorageProvider); }
        finally { _picking = false; if (IsVisible) Activate(); }
    }

    public void Exit() { _exit = true; Close(); }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_exit || e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown) return;
        e.Cancel = true;
        HidePanel();
    }

    private void OnKey(object? s, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (_vm.Dialog) _vm.Dismiss(); else if (_vm.Inner) _vm.Back.Execute(null); else HidePanel();
        }
        else if (_vm.Dialog || (e.KeyModifiers & KeyModifiers.Control) == 0) return;
        else if (e.Key == Key.OemComma) _vm.Page = 1;
        else return;
        e.Handled = true;
    }
}
