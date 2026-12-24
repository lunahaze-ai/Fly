namespace Fly.Tests;

/// <summary>Only what leaves the real pointer and keyboard alone.</summary>
public class WindowsInputTests
{
    [Fact] public void ExactPixels()
    {
        foreach (var b in new ScreenRect[] { new(0, 0, 1920, 1080), new(-1920, -200, 3840, 2160), new(0, 0, 1366, 768) })
            for (int x = b.Left; x < b.Right; x += 7)
                for (int y = b.Top; y < b.Bottom; y += 97)
                {
                    var (nx, ny) = WindowsInput.Absolute(x, y, b);
                    Assert.Equal((x, y), ((int)((long)nx * (b.Right - b.Left) >> 16) + b.Left, (int)((long)ny * (b.Bottom - b.Top) >> 16) + b.Top)); // as Windows does it
                }
    }

    /// <summary>For a moment the hooks are real, but they let everything pass.</summary>
    [Fact] public void HooksComeAndGo()
    {
        using var w = new WindowsInput();
        var s = new InputSource(w, () => Edge.Right, () => false, _ => throw new InvalidOperationException());
        for (int i = 0; i < 3; i++) { w.Listen(s); Assert.True(w.Hooked); w.Listen(null); }
        Assert.NotNull(w.Screens.Bounds.ToString());
    }

    /// <summary>Asks Windows only.</summary>
    [Fact] public void KnowsWhatItCanSee()
    {
        using var w = new WindowsInput();
        Assert.True(w.OnDesktop);
        Assert.Equal(0x2000, WindowsInput.Level(-1)! & 0xF000);
        using var system = System.Diagnostics.Process.GetProcessesByName("winlogon")[0]; // runs as SYSTEM
        Assert.False(WindowsInput.SeesKeysOf(system.Id));
        Assert.True(WindowsInput.SeesKeysOf(System.Diagnostics.Process.GetProcessesByName("explorer")[0].Id));
        Assert.False(w.IsDown(0x87 << 16)); // F24
    }
}
