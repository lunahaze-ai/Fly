using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Fly.Tests;

/// <summary>On a desktop of its own, which nobody sees: the real pointer isn't touched.</summary>
public class HookTests
{
    /// <summary>Everything the mouse does on this computer waits for the thread of the hooks. So nothing may keep it busy, not even the arrival effect.</summary>
    [Fact, Trait("Category", "Speed")]
    public void TheHookThreadAnswersDuringTheEffect()
    {
        var d = CreateDesktop("FlyHook" + Guid.NewGuid().ToString("N")[..8], 0, 0, 0, 0x10000000, 0);
        Assert.NotEqual(0, d);
        var lines = new List<string>();
        double worst = 0;
        using (var input = new WindowsInput(() => Assert.True(SetThreadDesktop(d))))
        {
            input.Listen(new InputSource(input, () => Edge.Right, () => false, _ => { }));
            int again = 0;
            foreach (var effect in Enum.GetValues<Effect>().Cast<Effect?>().Prepend(null))
            {
            Again:
                if (effect is { } e) { input.Ring = new(RingSize.Large, e); input.ShowEffectNow(); }
                var waits = new List<double>();
                for (var all = Stopwatch.StartNew(); all.ElapsedMilliseconds < 900; Thread.Sleep(1))
                {
                    using var done = new ManualResetEventSlim();
                    long at = Stopwatch.GetTimestamp();
                    input.OnHookThread(done.Set);
                    done.Wait();
                    waits.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
                }
                waits.Sort();
                // Another program may have been in the way. An effect that keeps the thread busy does it every time.
                if (waits[(int)(waits.Count * 0.99)] >= 1.5 && again++ < 6) { lines.Add($"{effect}: 99% {waits[(int)(waits.Count * 0.99)]:0.00}, once more"); Thread.Sleep(300); goto Again; }
                again = 0;
                if (effect is not null) worst = Math.Max(worst, waits[(int)(waits.Count * 0.99)]);
                lines.Add($"{effect?.ToString() ?? "nothing"}: 95% {waits[(int)(waits.Count * 0.95)]:0.00} ms, 99% {waits[(int)(waits.Count * 0.99)]:0.00}, worst {waits[^1]:0.0}");
            }
        }
        CloseDesktop(d);
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyTests"));
        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "FlyTests", "hook.txt"), lines);
        Assert.True(worst < 1.5, string.Join("\n", lines));
    }

    /// <summary>Without this a thread that wants to go on in 3 ms wakes up after 15.</summary>
    [Fact] public void WindowsWakesThreadsInTime()
    {
        static double Nap()
        {
            using var never = new AutoResetEvent(false);
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < 40; i++) never.WaitOne(3);
            return clock.Elapsed.TotalMilliseconds / 40;
        }
        double before = Nap();
        Steadiness.Use(true);
        try { double steady = Nap(); Assert.True(steady < 6, $"{before:0.0} ms before, {steady:0.0} ms after"); }
        finally { Steadiness.Use(false); }
    }

    [DllImport("user32", EntryPoint = "CreateDesktopW", CharSet = CharSet.Unicode)] private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr security);
    [DllImport("user32", SetLastError = true)] private static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32")] private static extern bool CloseDesktop(IntPtr desktop);
}
