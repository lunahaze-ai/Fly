using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Fly;

/// <summary>Login start and the firewall rule.</summary>
internal static class SystemSetup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static void SetAutoStart(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        k.DeleteValue("FlickFile", false); // the name in version 0.1
        if (on) k.SetValue("Fly", $"\"{Environment.ProcessPath}\" --background");
        else k.DeleteValue("Fly", false);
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
                  $"\"{netsh}\" advfirewall firewall add rule name=\"Fly\" dir=in action=allow program=\"{exe}\" remoteip=LocalSubnet profile=any\"";
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), cmd)
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden })!;
            return p.WaitForExit(30_000) && p.ExitCode == 0;
        }
        catch (Win32Exception) { return false; } // declined
    }

    [DllImport("user32")] public static extern bool LockWorkStation();
    [DllImport("kernel32")] private static extern uint SetThreadExecutionState(uint what);
    /// <summary>As if someone had just used it. The screen still goes dark, and the lock comes as usual.</summary>
    public static void StayAwake() => SetThreadExecutionState(1);

    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public int Size; public uint Time; }
    [DllImport("user32")] private static extern bool GetLastInputInfo(ref LastInput i);

    /// <summary>How long ago the mouse or keyboard was used. Input that comes through Deskflow counts too.</summary>
    public static TimeSpan Idle()
    {
        var i = new LastInput { Size = 8 };
        return GetLastInputInfo(ref i) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - i.Time)) : TimeSpan.Zero;
    }
}
