using System.Net;
using System.Net.Sockets;

namespace FlickFile;

internal static class Ui
{
    public static T Dialog<T>(this T f, string title) where T : Form
    {
        f.Text = title;
        f.Font = new Font("Segoe UI", 9f);
        f.AutoScaleMode = AutoScaleMode.Dpi;
        f.FormBorderStyle = FormBorderStyle.FixedDialog;
        f.MaximizeBox = f.MinimizeBox = false;
        f.StartPosition = FormStartPosition.CenterScreen;
        f.AutoSize = true;
        f.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        f.Padding = new Padding(12);
        return f;
    }

    public static TableLayoutPanel Grid(int columns) =>
        new() { ColumnCount = columns, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill };

    public static Button Button(string text, Action click)
    {
        var b = new Button { Text = text, AutoSize = true, Padding = new Padding(6, 2, 6, 2) };
        b.Click += (_, _) => click();
        return b;
    }

    public static FlowLayoutPanel Row(params Control[] c)
    {
        var p = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, 6, 0, 0) };
        p.Controls.AddRange(c);
        return p;
    }

    public static Label Label(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, MaximumSize = new Size(420, 0), UseMnemonic = false, Margin = new Padding(3, 6, 3, 3) };
}

/// <summary>Both computers show this at the same time.</summary>
internal sealed class PairingForm : Form
{
    private readonly TaskCompletionSource<bool> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>True once the user confirms; false when the window closes any other way.</summary>
    public Task<bool> Answer => _answer.Task;

    public PairingForm(PairingPrompt p)
    {
        this.Dialog("FlickFile pairing");
        TopMost = true;
        var g = Ui.Grid(1);
        g.Controls.Add(Ui.Label($"Pair with {p.PeerName}?\n\nCheck that both screens show this code:"));
        g.Controls.Add(new Label { Text = $"{p.Code[..3]} {p.Code[3..]}", Font = new Font("Segoe UI Semibold", 28f), AutoSize = true, Anchor = AnchorStyles.None });
        g.Controls.Add(Ui.Label("If the codes differ, choose Cancel: another device may be interfering."));
        g.Controls.Add(Ui.Row(
            Ui.Button("Codes match", () => { _answer.TrySetResult(true); Close(); }),
            Ui.Button("Cancel", Close)));
        Controls.Add(g);
        var reg = p.Cancelled.Register(() => { try { BeginInvoke(Close); } catch (InvalidOperationException) { } });
        Shown += (_, _) => { Activate(); if (p.Cancelled.IsCancellationRequested) Close(); };
        FormClosed += (_, _) => { reg.Dispose(); _answer.TrySetResult(false); };
    }
}

internal sealed class PeersForm : Form
{
    private readonly TransferNode _node;
    private readonly Label _paired = Ui.Label("");
    private readonly Label _status = Ui.Label("");
    private readonly ListBox _found = new() { Width = 380, Height = 110, IntegralHeight = false };
    private readonly TextBox _ip = new() { Width = 180, PlaceholderText = "192.168.1.42 or 192.168.1.42:52526" };
    private readonly Button _remove, _pair, _pairIp;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };

    private sealed record Row(DiscoveredPeer Peer) { public override string ToString() => $"{Peer.Name}   ({Peer.EndPoint.Address})"; }

    public PeersForm(TransferNode node)
    {
        this.Dialog("FlickFile peers");
        _node = node;
        _ip.Width = 260;
        _remove = Ui.Button("Remove pairing", Remove);
        _pair = Ui.Button("Pair with selected", () => { if (_found.SelectedItem is Row r) Pair(r.Peer.EndPoint); });
        _pairIp = Ui.Button("Pair by address", PairByAddress);
        var g = Ui.Grid(1);
        g.Controls.Add(_paired);
        g.Controls.Add(_remove);
        g.Controls.Add(Ui.Label("Computers found on this network. Keep this window open on both while pairing:"));
        g.Controls.Add(_found);
        g.Controls.Add(_pair);
        g.Controls.Add(Ui.Row(_ip, _pairIp));
        g.Controls.Add(Ui.Label($"This computer: {node.Me.Name}, {string.Join(", ", LocalAddresses())}, port {node.Me.Port}"));
        g.Controls.Add(_status);
        Controls.Add(g);
        _timer.Tick += (_, _) => Reload();
        _timer.Start();
        FormClosed += (_, _) => _timer.Dispose();
        Reload();
    }

    private static IEnumerable<string> LocalAddresses()
    {
        try { return Dns.GetHostAddresses(Dns.GetHostName(), AddressFamily.InterNetwork).Select(a => a.ToString()); }
        catch (SocketException) { return ["address unknown"]; }
    }

    private void Reload()
    {
        _paired.Text = _node.Peer is { } p ? $"Paired with {p.MachineName} ({p.LastIp}): {(_node.Online ? "connected" : "not reachable")}" : "Not paired yet.";
        _remove.Enabled = _node.Peer is not null;
        if (_node.ListenProblem is { } a) _status.Text = a;
        else if (_node.Discovery.Problem is { } b) _status.Text = b;
        var rows = _node.Discovery.Peers.Select(x => new Row(x)).ToList();
        if (rows.Select(r => r.ToString()).SequenceEqual(_found.Items.Cast<Row>().Select(r => r.ToString()))) return;
        var selected = (_found.SelectedItem as Row)?.Peer.DeviceId;
        _found.Items.Clear();
        foreach (var r in rows) { _found.Items.Add(r); if (r.Peer.DeviceId == selected) _found.SelectedItem = r; }
        if (_found.SelectedIndex < 0 && _found.Items.Count > 0) _found.SelectedIndex = 0;
    }

    private void Remove()
    {
        if (MessageBox.Show(this, $"Remove the pairing with {_node.Peer?.MachineName}?", "FlickFile", MessageBoxButtons.OKCancel) == DialogResult.OK) _node.RemovePeer();
        Reload();
    }

    private void PairByAddress()
    {
        if (!IPEndPoint.TryParse(_ip.Text.Trim(), out var ep) || ep.AddressFamily != AddressFamily.InterNetwork) { _status.Text = "Enter an IPv4 address such as 192.168.1.42."; return; }
        if (ep.Port == 0) ep.Port = 52526;
        Pair(ep);
    }

    private async void Pair(IPEndPoint ep)
    {
        _pair.Enabled = _pairIp.Enabled = false;
        _status.Text = $"Connecting to {ep}...";
        string result;
        try { await Task.Run(() => _node.PairAsync(ep, default)); result = "Paired."; }
        catch (Exception e) { result = e.Message; }
        if (IsDisposed) return;
        _status.Text = result;
        _pair.Enabled = _pairIp.Enabled = true;
        Reload();
    }
}

internal sealed class SettingsForm : Form
{
    public SettingsForm(AppConfig c, Action<bool> saved)
    {
        this.Dialog("FlickFile settings");
        var folder = new TextBox { Width = 280, Text = c.ReceiveFolder };
        var transfer = Number(c.TransferPort, 1024, 65535);
        var discovery = Number(c.DiscoveryPort, 1024, 65535);
        var limit = Number(c.ClipboardAutoLimitMb, 0, 1_000_000);
        var edge = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, DataSource = Enum.GetValues<Edge>() };
        var monitor = Number(c.OverlayMonitor + 1, 1, Math.Max(Screen.AllScreens.Length, c.OverlayMonitor + 1));
        var clip = Check("Sync copied files (Ctrl+C here, Ctrl+V there)", c.ClipboardSync);
        var overlay = Check("Show the drop area at the screen edge", c.ShowOverlay);
        var start = Check("Start with Windows", c.StartWithWindows);
        var sounds = Check("Play a sound when files arrive", c.Sounds);
        Load += (_, _) => edge.SelectedItem = c.OverlayEdge;

        var g = Ui.Grid(2);
        void Line(string label, Control x) { g.Controls.Add(Ui.Label(label)); g.Controls.Add(x); }
        Line("Receive folder", Ui.Row(folder, Ui.Button("Browse...", () =>
        {
            using var d = new FolderBrowserDialog { InitialDirectory = folder.Text };
            if (d.ShowDialog(this) == DialogResult.OK) folder.Text = d.SelectedPath;
        })));
        foreach (var x in new[] { clip, overlay, start, sounds }) { g.Controls.Add(x); g.SetColumnSpan(x, 2); }
        Line("Ask before sending copies above (MB)", limit);
        Line("Drop area edge", edge);
        Line("Drop area monitor", monitor);
        Line("Transfer port (TCP)", transfer);
        Line("Discovery port (UDP, same on both)", discovery);
        var buttons = Ui.Row(Ui.Button("Save", () =>
        {
            try
            {
                if (!Path.IsPathFullyQualified(folder.Text.Trim())) throw new IOException("Enter a full folder path.");
                Directory.CreateDirectory(folder.Text.Trim());
            }
            catch (Exception e) { MessageBox.Show(this, $"That receive folder can't be used: {e.Message}", "FlickFile"); return; }
            bool ports = c.TransferPort != (int)transfer.Value || c.DiscoveryPort != (int)discovery.Value;
            c.ReceiveFolder = folder.Text.Trim();
            (c.TransferPort, c.DiscoveryPort, c.ClipboardAutoLimitMb) = ((int)transfer.Value, (int)discovery.Value, (int)limit.Value);
            (c.OverlayEdge, c.OverlayMonitor) = ((Edge)edge.SelectedItem!, (int)monitor.Value - 1);
            (c.ClipboardSync, c.ShowOverlay, c.StartWithWindows, c.Sounds) = (clip.Checked, overlay.Checked, start.Checked, sounds.Checked);
            Close();
            saved(ports);
        }), Ui.Button("Cancel", Close));
        g.Controls.Add(buttons);
        g.SetColumnSpan(buttons, 2);
        Controls.Add(g);
    }

    private static NumericUpDown Number(int v, int min, int max) => new() { Minimum = min, Maximum = max, Value = Math.Clamp(v, min, max), Width = 90 };
    private static CheckBox Check(string t, bool v) => new() { Text = t, Checked = v, AutoSize = true };
}

internal sealed class HistoryForm : Form
{
    public HistoryForm(IEnumerable<HistoryEntry> entries)
    {
        Text = "FlickFile history";
        Font = new Font("Segoe UI", 9f);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(760, 380);
        var list = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true };
        foreach (var (name, width) in new[] { ("Time", 130), ("", 70), ("Computer", 110), ("Item", 200), ("Size", 70), ("Result", 170) }) list.Columns.Add(name, width);
        foreach (var e in entries)
            list.Items.Add(new ListViewItem([$"{e.Time:g}", e.Sent ? "Sent" : "Received", e.Peer, e.What, Format.Bytes(e.Bytes), e.Error ?? "OK"]));
        Controls.Add(list);
    }
}
