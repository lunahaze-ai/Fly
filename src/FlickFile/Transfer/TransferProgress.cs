namespace FlickFile;

internal sealed record TransferStatus(Guid Id, bool Sending, BatchKind Kind, string Title, long Done, long Total, double BytesPerSecond, long Resumed)
{
    public int Percent => Total == 0 ? 100 : (int)(Done * 100 / Total);
}

/// <summary>Turns byte counts into at most ten updates a second, with a smoothed speed.</summary>
internal sealed class ProgressMeter(Action<TransferStatus> report, Guid id, bool sending, BatchKind kind, string title, long total, long resumed)
{
    private readonly long _resumed = resumed;
    private long _lastTime = Environment.TickCount64, _lastBytes = resumed;
    private double _speed;

    public void Update(long done, bool force = false)
    {
        long now = Environment.TickCount64, ms = now - _lastTime;
        if (ms < 100 && !force) return;
        if (ms > 0)
        {
            double s = (done - _lastBytes) * 1000.0 / ms;
            _speed = _speed == 0 ? s : _speed * 0.7 + s * 0.3;
            (_lastTime, _lastBytes) = (now, done);
        }
        report(new TransferStatus(id, sending, kind, title, done, total, _speed, _resumed));
    }
}

internal static class Format
{
    public static string Bytes(double b)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        int u = 0;
        while (b >= 1024 && u < units.Length - 1) { b /= 1024; u++; }
        return u == 0 ? $"{b:0} B" : $"{b:0.0} {units[u]}";
    }
}
