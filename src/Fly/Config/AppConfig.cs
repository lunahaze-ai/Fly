using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fly;

internal enum Edge { Left, Right, Top, Bottom }

internal sealed class AppConfig
{
    public Guid DeviceId { get; set; } = Guid.NewGuid();
    public string ReceiveFolder { get; set; } = "";
    public int TransferPort { get; set; } = 52526;
    public int DiscoveryPort { get; set; } = 52525;
    public Edge OverlayEdge { get; set; } = Edge.Right;
    public int OverlayMonitor { get; set; }
    public bool StartWithWindows { get; set; } = true;
    public bool ShowOverlay { get; set; } = true;
    public bool ArrivalSound { get; set; }
    public bool AutoUpdate { get; set; } = true;
    public bool ClipboardSync { get; set; } = true;
    /// <summary>Copied files above this size are sent only after a click.</summary>
    public int ClipboardAutoLimitMb { get; set; } = 100;
    /// <summary>The exe path that the firewall question was already asked for.</summary>
    public string FirewallAskedFor { get; set; } = "";
}

internal sealed record PeerRecord(Guid DeviceId, string MachineName, string LastIp, int Port, DateTime PairedAt, DateTime LastSeen);
internal sealed class PeerFile { public List<PeerRecord> Peers { get; set; } = []; }
/// <summary>The copied files at the moment of a restart, so that they can still be pasted after it.</summary>
internal sealed record HeldFiles(DateTime Time, List<string> Paths);
internal sealed record HistoryEntry(DateTime Time, bool Sent, string Peer, string What, long Bytes, string? Error,
    BatchKind Kind = BatchKind.Files, List<string>? Paths = null);

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppConfig)), JsonSerializable(typeof(PeerFile)), JsonSerializable(typeof(HeldFiles)), JsonSerializable(typeof(List<HistoryEntry>))]
internal sealed partial class ConfigJson : JsonSerializerContext;

/// <summary>The JSON files under %APPDATA%\Fly (or Fly-{profile}).</summary>
internal sealed class Store(string folder)
{
    private readonly Lock _lock = new();
    public string Folder { get; } = folder;

    /// <summary>Copies the files of version 0.1, when the app was called FlickFile. The originals stay.</summary>
    public void ImportFrom(string old)
    {
        if (Directory.Exists(Folder) || !Directory.Exists(old)) return;
        Directory.CreateDirectory(Folder);
        foreach (var name in new[] { "config.json", "peers.json", "history.json" })
            if (File.Exists(Path.Combine(old, name))) File.Copy(Path.Combine(old, name), Path.Combine(Folder, name));
    }

    public AppConfig LoadConfig()
    {
        var c = Read("config.json", ConfigJson.Default.AppConfig) ?? new AppConfig();
        if (string.IsNullOrWhiteSpace(c.ReceiveFolder))
            c.ReceiveFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Fly");
        SaveConfig(c);
        return c;
    }

    public void SaveConfig(AppConfig c) => Write("config.json", c, ConfigJson.Default.AppConfig);
    public PeerRecord? LoadPeer() => Read("peers.json", ConfigJson.Default.PeerFile)?.Peers.FirstOrDefault();
    public void SavePeer(PeerRecord? p) => Write("peers.json", new PeerFile { Peers = p is null ? [] : [p] }, ConfigJson.Default.PeerFile);
    public List<HistoryEntry> LoadHistory() => Read("history.json", ConfigJson.Default.ListHistoryEntry) ?? [];

    public void SaveHeld(IReadOnlyList<string> paths) => Write("held.json", new HeldFiles(DateTime.UtcNow, [.. paths]), ConfigJson.Default.HeldFiles);
    /// <summary>Works once, and only shortly after the restart.</summary>
    public List<string>? TakeHeld()
    {
        if (Read("held.json", ConfigJson.Default.HeldFiles) is not { } h) return null;
        File.Delete(Path.Combine(Folder, "held.json"));
        return (DateTime.UtcNow - h.Time).Duration() < TimeSpan.FromMinutes(2) ? h.Paths : null;
    }

    public event Action? HistoryChanged;
    public void ClearHistory() { Write("history.json", [], ConfigJson.Default.ListHistoryEntry); HistoryChanged?.Invoke(); }

    public void AddHistory(HistoryEntry e)
    {
        lock (_lock)
        {
            var h = LoadHistory();
            h.Insert(0, e);
            Write("history.json", h.Take(50).ToList(), ConfigJson.Default.ListHistoryEntry);
        }
        HistoryChanged?.Invoke();
    }

    private T? Read<T>(string name, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) where T : class
    {
        var path = Path.Combine(Folder, name);
        lock (_lock)
        {
            if (!File.Exists(path)) return null;
            try { return JsonSerializer.Deserialize(File.ReadAllBytes(path), type); }
            catch (JsonException) { File.Copy(path, path + ".broken", true); return null; }
        }
    }

    private void Write<T>(string name, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(Folder);
            var path = Path.Combine(Folder, name);
            File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(value, type));
            File.Move(path + ".tmp", path, true);
        }
    }
}
