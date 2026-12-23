namespace FlickFile;

internal static class Program
{
    /// <summary>--profile NAME runs a separate copy with its own settings and pairing, for testing on one computer.</summary>
    [STAThread]
    private static int Main(string[] args)
    {
        var profile = "default";
        int i = Array.IndexOf(args, "--profile");
        if (i >= 0)
        {
            if (i + 1 >= args.Length || args[i + 1].Length > 32 || !args[i + 1].All(char.IsAsciiLetterOrDigit)) return 2;
            profile = args[i + 1].ToLowerInvariant();
        }
        using var single = new Mutex(true, $@"Local\FlickFile-{profile}", out bool first);
        if (!first) return 0; // already in the tray
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => MessageBox.Show(e.Exception.ToString(), "FlickFile error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        try { Application.Run(new App(profile)); }
        catch (Exception e)
        {
            MessageBox.Show(e.ToString(), "FlickFile couldn't start", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        return 0;
    }
}
