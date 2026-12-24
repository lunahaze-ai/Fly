using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text;
using System.Text.RegularExpressions;

namespace Fly;

/// <summary>"HTML Format": the page as UTF-8, after a header that says at which bytes the page and the copied part begin and end.</summary>
internal static partial class HtmlFormat
{
    private const string Start = "<!--StartFragment-->", End = "<!--EndFragment-->";

    public static string? Parse(byte[] data)
    {
        var ascii = Encoding.Latin1.GetString(data); // one character per byte, so that the positions fit
        int At(string name) => Regex.Match(ascii[..Math.Min(ascii.Length, 1000)], $@"^{name}:(-?\d{{1,10}})\s*$", RegexOptions.Multiline) is { Success: true } m && int.TryParse(m.Groups[1].Value, out int n) ? n : -1;
        string? Cut(int from, int to) => from > 0 && to > from && to <= data.Length ? Encoding.UTF8.GetString(data, from, to - from) : null;
        // The whole page has the styles too, but it is of use only when it says which part was copied.
        return Cut(At("StartHTML"), At("EndHTML")) is { } page && page.Contains(Start) && page.Contains(End) ? page : Cut(At("StartFragment"), At("EndFragment"));
    }

    public static byte[] Make(string html)
    {
        int s = html.IndexOf(Start, StringComparison.Ordinal), e = s < 0 ? -1 : html.IndexOf(End, s, StringComparison.Ordinal);
        if (e < 0)
        {
            html = html.Replace(Start, "").Replace(End, "");
            if (Body().Match(html) is { Success: true } b)
            {
                int from = b.Index + b.Length, to = html.LastIndexOf("</body", StringComparison.OrdinalIgnoreCase);
                if (to < from) to = html.Length;
                html = html[..from] + Start + html[from..to] + End + html[to..];
            }
            else html = $"<html><body>{Start}{html}{End}</body></html>";
            s = html.IndexOf(Start, StringComparison.Ordinal);
            e = html.IndexOf(End, s, StringComparison.Ordinal);
        }
        static string Head(int a, int b, int c, int d) => $"Version:0.9\r\nStartHTML:{a:D10}\r\nEndHTML:{b:D10}\r\nStartFragment:{c:D10}\r\nEndFragment:{d:D10}\r\n";
        int head = Head(0, 0, 0, 0).Length;
        int Bytes(int chars) => head + Encoding.UTF8.GetByteCount(html.AsSpan(0, chars));
        return Encoding.UTF8.GetBytes(Head(head, Bytes(html.Length), Bytes(s + Start.Length), Bytes(e)) + html + "\0");
    }

    [GeneratedRegex("<body[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex Body();
}

/// <summary>Pictures travel as PNG. Windows programs mostly read and write a DIB, which is a BMP file without its first 14 bytes.</summary>
internal static class Pictures
{
    private const int FileHead = 14;

    public static byte[]? DibToPng(byte[] dib)
    {
        if (dib.Length < 40) return null;
        int size = BitConverter.ToInt32(dib, 0), bits = BitConverter.ToInt16(dib, 14), compression = BitConverter.ToInt32(dib, 16), colours = BitConverter.ToInt32(dib, 32);
        int masks = size != 40 ? 0 : compression == 3 ? 12 : compression == 6 ? 16 : 0;
        long pixels = FileHead + (long)size + masks + 4L * (colours != 0 ? colours : bits <= 8 ? 1 << bits : 0);
        if (size < 40 || colours < 0 || pixels >= FileHead + dib.Length) return null;
        var bmp = new byte[FileHead + dib.Length];
        (bmp[0], bmp[1]) = ((byte)'B', (byte)'M');
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), (int)pixels);
        dib.CopyTo(bmp, FileHead);
        try
        {
            using var image = new Bitmap(new MemoryStream(bmp));
            var png = new MemoryStream();
            image.Save(png, ImageFormat.Png);
            return png.ToArray();
        }
        catch (Exception e) when (e is ArgumentException or System.Runtime.InteropServices.ExternalException) { return null; }
    }

    /// <summary>On white, because a DIB has no transparency that programs agree on.</summary>
    public static byte[]? PngToDib(byte[] png)
    {
        try
        {
            using var image = new Bitmap(new MemoryStream(png));
            using var flat = new Bitmap(image.Width, image.Height, PixelFormat.Format24bppRgb);
            flat.SetResolution(image.HorizontalResolution, image.VerticalResolution);
            using (var g = Graphics.FromImage(flat))
            {
                g.Clear(Color.White);
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(image, new Rectangle(0, 0, image.Width, image.Height), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
            }
            var bmp = new MemoryStream();
            flat.Save(bmp, ImageFormat.Bmp);
            return bmp.ToArray()[FileHead..];
        }
        catch (Exception e) when (e is ArgumentException or System.Runtime.InteropServices.ExternalException) { return null; }
    }
}
