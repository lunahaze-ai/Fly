using System.Diagnostics;
using System.Runtime.InteropServices;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

namespace Fly;

/// <summary>Facts about this system that the shared code needs. The Windows app has its own version of this class.</summary>
internal static class Platform
{
    /// <summary>The file in a GitHub release that is for this system.</summary>
    public const string Asset = "Fly-linux-x64";
    public static string Program { get; } = Environment.ProcessPath!; // read once: an update renames the running file
    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static string CacheFolder => Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } c ? c : Path.Combine(Home, ".cache");
    public static string DataFolder => Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } c ? c : Path.Combine(Home, ".local", "share");

    /// <summary>These packets go before all others, in this computer and on the Wi-Fi.</summary>
    public static void SendFirst(System.Net.Sockets.Socket s) =>
        s.SetSocketOption(System.Net.Sockets.SocketOptionLevel.IP, System.Net.Sockets.SocketOptionName.TypeOfService, 0xB8);

    [DllImport("libc")] private static extern unsafe int statx(int folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte* result);

    /// <summary>Not a pipe, a socket or a device.</summary>
    public static unsafe bool IsPlainFile(string path)
    {
        var s = stackalloc byte[256];
        return statx(-100, path, 0, 1, s) == 0 && (*(ushort*)(s + 28) & 0xF000) == 0x8000;
    }

    /// <summary>The version that a downloaded file says it is, or null when it isn't Fly.</summary>
    public static async Task<Version?> VersionOf(string file, CancellationToken ct)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, "--version") { RedirectStandardOutput = true, RedirectStandardError = true })!;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                var text = (await p.StandardOutput.ReadToEndAsync(limit.Token)).Trim();
                return text.StartsWith("Fly ") && Version.TryParse(text[4..], out var v) ? v : null;
            }
            finally { if (!p.HasExited) p.Kill(); }
        }
        catch (System.ComponentModel.Win32Exception) { return null; } // not a program at all
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    public static void MakeRunnable(string file) => File.SetUnixFileMode(file, File.GetUnixFileMode(file) | UnixFileMode.UserExecute);

    /// <summary>.NET unpacks the drawing library of each version into its own folder under ~/.net/Fly. Only the current one is needed.</summary>
    public static void CleanUpAfterUpdate()
    {
        var mine = (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string ?? "").Split(':').Select(Path.TrimEndingDirectorySeparator)
            .FirstOrDefault(d => Path.GetFileName(Path.GetDirectoryName(d)) == "Fly" && d.Contains("/.net/"));
        if (mine is null) return;
        foreach (var d in Directory.GetDirectories(Path.GetDirectoryName(mine)!))
            if (d != mine) try { Directory.Delete(d, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Pairing keys in files that only this user can read, like SSH keys.</summary>
internal sealed class FileKeyStore(string folder) : IKeyStore
{
    private const UnixFileMode Mine = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private string PathOf(Guid id) => Path.Combine(folder, id.ToString("N"));

    public byte[]? Load(Guid id) => File.Exists(PathOf(id)) && File.ReadAllBytes(PathOf(id)) is { Length: CryptoService.KeySize } key ? key : null;

    public void Save(Guid id, byte[] key)
    {
        Directory.CreateDirectory(folder, Mine | UnixFileMode.UserExecute);
        var temp = PathOf(id) + ".tmp";
        File.Delete(temp);
        using (var f = new FileStream(temp, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = Mine })) f.Write(key);
        File.Move(temp, PathOf(id), true);
    }

    public void Delete(Guid id) { if (Directory.Exists(folder)) File.Delete(PathOf(id)); }
}
