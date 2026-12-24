using System.Diagnostics;

namespace Fly;

/// <summary>Other programs that share the mouse. Two at once would fight over it.</summary>
internal static class Rivals
{
    private static readonly string[] Names = ["deskflow-core", "deskflow-server", "deskflow-client", "synergy-core", "synergys", "synergyc", "barriers", "barrierc", "input-leaps", "input-leapc", "lan-mouse", "MouseWithoutBorders", "PowerToys.MouseWithoutBorders"];

    public static string? Find()
    {
        string? found = null;
        foreach (var p in Process.GetProcesses())
            using (p)
                if (found is null && Names.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase))
                    found = p.ProcessName.StartsWith("deskflow", StringComparison.OrdinalIgnoreCase) ? "Deskflow" : p.ProcessName;
        return found;
    }
}
