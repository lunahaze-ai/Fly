using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Fly;

internal sealed record Release(Version Version, Uri File, long Size, byte[] Sha256);

/// <summary>
/// Finds a newer release on GitHub, downloads it next to the running exe and swaps the two files.
/// The file must have the checksum, the product name and the version that the release says, and it must be able to start.
/// </summary>
internal sealed class Updater(string exe, Version current, Uri feed, HttpMessageHandler? handler = null) : IDisposable
{
    public static readonly Uri GitHub = new("https://api.github.com/repos/lunahaze-ai/Fly/releases?per_page=20");
    private const long MaxSize = 500L << 20;
    private readonly HttpClient _http = new(handler ?? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(20) }) { Timeout = Timeout.InfiniteTimeSpan };
    private string New => exe + ".new";
    private string Old => exe + ".old";

    /// <summary>The newest release that is newer than this version, or null. Pre-releases count, drafts don't.</summary>
    public async Task<Release?> FindAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var q = new HttpRequestMessage(HttpMethod.Get, feed);
        q.Headers.UserAgent.Add(new ProductInfoHeaderValue("Fly", current.ToString(3))); // GitHub refuses requests without one
        q.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var r = await _http.SendAsync(q, limit.Token);
        r.EnsureSuccessStatusCode();
        using var json = await JsonDocument.ParseAsync(await r.Content.ReadAsStreamAsync(limit.Token), default, limit.Token);
        return json.RootElement.EnumerateArray().Select(Read).Where(x => x is not null && x.Version > current).MaxBy(x => x!.Version);
    }

    private Release? Read(JsonElement r)
    {
        if (r.GetProperty("draft").GetBoolean() || !Version.TryParse(r.GetProperty("tag_name").GetString()?.TrimStart('v'), out var v) || v.Build < 0 || v.Revision >= 0) return null;
        foreach (var a in r.GetProperty("assets").EnumerateArray())
        {
            if (a.GetProperty("name").GetString() != "Fly.exe") continue;
            if (!a.TryGetProperty("digest", out var d) || d.GetString() is not { Length: 71 } digest || !digest.StartsWith("sha256:")) return null;
            if (!Uri.TryCreate(a.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var url)) return null;
            // The file has to come from the place that the list came from.
            if (feed.IsLoopback ? !url.IsLoopback : url is not { Scheme: "https", Host: "github.com" }) return null;
            long size = a.GetProperty("size").GetInt64();
            return size is > 0 and <= MaxSize ? new Release(v, url, size, Convert.FromHexString(digest.AsSpan(7))) : null;
        }
        return null;
    }

    public async Task DownloadAsync(Release r, Action<int> percent, CancellationToken ct)
    {
        if (!await MatchesAsync(r, ct)) // else it is complete from an earlier run
        {
            using var answer = await _http.GetAsync(r.File, HttpCompletionOption.ResponseHeadersRead, ct);
            answer.EnsureSuccessStatusCode();
            await using var from = await answer.Content.ReadAsStreamAsync(ct);
            await using (var to = new FileStream(New, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                var buffer = new byte[1 << 17];
                long done = 0;
                int last = -1;
                using var stalled = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (true)
                {
                    stalled.CancelAfter(TimeSpan.FromMinutes(1));
                    int n = await from.ReadAsync(buffer, stalled.Token);
                    if (n == 0) break;
                    if ((done += n) > r.Size) break;
                    await to.WriteAsync(buffer.AsMemory(0, n), ct);
                    if ((int)(done * 100 / r.Size) is var p && p != last) percent(last = p);
                }
            }
            if (!await MatchesAsync(r, ct)) { File.Delete(New); throw new InvalidDataException("The download doesn't match its checksum."); }
        }
        var info = FileVersionInfo.GetVersionInfo(New);
        // A wrong version would be downloaded again and again.
        if (info.ProductName != "Fly" || new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) != r.Version || !await StartsAsync(ct))
        { File.Delete(New); throw new InvalidDataException("The new version doesn't work on this computer."); }
    }

    private async Task<bool> MatchesAsync(Release r, CancellationToken ct)
    {
        if (!File.Exists(New) || new FileInfo(New).Length != r.Size) return false;
        await using var f = File.OpenRead(New);
        return CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(f, ct), r.Sha256);
    }

    private async Task<bool> StartsAsync(CancellationToken ct)
    {
        using var p = Process.Start(new ProcessStartInfo(New, "--check") { UseShellExecute = false, CreateNoWindow = true })!;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try { await p.WaitForExitAsync(limit.Token); return p.ExitCode == 0; }
        catch (OperationCanceledException) { p.Kill(); await p.WaitForExitAsync(CancellationToken.None); ct.ThrowIfCancellationRequested(); return false; }
    }

    /// <summary>Windows lets a running exe be renamed, but not replaced.</summary>
    public void Swap()
    {
        File.Delete(Old);
        File.Move(exe, Old);
        try { File.Move(New, exe); }
        catch { File.Move(Old, exe); throw; }
    }

    /// <summary>Undoes <see cref="Swap"/>.</summary>
    public void Revert() { File.Move(exe, New, true); File.Move(Old, exe); }

    /// <summary>Removes the version before this one, once it has closed.</summary>
    public void DeleteOld() { try { File.Delete(Old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }

    public void Dispose() => _http.Dispose();
}
