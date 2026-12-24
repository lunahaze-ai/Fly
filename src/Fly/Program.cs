using System.Windows.Forms;

namespace Fly;

internal static class Program
{
    [System.Runtime.InteropServices.DllImport("user32")] private static extern bool AllowSetForegroundWindow(int process);

    /// <summary>
    /// --background starts in the tray without the panel (used at login). --wait lets a closing copy finish first.
    /// --profile NAME runs a separate copy with its own settings and pairing, for testing on one computer.
    /// --update-from URL gives such a test copy a local list of releases.
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--check")) return 0; // an update asks its new file whether it can start
        switch (args.FirstOrDefault()) // see Guard
        {
            case "--guard-setup": ApplicationConfiguration.Initialize(); return GuardSetup.Install(args[1..]);
            case "--guard-remove": ApplicationConfiguration.Initialize(); return GuardSetup.Remove();
            case "--guard-service": return GuardService.Run();
            case "--guard-helper": return args.Length == 2 ? GuardHelper.Run(args[1]) : 2;
        }
        var profile = "default";
        int i = Array.IndexOf(args, "--profile");
        if (i >= 0)
        {
            if (i + 1 >= args.Length || args[i + 1].Length > 32 || !args[i + 1].All(char.IsAsciiLetterOrDigit)) return 2;
            profile = args[i + 1].ToLowerInvariant();
        }
        bool background = args.Contains("--background");
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\Fly-{profile}-show");
        using var single = new Mutex(false, $@"Local\Fly-{profile}");
        try
        {
            if (!single.WaitOne(args.Contains("--wait") ? 30_000 : 0))
            {
                if (!background) { AllowSetForegroundWindow(-1); show.Set(); } // already running: open its panel
                return 0;
            }
        }
        catch (AbandonedMutexException) { } // the last copy was killed; the mutex is ours now
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => MessageBox.Show(e.Exception.ToString(), "Fly error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        try
        {
            var app = new App(profile, background, Array.IndexOf(args, "--update-from") is >= 0 and var u && u + 1 < args.Length ? new Uri(args[u + 1]) : null);
            var wait = ThreadPool.RegisterWaitForSingleObject(show, (_, _) => app.PostOpen(), null, Timeout.Infinite, false);
            Application.Run(app);
            wait.Unregister(null);
        }
        catch (Exception e)
        {
            MessageBox.Show(e.ToString(), "Fly couldn't start", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        finally { single.ReleaseMutex(); }
        return 0;
    }
}
