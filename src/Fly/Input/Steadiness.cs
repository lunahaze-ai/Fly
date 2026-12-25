using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Fly;

/// <summary>
/// Asks Windows for even timing while the mouse goes between the computers. Windows looks for other Wi-Fi networks now and
/// then, which stops all traffic for 100 ms and more, gives programs without a window less of the processor, and wakes
/// threads only every 15 ms. Programs that stream games ask for the same. Everything goes back when nobody needs it any more.
/// </summary>
internal static unsafe class Steadiness
{
    private static readonly Lock Gate = new();
    private static int _users;
    private static IntPtr _wlan;

    public static void Use(bool on)
    {
        lock (Gate)
        {
            _users += on ? 1 : -1;
            if (_users != (on ? 1 : 0)) return;
            // No slower processor for this program, and its timers count although it shows no window.
            var state = stackalloc uint[3] { 1, 1 | 4, 0 };
            if (!on) state[1] = 0; // as Windows likes
            SetProcessInformation(-1, 4, state, 12);
            if (on) timeBeginPeriod(1); else timeEndPeriod(1);
            if (on) SteadyWifi();
            else if (_wlan != 0) { WlanCloseHandle(_wlan, 0); _wlan = 0; } // that also takes back what was asked for
        }
    }

    private static void SteadyWifi()
    {
        try
        {
            if (WlanOpenHandle(2, 0, out _, out _wlan) != 0) { _wlan = 0; return; } // no Wi-Fi here
            if (WlanEnumInterfaces(_wlan, 0, out var list) != 0) return;
            int yes = 1, no = 0;
            for (int i = 0; i < *(int*)list; i++)
            {
                var id = (Guid*)(list + 8 + i * 532); // each entry: id, 256 characters of description, state
                WlanSetInterface(_wlan, id, 2, 4, &no, 0); // look for other networks in the background
                WlanSetInterface(_wlan, id, 3, 4, &yes, 0); // media streaming
            }
            WlanFreeMemory(list);
        }
        catch (DllNotFoundException) { } // Windows Server comes without
    }

    private static IntPtr _qos;

    /// <summary>These packets go before all others, in this computer and on the Wi-Fi.</summary>
    public static void SendFirst(Socket s)
    {
        try
        {
            lock (Gate)
            {
                int version = 1;
                if (_qos == 0 && !QOSCreateHandle(&version, out _qos)) return;
                uint flow = 0;
                QOSAddSocketToFlow(_qos, s.Handle, 0, 4, 2, ref flow); // voice, without measuring the network; ends with the socket
            }
        }
        catch (DllNotFoundException) { }
    }

    [DllImport("kernel32")] private static extern bool SetProcessInformation(IntPtr process, int kind, uint* info, int size);
    [DllImport("winmm")] private static extern int timeBeginPeriod(uint ms);
    [DllImport("winmm")] private static extern int timeEndPeriod(uint ms);
    [DllImport("wlanapi")] private static extern int WlanOpenHandle(uint version, IntPtr none, out uint used, out IntPtr handle);
    [DllImport("wlanapi")] private static extern int WlanCloseHandle(IntPtr handle, IntPtr none);
    [DllImport("wlanapi")] private static extern int WlanEnumInterfaces(IntPtr handle, IntPtr none, out IntPtr list);
    [DllImport("wlanapi")] private static extern int WlanSetInterface(IntPtr handle, Guid* id, int what, int size, void* value, IntPtr none);
    [DllImport("wlanapi")] private static extern void WlanFreeMemory(IntPtr memory);
    [DllImport("qwave")] private static extern bool QOSCreateHandle(int* version, out IntPtr handle);
    [DllImport("qwave")] private static extern bool QOSAddSocketToFlow(IntPtr handle, IntPtr socket, IntPtr to, int kind, uint flags, ref uint flow);
}
