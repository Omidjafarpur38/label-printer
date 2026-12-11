using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using LabelPrinter.Agent.Core.Contracts;
using LabelPrinter.Agent.Core.Spooling;

namespace LabelPrinter.Agent.Core.Printing;

/// <summary>Operator-chosen rendering options. Defaults are neutral; density/speed are emitted only when set and
/// are subject to what the printer supports (not detected here).</summary>
public sealed record RenderOptions(int Rotation = 0, double MarginMm = 0, int Threshold = 128, int? Density = null, int? Speed = null, double GapMm = 2);

public sealed class RenderException(string code) : Exception(code) { public string Code { get; } = code; }

public sealed record GrayImage(int Width, int Height, byte[] Pixels);

/// <summary>1-bit raster, MSB first, bit 1 = black, rows padded to whole bytes with white (0).</summary>
public sealed record Bitmap1(int Width, int Height, byte[] Data)
{
    public int RowBytes => (Width + 7) / 8;
}

/// <summary>Managed PNG reader (no dependency): non-interlaced, bit depth 1-16, colour types 0/2/3/4/6. Alpha is composited on white.</summary>
public static class PngDecoder
{
    public const int MaxPixels = 36_000_000;

    public static GrayImage Decode(ReadOnlySpan<byte> png)
    {
        try { return DecodeCore(png); }
        catch (RenderException) { throw; }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException or EndOfStreamException or OverflowException)
        { throw new RenderException("IMAGE_DECODE_FAILED"); }
    }

    private static GrayImage DecodeCore(ReadOnlySpan<byte> d)
    {
        if (!d.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) throw new RenderException("IMAGE_DECODE_FAILED");
        int w = 0, h = 0, depth = 0, ct = 0;
        byte[]? plte = null;
        var idat = new MemoryStream();
        var pos = 8;
        var sawEnd = false;
        while (pos + 12 <= d.Length)
        {
            var len = BinaryPrimitives.ReadUInt32BigEndian(d[pos..]);
            if (len > int.MaxValue || pos + 12L + len > d.Length) throw new RenderException("IMAGE_DECODE_FAILED");
            var type = Encoding.ASCII.GetString(d.Slice(pos + 4, 4));
            var body = d.Slice(pos + 8, (int)len);
            switch (type)
            {
                case "IHDR":
                    if (body.Length != 13) throw new RenderException("IMAGE_DECODE_FAILED");
                    w = (int)BinaryPrimitives.ReadUInt32BigEndian(body); h = (int)BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
                    depth = body[8]; ct = body[9];
                    if (body[12] != 0) throw new RenderException("IMAGE_INTERLACED_UNSUPPORTED");
                    break;
                case "PLTE": plte = body.ToArray(); break;
                case "IDAT": idat.Write(body); break;
            }
            pos += 12 + (int)len;
            if (type == "IEND") { sawEnd = true; break; }
        }
        if (!sawEnd) throw new RenderException("IMAGE_DECODE_FAILED");
        if (w <= 0 || h <= 0 || (long)w * h > MaxPixels) throw new RenderException("IMAGE_TOO_LARGE_OR_INVALID");
        var channels = ct switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw new RenderException("IMAGE_DECODE_FAILED") };
        if (depth is not (1 or 2 or 4 or 8 or 16) || (ct == 3 && (plte is null || depth == 16))) throw new RenderException("IMAGE_DECODE_FAILED");
        var bpp = Math.Max(1, channels * depth / 8);
        var rowLen = (int)(((long)w * channels * depth + 7) / 8);
        var expected = (long)(rowLen + 1) * h;
        if (expected > 200_000_000) throw new RenderException("IMAGE_TOO_LARGE_OR_INVALID");

        var raw = new byte[expected];
        idat.Position = 0;
        using (var z = new ZLibStream(idat, CompressionMode.Decompress)) z.ReadExactly(raw); // bounded: reads at most `expected`

        var prev = new byte[rowLen];
        var cur = new byte[rowLen];
        var gray = new byte[(long)w * h];
        for (var y = 0; y < h; y++)
        {
            var f = raw[(long)y * (rowLen + 1)];
            Array.Copy(raw, (long)y * (rowLen + 1) + 1, cur, 0, rowLen);
            for (var i = 0; i < rowLen; i++)
            {
                int a = i >= bpp ? cur[i - bpp] : 0, b = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                cur[i] = (byte)(cur[i] + f switch
                {
                    0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, 4 => Paeth(a, b, c),
                    _ => throw new RenderException("IMAGE_DECODE_FAILED"),
                });
            }
            for (var x = 0; x < w; x++) gray[(long)y * w + x] = Pixel(cur, x, ct, depth, plte);
            (prev, cur) = (cur, prev);
        }
        return new GrayImage(w, h, gray);
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c; var pa = Math.Abs(p - a); var pb = Math.Abs(p - b); var pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static int Sample(byte[] row, int index, int depth)
    {
        switch (depth)
        {
            case 16: return row[index * 2]; // high byte
            case 8: return row[index];
            default:
                var bit = index * depth; var v = (row[bit / 8] >> (8 - depth - bit % 8)) & ((1 << depth) - 1);
                return v;
        }
    }

    private static byte Pixel(byte[] row, int x, int ct, int depth, byte[]? plte)
    {
        int Scale(int v) => depth >= 8 ? v : v * 255 / ((1 << depth) - 1);
        int r, g, b, alpha = 255;
        switch (ct)
        {
            case 0: r = g = b = Scale(Sample(row, x, depth)); break;
            case 2: r = Sample(row, x * 3, depth); g = Sample(row, x * 3 + 1, depth); b = Sample(row, x * 3 + 2, depth); break;
            case 3:
                var idx = Sample(row, x, depth);
                if (idx * 3 + 2 >= plte!.Length) throw new RenderException("IMAGE_DECODE_FAILED");
                r = plte[idx * 3]; g = plte[idx * 3 + 1]; b = plte[idx * 3 + 2]; break;
            case 4: r = g = b = Sample(row, x * 2, depth); alpha = Sample(row, x * 2 + 1, depth); break;
            default: r = Sample(row, x * 4, depth); g = Sample(row, x * 4 + 1, depth); b = Sample(row, x * 4 + 2, depth); alpha = Sample(row, x * 4 + 3, depth); break;
        }
        var lum = (r * 299 + g * 587 + b * 114) / 1000;
        return (byte)((lum * alpha + 255 * (255 - alpha)) / 255);
    }
}

public static class LabelRaster
{
    /// <summary>
    /// Fits the image onto a white canvas of exactly Pixels(media, dpi) dots. Order: rotate, inset by margin, then
    /// scale to fit while keeping the aspect ratio. Larger sources are area-averaged down; smaller ones are enlarged only by a
    /// whole factor with nearest-neighbour (hard pixel edges, nothing invented). The result is centred and thresholded.
    /// </summary>
    public static Bitmap1 Render(GrayImage src, RenderOptions o, double mediaWidthMm, double mediaHeightMm, int dpi)
    {
        if (o.Rotation is not (0 or 90 or 180 or 270) || o.MarginMm < 0 || o.Threshold is < 1 or > 254) throw new RenderException("RENDER_OPTIONS_INVALID");
        int W, H, m;
        try { W = MediaMath.Pixels(mediaWidthMm, dpi); H = MediaMath.Pixels(mediaHeightMm, dpi); m = o.MarginMm == 0 ? 0 : MediaMath.Pixels(o.MarginMm, dpi); }
        catch (ArgumentOutOfRangeException) { throw new RenderException("RENDER_OPTIONS_INVALID"); }
        if ((long)W * H > 100_000_000 || 2 * m >= W || 2 * m >= H) throw new RenderException("RENDER_OPTIONS_INVALID");

        var img = Rotate(src, o.Rotation);
        int cw = W - 2 * m, ch = H - 2 * m;
        var f = Math.Min((double)cw / img.Width, (double)ch / img.Height);
        GrayImage scaled;
        if (f < 1) scaled = Downscale(img, Math.Max(1, (int)Math.Round(img.Width * f)), Math.Max(1, (int)Math.Round(img.Height * f)));
        else { var k = (int)Math.Floor(f); scaled = k == 1 ? img : Upscale(img, k); }
        scaled = scaled with { }; // no-op, keeps intent explicit
        var ox = m + (cw - scaled.Width) / 2; var oy = m + (ch - scaled.Height) / 2;

        var rowBytes = (W + 7) / 8;
        var data = new byte[rowBytes * H];
        for (var y = 0; y < scaled.Height; y++)
            for (var x = 0; x < scaled.Width; x++)
                if (scaled.Pixels[y * scaled.Width + x] < o.Threshold)
                {
                    var px = ox + x; var py = oy + y;
                    data[py * rowBytes + px / 8] |= (byte)(0x80 >> (px % 8));
                }
        return new Bitmap1(W, H, data);
    }

    private static GrayImage Rotate(GrayImage s, int deg)
    {
        if (deg == 0) return s;
        var (w, h) = (s.Width, s.Height);
        var swap = deg != 180;
        var o = new GrayImage(swap ? h : w, swap ? w : h, new byte[w * h]);
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var (nx, ny) = deg switch { 90 => (h - 1 - y, x), 180 => (w - 1 - x, h - 1 - y), _ => (y, w - 1 - x) };
                o.Pixels[ny * o.Width + nx] = s.Pixels[y * w + x];
            }
        return o;
    }

    private static GrayImage Upscale(GrayImage s, int k)
    {
        var o = new GrayImage(s.Width * k, s.Height * k, new byte[s.Width * k * s.Height * k]);
        for (var y = 0; y < o.Height; y++)
            for (var x = 0; x < o.Width; x++) o.Pixels[y * o.Width + x] = s.Pixels[y / k * s.Width + x / k];
        return o;
    }

    private static GrayImage Downscale(GrayImage s, int nw, int nh)
    {
        var o = new GrayImage(nw, nh, new byte[nw * nh]);
        for (var y = 0; y < nh; y++)
        {
            int y0 = (int)((long)y * s.Height / nh), y1 = Math.Max(y0 + 1, (int)((long)(y + 1) * s.Height / nh));
            for (var x = 0; x < nw; x++)
            {
                int x0 = (int)((long)x * s.Width / nw), x1 = Math.Max(x0 + 1, (int)((long)(x + 1) * s.Width / nw));
                long sum = 0;
                for (var yy = y0; yy < y1; yy++) for (var xx = x0; xx < x1; xx++) sum += s.Pixels[yy * s.Width + xx];
                o.Pixels[y * nw + x] = (byte)(sum / ((long)(y1 - y0) * (x1 - x0)));
            }
        }
        return o;
    }
}

/// <summary>
/// Printer-language encoders. Bit polarity is a property of each language and is NOT yet confirmed on hardware:
/// ZPL ^GF prints 1-bits; TSPL BITMAP mode 0 is encoded here with 0 = black (taken from a third-party sample, not from TSC's manual).
/// </summary>
public static class RasterEncoders
{
    public static byte[] Zpl(Bitmap1 b, int copies, RenderOptions o)
    {
        var total = b.Data.Length;
        var sb = new StringBuilder(total * 2 + 128);
        sb.Append("^XA^PW").Append(b.Width).Append("^LL").Append(b.Height).Append("^LH0,0");
        if (o.Speed is { } s) sb.Append("^PR").Append(s);
        if (o.Density is { } d) sb.Append("^MD").Append(d);
        sb.Append("^FO0,0^GFA,").Append(total).Append(',').Append(total).Append(',').Append(b.RowBytes).Append(',');
        sb.Append(Convert.ToHexString(b.Data));
        sb.Append("^FS^PQ").Append(copies).Append("^XZ");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    public static byte[] Tspl(Bitmap1 b, int copies, double widthMm, double heightMm, RenderOptions o)
    {
        var inv = b.Data.Select(x => (byte)~x).ToArray(); // padding bits become 1 = white, consistent with 0 = black
        var inv_ci = System.Globalization.CultureInfo.InvariantCulture;
        var head = $"SIZE {widthMm.ToString("0.##", inv_ci)} mm,{heightMm.ToString("0.##", inv_ci)} mm\r\nGAP {o.GapMm.ToString("0.##", inv_ci)} mm,0 mm\r\nDIRECTION 0\r\n"
            + (o.Density is { } d ? $"DENSITY {d}\r\n" : "") + (o.Speed is { } s ? $"SPEED {s}\r\n" : "")
            + $"CLS\r\nBITMAP 0,0,{b.RowBytes},{b.Height},0,";
        var tail = $"\r\nPRINT {copies},1\r\n";
        return [.. Encoding.ASCII.GetBytes(head), .. inv, .. Encoding.ASCII.GetBytes(tail)];
    }
}

/// <summary>
/// Raster path for Raw printers: PNG in, TSPL/ZPL out, handed to the existing Raw spooler. The original bytes stay in the journal;
/// only the converted copy reaches the spooler. Anything that fails before the spooler is called is "rejected, nothing written".
/// JPEG, PDF and HTML are not supported by this adapter.
/// </summary>
/// <paramref name="mediaOf"/>, when given, supplies each job's own label size and gap (its Flow Studio design) in place of the saved size.
public sealed class RasterAdapter(ISpooler raw, int dpi, double widthMm, double heightMm, RenderOptions options, Func<Guid, int>? copiesOf = null,
    Func<Guid, MediaSpec?>? mediaOf = null) : IRichAdapter
{
    public bool Supports(PayloadKind kind) => kind == PayloadKind.Png;

    public SpoolResult Submit(SpoolRequest request, PayloadKind kind)
    {
        byte[] converted;
        try
        {
            var media = mediaOf?.Invoke(request.JobId);
            double w = media?.WidthMm ?? widthMm, h = media?.HeightMm ?? heightMm;
            var o = media is null ? options : options with { GapMm = Math.Max(0, media.GapMm) };
            var bmp = LabelRaster.Render(PngDecoder.Decode(request.Payload.Span), o, w, h, dpi);
            var copies = Math.Clamp(copiesOf?.Invoke(request.JobId) ?? 1, 1, ContractInfo.MaxCopies); // SpoolRequest deliberately has no copy count
            converted = request.Language == PrinterLanguage.Zpl ? RasterEncoders.Zpl(bmp, copies, o) : RasterEncoders.Tspl(bmp, copies, w, h, o);
        }
        catch (RenderException ex) { return new SpoolResult(SpoolOutcome.RejectedNothingWritten, ErrorCode: ex.Code); }
        return raw.Submit(request with { Payload = converted });
    }
}
