using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fly;

/// <summary>A failure whose message is meant for the user.</summary>
internal class TransferException(string message, bool retry = false) : Exception(message)
{
    public bool Retry { get; } = retry;
}

internal sealed class ProtocolException(string message) : IOException(message);

internal enum BatchKind { Files, Clipboard }

/// <param name="Exec">The file may be run as a program. Only Linux says so and only Linux listens; other versions ignore it.</param>
internal sealed record OfferItem(string Path, long Size, long MTime, bool Dir, bool Exec = false);
/// <param name="Age">For a copy that couldn't be sent at once: how old it is, in milliseconds. A newer copy on the other computer stays. Older versions ignore it.</param>
internal sealed record Offer(BatchKind Kind, List<OfferItem> Items, int Age = 0)
{
    [JsonIgnore] public long TotalBytes => Items.Sum(i => i.Size);
}
/// <summary>Offsets: bytes the receiver already has for each item; -1 means the item is complete.</summary>
internal sealed record OfferReply(string? Refused, long[] Offsets);
internal sealed record BatchResult(string? Error, bool Retry);

/// <summary>Comes before the bytes of copied text, HTML and a picture, in this order. The numbers are their lengths.</summary>
/// <param name="Age">See <see cref="Offer"/>.</param>
internal sealed record ContentHead(int Text, int Html, int Png, bool Secret, bool Unix, int Age = 0);

[JsonSerializable(typeof(ContentHead)), JsonSerializable(typeof(Offer)), JsonSerializable(typeof(OfferReply)), JsonSerializable(typeof(BatchResult))]
internal sealed partial class WireJson : JsonSerializerContext;

/// <summary>
/// Checks names that arrive from the network and turns them into names that this system can store.
/// Linux allows names that Windows doesn't, such as "12:30.txt", or "A" next to "a". Those are changed, not refused.
/// Names that try to leave the receive folder are always refused.
/// </summary>
internal static class SafePath
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>The path under which each item is stored here, in the order of the items and with "/" between the parts.</summary>
    public static string[] Localize(Offer offer, bool? windows = null)
    {
        bool win = windows ?? OperatingSystem.IsWindows();
        if (offer.Items is not { Count: > 0 }) throw new TransferException("The transfer was empty.");
        if (!Enum.IsDefined(offer.Kind)) throw new TransferException("Unknown transfer type.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var i in offer.Items)
        {
            if (i?.Path is null || !i.Path.Split('/').All(n => n.Length is > 0 and <= 255 && n is not ("." or "..") && !n.Contains('\0')))
                throw new TransferException($"Unsafe file name refused: {i?.Path}");
            if (i.Size < 0 || (i.Dir && i.Size != 0) || i.MTime < 0 || i.MTime > DateTime.MaxValue.Ticks)
                throw new TransferException("Invalid file details refused.");
            total = checked(total + i.Size);
            if (!seen.Add(i.Path)) throw new TransferException($"Duplicate name refused: {i.Path}");
            if (!i.Dir) files.Add(i.Path);
        }
        foreach (var p in seen)
            for (int s = p.LastIndexOf('/'); s > 0; s = p.LastIndexOf('/', s - 1))
                if (files.Contains(p[..s])) throw new TransferException($"Conflicting name refused: {p}");

        var local = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = new HashSet<string>(win ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        return [.. offer.Items.Select(i => Map(i.Path, i.Dir))];

        string Map(string path, bool dir)
        {
            if (local.TryGetValue(path, out var known)) return known;
            int cut = path.LastIndexOf('/');
            var parent = cut < 0 ? "" : Map(path[..cut], true) + "/";
            var name = SendBatch.UniqueName(Clean(path[(cut + 1)..], win), dir, n => used.Contains(parent + n));
            used.Add(parent + name);
            return local[path] = parent + name;
        }
    }

    internal static string Clean(string name, bool windows)
    {
        var c = name.ToCharArray();
        for (int i = 0; i < c.Length; i++)
            if (char.IsControl(c[i]) || windows && "<>:\"/\\|?*".Contains(c[i])) c[i] = '_';
        name = new string(c);
        if (windows)
        {
            if (name[^1] is '.' or ' ') name = name[..^1] + '_';
            if (Reserved.Contains(name.Split('.')[0].TrimEnd())) name = '_' + name;
        }
        // Windows counts characters, Linux counts bytes. Room is left for a number, as in "name (1).txt".
        else if (System.Text.Encoding.UTF8.GetByteCount(name) > 255)
        {
            var ext = Path.GetExtension(name) is { Length: < 20 } e ? e : "";
            var stem = name[..^ext.Length];
            while (System.Text.Encoding.UTF8.GetByteCount(stem + ext) > 240) stem = stem[..^(char.IsLowSurrogate(stem[^1]) ? 2 : 1)];
            name = stem + ext;
        }
        return name;
    }
}
