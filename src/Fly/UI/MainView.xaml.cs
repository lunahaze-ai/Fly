using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace Fly;

/// <summary>Visible when the value is set; with a parameter, when the value equals it.</summary>
internal sealed class ShowWhen : IValueConverter
{
    public object Convert(object? v, Type t, object? p, CultureInfo c) =>
        (p is string s ? v?.ToString() == s : v is true or string { Length: > 0 }) ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object? v, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

internal partial class MainView : UserControl
{
    private MainViewModel? _vm;
    private IInputElement? _focusBeforeDialog;
    private int _from;

    public MainView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is MainViewModel old) old.PropertyChanged -= OnModelChanged;
            _vm = e.NewValue as MainViewModel;
            if (_vm is not null) _vm.PropertyChanged += OnModelChanged;
        };
        AddressBox.KeyDown += (_, e) => { if (e.Key == Key.Enter && _vm!.CanPair) { _vm.PairByAddress.Execute(null); e.Handled = true; } };
    }

    public IHost? Host { get; set; }

    public void UseTheme(string name)
    {
        var d = new ResourceDictionary { Source = new Uri($"/Fly;component/UI/Themes/{name}.xaml", UriKind.Relative) };
        if (name != "Contrast") // the same shades of the user's accent colour that Windows uses
        {
            bool dark = name == "Dark";
            Color fill = dark ? SystemColors.AccentColorLight2 : SystemColors.AccentColorDark1, text = dark ? SystemColors.AccentColorLight3 : SystemColors.AccentColorDark2;
            var bg = ((SolidColorBrush)d["Bg"]).Color;
            if (Contrast(fill, bg) >= 3)
            {
                d["Accent"] = new SolidColorBrush(fill);
                d["OnAccent"] = Contrast(fill, Colors.White) >= Contrast(fill, Colors.Black) ? Brushes.White : Brushes.Black;
            }
            if (Contrast(text, bg) >= 4.5) d["AccentText"] = new SolidColorBrush(text);
        }
        Resources.MergedDictionaries[0] = d;
    }

    /// <summary>WCAG contrast ratio.</summary>
    internal static double Contrast(Color a, Color b)
    {
        double x = Light(a), y = Light(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
        static double Light(Color c) => 0.2126 * F(c.R) + 0.7152 * F(c.G) + 0.0722 * F(c.B);
        static double F(byte v) { double s = v / 255.0; return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
    }

    private void OnModelChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.Page):
                SettingsScroll.ScrollToTop();
                // Back in the overview, on the part that was open.
                var row = _vm!.Page == 1 && _from > 1 ? Parts.Children[_from - 2] : _vm.Inner ? BackButton : SettingsButton;
                _from = _vm.Page;
                if (IsKeyboardFocusWithin) Dispatcher.BeginInvoke(() => row.Focus(), System.Windows.Threading.DispatcherPriority.Input);
                break;
            case nameof(MainViewModel.ByAddress): Dispatcher.BeginInvoke(() => AddressBox.Focus(), System.Windows.Threading.DispatcherPriority.Input); break;
            case nameof(MainViewModel.Status): Announce(StatusLine); break;
            case nameof(MainViewModel.PairError): Announce(PairErrorLine); break;
            case nameof(MainViewModel.Code): Announce(CodeLine); break;
            case nameof(MainViewModel.Dialog): MoveFocusForDialog(); break;
        }
    }

    /// <summary>Tells screen readers about a change they would otherwise miss.</summary>
    private void Announce(UIElement line) => Dispatcher.BeginInvoke(() => UIElementAutomationPeer.CreatePeerForElement(line)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged));

    private void MoveFocusForDialog()
    {
        bool open = _vm!.Dialog;
        if (open) _focusBeforeDialog = Keyboard.FocusedElement;
        Dispatcher.BeginInvoke(() =>
        {
            // For a pairing code the first button is "match", so nothing gets focus that Enter could confirm by accident.
            if (open && _vm.Code is null) DialogLayer.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            else if (open) DialogLayer.Focus();
            else if (_focusBeforeDialog is UIElement { IsVisible: true } f) f.Focus();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    // ---- files dragged or pasted anywhere in the window ----

    private bool Accepts(DragEventArgs e) => _vm is { ShowSend: true, Dialog: false } && e.Data.GetDataPresent(DataFormats.FileDrop);

    protected override void OnDragOver(DragEventArgs e)
    {
        bool ok = Accepts(e);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        DropText.Text = $"Send to {_vm?.Peer}";
        DropHint.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    protected override void OnDragLeave(DragEventArgs e) => DropHint.Visibility = Visibility.Collapsed;

    protected override void OnDrop(DragEventArgs e)
    {
        DropHint.Visibility = Visibility.Collapsed;
        if (Accepts(e) && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) Host?.Send(files);
        e.Handled = true;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (_vm is null) return;
        var mods = Keyboard.Modifiers;
        if (e.Key == Key.Escape)
        {
            if (_vm.Dialog) _vm.Dismiss(); else if (_vm.Inner) _vm.Back.Execute(null); else Host?.HideWindow();
            e.Handled = true;
        }
        else if (_vm.Dialog || (mods & ModifierKeys.Control) == 0) return;
        else if (e.Key == Key.OemComma) { _vm.Page = 1; e.Handled = true; }
        else if (e.Key == Key.V && _vm.ShowSend && e.OriginalSource is not TextBox && Clipboard.ContainsFileDropList())
        { Host?.Send([.. Clipboard.GetFileDropList().Cast<string>()]); e.Handled = true; }
    }
}
