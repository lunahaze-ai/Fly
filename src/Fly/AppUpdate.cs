using System.Runtime.InteropServices;

namespace Fly;

/// <summary>When to look for updates and when to install them. Runs on the UI thread, once a second.</summary>
internal sealed class AppUpdate : IDisposable
{
    private static readonly TimeSpan Every = TimeSpan.FromHours(6), AfterFailure = TimeSpan.FromHours(1);
    private readonly Updater _updater;
    private readonly MainViewModel _model;
    private readonly Func<bool> _busy, _visible;
    private readonly Action<bool> _restart;
    private readonly CancellationTokenSource _stop = new();
    private readonly TimeSpan _away;
    private DateTime _next;
    private Release? _found;
    private bool _working, _ready, _now, _cleaned;

    /// <param name="busy">A transfer or a question is open: never restart then.</param>
    /// <param name="restart">Starts the new version and closes this one. True: the user asked for it.</param>
    public AppUpdate(Updater updater, MainViewModel model, Func<bool> busy, Func<bool> visible, Action<bool> restart, bool test)
    {
        (_updater, _model, _busy, _visible, _restart) = (updater, model, busy, visible, restart);
        _next = DateTime.UtcNow.AddSeconds(test ? 2 : 60); // not while Windows is still starting
        _away = test ? TimeSpan.Zero : TimeSpan.FromMinutes(3);
        Show("", "Check now");
    }

    private void Show(string text, string? button) => (_model.UpdateText, _model.UpdateButton) = (text, button);

    public void Tick()
    {
        if (!_cleaned && DateTime.UtcNow >= _next) { _cleaned = true; _updater.DeleteOld(); } // also when updates are off
        if (_ready)
        {
            if (!_busy() && (_now || _model.AutoUpdate && !_visible() && Away() >= _away)) Install();
        }
        else if (!_working && _model.AutoUpdate && DateTime.UtcNow >= _next) Work(false);
    }

    /// <summary>The button in Settings: check, install or restart, whichever comes next.</summary>
    public void Press()
    {
        if (_working) return;
        if (_found is not null) _now = true;
        if (!_ready) Work(true);
    }

    private async void Work(bool asked)
    {
        _working = true;
        try
        {
            if (!_now) // else it was found before
            {
                if (asked) Show("Checking…", null);
                _found = await Task.Run(() => _updater.FindAsync(_stop.Token));
            }
            _next = DateTime.UtcNow + Every;
            if (_found is not { } r) { Show("Up to date", "Check now"); return; }
            if (!_model.AutoUpdate && !_now) { Show($"{r.Version} is available", "Install"); return; }
            Show($"Downloading {r.Version}…", null);
            var progress = new Progress<int>(p => { if (_working && !_stop.IsCancellationRequested) Show($"Downloading {r.Version}, {p}%", null); });
            await Task.Run(() => _updater.DownloadAsync(r, ((IProgress<int>)progress).Report, _stop.Token));
            _ready = true;
            _working = false;
            Show($"{r.Version} installs when you're away", "Install now");
        }
        catch (Exception) when (_stop.IsCancellationRequested) { }
        catch (Exception e)
        {
            // Updates are never worth a notification: it tries again later and says so in Settings only.
            _next = DateTime.UtcNow + AfterFailure;
            Show(e switch
            {
                UnauthorizedAccessException => "Fly can't change files in its folder",
                InvalidDataException => e.Message,
                _ => _found is null ? "Couldn't check for updates" : "Couldn't download the update",
            }, "Try again");
            (_found, _now) = (null, false);
        }
        finally { _working = false; }
    }

    private void Install()
    {
        _ready = false;
        try
        {
            _updater.Swap();
            try { _restart(_now); }
            catch { _updater.Revert(); throw; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            (_found, _now, _next) = (null, false, DateTime.UtcNow + AfterFailure);
            Show("Couldn't install the update", "Try again");
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public int Size; public uint Time; }
    [DllImport("user32")] private static extern bool GetLastInputInfo(ref LastInput i);

    /// <summary>How long ago the mouse or keyboard was used. Input that comes through Deskflow counts too.</summary>
    private static TimeSpan Away()
    {
        var i = new LastInput { Size = 8 };
        return GetLastInputInfo(ref i) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - i.Time)) : TimeSpan.Zero;
    }

    /// <summary>
    /// Only the published single file can replace itself. A test profile may use a local list instead of GitHub.
    /// </summary>
    public static Updater? Create(string profile, Uri? testFeed)
    {
#pragma warning disable IL3000 // the empty path is the point: it means "single file"
        bool published = typeof(AppUpdate).Assembly.Location.Length == 0;
#pragma warning restore IL3000
        if (!published || Environment.ProcessPath is not { } exe) return null;
        var feed = profile == "default" ? Updater.GitHub : testFeed is { IsLoopback: true } ? testFeed : null;
        return feed is null ? null : new Updater(exe, typeof(AppUpdate).Assembly.GetName().Version!.ThreeParts(), feed);
    }

    public void Dispose() { _stop.Cancel(); _updater.Dispose(); }
}

internal static class VersionParts { public static Version ThreeParts(this Version v) => new(v.Major, v.Minor, v.Build); }
