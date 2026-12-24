using System.Collections.Concurrent;
using System.Diagnostics;

namespace Fly.Tests;

/// <summary>Mouse and keyboard sharing with made-up computers: nothing here touches the real pointer.</summary>
public class InputTests
{
    private const int A = 0x41 << 16 | 0x1E, Ctrl = 0xA2 << 16 | 0x1D, Alt = 0xA4 << 16 | 0x38, Backspace = 0x08 << 16 | 0x0E, Shift = 0xA0 << 16 | 0x2A;

    internal sealed class Computer(params ScreenRect[] screens) : IInputSystem
    {
        public readonly ConcurrentQueue<string> Log = new();
        public readonly ConcurrentDictionary<int, bool> Down = new();
        public volatile bool Refuse, Ignore, Hidden; // Ignore: refuses without saying so
        public bool OnDesktop { get; set; } = true;
        public bool SeesKeys { get; set; } = true;
        public event Action? Interrupted;
        public void Interrupt() => Interrupted?.Invoke();
        public bool IsDown(int k) => Down.ContainsKey(k);
        public string? Other;
        public Action? Moved;
        public ScreenMap Screens { get; } = new(screens.Length > 0 ? screens : [new(0, 0, 1000, 800)]);
        public (int X, int Y) Position { get; set; } = (500, 400);
        private bool Do(string s) { if (!Refuse) Log.Enqueue(s); return !Refuse; }
        public bool MoveTo(int x, int y) { if (Refuse) return false; Position = (x, y); Moved?.Invoke(); return true; }
        public bool Button(int b, bool down) { Hold(-b, down); return Do($"button {b} {down}"); }
        public bool Wheel(int a, bool s) => Do($"wheel {a} {s}");
        public bool Key(int c, bool down) { Hold(c, down); return Do($"key {KeyCode.Vk(c):X} {down}"); }
        private void Hold(int c, bool down) { if (Refuse || Ignore) return; if (down) Down[c] = true; else Down.TryRemove(c, out _); }
        public void Park() => Hidden = true;
        public void Unpark(int x, int y) { Hidden = false; Position = (x, y); }
        public void Listen(InputSource? s) { }
        public string? Rival() => Other;
        public bool CanPlay { get; set; } = true;
        public void Dispose() { }

        /// <summary>What the hook does with a real movement.</summary>
        public bool Push(InputSource s, int dx, int dy)
        {
            var (x, y) = Position;
            bool taken = s.Move(x, y, x + dx, y + dy);
            if (!taken) { var p = Screens.Step(x, y, dx, dy, Edge.Right); Position = (p.X, p.Y); }
            return taken;
        }
    }

    [Fact] public void PointerCrossesOnlyAtTheOutermostEdge()
    {
        // A tall screen, and a smaller one to its right that starts lower.
        var m = new ScreenMap([new(0, 0, 1000, 1000), new(1000, 300, 1800, 900)]);
        Assert.Equal((1005, 400, null), m.Step(995, 400, 10, 0, Edge.Right)); // from screen to screen
        Assert.NotNull(m.Step(1795, 400, 10, 0, Edge.Right).Crossed);
        Assert.NotNull(m.Step(995, 100, 10, 0, Edge.Right).Crossed); // no second screen at this height
        Assert.Null(m.Step(5, 400, -10, 0, Edge.Right).Crossed);
        Assert.Equal((0, 400, null), m.Step(5, 400, -10, 0, Edge.Right));
        Assert.NotNull(m.Step(5, 400, -10, 0, Edge.Left).Crossed);
        Assert.NotNull(m.Step(500, 5, 0, -10, Edge.Top).Crossed);
        Assert.NotNull(m.Step(1500, 895, 0, 10, Edge.Bottom).Crossed);
        foreach (var e in Enum.GetValues<Edge>())
            foreach (int along in new[] { 0, 20000, 65535 })
            {
                var (x, y) = m.At(e, along);
                Assert.Equal((x, y, null), m.Step(x, y, 0, 0, e)); // always on a screen
            }
        // The same height on screens of different size, there and back.
        var small = new ScreenMap([new(0, 0, 1280, 720)]);
        var big = new ScreenMap([new(-3840, 0, 0, 2160)]);
        int cross = small.Step(1279, 360, 5, 0, Edge.Right).Crossed!.Value;
        Assert.Equal(-3840, big.At(Edge.Left, cross).X);
        Assert.InRange(big.At(Edge.Left, cross).Y, 1078, 1084);
    }

    [Fact] public void KeysBelongToTheComputerWhereTheyWerePressed()
    {
        var pc = new Computer();
        var sent = new List<InputEvent>();
        bool ready = false;
        var s = new InputSource(pc, () => Edge.Right, () => ready, sent.Add);
        pc.Position = (995, 400);
        Assert.False(pc.Push(s, 50, 0)); // no connection: the pointer just stops at the edge
        ready = true;
        Assert.False(s.Button(1, true));
        Assert.False(pc.Push(s, 50, 0)); // dragging
        Assert.False(s.Button(1, false));
        Assert.False(s.Key(Shift, true, 0));
        Assert.Empty(sent);

        Assert.True(pc.Push(s, 50, 0));
        Assert.True(s.Away && pc.Hidden);
        Assert.False(s.Key(Shift, false, 10)); // pressed here, so released here
        Assert.True(s.Key(A, true, 20));
        Assert.True(s.Button(1, true));
        Assert.True(pc.Push(s, -3, 4));
        s.Return();
        Assert.False(pc.Hidden);
        Assert.Equal([InputKind.Enter, InputKind.Key, InputKind.Button, InputKind.Move, InputKind.Leave], sent.Select(e => e.Kind));
        Assert.Equal((-3, 4), (sent[3].A, sent[3].B));

        Assert.True(s.Key(A, true, 500)); // still held: its repeats and its release don't appear here
        Assert.True(s.Key(A, false, 600));
        Assert.True(s.Button(1, false));
        Assert.False(s.Key(A, true, 700)); // pressed anew
        Assert.False(s.Key(A, false, 710));
        Assert.Equal(5, sent.Count);
        s.Return(); // nothing to do
        Assert.Equal(5, sent.Count);
    }

    [Fact] public void ShortcutBringsTheMouseBack()
    {
        var pc = new Computer();
        var sent = new List<InputEvent>();
        var s = new InputSource(pc, () => Edge.Right, () => true, sent.Add);
        pc.Position = (999, 100);
        pc.Push(s, 5, 0);
        s.Key(Ctrl, true, 0); s.Key(Alt, true, 1);
        Assert.True(s.Key(Backspace, true, 2));
        Assert.False(s.Away);
        Assert.Equal((999, 100), pc.Position);
        Assert.DoesNotContain(sent, e => e.Kind == InputKind.Key && KeyCode.Vk(e.A) == 0x08);
        Assert.True(s.Key(Backspace, false, 3)); Assert.True(s.Key(Alt, false, 4)); Assert.True(s.Key(Ctrl, false, 5));
        // The hand is still pushing: the pointer stays for a moment.
        pc.Position = (999, 100);
        Assert.False(pc.Push(s, 5, 0));
        s = new InputSource(pc, () => Edge.Right, () => true, sent.Add) { Rest = 0 };
        // A release that got lost, for example on the lock screen, doesn't swallow the next press.
        pc.Position = (999, 100); pc.Push(s, 5, 0);
        s.Key(Ctrl, true, 100); s.Return();
        Assert.False(s.Key(Ctrl, true, 5000));
    }

    [Fact] public void TargetLetsGoOfEverything()
    {
        var pc = new Computer();
        bool busy = false;
        var t = new InputTarget(pc, () => busy);
        Assert.Null(t.Play(new(InputKind.Key, A, 1))); // before a visit: ignored
        Assert.Empty(pc.Log);
        int enter(int visit) => (int)Edge.Right + visit * 4;
        Assert.Null(t.Play(new(InputKind.Enter, 32768, enter(1))));
        Assert.Equal((0, 399), pc.Position); // came in on the left
        t.Play(new(InputKind.Key, A, 1)); t.Play(new(InputKind.Button, 1, 1));
        Assert.Null(t.Play(new(InputKind.Move, -50, 0))); // holding a button: stays
        t.Play(new(InputKind.Button, 1, 0));
        var back = t.Play(new(InputKind.Move, -50, 0));
        Assert.Equal(1, back!.Value.Visit);
        Assert.InRange(back.Value.Along, 32000, 33500);
        Assert.Empty(pc.Down);
        Assert.Null(t.Play(new(InputKind.Move, 50, 0))); // was still on its way
        Assert.False(t.Active);

        t.Play(new(InputKind.Enter, 0, enter(2)));
        t.Play(new(InputKind.Key, Shift, 1));
        pc.Refuse = true; // the lock screen came up
        Assert.Equal((2, -1), t.Play(new(InputKind.Move, 5, 5)));
        Assert.Single(pc.Down); // the lock screen refuses the release, too
        Assert.Equal((3, -1), t.Play(new(InputKind.Enter, 0, enter(3))));
        pc.Refuse = false; busy = true;
        Assert.True(SpinWait.SpinUntil(() => pc.Down.IsEmpty && t.Owed == 0, 2000)); // made up for later
        Assert.Equal((3, -1), t.Play(new(InputKind.Enter, 0, enter(3))));
    }

    [Fact] public void ReleasesAreRepeatedUntilTheyWork()
    {
        var pc = new Computer();
        int here = 0;
        var t = new InputTarget(pc, () => false, k => k == here);
        void Visit(int n) => t.Play(new(InputKind.Enter, 0, (int)Edge.Right + n * 4));
        Visit(1);
        t.Play(new(InputKind.Key, Shift, 1)); t.Play(new(InputKind.Button, 1, 1));
        pc.Ignore = true; // an administrator's window: Windows says yes and does nothing
        t.Play(new(InputKind.Key, Shift, 0));
        t.Play(new(InputKind.Leave));
        Thread.Sleep(600);
        Assert.Equal(2, pc.Down.Count);
        Assert.Equal(2, t.Owed);
        pc.Ignore = false;
        Assert.True(SpinWait.SpinUntil(() => pc.Down.IsEmpty && t.Owed == 0, 2000));

        // Pressed again meanwhile, here or from the other computer: that press counts.
        Visit(2);
        t.Play(new(InputKind.Key, Shift, 1)); t.Play(new(InputKind.Key, A, 1));
        pc.Ignore = true;
        t.Play(new(InputKind.Key, Shift, 0)); t.Play(new(InputKind.Key, A, 0));
        here = A;
        t.Play(new(InputKind.Key, Shift, 1));
        pc.Ignore = false;
        Thread.Sleep(600);
        Assert.Equal(0, t.Owed);
        Assert.Equal(2, pc.Down.Count);
    }

    [Fact] public void StaysWhereTheKeysCanBeSeen()
    {
        var pc = new Computer { SeesKeys = false, Position = (999, 100) };
        var sent = new List<InputEvent>();
        var s = new InputSource(pc, () => Edge.Right, () => true, sent.Add) { Rest = 0 };
        Assert.False(pc.Push(s, 5, 0));
        Assert.True(s.Blocked);
        (pc.SeesKeys, pc.OnDesktop) = (true, false);
        Assert.False(pc.Push(s, 5, 0));
        Assert.Empty(sent);
        pc.OnDesktop = true;
        // Ctrl+Alt+Del here: the releases of these are never seen.
        s.Key(Ctrl, true, 0); s.Key(Alt, true, 1); s.Button(1, true);
        s.Interrupt();
        Assert.True(pc.Push(s, 5, 0));
        Assert.False(s.Blocked);
        Assert.True(s.Key(Backspace, true, 2)); // plain Backspace, not the shortcut
        Assert.True(s.Away);
        s.Interrupt();
        Assert.False(s.Away || pc.Hidden);
    }

    [Fact] public void RefusesBadEvents()
    {
        var b = new byte[InputEvent.Size];
        void Bad(InputEvent e) { e.Write(b); Assert.Throws<ProtocolException>(() => InputEvent.Read(b)); }
        Bad(new(0)); Bad(new((InputKind)99)); Bad(new(InputKind.Enter, 70000)); Bad(new(InputKind.Enter, 1, -1)); Bad(new(InputKind.Move, int.MinValue));
        Bad(new(InputKind.Button, 0, 1)); Bad(new(InputKind.Button, 9, 1)); Bad(new(InputKind.Key, 0, 1)); Bad(new(InputKind.Key, 5, 2));
        var e = new InputEvent(InputKind.Move, -7, 99999); e.Write(b); Assert.Equal(e, InputEvent.Read(b));
    }

    // ---- two engines ----

    private sealed class Two : IDisposable
    {
        public readonly Pair P = new();
        public readonly Computer A = new(), B = new(new ScreenRect(0, 0, 2000, 1600));
        public readonly AppConfig Ca = new() { ShareInput = true }, Cb = new() { ShareInput = true, PeerSide = Edge.Left };
        public InputLink La = null!, Lb = null!;
        public async Task<Two> Start(bool b = true)
        {
            await P.Connect();
            Cb.ShareInput = b;
            (La, Lb) = (new(P.A, A, Ca), new(P.B, B, Cb));
            if (b) await Until(() => La.Status.StartsWith("Ready") && Lb.Status.StartsWith("Ready"), "links ready");
            return this;
        }
        public async Task Cross() { A.Position = (999, 400); Assert.True(A.Push(La.Source, 5, 0)); await Until(() => Lb.Target.Active, "pointer on B"); }
        public void Dispose() { La.Dispose(); Lb.Dispose(); P.Dispose(); }
    }

    private static async Task Until(Func<bool> f, string what, int ms = 8000)
    {
        for (var t = Stopwatch.StartNew(); t.ElapsedMilliseconds < ms; await Task.Delay(5)) if (f()) return;
        Assert.Fail(what);
    }

    [Fact] public async Task MouseAndKeyboardWorkOnTheOtherComputer()
    {
        using var t = await new Two().Start();
        await t.Cross();
        Assert.Equal(0, t.B.Position.X);
        for (int i = 0; i < 300; i++) t.A.Push(t.La.Source, 2, 1);
        t.La.Source.Key(A, true, 0); t.La.Source.Key(A, false, 1); t.La.Source.Button(1, true); t.La.Source.Button(1, false); t.La.Source.Wheel(-120, false);
        await Until(() => t.B.Log.Count == 5, "events on B");
        Assert.Equal(["key 41 True", "key 41 False", "button 1 True", "button 1 False", "wheel -120 False"], t.B.Log);
        Assert.Equal(600, t.B.Position.X); // no movement lost, though many were added up
        t.B.Position = (300, 200); // someone uses B's own mouse meanwhile
        t.A.Push(t.La.Source, 10, 0);
        await Until(() => t.B.Position == (310, 200), "goes on from there");
        t.A.Push(t.La.Source, -400, 0);
        await Until(() => !t.La.Source.Away, "back on A");
        await Until(() => !t.A.Hidden, "pointer shown");
        Assert.Equal(999, t.A.Position.X);
        Assert.InRange(t.A.Position.Y, 99, 101); // the same height, as part of the screen

        // The other way round, with B's mouse. A can't take over while B's pointer is there.
        t.B.Position = (0, 800);
        Assert.True(t.B.Push(t.Lb.Source, -5, 0));
        await Until(() => t.La.Target.Active, "B's mouse on A");
        t.A.Position = (999, 400);
        Assert.False(t.A.Push(t.La.Source, 5, 0));
    }

    [Fact] public async Task NothingHappensWithoutPermission()
    {
        using var t = await new Two().Start(b: false);
        await Until(() => t.La.Status.Contains("other computer too"), "says what is missing");
        t.A.Position = (999, 400);
        Assert.False(t.A.Push(t.La.Source, 5, 0));
        t.Cb.ShareInput = true; t.Lb.Apply();
        t.B.Other = "Deskflow";
        await Task.Delay(2000);
        Assert.False(t.A.Push(t.La.Source, 5, 0));
        Assert.Contains("Deskflow is running", t.Lb.Status);
        await Until(() => t.La.Status.Contains("Stop it there"), "A says why");
        Assert.Contains("Stop it there", t.La.Trouble);
        t.B.Other = null;
        await Until(() => t.La.Status.StartsWith("Ready"), "ready once Deskflow is gone");
        Assert.Null(t.La.Trouble);
        await t.Cross();
        t.La.Source.Key(Shift, true, 0);
        await Until(() => t.B.Down.Count == 1, "key down on B");
        t.Cb.ShareInput = false; t.Lb.Apply(); // turned off on B during a visit
        Assert.Empty(t.B.Down);
        await Until(() => !t.La.Source.Away, "mouse back on A");
        t.A.Position = (999, 400);
        t.A.Push(t.La.Source, 5, 0);
        await Task.Delay(300);
        Assert.False(t.Lb.Target.Active);
    }

    [Fact] public async Task TheSideIsChosenOnOneComputer()
    {
        using var p = await new Pair().Connect();
        var told = new ConcurrentQueue<Edge>();
        p.B.SideTold += told.Enqueue;
        foreach (var e in Enum.GetValues<Edge>()) await p.A.TellSideAsync(e);
        Assert.Equal(Enum.GetValues<Edge>(), told);
        p.B.RemovePeer();
        await p.A.TellSideAsync(Edge.Left); // fails without a word
        Assert.Equal(4, told.Count);
    }

    /// <summary>It is asked while the pointer moves, so it must not hold anything up.</summary>
    [Fact] public void LookingForRivalsTakesNoTime()
    {
        Rivals.Find();
        Thread.Sleep(3100);
        var t = Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++) Rivals.Find();
        Assert.InRange(t.ElapsedMilliseconds, 0, 4);
        Assert.Equal(Rivals.Search(), Rivals.Find());
    }

    [Fact] public async Task EitherComputerCanEndTheVisit()
    {
        using var t = await new Two().Start();
        async Task Ended(string how)
        {
            await Until(() => !t.La.Source.Away && !t.A.Hidden && !t.Lb.Target.Active && t.B.Down.IsEmpty, how, 1500);
            t.A.Position = (999, 400);
            Assert.False(t.A.Push(t.La.Source, 5, 0)); // doesn't slip back at once
            await Task.Delay(1050);
        }
        async Task Hold() { await t.Cross(); t.La.Source.Key(Shift, true, 0); await Until(() => t.B.Down.Count == 1, "key down on B"); }

        // Someone at B takes B back with B's keyboard, while A's mouse doesn't move.
        await Hold();
        Assert.False(t.Lb.Source.Key(Ctrl, true, 0)); Assert.False(t.Lb.Source.Key(Alt, true, 1));
        Assert.True(t.Lb.Source.Key(Backspace, true, 2));
        t.Lb.Source.Key(Backspace, false, 3); t.Lb.Source.Key(Alt, false, 4); t.Lb.Source.Key(Ctrl, false, 5);
        await Ended("shortcut on B");

        await Hold(); t.B.Interrupt(); await Ended("B is locked");
        await Hold(); t.A.Interrupt(); await Ended("A is locked");
        t.B.OnDesktop = false;
        t.A.Push(t.La.Source, 600, 0); // B is still locked: comes straight back
        await Ended("B stays locked");
        Assert.Empty(t.B.Down);

        // Without a visit the shortcut is an ordinary key.
        t.Lb.Source.Key(Ctrl, true, 100); t.Lb.Source.Key(Alt, true, 101);
        Assert.False(t.Lb.Source.Key(Backspace, true, 102));
    }

    [Fact] public async Task SilenceLeavesNoKeyDown()
    {
        using var t = await new Two().Start();
        // A stops answering in the middle of a visit, as when its Wi-Fi drops: B lets go of the keys by itself.
        using (var ch = await t.P.A.OpenInputAsync(default))
        {
            var b = new byte[InputEvent.Size * 2];
            new InputEvent(InputKind.Enter, 100, (int)Edge.Right + 4).Write(b);
            new InputEvent(InputKind.Key, Shift, 1).Write(b.AsSpan(InputEvent.Size));
            await ch.SendAsync(Msg.Data, b, default);
            await Until(() => t.B.Down.Count == 1, "key down on B");
            await Until(() => t.B.Down.IsEmpty && !t.Lb.Target.Active, "released on B", 4000);
        }
        // B stops answering: the mouse comes back to A by itself.
        await Until(() => t.La.Status.StartsWith("Ready") && t.A.Push(t.La.Source, 600, 0), "connected again");
        using var frozen = new ManualResetEventSlim();
        t.B.Moved = () => frozen.Wait(6000);
        t.A.Push(t.La.Source, 5, 0);
        var clock = Stopwatch.StartNew();
        await Until(() => !t.La.Source.Away && !t.A.Hidden, "mouse back on A", 4000);
        Assert.InRange(clock.ElapsedMilliseconds, 1000, 3500);
        frozen.Set();
        // A quits during a visit.
        t.B.Moved = null;
        await Until(() => t.La.Status.StartsWith("Ready") && t.A.Push(t.La.Source, 600, 0), "connected once more");
        t.La.Source.Key(Shift, true, 0);
        await Until(() => t.B.Down.Count == 1, "key down on B again");
        t.La.Dispose();
        await Until(() => t.B.Down.IsEmpty && !t.Lb.Target.Active, "released when A quits", 1000);
    }

    [Fact] public async Task SilentStrangersAreCutOff()
    {
        using var p = new Pair();
        using var s = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        await s.ConnectAsync(p.AddressB);
        var read = Task.Run(() => { try { return s.Receive(new byte[1]); } catch (System.Net.Sockets.SocketException) { return 0; } });
        Assert.Equal(0, await read.WaitAsync(TimeSpan.FromSeconds(14))); // the limit is ten seconds
    }

    /// <summary>The question behind the prototype: does the pointer stay smooth while a large file goes the same way?</summary>
    [Fact, Trait("Category", "Speed")]
    public async Task InputDelay()
    {
        using var t = await new Two().Start();
        await t.Cross();
        async Task<string> Measure(string name)
        {
            // One movement every 2 ms, like a fast mouse; the time until it is played on B.
            var delays = new List<double>();
            for (int i = 0; i < 1000; i++)
            {
                using var played = new ManualResetEventSlim();
                t.B.Moved = played.Set;
                long at = Stopwatch.GetTimestamp();
                t.A.Push(t.La.Source, i % 2 == 0 ? 1 : -1, 0);
                Assert.True(played.Wait(3000), "a movement got lost");
                delays.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
                while (Stopwatch.GetElapsedTime(at).TotalMilliseconds < 2) Thread.SpinWait(200);
            }
            delays.Sort();
            Assert.True(delays[950] < 20, $"{name}: too slow, {delays[950]:0.0} ms");
            return $"{name}: median {delays[500]:0.00} ms, 95% {delays[950]:0.00} ms, 99% {delays[990]:0.00} ms, worst {delays[^1]:0.0} ms";
        }
        t.B.Position = (500, 500);
        var quiet = await Task.Run(() => Measure("quiet"));
        var f = t.P.File("big.bin", 1_000_000_000);
        using var stop = new CancellationTokenSource();
        var sending = Task.Run(async () => { while (!stop.IsCancellationRequested) await t.P.A.SendAsync(SendBatch.Create(BatchKind.Files, [f]), stop.Token); });
        await Task.Delay(300);
        var busy = await Task.Run(() => Measure("during a transfer"));
        Assert.False(sending.IsCompleted);
        stop.Cancel();
        try { await sending; } catch (OperationCanceledException) { }
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyTests"));
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "FlyTests", "input.txt"), $"{quiet}\n{busy}\n");
    }
}
