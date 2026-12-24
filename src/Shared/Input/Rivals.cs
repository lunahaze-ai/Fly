using System.Diagnostics;

namespace Fly;

/// <summary>Other programs that share the mouse. Two at once would fight over it.</summary>
internal static class Rivals
{
    private static readonly string[] Names = ["deskflow-core", "deskflow-server", "deskflow-client", "synergy-core", "synergys", "synergyc", "barriers", "barrierc", "input-leaps", "input-leapc", "lan-mouse", "MouseWithoutBorders", "PowerToys.MouseWithoutBorders"];

    private static volatile string? _found;
    private static long _at;
    private static int _looking;

    /// <summary>
    /// At most a few seconds old. Listing all programs takes up to 20 ms, and this is asked while the other computer's
    /// mouse is moving here, so only the very first call waits for it.
    /// </summary>
    public static string? Find()
    {
        long at = Interlocked.Read(ref _at);
        if (at == 0) Look();
        else if (Environment.TickCount64 - at > 3000 && Interlocked.Exchange(ref _looking, 1) == 0)
            _ = Task.Run(() => { try { Look(); } finally { Interlocked.Exchange(ref _looking, 0); } });
        return _found;
    }

    private static void Look()
    {
        _found = Search();
        Interlocked.Exchange(ref _at, Environment.TickCount64);
    }

    internal static string? Search()
    {
        string? found = null;
        foreach (var p in Process.GetProcesses())
            using (p)
                if (found is null && Names.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase))
                    found = p.ProcessName.StartsWith("deskflow", StringComparison.OrdinalIgnoreCase) ? "Deskflow" : p.ProcessName;
        return found;
    }
}
