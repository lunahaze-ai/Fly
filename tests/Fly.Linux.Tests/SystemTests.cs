using System.Diagnostics;
using System.Security.Cryptography;

namespace Fly.Tests;

public sealed class SystemTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyTests", Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void KeysAreForThisUserOnly()
    {
        var s = new FileKeyStore(Path.Combine(_dir, "keys"));
        var id = Guid.NewGuid();
        Assert.Null(s.Load(id));
        s.Delete(id);
        var key = RandomNumberGenerator.GetBytes(32);
        s.Save(id, RandomNumberGenerator.GetBytes(32));
        s.Save(id, key);
        Assert.Equal(key, s.Load(id));
        var file = Directory.GetFiles(Path.Combine(_dir, "keys")).Single();
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(file)!));
        s.Delete(id);
        Assert.Null(s.Load(id));
    }

    [Fact]
    public async Task LinksPipesAndProgramsInAFolder()
    {
        using var p = await new Pair().Connect();
        var script = p.File("f/run.sh", 20);
        File.SetUnixFileMode(script, File.GetUnixFileMode(script) | UnixFileMode.UserExecute);
        var outside = p.File("outside.txt", 3000);
        var f = Path.Combine(p.Source, "f");
        File.CreateSymbolicLink(Path.Combine(f, "link.txt"), outside);
        File.CreateSymbolicLink(Path.Combine(f, "broken"), "/nowhere");
        Directory.CreateSymbolicLink(Path.Combine(f, "loop"), f);
        Process.Start("mkfifo", Path.Combine(f, "pipe")).WaitForExit();
        p.File("f/a:b?.txt", 5); p.File("f/Same", 1); p.File("f/same", 2);
        await p.Send(f).WaitAsync(TimeSpan.FromSeconds(10));
        var got = Path.Combine(p.Inbox, "f");
        Assert.Equal(["Same", "a:b?.txt", "link.txt", "run.sh", "same"], Directory.GetFileSystemEntries(got).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(File.ReadAllBytes(outside), File.ReadAllBytes(Path.Combine(got, "link.txt")));
        Assert.Null(new FileInfo(Path.Combine(got, "link.txt")).LinkTarget);
        Assert.True((File.GetUnixFileMode(Path.Combine(got, "run.sh")) & UnixFileMode.UserExecute) != 0);
        Assert.True((File.GetUnixFileMode(Path.Combine(got, "same")) & UnixFileMode.UserExecute) == 0);
    }

    [Fact]
    public void FirewallCommandAllowsPrivateNetworksOnly()
    {
        var c = Desktop.FirewallCommand(52526, 52525);
        Assert.Equal(6, c.Split(" && ").Length);
        Assert.Contains("ufw allow proto tcp from 192.168.0.0/16 to any port 52526", c);
        Assert.DoesNotContain("any to", c);
    }
}
