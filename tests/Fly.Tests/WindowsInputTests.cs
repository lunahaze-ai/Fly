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

    [Fact] public void NoticesADeadPointer()
    {
        var s = new WindowsInput.Stuck();
        for (int i = 0; i < 50; i++) Assert.True(s.Still(1000 + i)); // many movements in a moment: a program may be holding it
        Assert.False(s.Still(1500));
        s.Moved();
        for (int i = 0; i < 9; i++) Assert.True(s.Still(5000 + i * 100));
        Assert.False(s.Still(6000));
    }

    /// <summary>For a moment the hooks are real, but they let everything pass.</summary>
    [Fact] public void HooksComeAndGo()
    {
        using var w = new WindowsInput();
        var s = new InputSource(w, () => Edge.Right, () => false, _ => throw new InvalidOperationException());
        for (int i = 0; i < 3; i++) { w.Listen(s); Assert.True(w.Hooked); w.Listen(null); }
        Assert.NotNull(w.Screens.Bounds.ToString());
    }

    /// <summary>With windows on a desktop that nobody sees.</summary>
    [Fact] public void KnowsFullScreenWindows()
    {
        var d = CreateDesktop("FlyFront" + Guid.NewGuid().ToString("N")[..8], 0, 0, 0, 0x10000000, 0);
        Exception? failed = null;
        var t = new Thread(() =>
        {
            try
            {
                Assert.True(SetThreadDesktop(d));
                var all = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
                InFront Look(System.Windows.Forms.FormBorderStyle style, System.Drawing.Rectangle at, bool zoomed = false)
                {
                    using var f = new System.Windows.Forms.Form { FormBorderStyle = style, StartPosition = System.Windows.Forms.FormStartPosition.Manual, Bounds = at, ShowInTaskbar = false };
                    if (zoomed) f.WindowState = System.Windows.Forms.FormWindowState.Maximized;
                    f.Show();
                    System.Windows.Forms.Application.DoEvents();
                    return WindowsInput.Front(f.Handle, all.Left + 5, all.Top + 50);
                }
                Assert.NotEqual(InFront.Windows, Look(System.Windows.Forms.FormBorderStyle.None, all));
                Assert.Equal(InFront.Windows, Look(System.Windows.Forms.FormBorderStyle.None, all with { Height = all.Height - 40 }));
                Assert.Equal(InFront.Windows, Look(System.Windows.Forms.FormBorderStyle.Sizable, all, true)); // large, but an ordinary window
                Assert.Equal(InFront.Windows, WindowsInput.Front(0, 0, 0));
            }
            catch (Exception e) { failed = e; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start(); t.Join();
        CloseDesktop(d);
        Assert.Null(failed);
        Assert.Equal(InFront.Windows, WindowsInput.Front(GetShellWindow(), 5, 50)); // the desktop itself
    }

    [System.Runtime.InteropServices.DllImport("user32", EntryPoint = "CreateDesktopW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, int flags, uint access, IntPtr attributes);
    [System.Runtime.InteropServices.DllImport("user32")] private static extern bool SetThreadDesktop(IntPtr d);
    [System.Runtime.InteropServices.DllImport("user32")] private static extern bool CloseDesktop(IntPtr d);
    [System.Runtime.InteropServices.DllImport("user32")] private static extern IntPtr GetShellWindow();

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
