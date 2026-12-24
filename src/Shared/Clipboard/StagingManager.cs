namespace Fly;

/// <summary>Received clipboard files live in a cache folder, one folder per batch, until something else replaces them.</summary>
internal sealed class StagingManager(string root)
{
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, DateTime> _unusedSince = new(StringComparer.OrdinalIgnoreCase);
    public string Root { get; } = root;

    /// <summary>Deletes batches that nothing has referred to for ten minutes, so a paste in progress can finish.</summary>
    public void Clean(IEnumerable<string> inUse)
    {
        ReceiveBatch.CleanStale(Root, TimeSpan.FromHours(6));
        if (!Directory.Exists(Root)) return;
        var used = inUse.ToList();
        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            if (Path.GetFileName(dir) == ReceiveBatch.WorkName) continue;
            if (used.Any(f => f.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) { _unusedSince.Remove(dir); continue; }
            if (!_unusedSince.TryGetValue(dir, out var since)) { _unusedSince[dir] = DateTime.UtcNow; continue; }
            if (DateTime.UtcNow - since < Grace) continue;
            try { Directory.Delete(dir, true); _unusedSince.Remove(dir); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // still open somewhere: next round
        }
    }
}
