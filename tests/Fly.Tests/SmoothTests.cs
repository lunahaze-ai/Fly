using System.Collections.Concurrent;
using System.Diagnostics;

namespace Fly.Tests;

/// <summary>How far the pointer stays behind the hand, measured the way it is felt: the mouse goes on moving, whatever happens to the network.</summary>
[Collection("Input")] // one after another: what InputLane.Lose drops would be missing in all of them
public class SmoothTests
{
    /// <summary>Moves at a steady rate and notes when the other computer's pointer gets to each place.</summary>
    internal static async Task<(double[] Late, int Freezes, double Frozen)> Measure(InputTests.Two t, int seconds, int gap)
    {
        var seen = new ConcurrentQueue<(long At, int X)>();
        await t.Cross();
        t.B.Position = (0, 800);
        t.B.Moved = () => seen.Enqueue((Stopwatch.GetTimestamp(), t.B.Position.X));
        int n = seconds * 1000 / gap;
        var sent = new long[n];
        var hand = new Thread(() =>
        {
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < n; i++)
            {
                while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < i * gap) Thread.Sleep(Stopwatch.GetElapsedTime(start).TotalMilliseconds < i * gap - 2 ? 1 : 0);
                sent[i] = Stopwatch.GetTimestamp();
                t.A.Push(t.La.Source, 1, 0);
            }
        }) { Priority = ThreadPriority.Highest };
        hand.Start();
        await Task.Run(hand.Join);
        await InputTests.Until(() => t.B.Position.X >= n, "the pointer arrives exactly where the hand led it");
        t.B.Moved = null;
        Assert.Equal(n, t.B.Position.X);
        var late = new double[n];
        int at = 0;
        foreach (var (when, x) in seen) for (; at < x && at < n; at++) late[at] = Stopwatch.GetElapsedTime(sent[at], when).TotalMilliseconds;
        // A freeze: the pointer stands still for longer than two frames of the screen although the hand moves.
        int freezes = 0; double frozen = 0; long before = 0;
        foreach (var (when, _) in seen)
        {
            if (before != 0 && Stopwatch.GetElapsedTime(before, when).TotalMilliseconds is > 34 and var still) { freezes++; frozen = Math.Max(frozen, still); }
            before = when;
        }
        Array.Sort(late);
        return (late, freezes, frozen);
    }

    internal static string Tell(string name, (double[] Late, int Freezes, double Frozen) m) =>
        $"{name}: behind by {m.Late[m.Late.Length / 2]:0.0} ms, 95% {m.Late[(int)(m.Late.Length * 0.95)]:0.0}, 99% {m.Late[(int)(m.Late.Length * 0.99)]:0.0}, worst {m.Late[^1]:0}; {m.Freezes} freezes, longest {m.Frozen:0} ms";

    /// <summary>With TCP alone each of these would stop the pointer for 200 to 300 ms.</summary>
    [Fact, Trait("Category", "Speed")]
    public async Task LostPacketsDontFreezeThePointer()
    {
        using var t = await new InputTests.Two(new ScreenRect(0, 0, 100_000, 1600)).Start();
        await InputTests.Until(() => t.La.UsesLane, "fast lane");
        InputLane.Lose = () => Random.Shared.Next(20) == 0;
        try
        {
            var m = await Measure(t, 5, 8);
            await File.WriteAllTextAsync(Path.Combine(Path.GetTempPath(), "FlyTests", "lost.txt"), Tell("5% lost", m));
            Assert.True(m.Frozen < 100, Tell("5% lost", m));
        }
        finally { InputLane.Lose = null; }
    }

    /// <summary>Run by hand in a network that loses packets. See FLY_NET.</summary>
    [Fact, Trait("Category", "Speed")]
    public async Task OnThisNetwork()
    {
        using var t = await new InputTests.Two(new ScreenRect(0, 0, 100_000, 1600)).Start();
        var line = Tell(Environment.GetEnvironmentVariable("FLY_NET") ?? "loopback", await Measure(t, 10, 8));
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyTests"));
        await File.AppendAllTextAsync(Path.Combine(Path.GetTempPath(), "FlyTests", "smooth.txt"), line + "\n");
    }
}
