namespace Fly;

/// <summary>Ctrl+C here, Ctrl+V there. Runs on the UI thread; transfers run in the background.</summary>
internal sealed class ClipboardSync : IDisposable
{
    private readonly AppConfig _config;
    private readonly TransferNode _node;
    private readonly IClipboard _board;
    private readonly ClipboardPolicy _policy = new();
    private readonly StagingManager _staging;
    private readonly System.Threading.Timer _cleaner;
    private CancellationTokenSource? _sending;
    private bool _peerHolds; // the peer may still hold a shared copy
    private bool _sentSecret;
    private (ClipContent Content, long Since)? _shared; // on both computers since then
    private int _localCopies;

    /// <summary>A copy that is waiting for the user's click because of its size.</summary>
    public SendBatch? Pending { get; private set { if (field != value) { field = value; PendingChanged?.Invoke(); } } }
    public event Action<SendBatch>? AskToSend;
    public event Action? PendingChanged;
    public event Action<string>? Failed;
    public event Action<ReceivedBatch, bool>? Arrived;

    /// <param name="held">The files that the program held before it restarted.</param>
    public ClipboardSync(AppConfig config, TransferNode node, StagingManager staging, IClipboard board, IReadOnlyList<string>? held = null)
    {
        (_config, _node, _staging, _board) = (config, node, staging, board);
        // They still count unless something else was copied during the restart.
        if (held is not null && _board.State is { } s && (s.Ours || s.Deskflow || s.Files))
        {
            _policy.Hold(held);
            _peerHolds = true;
            if (s is { Deskflow: true, Ours: false, Content: false }) _ = GuardAsync(() => _board.WriteFilesAsync(held)); // on Linux the clipboard is empty after a program closes
        }
        _board.Changed += () => _ = GuardAsync(OnChangedAsync);
        var ui = SynchronizationContext.Current!;
        _cleaner = new(_ => ui.Post(_ => _ = GuardAsync(CleanAsync), null), null, 60_000, 60_000);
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
        if (_board.State.Files)
        {
            if (await _board.ReadFilesAsync() is not { } now) return; // unknown: delete nothing
            used = used.Concat(now);
        }
        var list = used.ToList();
        await Task.Run(() => _staging.Clean(list));
    }

    private async Task OnChangedAsync()
    {
        if (!_config.ClipboardSync) return;
        // The formats are read without opening the clipboard: Deskflow gives up if it finds the clipboard open.
        uint seq = _board.Sequence;
        var state = _board.State;
        // A password manager emptied the clipboard. On Linux that looks the same as Deskflow doing it.
        if (_sentSecret && state is { Ours: false, Files: false, Content: false }) { StartLocalCopy(); ClearPeer(); }
        switch (_policy.OnChange(state))
        {
            case ClipboardAction.Restore:
                var (held, content) = (_policy.Held, _policy.HeldContent);
                await Task.Delay(30); // let Deskflow finish
                if (!ReferenceEquals(held, _policy.Held) || !ReferenceEquals(content, _policy.HeldContent)) return;
                if (held is not null) await _board.WriteFilesAsync(held, seq);
                else await _board.WriteContentAsync(content!, seq);
                break;
            case ClipboardAction.LocalOther:
                await ShareContentAsync(StartLocalCopy(), state.Content);
                break;
            case ClipboardAction.LocalFiles:
                int copy = StartLocalCopy();
                await Task.Delay(50); // other clipboard tools read first
                if (copy != _localCopies) return;
                var files = await _board.ReadFilesAsync();
                if (copy != _localCopies) return;
                if (files is not { Count: > 0 }) { ClearPeer(); return; } // a cut stays local
                _policy.Hold(files);
                if (_board.TakesOverCopies && _node.Online) await _board.WriteFilesAsync(files, seq);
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

    /// <summary>
    /// Text, HTML or a picture was copied here. Failures stay silent: people copy text all the time, and a message
    /// for each copy while the other computer sleeps would be worse than the missing paste.
    /// </summary>
    private async Task ShareContentAsync(int copy, bool any)
    {
        if (!any || !_node.Online) { ClearPeer(); return; }
        await Task.Delay(50); // other clipboard tools read first, and some programs copy in several steps
        if (copy != _localCopies) return;
        ClipContent? c;
        try { c = await _board.ReadContentAsync(); }
        catch (TransferException) when (copy == _localCopies) { ClearPeer(); throw; }
        if (copy != _localCopies) return;
        if (c is not { Empty: false }) { ClearPeer(); return; }
        // Clipboard managers put a copy back as their own. With one on each computer it would go back and forth without end.
        if (_shared is { } s && Environment.TickCount64 - s.Since < 2000 && s.Content.SameAs(c)) return;
        var cts = _sending = new CancellationTokenSource();
        (_peerHolds, _sentSecret, _shared) = (true, c.Secret, null);
        bool sent = false;
        try { sent = await Task.Run(() => _node.SendContentAsync(c, cts.Token), cts.Token); }
        finally
        {
            if (copy == _localCopies)
                if (sent) _shared = (c, Environment.TickCount64);
                else ClearPeer();
        }
    }

    /// <summary>Text, HTML or a picture arrived. A copy made here meanwhile is newer and wins.</summary>
    public void OnContent(ClipContent c, int copiesAtStart)
    {
        if (copiesAtStart != _localCopies || !_config.ClipboardSync) return;
        _policy.Hold(c);
        (_peerHolds, _sentSecret, _shared, Pending) = (true, false, (c, Environment.TickCount64), null);
        _ = GuardAsync(() => _board.WriteContentAsync(c));
    }

    /// <summary>Fly has to stay open for the copy to be pasted.</summary>
    public bool LosesCopyOnExit => _board.TakesOverCopies && _policy.HeldContent is not null && _board.State.Ours;

    private void ClearPeer()
    {
        if (!_peerHolds) return;
        (_peerHolds, _sentSecret, _shared) = (false, false, null);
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
        (_peerHolds, _sentSecret, _shared) = (true, false, null);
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
                (_peerHolds, _sentSecret, _shared, Pending) = (true, false, null, null);
                newer = !await _board.WriteFilesAsync(b.Paths);
            }
            Arrived?.Invoke(b, !newer);
        }
        catch (Exception e) { Failed?.Invoke(e.Message); }
    }

    public IReadOnlyList<string>? Held => _policy.Held;
    public int LocalCopies => Volatile.Read(ref _localCopies);

    public void OnCleared()
    {
        if (_policy.HeldContent is { Secret: true }) _ = GuardAsync(_board.ClearOwnAsync);
        _policy.Drop();
        (_peerHolds, _shared) = (false, null);
    }

    public void Dispose()
    {
        _sending?.Cancel();
        _cleaner.Dispose();
        _board.Dispose();
    }
}
