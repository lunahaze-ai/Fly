using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Fly;

/// <summary>
/// Installs and removes the guard. Runs as administrator, in a process of its own.
/// The guard is a copy of this program in Program Files: whoever could change its file would have the system's rights.
/// So Fly's own updates never touch it. When it has to be replaced, Settings offers that and Windows asks again.
/// </summary>
internal static class GuardSetup
{
    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Fly Guard"); // not "Fly": the user may keep the app itself there
    private static string Exe => Path.Combine(Folder, "Fly.exe");
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\FlyGuard";
    private const string Title = "Fly on the lock screen";

    /// <summary>--guard-setup ADDRESS ME PEER</summary>
    public static int Install(string[] a)
    {
        if (a.Length != 3 || !IPEndPoint.TryParse(a[0], out var address) || !Guid.TryParse(a[1], out var me) || !Guid.TryParse(a[2], out var peer)) return 2;
        return Try(() =>
        {
            var key = Guard.PairAsync(address, me, Environment.MachineName, peer, p => Task.Run(() => Same(p)), default).GetAwaiter().GetResult();
            if (key is null) return 3;
            StopService();
            Directory.CreateDirectory(Folder);
            File.Copy(Environment.ProcessPath!, Exe, true);
            GuardStore.Save(new(me, Environment.MachineName, peer, key), address);
            CreateService();
            using var k = Registry.LocalMachine.CreateSubKey(Uninstall);
            k.SetValue("DisplayName", "Fly lock screen access");
            k.SetValue("DisplayIcon", Exe);
            k.SetValue("DisplayVersion", typeof(GuardSetup).Assembly.GetName().Version!.ThreeParts().ToString());
            k.SetValue("Publisher", "Fly");
            k.SetValue("UninstallString", $"\"{Exe}\" --guard-remove");
            k.SetValue("NoModify", 1);
            k.SetValue("NoRepair", 1);
            return 0;
        });
    }

    public static int Remove() => Try(() =>
    {
        StopService();
        DeleteService();
        GuardStore.Delete();
        Registry.LocalMachine.DeleteSubKeyTree(Uninstall, false);
        if (!Directory.Exists(Folder)) return 0;
        try { Directory.Delete(Folder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) // started from there, by Windows' list of apps
        {
            foreach (var f in Directory.GetFiles(Folder, "*", SearchOption.AllDirectories)) MoveFileEx(f, null, 4); // with the next restart
            foreach (var d in Directory.GetDirectories(Folder, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length)) MoveFileEx(d, null, 4);
            MoveFileEx(Folder, null, 4);
        }
        return 0;
    });

    private static int Try(Func<int> f)
    {
        try
        {
            using var me = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator)) return 5;
            return f();
        }
        catch (Exception e)
        {
            MessageBox.Show(e is TransferException or Win32Exception or IOException or UnauthorizedAccessException ? e.Message : e.ToString(), Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    /// <summary>Normal programs can't click in this window, because it belongs to an administrator's process.</summary>
    private static bool Same(PairingPrompt p)
    {
        var yes = new TaskDialogButton("Yes, allow");
        var no = new TaskDialogButton("No");
        var page = new TaskDialogPage
        {
            Caption = Title, Heading = $"{p.Code[..3]} {p.Code[3..]}", Buttons = { yes, no }, DefaultButton = no, AllowCancel = true, Icon = TaskDialogIcon.ShieldBlueBar,
            Text = $"Does {p.PeerName} show the same code?\n\nIts mouse and keyboard will then work here on the lock screen, in UAC prompts and in administrator windows.",
        };
        using var gone = p.Cancelled.Register(() => { try { page.BoundDialog?.Close(); } catch (InvalidOperationException) { } });
        return RunSta(() => TaskDialog.ShowDialog(page) == yes) && !p.Cancelled.IsCancellationRequested;
    }

    private static T RunSta<T>(Func<T> f)
    {
        T r = default!;
        var t = new Thread(() => r = f());
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        return r;
    }

    // ---- the service ----

    private static void CreateService()
    {
        var m = OpenSCManager(null, null, 0x0002);
        if (m == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            var command = $"\"{Exe}\" --guard-service";
            var s = OpenService(m, GuardService.Name, 0xF01FF);
            if (s == 0) s = Marshal.GetLastPInvokeError() == 1060 ? CreateService(m, GuardService.Name, Title, 0xF01FF, 0x10, 2, 1, command, null, 0, null, null, null) : 0;
            if (s == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{GuardService.Name}", true)!)
                {
                    k.SetValue("Description", "Lets the paired computer's mouse and keyboard work on the lock screen and in UAC prompts.");
                    // Where the program unpacks its libraries. The usual place is a folder that everyone can write to.
                    k.SetValue("Environment", new[] { $"DOTNET_BUNDLE_EXTRACT_BASE_DIR={Path.Combine(Folder, "runtime")}" }, RegistryValueKind.MultiString);
                }
                if (!StartService(s, 0, 0) && Marshal.GetLastPInvokeError() is not 1056 and var e) throw new Win32Exception(e);
            }
            finally { CloseServiceHandle(s); }
        }
        finally { CloseServiceHandle(m); }
    }

    private static void StopService() => WithService(s =>
    {
        ControlService(s, 1, out var status);
        for (int i = 0; i < 100 && QueryServiceStatus(s, out status) && status.State != 1; i++) Thread.Sleep(100);
        if (status.State != 1) throw new IOException("The service doesn't stop. Restart Windows, then try again.");
        // The state changes just before the process ends and lets go of its file.
        for (int i = 0; i < 50 && File.Exists(Exe); i++)
            try { using var f = new FileStream(Exe, FileMode.Open, FileAccess.ReadWrite, FileShare.None); break; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
    });

    private static void DeleteService() => WithService(s => { if (!DeleteService(s)) throw new Win32Exception(Marshal.GetLastPInvokeError()); });

    private static void WithService(Action<IntPtr> f)
    {
        var m = OpenSCManager(null, null, 1);
        var s = OpenService(m, GuardService.Name, 0xF01FF);
        try { if (s != 0) f(s); }
        finally { if (s != 0) CloseServiceHandle(s); CloseServiceHandle(m); }
    }

    private struct Status { public int Type, State, Accepts, ExitCode, SpecificCode, CheckPoint, WaitHint; }
    [DllImport("advapi32", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenService(IntPtr manager, string name, uint access);
    [DllImport("advapi32", EntryPoint = "CreateServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateService(IntPtr manager, string name, string title, uint access, int type, int start, int error, string command, string? group, IntPtr tag, string? needs, string? user, string? password);
    [DllImport("advapi32", EntryPoint = "StartServiceW", SetLastError = true)] private static extern bool StartService(IntPtr service, int count, IntPtr args);
    [DllImport("advapi32", SetLastError = true)] private static extern bool ControlService(IntPtr service, int control, out Status status);
    [DllImport("advapi32")] private static extern bool QueryServiceStatus(IntPtr service, out Status status);
    [DllImport("advapi32", SetLastError = true)] private static extern bool DeleteService(IntPtr service);
    [DllImport("advapi32")] private static extern bool CloseServiceHandle(IntPtr handle);
    [DllImport("kernel32", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode)] private static extern bool MoveFileEx(string from, string? to, int flags);
}

/// <summary>The user's side: tells the guard what the user wants, and asks how it is doing.</summary>
internal sealed class GuardClient : IGuard
{
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _changed = new(0);
    private volatile GuardState? _state;
    private volatile GuardWish? _wish;
    private volatile bool _installed = Installed();

    public GuardClient() => _ = Task.Run(RunAsync);

    private static bool Installed()
    {
        using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{GuardService.Name}");
        return k is not null;
    }

    public (string? Text, string? Button) State(PeerRecord? peer, bool share) => Describe(_installed, _state, peer, share);

    /// <summary>Whatever else is off, an installed guard can always be removed.</summary>
    internal static (string?, string?) Describe(bool installed, GuardState? s, PeerRecord? peer, bool share) => (installed, s) switch
    {
        (false, _) when peer is null || !share => (null, null),
        (true, _) when peer is null || !share => ("Not in use", "Remove"),
        (false, _) => ($"{peer.MachineName} can't type there yet", "Set up"),
        (true, null) => ("Starting…", "Remove"),
        (true, { } x) when x.Peer != peer.DeviceId => ("Set up for another computer", "Set up"),
        (true, { } x) when x.Version != Guard.Version => ("Needs an update", "Update"),
        (true, { Connected: true }) => ($"{peer.MachineName} can type there", "Remove"),
        _ => ($"Waiting for {peer.MachineName}", "Remove"),
    };

    public bool NeedsPairing => !_installed || _wish is { Share: true } w && w.Peer != default && _state is { } s && (s.Peer != w.Peer || s.Version != Guard.Version);

    public void Tell(PeerRecord? p, AppConfig c, bool flyShows)
    {
        var (effect, newer) = GuardWish.Say(c.ArrivalEffect);
        var w = new GuardWish(c.ShareInput, p?.DeviceId ?? default, p?.LastIp ?? "", p?.Port ?? 0, Ring: flyShows ? RingSize.Off : c.ArrivalRing, Crossing: c.Crossing, Effect: effect, Newer: newer);
        if (w == _wish) return;
        _wish = w;
        _changed.Release();
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                _installed = Installed();
                _state = _installed && _wish is { } w ? await AskAsync(w, _stop.Token) : null;
                await _changed.WaitAsync(3000, _stop.Token);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
        }
    }

    internal static async Task<GuardState?> AskAsync(GuardWish w, CancellationToken ct, string pipe = GuardHelper.Pipe)
    {
        try
        {
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
            t.CancelAfter(2000);
            // The guard may not act in this user's name.
            using var p = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
            await p.ConnectAsync(t.Token);
            await p.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(w, GuardJson.Default.GuardWish), t.Token);
            var b = new byte[1024];
            int n = await p.ReadAsync(b, t.Token);
            return n == 0 ? null : JsonSerializer.Deserialize(b.AsSpan(0, n), GuardJson.Default.GuardState);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or OperationCanceledException) { ct.ThrowIfCancellationRequested(); return null; }
    }

    public Task ChangeAsync(IPEndPoint? address, Identity me, Guid peer) => Task.Run(() =>
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, address is null ? "--guard-remove" : $"--guard-setup {address} {me.DeviceId} {peer}") { UseShellExecute = true, Verb = "runas" });
            p?.WaitForExit();
            if (p?.ExitCode == 3) throw new TransferException("The codes weren't confirmed on both computers.");
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { } // the user said no
        finally { _installed = Installed(); _changed.Release(); }
    });

    /// <summary>On another thread, because this one waits.</summary>
    internal static bool SayQuit(GuardWish w, string pipe = GuardHelper.Pipe) => Task.Run(() => AskAsync(w with { Quit = true }, default, pipe)).Wait(1500);

    /// <summary>Fly closes, so the guard rests until Fly is back or the computer restarts.</summary>
    public void Dispose()
    {
        _stop.Cancel();
        if (_installed && _wish is { } w) SayQuit(w);
    }
}
