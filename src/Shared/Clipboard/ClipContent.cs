using System.Text;

namespace Fly;

/// <summary>Copied text, HTML or a picture. Kept in memory only, never on disk.</summary>
/// <param name="Secret">A password manager marked it: clipboard histories must not keep it, and it goes away when the original does.</param>
/// <param name="Unix">Lines end with \n alone, because it was copied on Linux.</param>
internal sealed record ClipContent(string? Text, string? Html, byte[]? Png, bool Secret = false, bool Unix = false)
{
    /// <summary>What one X11 message can carry, so that Linux can offer it in one piece.</summary>
    public const int Limit = 15 << 20;
    private const long MaxPixels = 100_000_000;

    public bool Empty => string.IsNullOrEmpty(Text) && string.IsNullOrEmpty(Html) && Png is null;
    public string? WindowsText => Unix ? Text?.Replace("\r\n", "\n").Replace("\n", "\r\n") : Text;
    public string? UnixText => Text?.Replace("\r\n", "\n");

    /// <summary>Whether it is the same copy, even if another program changed the line ends or dropped the HTML.</summary>
    public bool SameAs(ClipContent o) =>
        Text is not null || o.Text is not null ? UnixText == o.UnixText
        : Png is not null || o.Png is not null ? Png.AsSpan().SequenceEqual(o.Png)
        : Html == o.Html;

    public (ContentHead Head, byte[] Body) Pack()
    {
        byte[] text = Encoding.UTF8.GetBytes(Text ?? ""), html = Encoding.UTF8.GetBytes(Html ?? ""), png = Png ?? [];
        return (new ContentHead(text.Length, html.Length, png.Length, Secret, Unix), [.. text, .. html, .. png]);
    }

    public static ClipContent Unpack(ContentHead h, ReadOnlySpan<byte> body)
    {
        if (h.Text < 0 || h.Html < 0 || h.Png < 0 || (long)h.Text + h.Html + h.Png is var all && (all is 0 or > Limit || all != body.Length))
            throw new ProtocolException("Bad clipboard content.");
        string? Part(ReadOnlySpan<byte> b) => b.Length == 0 ? null : Encoding.UTF8.GetString(b);
        var png = h.Png == 0 ? null : body[(h.Text + h.Html)..].ToArray();
        if (png is not null && !IsPng(png)) throw new ProtocolException("Bad picture.");
        return new(Part(body[..h.Text]), Part(body.Slice(h.Text, h.Html)), png, h.Secret, h.Unix);
    }

    /// <summary>Looks at the size too: a small file can claim a picture that would fill the memory.</summary>
    public static bool IsPng(ReadOnlySpan<byte> b)
    {
        if (b.Length < 33 || !b.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return false;
        long w = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(b[16..]), h = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(b[20..]);
        return w > 0 && h > 0 && w <= 65535 && h <= 65535 && w * h <= MaxPixels;
    }
}
