using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FlickFile;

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

    public MainView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is MainViewModel old) old.PropertyChanged -= OnModelChanged;
            _vm = e.NewValue as MainViewModel;
            if (_vm is not null) _vm.PropertyChanged += OnModelChanged;
            Animate();
        };
        IsVisibleChanged += (_, _) => Animate();
        Track.SizeChanged += (_, _) => Animate();
        AddressBox.KeyDown += (_, e) => { if (e.Key == Key.Enter && _vm!.CanPair) { _vm.PairByAddress.Execute(null); e.Handled = true; } };
    }

    public IHost? Host { get; set; }

    public void UseTheme(string name) =>
        Resources.MergedDictionaries[0] = new ResourceDictionary { Source = new Uri($"/FlickFile;component/UI/Themes/{name}.xaml", UriKind.Relative) };

    private static bool Motion => SystemParameters.ClientAreaAnimation;

    private void OnModelChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.Page):
                Scroller.ScrollToTop();
                if (Motion && IsVisible) Scroller.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
                break;
            case nameof(MainViewModel.Busy) or nameof(MainViewModel.Link): Animate(); break;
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
        Main.IsEnabled = !open; // nothing behind the dialog can be reached by keyboard
        Dispatcher.BeginInvoke(() =>
        {
            // For a pairing code the first button is "match", so nothing gets focus that Enter could confirm by accident.
            if (open && _vm.Code is null) DialogLayer.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            else if (open) { DialogLayer.Focusable = true; DialogLayer.FocusVisualStyle = null; DialogLayer.Focus(); }
            else if (_focusBeforeDialog is UIElement { IsVisible: true } f) f.Focus();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>Runs an animation only while it means something and can be seen, so an idle window costs nothing.</summary>
    private void Animate()
    {
        bool flow = Motion && IsVisible && _vm is { Busy: true, Link: Link.Connected } && Track.ActualWidth > 20;
        Packet.Visibility = flow ? Visibility.Visible : Visibility.Collapsed;
        var move = (TranslateTransform)Packet.RenderTransform;
        if (flow)
        {
            double width = Track.ActualWidth - Packet.Width;
            bool send = _vm!.Transfers.FirstOrDefault()?.Sending ?? true;
            move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(send ? 0 : width, send ? width : 0, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut } });
        }
        else move.BeginAnimation(TranslateTransform.XProperty, null);

        bool search = Motion && IsVisible && _vm is { Link: Link.Unpaired };
        var scale = (ScaleTransform)Pulse.RenderTransform;
        var grow = search ? new DoubleAnimation(0.9, 1.25, TimeSpan.FromSeconds(1.4)) { RepeatBehavior = RepeatBehavior.Forever } : null;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        Pulse.BeginAnimation(OpacityProperty, search ? new DoubleAnimation(0.7, 0, TimeSpan.FromSeconds(1.4)) { RepeatBehavior = RepeatBehavior.Forever } : null);
    }

    // ---- files dragged or pasted anywhere in the window ----

    private bool Accepts(DragEventArgs e) => _vm is { ShowSend: true, Dialog: false } && e.Data.GetDataPresent(DataFormats.FileDrop);

    protected override void OnDragOver(DragEventArgs e)
    {
        bool ok = Accepts(e);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        DropText.Text = $"Drop to send to {_vm?.Peer}";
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
            if (_vm.Dialog) _vm.Dismiss(); else Window.GetWindow(this)?.Close();
            e.Handled = true;
        }
        else if (_vm.Dialog || (mods & ModifierKeys.Control) == 0) return;
        else if (e.Key is >= Key.D1 and <= Key.D3) { _vm.Page = e.Key - Key.D1; e.Handled = true; }
        else if (e.Key == Key.OemComma) { _vm.Page = 2; e.Handled = true; }
        else if (e.Key == Key.O && _vm.ShowSend) { if ((mods & ModifierKeys.Shift) != 0) Host?.PickFolder(); else Host?.PickFiles(); e.Handled = true; }
        else if (e.Key == Key.V && _vm.ShowSend && e.OriginalSource is not TextBox && Clipboard.ContainsFileDropList())
        { Host?.Send([.. Clipboard.GetFileDropList().Cast<string>()]); e.Handled = true; }
    }
}
