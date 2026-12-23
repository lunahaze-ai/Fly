using System.Text.Json;
using System.Text.Json.Serialization;

namespace FlickFile;

/// <summary>A failure whose message is meant for the user.</summary>
internal class TransferException(string message, bool retry = false) : Exception(message)
{
    public bool Retry { get; } = retry;
}

internal sealed class ProtocolException(string message) : IOException(message);

internal enum BatchKind { Files, Clipboard }

internal sealed record OfferItem(string Path, long Size, long MTime, bool Dir);
internal sealed record Offer(BatchKind Kind, List<OfferItem> Items)
{
    [JsonIgnore] public long TotalBytes => Items.Sum(i => i.Size);
}
/// <summary>Offsets: bytes the receiver already has for each item; -1 means the item is complete.</summary>
internal sealed record OfferReply(string? Refused, long[] Offsets);
internal sealed record BatchResult(string? Error, bool Retry);

[JsonSerializable(typeof(Offer)), JsonSerializable(typeof(OfferReply)), JsonSerializable(typeof(BatchResult))]
internal sealed partial class WireJson : JsonSerializerContext;

/// <summary>Checks for names that arrive from the network.</summary>
internal static class SafePath
{
    private static readonly char[] Bad = System.IO.Path.GetInvalidFileNameChars();
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    public static bool IsSafeName(string s) =>
        s.Length is > 0 and <= 255 && s.IndexOfAny(Bad) < 0 && s[^1] is not ('.' or ' ')
        && !Reserved.Contains(s.Split('.')[0].TrimEnd());

    public static void Validate(Offer offer)
    {
        if (offer.Items is not { Count: > 0 }) throw new TransferException("The transfer was empty.");
        if (!Enum.IsDefined(offer.Kind)) throw new TransferException("Unknown transfer type.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var i in offer.Items)
        {
            if (i?.Path is null || !i.Path.Split('/').All(IsSafeName))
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
    }
}
