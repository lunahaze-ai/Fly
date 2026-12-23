namespace Fly;

/// <summary>Ctrl+C here, Ctrl+V there. Runs on the UI thread; transfers run in the background.</summary>
internal sealed class ClipboardFileSync : IDisposable
{
    private readonly AppConfig _config;
    private readonly TransferNode _node;
    private readonly ClipboardWatcher _watcher = new();
    private readonly ClipboardPolicy _policy = new();
    private readonly StagingManager _staging;
    private readonly System.Windows.Forms.Timer _cleaner = new() { Interval = 60_000 };
    private CancellationTokenSource? _sending;
    private bool _peerHolds; // the peer may still show files from a shared copy
    private int _localCopies;

    /// <summary>A copy that is waiting for the user's click because of its size.</summary>
    public SendBatch? Pending { get; private set { if (field != value) { field = value; PendingChanged?.Invoke(); } } }
    public event Action<SendBatch>? AskToSend;
    public event Action? PendingChanged;
    public event Action<string>? Failed;
    public event Action<ReceivedBatch, bool>? Arrived;

    /// <param name="held">The files that the program held before it restarted.</param>
    public ClipboardFileSync(AppConfig config, TransferNode node, StagingManager staging, IReadOnlyList<string>? held = null)
    {
        (_config, _node, _staging) = (config, node, staging);
        // They still count unless something else was copied during the restart.
        if (held is not null && ClipboardWatcher.State() is { } s && (s.Ours || s.Deskflow || s.Files)) { _policy.Hold(held); _peerHolds = true; }
        _watcher.Changed += () => _ = GuardAsync(OnChangedAsync);
        _cleaner.Tick += (_, _) => _ = GuardAsync(CleanAsync);
        _cleaner.Start();
        _ = GuardAsync(CleanAsync);
    }

    private async Task GuardAsync(Func<Task> f)
    {
        try { await f(); }
        catch (OperationCanceledException) { }
        catch (Exception e) { Failed?.Invoke(e.Message); }
    }

    private async Task CleanAsync()
    {
        IEnumerable<string> used = _policy.Held ?? [];
        if (ClipboardWatcher.State().Files)
        {
            if (await _watcher.ReadFilesAsync() is not { } now) return; // unknown: delete nothing
            used = used.Concat(now);
        }
        var list = used.ToList();
        await Task.Run(() => _staging.Clean(list));
    }

    private async Task OnChangedAsync()
    {
        if (!_config.ClipboardSync) return;
        // The formats are read without opening the clipboard: Deskflow gives up if it finds the clipboard open.
        uint seq = ClipboardWatcher.Sequence;
        switch (_policy.OnChange(ClipboardWatcher.State()))
        {
            case ClipboardAction.Restore:
                var held = _policy.Held!;
                await Task.Delay(30); // let Deskflow finish
                if (ReferenceEquals(held, _policy.Held)) await _watcher.WriteFilesAsync(held, seq);
                break;
            case ClipboardAction.LocalOther:
                StartLocalCopy();
                ClearPeer();
                break;
            case ClipboardAction.LocalFiles:
                int copy = StartLocalCopy();
                await Task.Delay(50); // other clipboard tools read first
                if (copy != _localCopies) return;
                var files = await _watcher.ReadFilesAsync();
                if (copy != _localCopies) return;
                if (files is not { Count: > 0 }) { ClearPeer(); return; } // a cut stays local
                _policy.Hold(files);
                await OfferAsync(files, copy);
                break;
        }
    }

    private int StartLocalCopy()
    {
        _sending?.Cancel();
        _sending = null;
        Pending = null;
        return ++_localCopies;
    }

    private void ClearPeer()
    {
        if (!_peerHolds) return;
        _peerHolds = false;
        _ = GuardAsync(_node.ClearPeerClipboardAsync);
    }

    private async Task OfferAsync(List<string> files, int copy)
    {
        if (!_node.Online) return;
        var cts = _sending = new CancellationTokenSource();
        var batch = await Task.Run(() => SendBatch.Create(BatchKind.Clipboard, files, cts.Token));
        if (copy != _localCopies) return;
        if (batch.Offer.TotalBytes > _config.ClipboardAutoLimitMb * 1024L * 1024)
        {
            ClearPeer();
            Pending = batch;
            AskToSend?.Invoke(batch);
            return;
        }
        await SendAsync(batch, cts.Token);
    }

    public void DismissPending() => Pending = null;
    public void CancelSending() => _sending?.Cancel();

    public void SendPending()
    {
        if (Pending is not { } batch) return;
        Pending = null;
        var cts = _sending = new CancellationTokenSource();
        _ = GuardAsync(() => SendAsync(batch, cts.Token));
    }

    private async Task SendAsync(SendBatch batch, CancellationToken ct)
    {
        _peerHolds = true;
        await Task.Run(() => _node.SendAsync(batch, ct), ct);
    }

    /// <summary>Files arrived from the peer. A copy made here during the transfer is newer and wins.</summary>
    public async void OnReceived(ReceivedBatch b, int copiesAtStart)
    {
        try
        {
            bool newer = copiesAtStart != _localCopies || !_config.ClipboardSync;
            if (!newer)
            {
                _policy.Hold(b.Paths);
                _peerHolds = true;
                Pending = null;
                newer = !await _watcher.WriteFilesAsync(b.Paths);
            }
            Arrived?.Invoke(b, !newer);
        }
        catch (Exception e) { Failed?.Invoke(e.Message); }
    }

    public IReadOnlyList<string>? Held => _policy.Held;
    public int LocalCopies => Volatile.Read(ref _localCopies);

    public void OnCleared() { _policy.Drop(); _peerHolds = false; }

    public void Dispose()
    {
        _sending?.Cancel();
        _cleaner.Dispose();
        _watcher.Dispose();
    }
}
