using System.Diagnostics;

namespace Fly;

/// <summary>Facts about this system that the shared code needs. The Linux app has its own version of this class.</summary>
internal static class Platform
{
    /// <summary>The file in a GitHub release that is for this system.</summary>
    public const string Asset = "Fly.exe";
    public static string Program => Environment.ProcessPath!;
    public static string CacheFolder => Path.GetTempPath();

    /// <summary>The version that a downloaded file says it is, or null when it isn't Fly.</summary>
    public static Task<Version?> VersionOf(string file, CancellationToken ct)
    {
        var i = FileVersionInfo.GetVersionInfo(file);
        return Task.FromResult(i.ProductName == "Fly" ? new Version(i.FileMajorPart, i.FileMinorPart, i.FileBuildPart) : null);
    }

    public static void SendFirst(System.Net.Sockets.Socket s) => Steadiness.SendFirst(s);
    public static bool IsPlainFile(string path) => true;
    public static void MakeRunnable(string file) { }
    public static void CleanUpAfterUpdate() { }
}
