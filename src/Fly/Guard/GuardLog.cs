namespace Fly;

/// <summary>What the guard did last, in a file next to it that everybody can read. No names, addresses or keys.</summary>
internal static class GuardLog
{
    private const int Most = 32 * 1024;
    private static readonly Lock Gate = new();
    private static string File => Path.Combine(AppContext.BaseDirectory, "log.txt");

    public static void Say(string what)
    {
        try
        {
            lock (Gate)
            {
                if (new FileInfo(File) is { Exists: true, Length: > Most }) System.IO.File.Delete(File);
                System.IO.File.AppendAllText(File, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {Environment.ProcessId} {what}{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
