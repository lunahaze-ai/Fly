using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace Fly.Tests;

public sealed class UpdateTests : IDisposable
{
    private sealed class Web(Func<Uri, byte[]?> answer) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage q, CancellationToken ct)
        {
            Asked.Add(q.RequestUri!.ToString());
            return Task.FromResult(answer(q.RequestUri) is { } b ? new HttpResponseMessage { Content = new ByteArrayContent(b) } : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "FlyTests", Guid.NewGuid().ToString("N"))).FullName;
    private string Exe => Path.Combine(_dir, "Fly.exe");
    public void Dispose() => Directory.Delete(_dir, true);

    private static string Entry(string tag, byte[]? file = null, bool draft = false, string name = Platform.Asset, string url = "https://github.com/x/Fly.exe", string? digest = null) =>
        $$"""{"tag_name":"{{tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":true,"assets":[{"name":"{{name}}","size":{{(file ?? [1]).Length}},"digest":{{digest ?? $"\"sha256:{Convert.ToHexStringLower(SHA256.HashData(file ?? [1]))}\""}},"browser_download_url":"{{url}}"}]}""";

    private Updater Make(string[] entries, out Web web, byte[]? file = null)
    {
        web = new Web(u => u.Host == "api.github.com" ? System.Text.Encoding.UTF8.GetBytes("[" + string.Join(",", entries) + "]") : file);
        return new Updater(Exe, new(0, 3, 0), Updater.GitHub, web);
    }

    [Fact]
    public async Task FindsTheNewestUsableRelease()
    {
        using var u = Make([Entry("v0.2.0"), Entry("v0.10.0"), Entry("v0.9.0"), Entry("v9.0.0", draft: true), Entry("v8.0.0", name: "Other.exe"),
            Entry("v7.0.0", url: "https://evil.example/Fly.exe"), Entry("v6.0.0", url: "http://github.com/Fly.exe"), Entry("v5.0.0", digest: "null"), Entry("nonsense"), Entry("v4.0")], out _);
        Assert.Equal(new Version(0, 10, 0), (await u.FindAsync(default))!.Version);
        using var none = Make([Entry("v0.3.0"), Entry("v0.2.0")], out _);
        Assert.Null(await none.FindAsync(default));
    }

    [Fact]
    public async Task RefusesDamagedAndForeignFiles()
    {
        File.WriteAllText(Exe, "running version");
        byte[] good = RandomNumberGenerator.GetBytes(300_000), bad = [.. good];
        bad[1000] ^= 1;
        foreach (var sent in new[] { bad, good[..^1], [.. good, 0] })
        {
            using var u = Make([Entry("v0.4.0", good)], out _, sent);
            await Assert.ThrowsAsync<InvalidDataException>(async () => await u.DownloadAsync((await u.FindAsync(default))!, _ => { }, default));
            Assert.Equal([Exe], Directory.GetFiles(_dir));
        }
        // The checksum is right, but it isn't Fly.
        using var other = Make([Entry("v0.4.0", good)], out _, good);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await other.DownloadAsync((await other.FindAsync(default))!, _ => { }, default));
        Assert.Equal([Exe], Directory.GetFiles(_dir));
        Assert.Equal("running version", File.ReadAllText(Exe));
    }

    [Fact]
    public void SwapsAndUndoes()
    {
        using var u = Make([], out _);
        File.WriteAllText(Exe, "a");
        Assert.Throws<FileNotFoundException>(u.Swap);
        Assert.Equal("a", File.ReadAllText(Exe)); // still there after a failed swap
        File.WriteAllText(Exe + ".new", "b");
        u.Swap(); Assert.Equal("b", File.ReadAllText(Exe));
        u.Revert(); Assert.Equal("a", File.ReadAllText(Exe));
        u.Swap(); u.DeleteOld();
        Assert.Equal([Exe], Directory.GetFiles(_dir));
        Assert.Equal("b", File.ReadAllText(Exe));
    }

    [Fact]
    public void CopiedFilesSurviveARestartOnce()
    {
        var s = new Store(Path.Combine(_dir, "cfg"));
        Assert.Null(s.TakeHeld());
        s.SaveHeld([@"C:\a", @"C:\b"]);
        Assert.Equal([@"C:\a", @"C:\b"], s.TakeHeld()!);
        Assert.Null(s.TakeHeld());
    }

    [Fact]
    public async Task InstallsOnlyWhenNothingIsGoingOn()
    {
        var model = new MainViewModel(new AppConfig { AutoUpdate = false }, new FakeHost(), "A");
        SynchronizationContext.SetSynchronizationContext(null);
        using var u = Make([Entry("v0.4.0")], out var web);
        int restarts = 0;
        using var a = new AppUpdate(u, model, () => true, () => false, _ => restarts++, true);
        await Task.Delay(2100);
        a.Tick(); await Task.Delay(100);
        Assert.Empty(web.Asked); // off means no contact with GitHub
        a.Press(); for (int i = 0; i < 50 && model.UpdateButton != "Install"; i++) await Task.Delay(20);
        Assert.Equal(("0.4.0 is available", "Install"), (model.UpdateText, model.UpdateButton));
        a.Press(); for (int i = 0; i < 50 && model.UpdateButton != "Try again"; i++) await Task.Delay(20); // there is no file to download
        Assert.Equal("Couldn't download the update", model.UpdateText);
        Assert.Equal(0, restarts);
    }
}
