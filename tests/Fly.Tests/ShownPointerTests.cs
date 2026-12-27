namespace Fly.Tests;

public class ShownPointerTests
{
    /// <summary>As Windows 11 behaved on a real computer: without a mouse, only switching Mouse Keys on shows the pointer.</summary>
    private sealed class Pc : IPointerSettings
    {
        public int Flags = 62, Changes;
        public bool Shown { get; set; }
        public bool RealMouse { get; set; }
        public bool NumLock { get; set; } = true;
        public bool Wanted { get; set; }
        public int? Keys
        {
            get => Flags;
            set
            {
                bool was = (Flags & 1) != 0, on = (value!.Value & 1) != 0;
                if (was != on) Shown = on || RealMouse;
                (Flags, Changes) = (value.Value, Changes + 1);
            }
        }
        /// <summary>The setting stays, but the pointer goes.</summary>
        public void Unplug() => (RealMouse, Shown) = (false, false);
        /// <summary>Mouse Keys takes the number pad when Num Lock is as this flag says.</summary>
        public bool PadTypes => (Flags & 1) == 0 || (Flags & 0x80) != 0 != NumLock;
    }

    [Fact] public void ShowsThePointerWithoutAMouse()
    {
        var pc = new Pc();
        using (var p = new ShownPointer(pc))
        {
            p.Check();
            Assert.Equal(0, pc.Changes); // only when the pointer is needed
            p.Moves(10_000);
            Assert.True(pc.Shown && pc.PadTypes);
            pc.NumLock = false;
            p.Check();
            Assert.True(pc.Shown && pc.PadTypes);
            int n = pc.Changes;
            for (int i = 0; i < 50; i++) { p.Moves(10_000 + i); p.Check(); }
            Assert.Equal(n, pc.Changes);
        }
        Assert.Equal(62, pc.Flags);
    }

    [Fact] public void ShowsItAgainAfterTheMouseIsUnplugged()
    {
        // As found: a program that is gone had left it on, then the mouse went.
        var pc = new Pc { Flags = unchecked((int)0x90000083) };
        pc.Unplug();
        using var p = new ShownPointer(pc);
        p.Moves(10_000);
        Assert.True(pc.Shown && pc.PadTypes);
        // A mouse comes: everything is as before, and it works a second time.
        (pc.RealMouse, pc.Shown) = (true, true);
        p.Check();
        Assert.Equal(0, pc.Flags & 1);
        Assert.True(pc.Shown);
        pc.Unplug();
        p.Moves(20_000);
        Assert.True(pc.Shown);
    }

    [Fact] public void LeavesTheUsersOwnSettingAlone()
    {
        var pc = new Pc { Flags = 0xBF, Wanted = true };
        pc.Unplug();
        using (var p = new ShownPointer(pc))
        {
            p.Moves(10_000);
            p.Check();
            Assert.True(pc.Shown);
            Assert.Equal(0xBF, pc.Flags);
        }
        Assert.Equal(0xBF, pc.Flags);
        var plain = new Pc { RealMouse = true, Shown = true };
        using (var p = new ShownPointer(plain)) { p.Moves(1); p.Check(); }
        Assert.Equal(0, plain.Changes);
    }

    [Fact] public void DoesNotTryAllTheTime()
    {
        var pc = new Stubborn();
        var p = new ShownPointer(pc);
        for (int i = 0; i < 4000; i++) p.Moves(10_000 + i);
        Assert.Equal(1, pc.Tries);
    }

    private sealed class Stubborn : IPointerSettings
    {
        public int Tries;
        public bool Shown => false;
        public bool RealMouse => false;
        public bool NumLock => true;
        public bool Wanted => false;
        public int? Keys { get => 62; set => Tries++; }
    }

    /// <summary>Only reads.</summary>
    [Fact] public void ReadsTheRealSettings()
    {
        var s = new PointerSettings();
        Assert.NotNull(s.Keys);
        _ = (s.Shown, s.RealMouse, s.NumLock, s.Wanted);
    }
}
