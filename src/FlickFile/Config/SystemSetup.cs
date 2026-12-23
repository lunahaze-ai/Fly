using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;

namespace FlickFile;

/// <summary>Login start and the firewall rule.</summary>
internal static class SystemSetup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static void SetAutoStart(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue("FlickFile", $"\"{Environment.ProcessPath}\" --background");
        else k.DeleteValue("FlickFile", false);
    }

    /// <summary>
    /// Allows inbound connections to this exe from the local subnet only. Windows asks for admin approval.
    /// Earlier rules for this exe go first, because a "block" rule from a dismissed firewall prompt would win.
    /// </summary>
    public static bool AddFirewallRule()
    {
        var exe = Environment.ProcessPath!;
        var netsh = Path.Combine(Environment.SystemDirectory, "netsh.exe");
        var cmd = $"/c \"\"{netsh}\" advfirewall firewall delete rule name=all program=\"{exe}\" & " +
                  $"\"{netsh}\" advfirewall firewall add rule name=\"FlickFile\" dir=in action=allow program=\"{exe}\" remoteip=LocalSubnet profile=any\"";
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), cmd)
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden })!;
            return p.WaitForExit(30_000) && p.ExitCode == 0;
        }
        catch (Win32Exception) { return false; } // declined
    }
}
