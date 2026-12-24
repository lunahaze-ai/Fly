using System.Net.Sockets;
using System.Runtime.InteropServices;
using Avalonia;

namespace Fly;

internal static class Program
{
    internal static string Profile = "default";
    internal static bool Background;
    internal static Uri? TestFeed;
    internal static Socket? Door; // a second start knocks here

    /// <summary>The same options as on Windows (see src/Fly/Program.cs), and --version, which an update asks its new file.</summary>
    [STAThread]
    private static int Main(string[] args)
    {
        _ = Platform.Program;
        if (args.Contains("--version")) { Console.WriteLine($"Fly {typeof(Program).Assembly.GetName().Version!.ToString(3)}"); return 0; }
        foreach (var lib in new[] { "libX11.so.6", "libXfixes.so.3", "libfontconfig.so.1" })
            if (!NativeLibrary.TryLoad(lib, out _)) { Console.Error.WriteLine($"Fly needs {lib}. Install it with your package manager."); return 1; }
        if (args.Contains("--check")) return 0;
        int i = Array.IndexOf(args, "--profile");
        if (i >= 0)
        {
            if (i + 1 >= args.Length || args[i + 1].Length > 32 || !args[i + 1].All(char.IsAsciiLetterOrDigit)) return 2;
            Profile = args[i + 1].ToLowerInvariant();
        }
        Background = args.Contains("--background");
        TestFeed = Array.IndexOf(args, "--update-from") is >= 0 and var u && u + 1 < args.Length ? new Uri(args[u + 1]) : null;

        var folder = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } r && Directory.Exists(r) ? r : Directory.CreateDirectory(AppCore.SettingsFolder(Profile)).FullName;
        var door = new UnixDomainSocketEndPoint(Path.Combine(folder, $"fly-{Profile}.sock"));
        using var single = Lock(Path.Combine(folder, $"fly-{Profile}.lock"), args.Contains("--wait") ? 30 : 0);
        if (single is null)
        {
            if (!Background) // already running: open its panel
                try { using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified); s.Connect(door); }
                catch (SocketException) { }
            return 0;
        }
        File.Delete(door.ToString()!);
        Door = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        Door.Bind(door);
        Door.Listen(4);
        try { return BuildAvaloniaApp().StartWithClassicDesktopLifetime([], Avalonia.Controls.ShutdownMode.OnExplicitShutdown); }
        catch (Exception e) when (e is not OutOfMemoryException) { Console.Error.WriteLine($"Fly couldn't start: {e}"); return 1; }
        finally { Door.Dispose(); File.Delete(door.ToString()!); }
    }

    private static FileStream? Lock(string path, int seconds)
    {
        for (long until = Environment.TickCount64 + seconds * 1000; ; Thread.Sleep(50))
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { if (Environment.TickCount64 >= until) return null; }
    }

    /// <summary>Drawn without the graphics driver: the panel is small, and drivers take a lot of memory.</summary>
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect()
        .With(new X11PlatformOptions { RenderingMode = [X11RenderingMode.Software], WmClass = "Fly" });
}
