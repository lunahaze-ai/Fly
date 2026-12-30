using System.Collections.Concurrent;
using System.Diagnostics;

namespace Fly.Tests;

/// <summary>Mouse and keyboard sharing with made-up computers: nothing here touches the real pointer.</summary>
[Collection("Input")] // one after another: what InputLane.Lose drops would be missing in all of them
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
        public readonly ConcurrentQueue<(int X, int Y)> Clicks = new();
        public bool Button(int b, bool down) { Hold(-b, down); if (down) Clicks.Enqueue(Position); return Do($"button {b} {down}"); }
        public bool Wheel(int a, bool s) => Do($"wheel {a} {s}");
        public bool Key(int c, bool down) { Hold(c, down); if (down && Locks is { } l) Locks = (l.Caps ^ c == KeyCode.CapsLock, l.Num ^ c == KeyCode.NumLock); return Do($"key {KeyCode.Vk(c):X} {down}"); }
        private void Hold(int c, bool down) { if (Refuse || Ignore) return; if (down) Down[c] = true; else Down.TryRemove(c, out _); }
        public (bool Caps, bool Num)? Locks { get; set; }
        public readonly ConcurrentQueue<string> Adopted = new();
        public int Rings, Shut;
        public void Adopt(int c, bool down) => Adopted.Enqueue($"{KeyCode.Vk(c):X} {down}");
        public void KeepMenusShut() => Interlocked.Increment(ref Shut);
        public void ShowArrival() => Interlocked.Increment(ref Rings);
        public ArrivalLook Ring { get; set; } = new(RingSize.Off);
        public InFront Shows;
        public InFront Front(int x, int y) => Shows;
        public void Park() => Hidden = true;
        public void Unpark(int x, int y) { Position = (x, y); Hidden = false; }
        public InputSource? Heard;
        public void Listen(InputSource? s) => Heard = s;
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
        Assert.False(s.Key(Shift, false, 10)); // pressed here, so released here, and there too
        Assert.True(s.Key(A, true, 20));
        Assert.True(s.Button(1, true));
        Assert.True(pc.Push(s, -3, 4));
        s.Return();
        Assert.False(pc.Hidden);
        Assert.Equal([InputKind.Enter, InputKind.Key, InputKind.Move, InputKind.Key, InputKind.Key, InputKind.Button, InputKind.Move, InputKind.Leave], sent.Select(e => e.Kind));
        Assert.Equal([new(InputKind.Key, Shift, 1), new(InputKind.Move, 49, 0), new(InputKind.Key, Shift, 0)], sent[1..4]); // 999 + 50: 49 pixels past the first one over there
        Assert.Equal((-3, 4), (sent[6].A, sent[6].B));

        Assert.True(s.Key(A, true, 500)); // still held: its repeats and its release don't appear here
        Assert.True(s.Key(A, false, 600));
        Assert.True(s.Button(1, false));
        Assert.False(s.Key(A, true, 700)); // pressed anew
        Assert.False(s.Key(A, false, 710));
        Assert.Equal(8, sent.Count);
        s.Return(); // nothing to do
        Assert.Equal(8, sent.Count);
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

    /// <summary>The user clicks an administrator's terminal in B's taskbar: from then on Windows ignores Fly's clicks and keys, without an error.</summary>
    [Fact] public void ThePointerStaysAliveInFrontOfAnAdministratorsWindow()
    {
        var pc = new Computer();
        var t = new InputTarget(pc, () => false);
        int dropped = 0;
        t.Dropped += () => dropped++;
        Assert.Null(t.Play(new(InputKind.Enter, 32768, (int)Edge.Right + 4)));
        t.Play(new(InputKind.Button, 1, 1));
        (pc.SeesKeys, pc.Ignore) = (false, true); // the press opened the window
        Assert.Null(t.Play(new(InputKind.Button, 1, 0)));
        Assert.Equal(0, dropped);
        Assert.Null(t.Play(new(InputKind.Move, 100, 0)));
        Assert.Equal(100, pc.Position.X);
        int log = pc.Log.Count;
        foreach (var e in new InputEvent[] { new(InputKind.Key, A, 1), new(InputKind.Key, A, 0), new(InputKind.Button, 1, 1), new(InputKind.Button, 1, 0), new(InputKind.Wheel, 120, 0) }) Assert.Null(t.Play(e));
        Assert.Equal(3, dropped);
        Assert.DoesNotContain(pc.Log.Skip(log), l => l != "button 1 False"); // only the release from before is tried again
        Assert.Equal(1, t.Play(new(InputKind.Move, -200, 0))!.Value.Visit); // and the way home is open
        (pc.SeesKeys, pc.Ignore) = (true, false);
        Assert.True(SpinWait.SpinUntil(() => pc.Down.IsEmpty && t.Owed == 0, 2000));
    }

    [Fact] public async Task TheUserHearsWhyTheMouseStops()
    {
        using var t = await new Two().Start();
        var told = new ConcurrentQueue<string>();
        t.La.Noticed += n => told.Enqueue($"A {n}");
        int locked = 0;
        t.Lb.Noticed += n => { if (n == InputNotice.LockedHere) locked++; else told.Enqueue($"B {n}"); };
        await t.Cross();
        t.B.OnDesktop = false; t.B.Interrupt(); // the password screen, or UAC
        await Until(() => !t.La.Source.Away && !t.A.Hidden, "back on A");
        await Until(() => told.Count == 1, "A says why");
        Assert.Equal(1, locked);
        t.B.OnDesktop = true;
        await Task.Delay(1050);
        await t.Cross();
        t.B.SeesKeys = false;
        t.La.Source.Key(A, true, 0); t.La.Source.Key(A, false, 1); t.La.Source.Key(A, true, 2);
        await Until(() => told.Count == 2, "B says why");
        Assert.True(t.La.Source.Away);
        t.La.Interrupt();
        await Task.Delay(1050);
        t.A.SeesKeys = false; t.A.Position = (999, 400);
        for (int i = 0; i < 5; i++) Assert.False(t.A.Push(t.La.Source, 5, 0));
        await Task.Delay(100);
        Assert.Equal(["A PeerLocked", "B CantType", "A AdministratorHere"], told); // each once
        // Windows lets the pointer move no more: it comes home, and A says why.
        t.A.SeesKeys = t.B.SeesKeys = true;
        await Until(() => t.La.Source.CanLeave, "may go again");
        await t.Cross();
        (t.B.SeesKeys, t.B.Refuse) = (false, true);
        t.A.Push(t.La.Source, 5, 0);
        await Until(() => !t.La.Source.Away && !t.A.Hidden, "back from the administrator's window", 1000);
        await Until(() => told.Contains("A PeerAdministrator"), "says why");
        t.B.Refuse = false;
    }

    /// <summary>With an administrator's window in front here, the hook is deaf and only the pointer's place is known.</summary>
    [Fact] public void CrossesWithoutTheHook()
    {
        var pc = new Computer { SeesKeys = false };
        var sent = new List<InputEvent>();
        bool ready = true;
        var how = Crossing.Edge;
        long now = 10_000;
        var s = new InputSource(pc, () => Edge.Right, () => ready, sent.Add, null, () => how) { Rest = 0, Clock = () => now };
        var e = new BlindEdge(pc);
        bool Look(int x, int y, double idle = 0) { now += 15; return e.Look(x, y, Edge.Right, idle) is { } p && s.Wants(x, y, p.X, p.Y); }
        Assert.False(Look(999, 400)); // it was there before
        for (int i = 0; i < 50; i++) Assert.False(Look(999, 400)); // someone types
        Assert.False(Look(900, 400));
        Assert.True(Look(999, 410));
        ready = false;
        Assert.False(Look(900, 400) || Look(999, 400));
        ready = true;
        Assert.True(Look(999, 401)); // still pushing
        Assert.False(Look(999, 401, 200)); // stopped
        Assert.False(Look(999, 401)); // only typing
        Assert.False(Look(900, 400) || Look(900, 799) || Look(0, 400)); // other edges
        // After a push, if the user wants it so.
        how = Crossing.Push;
        Assert.False(Look(900, 400));
        int looks = 1;
        while (!Look(999, 400)) Assert.True(++looks < 30);
        Assert.InRange(looks * 15, EdgeGate.Push, EdgeGate.Push + 60);
        how = Crossing.Shortcut;
        Assert.False(Look(900, 400) || Look(999, 400));
        // What the hook saw last is out of date: this button and key were released in that window.
        s.Button(1, true); s.Key(A, true, 0);
        int held = 0;
        s.Held += () => held++;
        s.Stay();
        Assert.True(s.Blocked && held == 1 && !s.Away && sent.Count == 0);
        Assert.True(s.Go(999, 400, 5, 0, [Ctrl]));
        Assert.True(s.Away && pc.Hidden && !s.Blocked);
        Assert.Equal([InputKind.Enter, InputKind.Key, InputKind.Move], sent.Select(i => i.Kind));
        Assert.False(s.Holds(-1) || s.Holds(A));
        Assert.False(s.Key(Ctrl, false, 1)); // its release belongs to this computer
        Assert.Equal(new(InputKind.Key, Ctrl, 0), sent[^1]);
        Assert.False(s.Go(999, 400, 5, 0, []));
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

    // ---- not by accident ----

    [Fact] public void NoCornerStaysShut()
    {
        var pc = new Computer();
        long now = 1_000_000;
        var way = Edge.Top;
        var s = new InputSource(pc, () => way, () => true, _ => { }) { Rest = 0, Clock = () => now };
        int? Go(int x, int y, int dx, int dy)
        {
            now += 1000; pc.Position = (x, y);
            for (int t = 0; t <= 1000; t += 10, now += 10)
            {
                var (px, py) = pc.Position;
                if (s.Move(px, py, px + dx, py + dy)) { s.Return(); return t; }
                var p = pc.Screens.Step(px, py, dx, dy, way);
                pc.Position = (p.X, p.Y);
            }
            return null;
        }
        // Up along the left side of the screen, with the hand leaning against it.
        int left = OperatingSystem.IsLinux() ? EdgeGate.CornerPush : 0, right = EdgeGate.CornerPush;
        Assert.Equal(left + 10, Go(0, 9, 0, -9));
        Assert.Equal(left + 10, Go(0, 9, -3, -9));
        Assert.Equal(right + 10, Go(999, 9, 3, -9)); // where a window is closed
        Assert.Equal(0, Go(500, 0, 0, -5));
        way = Edge.Bottom;
        foreach (int x in new[] { 0, 999 }) Assert.Equal(0, Go(x, 799, 0, 5));
        way = Edge.Right;
        Assert.Equal(right, Go(999, 0, 5, 0)); Assert.Equal(0, Go(999, 32, 5, 0)); Assert.Equal(0, Go(999, 799, 5, 0));
        way = Edge.Left;
        Assert.Equal(left, Go(0, 0, -5, 0)); Assert.Equal(0, Go(0, 799, -5, 0));

        // A throw at the close button: the hand stops there.
        way = Edge.Top; now += 1000; pc.Position = (999, 0);
        for (int t = 0; t < 100; t += 10, now += 10) Assert.False(pc.Push(s, 20, -30));

        // Two screens next to each other have no corner between them. At 200 percent corners are twice as large.
        var m = new ScreenMap([new(0, 0, 1000, 800), new(1000, 0, 2000, 800, 200)]);
        Assert.False(m.InBusyCorner(999, 0, Edge.Top, true) || m.InBusyCorner(1000, 0, Edge.Top, true));
        Assert.True(m.InBusyCorner(2000 - 64, 0, Edge.Top, false));
        Assert.False(m.InBusyCorner(2000 - 65, 0, Edge.Top, false));
        Assert.True(m.InBusyCorner(0, 0, Edge.Top, true));
        Assert.False(m.InBusyCorner(0, 0, Edge.Top, false));
    }

    [Fact] public void APushIsMeant()
    {
        var pc = new Computer();
        long now = 1_000_000;
        var how = Crossing.Push;
        var s = new InputSource(pc, () => Edge.Right, () => true, _ => { }, how: () => how) { Rest = 0, Clock = () => now };
        // Pushes with a movement every 10 ms, and says after how long the pointer left.
        int? Push(int ms, int dx = 3, int dy = 0) { for (int t = 0; t <= ms; t += 10, now += 10) { if (pc.Push(s, dx, dy)) { s.Return(); return t; } } return null; }
        void New() { now += 1000; pc.Position = (999, 400); }
        New(); Assert.Null(Push(150)); // a quick movement that overshoots
        now += 300; Assert.Null(Push(150)); // and again: not added up
        New(); Assert.Equal(EdgeGate.Push, Push(1000));
        New(); Assert.Null(Push(1000, 1, 2)); // along a scroll bar
        New(); Push(150); pc.Push(s, -40, 0); now += 200; pc.Position = (999, 400); Assert.Null(Push(150));

        // A program in full screen always asks for one. A game that keeps the pointer lets only the shortcut through.
        how = Crossing.Edge;
        New(); Assert.Equal(0, Push(100));
        pc.Shows = InFront.FullScreen;
        New(); Assert.Equal(EdgeGate.Push, Push(1000));
        pc.Shows = InFront.Game;
        New(); Assert.Null(Push(1000));
        s.Key(Ctrl, true, 0); s.Key(Alt, true, 1); Assert.True(s.Key(Backspace, true, 2)); Assert.True(s.Away); s.Return();
        s.Key(Backspace, false, 3); s.Key(Alt, false, 4); s.Key(Ctrl, false, 5);
        pc.Shows = InFront.Windows; how = Crossing.Shortcut;
        New(); Assert.Null(Push(1000));
        s.Key(Ctrl, true, 2000); s.Key(Alt, true, 2001); Assert.True(s.Key(Backspace, true, 2002)); Assert.True(s.Away);
    }

    [Fact] public void TheWayBackKeepsToTheSameRules()
    {
        var pc = new Computer();
        long now = 1_000_000;
        var how = Crossing.Push;
        var t = new InputTarget(pc, () => false, how: () => how) { Clock = () => now };
        int visit = 0;
        void Enter(int along = 32768) => Assert.Null(t.Play(new(InputKind.Enter, along, (int)Edge.Right + ++visit * 4)));
        int? Push(int ms) { for (int i = 0; i <= ms; i += 10, now += 10) if (t.Play(new(InputKind.Move, -3, 0)) is { Along: >= 0 }) return i; return null; }
        Enter(); Assert.Null(Push(150)); Assert.True(t.Active); Assert.Equal(0, pc.Position.X);
        now += 300; Assert.Equal(EdgeGate.Push, Push(1000)); Assert.False(t.Active);
        how = Crossing.Shortcut; Enter(); Assert.Null(Push(1000));
        how = Crossing.Edge; Enter(); Assert.Equal(0, Push(100));
        Enter(0); Assert.Equal(OperatingSystem.IsLinux() ? EdgeGate.CornerPush : 0, Push(300)); // came in at a corner
        Enter(65535); Assert.Equal(0, Push(100));
        foreach (var f in new[] { InFront.FullScreen, InFront.Game }) { pc.Shows = f; Enter(); Assert.Equal(EdgeGate.Push, Push(1000)); } // never locked in
    }

    [Fact] public async Task ShortcutOnlyLeavesTheEdgeAlone()
    {
        using var t = await new Two().Start();
        t.Ca.Crossing = Crossing.Shortcut; t.La.Apply();
        t.A.Position = (999, 400);
        for (int i = 0; i < 30; i++) { Assert.False(t.A.Push(t.La.Source, 5, 0)); await Task.Delay(10); }
        t.La.Source.Key(Ctrl, true, 0); t.La.Source.Key(Alt, true, 1); Assert.True(t.La.Source.Key(Backspace, true, 2));
        await Until(() => t.B.Rings == 1, "over by the shortcut");
        t.A.Push(t.La.Source, -5000, 0); // B has its own choice, which is right away
        await Until(() => !t.La.Source.Away && !t.A.Hidden, "back over the edge");
    }

    // ---- like one computer ----

    [Fact] public async Task HeldKeysComeAlong()
    {
        using var t = await new Two().Start();
        t.La.Source.Key(Ctrl, true, 0); t.La.Source.Key(A, true, 1);
        await t.Cross();
        t.La.Source.Button(1, true);
        await Until(() => t.B.Log.Count == 2, "Ctrl+click on B");
        Assert.Equal(["key A2 True", "button 1 True"], t.B.Log); // the letter stays: it would be typed twice
        t.La.Source.Button(1, false);
        Assert.False(t.La.Source.Key(Ctrl, false, 2)); // released on both
        await Until(() => t.B.Down.IsEmpty, "all up on B");

        // Shift pressed on B, back over the edge: Windows on A never saw the press and gets one now.
        t.La.Source.Key(Shift, true, 10); t.La.Source.Key(Alt, true, 11); t.La.Source.Key(66 << 16 | 0x30, true, 12);
        t.A.Push(t.La.Source, -5, 0);
        await Until(() => t.A.Adopted.Count == 2, "Shift and Alt come back");
        Assert.Equal(["A0 True", "A4 True"], t.A.Adopted.Order());
        await Until(() => t.B.Down.IsEmpty, "nothing stays down on B");
        Assert.Equal(1, t.B.Shut); // Alt goes up there without a menu
        Assert.False(t.La.Source.Key(Shift, false, 20)); // the real release reaches Windows
        Assert.True(t.La.Source.Key(66 << 16 | 0x30, false, 21)); // the letter's doesn't

        // After the shortcut its own keys stay out.
        t.La.Source.Key(Alt, false, 22);
        await t.Cross();
        t.La.Source.Key(Ctrl, true, 30); t.La.Source.Key(Alt, true, 31); t.La.Source.Key(Backspace, true, 32);
        await Until(() => t.A.Rings == 2, "back");
        Assert.Equal(2, t.A.Adopted.Count);
    }

    [Fact] public async Task LocksAreTheSameOnBothSides()
    {
        using var t = await new Two().Start();
        (t.A.Locks, t.B.Locks) = ((true, false), (false, true));
        await t.Cross();
        await Until(() => t.B.Locks == (true, false), "B follows A");
        foreach (int caps in new[] { KeyCode.CapsLock, 0x3A }) // from Windows, from Linux
        {
            Assert.False(t.La.Source.Key(caps, true, 0)); // A gets it too, for the light on its keyboard
            Assert.False(t.La.Source.Key(caps, false, 1));
        }
        await Until(() => t.B.Log.Count == 8, "Caps Lock on B");
        Assert.Empty(t.B.Down);
        t.La.Source.Return();
        await Until(() => !t.Lb.Target.Active, "gone");
        t.B.Log.Clear(); t.B.Locks = null; // Wayland doesn't always tell
        t.La.Source.Key(Ctrl, true, 5); t.La.Source.Key(Alt, true, 6); t.La.Source.Key(Backspace, true, 7);
        await Until(() => t.B.Rings == 2, "over by the shortcut");
        Assert.Empty(t.B.Log);
    }

    [Fact] public async Task RingSizeIsShownWhenChosen()
    {
        using var t = await new Two().Start();
        Assert.Equal((RingSize.Medium, 0), (t.A.Ring.Size, t.A.Rings));
        t.Ca.ArrivalRing = RingSize.Large; t.La.Apply(); t.La.Apply();
        Assert.Equal((RingSize.Large, 1), (t.A.Ring.Size, t.A.Rings)); // once
        t.Ca.ArrivalEffect = Effect.Comet; t.La.Apply(); t.La.Apply();
        Assert.Equal((new ArrivalLook(RingSize.Large, Effect.Comet), 2), (t.A.Ring, t.A.Rings));
        t.Ca.ArrivalRing = RingSize.Off; t.La.Apply();
        Assert.Equal((RingSize.Off, RingSize.Medium), (t.A.Ring.Size, t.B.Ring.Size)); // each computer has its own
    }

    [Fact] public async Task ShortcutWorksBothWays()
    {
        using var t = await new Two().Start();
        t.A.Position = (123, 45);
        var s = t.La.Source;
        s.Key(Ctrl, true, 0); s.Key(Alt, true, 1);
        Assert.True(s.Key(Backspace, true, 2));
        for (int i = 0; i < 20; i++) Assert.True(s.Key(Backspace, true, 500 + i * 33)); // held: goes over once
        await Until(() => t.B.Rings == 1, "pointer on B");
        Assert.Equal((1000, 800), t.B.Position); // the middle, far from the edge that leads back
        Assert.True(s.Away && t.A.Hidden);
        s.Key(Backspace, false, 1200); Assert.False(s.Key(Alt, false, 1201)); Assert.False(s.Key(Ctrl, false, 1202));
        s.Key(A, true, 1300); s.Key(A, false, 1301);
        await Until(() => t.B.Log.Count == 2, "typing on B");
        Assert.Equal(["key 41 True", "key 41 False"], t.B.Log); // and nothing of the shortcut
        s.Key(Ctrl, true, 2000); s.Key(Alt, true, 2001); s.Key(Backspace, true, 2002);
        await Until(() => !t.Lb.Target.Active && t.A.Rings == 1, "back on A");
        Assert.Equal((123, 45), t.A.Position);
        for (int i = 0; i < 20; i++) Assert.True(s.Key(Backspace, true, 2500 + i * 33));
        Assert.False(s.Away);
        // Not while something is dragged.
        s.Key(Backspace, false, 3200); s.Button(1, true);
        Assert.False(s.Key(Backspace, true, 3300));
    }

    [Fact] public async Task SameSpeedOnScreensOfDifferentScale()
    {
        using var t = await new Two(new(0, 0, 2000, 1600, 200)).Start();
        await t.Cross();
        for (int i = 0; i < 100; i++) t.A.Push(t.La.Source, 3, 1);
        await Until(() => t.B.Position.X == 600, "twice as many pixels");
        Assert.InRange(t.B.Position.Y, 998, 1002);
        // Nothing gets lost on the way back: A's own pixels again.
        for (int i = 0; i < 100; i++) t.A.Push(t.La.Source, -5, 0);
        await Until(() => !t.A.Hidden, "back on A");
        Assert.InRange(t.A.Position.X, 999 - 201, 999 - 198);

        // From 200 to 100 percent, slowly: half pixels add up.
        var pc = new Computer();
        var target = new InputTarget(pc, () => false);
        target.Play(new(InputKind.Enter, 0, (int)Edge.Right + new Arrival(1, null, 200, false).Pack() * 4));
        for (int i = 0; i < 100; i++) target.Play(new(InputKind.Move, 1, 1));
        Assert.Equal((50, 50), pc.Position);
        target.Play(new(InputKind.Enter, 0, (int)Edge.Right + 7 * 4)); // from an older version, which doesn't tell: as it was
        for (int i = 0; i < 100; i++) target.Play(new(InputKind.Move, 1, 1));
        Assert.Equal((100, 100), pc.Position);
        Assert.Equal(7, target.Play(new(InputKind.Move, -500, 0))!.Value.Visit);
        Assert.Null(target.Used);
    }

    [Fact] public void FastMovementsCrossWithoutACatch()
    {
        var m = new ScreenMap([new(0, 0, 1000, 1001)]);
        // Diagonally: it leaves at the height where it meets the edge, not where it started.
        Assert.InRange(m.Step(900, 400, 200, 200, Edge.Right).Crossed!.Value, 32700, 32800);
        Assert.Equal((100, 100), m.Rest(900, 400, 200, 200, Edge.Right));
        Assert.Equal((-90, 0), m.Rest(9, 400, -100, 0, Edge.Left));
        Assert.Equal((0, -90), m.Rest(9, 9, 0, -100, Edge.Top));
        Assert.Equal((0, 0), m.Rest(999, 400, 1, 0, Edge.Right));
        Assert.Equal((0, 0), m.Rest(500, 1000, 0, 1, Edge.Bottom));
    }

    [Fact] public void ArrivalSurvivesTheTrip()
    {
        foreach (var locks in new (bool, bool)?[] { null, (false, false), (true, false), (false, true), (true, true) })
            foreach (int scale in new[] { 100, 125, 150, 300, 775 })
                foreach (bool jump in new[] { false, true })
                {
                    var a = new Arrival(0xFFFFF, locks, scale, jump);
                    Assert.Equal(a, Arrival.Read(a.Pack()));
                    var b = new byte[InputEvent.Size];
                    new InputEvent(InputKind.Enter, 1, 3 + a.Pack() * 4).Write(b); // as older versions check it
                    Assert.Equal(a.Pack(), InputEvent.Read(b).B >> 2);
                }
        Assert.Equal(new Arrival(12, null, 0, false), Arrival.Read(12));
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

    internal sealed class Two(ScreenRect? b = null) : IDisposable
    {
        public readonly Pair P = new();
        public readonly Computer A = new(), B = new(b ?? new ScreenRect(0, 0, 2000, 1600));
        public readonly AppConfig Ca = new() { ShareInput = true }, Cb = new() { ShareInput = true, PeerSide = Edge.Left };
        public InputLink La = null!, Lb = null!;
        public async Task<Two> Start(bool shared = true)
        {
            await P.Connect();
            Cb.ShareInput = shared;
            (La, Lb) = (new(P.A, A, Ca), new(P.B, B, Cb));
            if (shared) await Until(() => La.Status.StartsWith("Ready") && Lb.Status.StartsWith("Ready"), "links ready");
            return this;
        }
        /// <summary>The ring comes last. Before it, the visit has begun but the pointer may not be there yet.</summary>
        public async Task Cross() { int rings = B.Rings; A.Position = (999, 400); Assert.True(A.Push(La.Source, 1, 0)); await Until(() => Lb.Target.Active && B.Rings > rings, "pointer on B"); }
        public void Dispose() { La.Dispose(); Lb.Dispose(); P.Dispose(); }
    }

    internal static async Task Until(Func<bool> f, string what, int ms = 8000)
    {
        for (var t = Stopwatch.StartNew(); t.ElapsedMilliseconds < ms; await Task.Delay(5)) if (f()) return;
        Assert.Fail(what);
    }

    /// <summary>Whatever gets lost on the way: each click lands where the hand made it, each key comes once and in order, and the mouse comes back.</summary>
    [Theory, InlineData(0), InlineData(30), InlineData(100), InlineData(-1)]
    public async Task NothingIsLostWithTheDatagrams(int percent)
    {
        InputLane.Lose = percent > 0 ? () => Random.Shared.Next(100) < percent : null;
        InputLane.Unknown = percent < 0; // an older version on the other side
        try
        {
            using var t = await new Two(new ScreenRect(0, 0, 3000, 3000)).Start();
            if (percent is 0 or 30) await Until(() => t.La.UsesLane, "fast lane", 40000); // at rest it seldom tries, and chance may take several tries in a row
            await t.Cross();
            t.B.Position = (1500, 1500);
            var clicks = new List<(int, int)>();
            var log = new List<string>();
            var (x, y) = (1500, 1500);
            var random = new Random(percent);
            for (int i = 0; i < 1500; i++)
            {
                int dx = random.Next(-9, 10), dy = random.Next(-9, 10);
                (x, y) = (x + dx, y + dy);
                t.A.Push(t.La.Source, dx, dy);
                if (i % 50 == 20) { t.La.Source.Button(1, true); clicks.Add((x, y)); log.Add("button 1 True"); }
                if (i % 50 == 30) { t.La.Source.Button(1, false); log.Add("button 1 False"); }
                if (i % 50 == 40) for (int k = 0x10; k < 0x14; k++) { t.La.Source.Key(k, true, 0); t.La.Source.Key(k, false, 0); log.AddRange(["key 0 True", "key 0 False"]); }
                if (i % 3 == 0) await Task.Delay(1);
            }
            await Until(() => t.B.Log.Count >= log.Count && t.B.Position == (x, y), "everything on B");
            Assert.Equal(clicks, t.B.Clicks);
            Assert.Equal(log, t.B.Log);
            Assert.Equal(percent is 0 or 30, t.La.UsesLane);
            t.A.Push(t.La.Source, -5000, 0);
            await Until(() => !t.La.Source.Away && !t.Lb.Target.Active, "back on A");
            Assert.InRange(t.A.Position.X, 0, 999);
            InputLane.Lose = null;
            if (percent == 100) await Until(() => t.La.UsesLane, "the fast lane works again");
        }
        finally { (InputLane.Lose, InputLane.Unknown) = (null, false); }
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
        await Until(() => !t.La.Source.Away && !t.A.Hidden, "back on A");
        Assert.Equal(999 - 89, t.A.Position.X); // the 311th pixel arrives on A, and the movement goes on from there
        Assert.InRange(t.A.Position.Y, 99, 101); // the same height, as part of the screen

        // The other way round, with B's mouse. A can't take over while B's pointer is there.
        t.B.Position = (0, 800);
        int rings = t.A.Rings;
        Assert.True(t.B.Push(t.Lb.Source, -5, 0));
        await Until(() => t.La.Target.Active && t.A.Rings > rings, "B's mouse on A");
        t.A.Position = (999, 400);
        Assert.False(t.A.Push(t.La.Source, 5, 0));
    }

    [Fact] public async Task NothingHappensWithoutPermission()
    {
        using var t = await new Two().Start(shared: false);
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
        await Until(() => !t.La.Source.Away && !t.A.Hidden, "mouse back on A");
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
        t.B.OnDesktop = true;

        // Pressed on B once more, it takes B's mouse to A. Not at once: A was only just given back.
        t.Lb.Source.Key(Ctrl, true, 100); t.Lb.Source.Key(Alt, true, 101);
        await Until(() => t.Lb.Source.CanLeave, "B may go");
        int rings = t.A.Rings;
        Assert.True(t.Lb.Source.Key(Backspace, true, 102));
        await Until(() => t.La.Target.Active && t.A.Rings > rings, "B's mouse on A");
        Assert.Equal((500, 400), t.A.Position); // in the middle of the screen
        Assert.True(t.Lb.Source.Away);
        t.Lb.Dispose();
        // Without the other computer it is an ordinary key.
        var alone = new InputSource(new Computer(), () => Edge.Right, () => false, _ => { });
        alone.Key(Ctrl, true, 0); alone.Key(Alt, true, 1);
        Assert.False(alone.Key(Backspace, true, 2));
    }

    [Fact] public async Task SilenceLeavesNoKeyDown()
    {
        using var t = await new Two().Start();
        // A stops answering in the middle of a visit, as when its Wi-Fi drops: B lets go of the keys by itself.
        using (var ch = await t.P.A.OpenInputAsync(default))
        {
            await Until(() => !t.La.Source.CanLeave, "A notices that B closed its connection", 250);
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

    /// <summary>While the mouse rests at home, the computers speak only every two seconds. That doesn't count as silence when it crosses.</summary>
    [Fact] public async Task PatienceStartsWithTheVisit()
    {
        using var t = await new Two().Start();
        using var frozen = new ManualResetEventSlim();
        var early = new List<long>();
        for (int i = 0; i < 3; i++)
        {
            await Until(() => t.La.Status.StartsWith("Ready"), "connected");
            await Task.Delay(1400 + i * 200);
            t.A.Position = (999, 400);
            await Until(() => t.A.Push(t.La.Source, 1, 0), "crossed");
            t.B.Moved = () => frozen.Wait(6000);
            t.A.Push(t.La.Source, 5, 0);
            var clock = Stopwatch.StartNew();
            await Until(() => !t.La.Source.Away, "mouse back on A", 4000);
            if (clock.ElapsedMilliseconds < 1700) early.Add(clock.ElapsedMilliseconds);
            t.B.Moved = null; frozen.Set(); await Task.Delay(50); frozen.Reset();
        }
        Assert.Empty(early);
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
