using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Fly;

/// <summary>
/// The Windows service. It only keeps one <see cref="GuardHelper"/> running in the session that is on the screen,
/// also before anyone has signed in.
/// </summary>
internal static unsafe class GuardService
{
    public const string Name = "FlyGuard";
    private static readonly ManualResetEvent Stopping = new(false);
    private static IntPtr _status;
    private static ServiceMainProc? _main; // kept from the garbage collector
    private static HandlerProc? _handler;

    public static int Run()
    {
        _main = Serve;
        fixed (char* name = Name)
        {
            var table = stackalloc IntPtr[4];
            table[0] = (IntPtr)name;
            table[1] = Marshal.GetFunctionPointerForDelegate(_main);
            table[2] = table[3] = 0;
            return StartServiceCtrlDispatcher(table) ? 0 : 1; // fails when it isn't started by Windows
        }
    }

    private static void Serve(int count, IntPtr args)
    {
        _handler = (control, _, _, _) =>
        {
            if (control is 1 or 5) { Report(3); Stopping.Set(); } // stop, shutdown
            return 0;
        };
        _status = RegisterServiceCtrlHandlerEx(Name, _handler, 0);
        Report(4);
        try { Watch(); } finally { Report(1); }
    }

    private static void Report(int state)
    {
        var s = new ServiceStatus { Type = 0x10, State = state, Accepts = state == 4 ? 5 : 0, WaitHint = state == 3 ? 5000 : 0 };
        SetServiceStatus(_status, &s);
    }

    private static void Watch()
    {
        using var job = new Job();
        Process? helper = null;
        EventWaitHandle? stop = null;
        uint session = uint.MaxValue;
        long started = 0, wait = 5000;
        void End()
        {
            stop?.Set();
            if (helper?.WaitForExit(2500) == false) helper.Kill();
            helper?.Dispose();
            stop?.Dispose();
            (helper, stop) = (null, null);
        }
        do
        {
            uint now = WTSGetActiveConsoleSessionId();
            if (helper is not null && (now != session || helper.HasExited)) End();
            if (helper is not null && Environment.TickCount64 - started > 60_000) wait = 5000;
            // A helper that fails is started again after a while, not all the time, and more and more rarely.
            if (helper is not null || now == uint.MaxValue || now == session && Environment.TickCount64 - started < wait) continue;
            wait = now == session ? Math.Min(wait * 2, 60_000) : 5000;
            (session, started) = (now, Environment.TickCount64);
            try
            {
                var name = $@"Global\FlyGuard-{Guid.NewGuid():N}"; // made by the system, so only the system can use it
                stop = new EventWaitHandle(false, EventResetMode.ManualReset, name);
                helper = Start($"--guard-helper {name}", now);
                job.Add(helper);
            }
            catch (Win32Exception) { End(); } // the session is just ending or beginning
        } while (!Stopping.WaitOne(1000));
        End();
    }

    /// <summary>Starts this program with the service's own rights in another session.</summary>
    private static Process Start(string arguments, uint session)
    {
        IntPtr mine = 0, token = 0;
        try
        {
            Check(OpenProcessToken(GetCurrentProcess(), 0xF01FF, out mine));
            Check(DuplicateTokenEx(mine, 0x02000000, 0, 2, 1, out token));
            Check(SetTokenInformation(token, 12, &session, 4));
            var command = $"\"{Environment.ProcessPath}\" {arguments}\0".ToCharArray();
            fixed (char* desktop = "winsta0\\default", line = command)
            {
                var info = new StartupInfo { Size = sizeof(StartupInfo), Desktop = desktop };
                // The environment is the service's, with the safe folder for unpacked libraries that the setup chose.
                Check(CreateProcessAsUser(token, Environment.ProcessPath!, line, 0, 0, false, 0x08000000, 0, Environment.SystemDirectory, &info, out var made));
                CloseHandle(made.Thread);
                try { return Process.GetProcessById(made.Id); }
                catch (ArgumentException) { throw new Win32Exception("The helper ended at once."); }
                finally { CloseHandle(made.Process); }
            }
        }
        finally { if (token != 0) CloseHandle(token); if (mine != 0) CloseHandle(mine); }
    }

    private static void Check(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastPInvokeError()); }

    /// <summary>If the service itself ends for any reason, its helper ends too.</summary>
    private sealed class Job : IDisposable
    {
        private readonly IntPtr _job = CreateJobObject(0, null);
        public Job()
        {
            var limits = stackalloc byte[144]; // JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            new Span<byte>(limits, 144).Clear();
            *(int*)(limits + 16) = 0x2000; // kill on close
            Check(SetInformationJobObject(_job, 9, limits, 144));
        }
        public void Add(Process p) => Check(AssignProcessToJobObject(_job, p.Handle));
        public void Dispose() => CloseHandle(_job);
    }

    private delegate void ServiceMainProc(int count, IntPtr args);
    private delegate int HandlerProc(int control, int type, IntPtr data, IntPtr context);
    private struct ServiceStatus { public int Type, State, Accepts, ExitCode, SpecificCode, CheckPoint, WaitHint; }
    private struct StartupInfo
    {
        public int Size; public char* Reserved, Desktop, Title;
        public int X, Y, Width, Height, CharsX, CharsY, Fill, Flags; public short Show, Extra; public byte* More; public IntPtr In, Out, Error;
    }
    private struct ProcessInfo { public IntPtr Process, Thread; public int Id, ThreadId; }

    [DllImport("advapi32", EntryPoint = "StartServiceCtrlDispatcherW", SetLastError = true)] private static extern bool StartServiceCtrlDispatcher(IntPtr* table);
    [DllImport("advapi32", EntryPoint = "RegisterServiceCtrlHandlerExW", CharSet = CharSet.Unicode)] private static extern IntPtr RegisterServiceCtrlHandlerEx(string name, HandlerProc handler, IntPtr context);
    [DllImport("advapi32")] private static extern bool SetServiceStatus(IntPtr handle, ServiceStatus* status);
    [DllImport("kernel32")] private static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("advapi32", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32", SetLastError = true)] private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr made);
    [DllImport("advapi32", SetLastError = true)] private static extern bool SetTokenInformation(IntPtr token, int what, uint* value, int size);
    [DllImport("advapi32", EntryPoint = "CreateProcessAsUserW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUser(IntPtr token, string program, char* command, IntPtr a, IntPtr b, bool inherit, uint flags, IntPtr environment, string folder, StartupInfo* info, out ProcessInfo made);
    [DllImport("kernel32", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetInformationJobObject(IntPtr job, int what, byte* info, int size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
