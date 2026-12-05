using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using LabelPrinter.Agent.Core.Contracts;
using LabelPrinter.Agent.Core.Printing;
using LabelPrinter.Agent.Core.Spooling;
using LabelPrinter.Agent.Core.Tests.Fakes;
using LabelPrinter.Agent.Core.Tests.Harness;

namespace LabelPrinter.Agent.Core.Tests;

public sealed class RasterTests
{
    // ---- test-only PNG writer: gray8, filter chosen per row (cycles 0..4) to exercise the decoder's unfiltering
    private static byte[] Png(int w, int h, Func<int, int, byte> px, bool filters = true, byte interlace = 0, int colorType = 0)
    {
        var raw = new List<byte>();
        var prev = new byte[w];
        for (var y = 0; y < h; y++)
        {
            var row = Enumerable.Range(0, w).Select(x => px(x, y)).ToArray();
            var f = filters ? y % 5 : 0;
            raw.Add((byte)f);
            for (var i = 0; i < w; i++)
            {
                int a = i > 0 ? row[i - 1] : 0, b = prev[i], c = i > 0 ? prev[i - 1] : 0;
                var pr = f switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, _ => P(a, b, c) };
                raw.Add((byte)(row[i] - pr));
            }
            prev = row;
        }
        var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Fastest, true)) z.Write(raw.ToArray());
        var o = new MemoryStream();
        o.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13]; BinaryPrimitives.WriteInt32BigEndian(ihdr, w); BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = 8; ihdr[9] = (byte)colorType; ihdr[12] = interlace;
        Chunk(o, "IHDR", ihdr); Chunk(o, "IDAT", ms.ToArray()); Chunk(o, "IEND", []);
        return o.ToArray();
    }
    private static int P(int a, int b, int c) { var p = a + b - c; int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c); return pa <= pb && pa <= pc ? a : pb <= pc ? b : c; }
    private static void Chunk(Stream o, string type, byte[] body)
    {
        var len = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(len, body.Length); o.Write(len);
        o.Write(Encoding.ASCII.GetBytes(type)); o.Write(body); o.Write(new byte[4]); // CRC not checked by the decoder
    }

    private static int Black(Bitmap1 b) => b.Data.Sum(x => System.Numerics.BitOperations.PopCount(x));
    private static GrayImage Solid(int w, int h, byte v = 0) => new(w, h, [.. Enumerable.Repeat(v, w * h)]);

    [Test] public void DecodesEveryFilterType()
    {
        var png = Png(37, 23, (x, y) => (byte)((x * 7 + y * 13) % 256));
        var img = PngDecoder.Decode(png);
        Check.Equal(37, img.Width, "w"); Check.Equal(23, img.Height, "h");
        for (var y = 0; y < 23; y++) for (var x = 0; x < 37; x++) Check.Equal((byte)((x * 7 + y * 13) % 256), img.Pixels[y * 37 + x], $"px {x},{y}");
    }

    [Test] public void RejectsInterlacedGarbageTruncatedAndHugeImages()
    {
        Check.Equal("IMAGE_INTERLACED_UNSUPPORTED", Check.Throws<RenderException>(() => PngDecoder.Decode(Png(4, 4, (_, _) => 0, interlace: 1)), "interlaced").Code, "code");
        Check.Throws<RenderException>(() => PngDecoder.Decode("not a png"u8), "garbage");
        var good = Png(8, 8, (_, _) => 0);
        Check.Throws<RenderException>(() => PngDecoder.Decode(good.AsSpan(0, good.Length - 30)), "truncated");
        var huge = Png(8, 8, (_, _) => 0); BinaryPrimitives.WriteInt32BigEndian(huge.AsSpan(16), 30000); BinaryPrimitives.WriteInt32BigEndian(huge.AsSpan(20), 30000);
        Check.Equal("IMAGE_TOO_LARGE_OR_INVALID", Check.Throws<RenderException>(() => PngDecoder.Decode(huge), "bomb").Code, "limit before allocation");
    }

    [Test] public void CanvasMatchesMediaAt203_300_600()
    {
        foreach (var (dpi, w, h) in new[] { (203, 400, 240), (300, 591, 354), (600, 1181, 709) })
        {
            var b = LabelRaster.Render(Solid(50, 30), new RenderOptions(), 50, 30, dpi);
            Check.Equal(w, b.Width, $"{dpi} width"); Check.Equal(h, b.Height, $"{dpi} height");
            Check.Equal(b.RowBytes * h, b.Data.Length, $"{dpi} bytes");
            var zpl = Encoding.ASCII.GetString(RasterEncoders.Zpl(b, 1, new RenderOptions()));
            Check.True(zpl.Contains($"^PW{w}^LL{h}"), $"{dpi} zpl size header");
            Check.True(zpl.Contains($"^GFA,{b.Data.Length},{b.Data.Length},{b.RowBytes},"), $"{dpi} zpl ^GF");
        }
    }

    [Test] public void SmallSourceIsEnlargedByWholeFactorOnly()
    {
        // 100x100 into 400x240: fit factor 2.4 -> integer 2 -> exactly 200x200 black dots, no interpolation.
        var b = LabelRaster.Render(Solid(100, 100), new RenderOptions(), 50, 30, 203);
        Check.Equal(200 * 200, Black(b), "black dots");
    }

    [Test] public void LargeSourceIsAreaAveragedAndKeepsAspect()
    {
        var b = LabelRaster.Render(Solid(1200, 720), new RenderOptions(), 50, 30, 203);
        Check.Equal(400 * 240, Black(b), "solid black stays solid after downscale");
        var wide = LabelRaster.Render(Solid(2000, 500), new RenderOptions(), 50, 30, 203);
        Check.Equal(400 * 100, Black(wide), "aspect 4:1 -> 400x100");
    }

    [Test] public void RotationAndMargin()
    {
        var plain = LabelRaster.Render(Solid(100, 50), new RenderOptions(), 50, 30, 203);
        Check.Equal(400 * 200, Black(plain), "unrotated 100x50 x4");
        var rot = LabelRaster.Render(Solid(100, 50), new RenderOptions(Rotation: 90), 50, 30, 203);
        Check.Equal(100 * 200, Black(rot), "rotated 50x100 x2");
        // asymmetric source: top-left pixel black only; rotating 180 moves it to the bottom-right corner
        var corner = new GrayImage(2, 2, [0, 255, 255, 255]);
        var r180 = LabelRaster.Render(corner, new RenderOptions(Rotation: 180), 10, 10, 203);
        var tl = LabelRaster.Render(corner, new RenderOptions(), 10, 10, 203);
        Check.True((tl.Data[0] & 0x80) != 0, "unrotated: black at top-left");
        Check.True((r180.Data[0] & 0x80) == 0, "rotated 180: top-left is white");
        var m = LabelRaster.Render(Solid(368, 208), new RenderOptions(MarginMm: 2), 50, 30, 203);
        Check.Equal(368 * 208, Black(m), "2 mm margin = 16 dots each side");
        Check.True((m.Data[0] & 0x80) == 0, "margin is white");
        Check.Equal("RENDER_OPTIONS_INVALID", Check.Throws<RenderException>(() => LabelRaster.Render(Solid(2, 2), new RenderOptions(Rotation: 45), 50, 30, 203), "bad rotation").Code, "code");
    }

    [Test] public void EncodersAndPolarity()
    {
        var white = LabelRaster.Render(Solid(10, 10, 255), new RenderOptions(), 50, 30, 203);
        Check.Equal(0, Black(white), "white image has no black dots");
        var tspl = RasterEncoders.Tspl(white, 3, 50, 30, new RenderOptions(Density: 8, Speed: 4));
        var text = Encoding.Latin1.GetString(tspl);
        Check.True(text.StartsWith("SIZE 50 mm,30 mm\r\nGAP 2 mm,0 mm\r\nDIRECTION 0\r\nDENSITY 8\r\nSPEED 4\r\nCLS\r\nBITMAP 0,0,50,240,0,"), "tspl header");
        Check.True(text.EndsWith("\r\nPRINT 3,1\r\n"), "tspl copies");
        var dataStart = text.IndexOf("240,0,", StringComparison.Ordinal) + 6;
        Check.True(tspl.AsSpan(dataStart, 50 * 240).ToArray().All(x => x == 0xFF), "white = 1 bits in tspl payload");
        var zpl = Encoding.ASCII.GetString(RasterEncoders.Zpl(white, 2, new RenderOptions()));
        Check.True(zpl.EndsWith("^FS^PQ2^XZ") && zpl.StartsWith("^XA^PW400^LL240"), "zpl frame");
        Check.True(zpl.Contains(new string('0', 100)), "white = 0 bits in zpl");
    }

    private static SpoolRequest Req(byte[] png, PrinterLanguage lang = PrinterLanguage.Zpl) =>
        new(Rig.JobId(1), Rig.Printer, lang, lang == PrinterLanguage.Zpl ? "zpl-bitmap-v1" : "tspl-bitmap-v1", Transport.SpoolerRaw, png);

    [Test] public void PngToZplThroughRouterAndFakePrinter()
    {
        var png = Png(100, 100, (_, _) => 0);
        var fake = new FakeSpooler();
        var sp = new RoutingSpooler(fake, new PrintFeatures(RichFormats: true), new RasterAdapter(fake, 203, 50, 30, new RenderOptions(), _ => 2));
        var r = sp.Submit(Req(png));
        Check.Equal(SpoolOutcome.Accepted, r.Outcome, "accepted");
        var sent = Encoding.ASCII.GetString(fake.Submissions.Single().Payload);
        Check.True(sent.StartsWith("^XA^PW400^LL240") && sent.EndsWith("^PQ2^XZ"), "converted zpl with copies");
        Check.True(!fake.Submissions[0].Payload.AsSpan().StartsWith(png.AsSpan(0, 8)), "png bytes are not sent as-is");
    }

    [Test] public void UnsupportedOrBrokenImageNeverReachesThePrinter()
    {
        var fake = new FakeSpooler();
        var sp = new RoutingSpooler(fake, new PrintFeatures(RichFormats: true), new RasterAdapter(fake, 203, 50, 30, new RenderOptions()));
        var bad = Png(4, 4, (_, _) => 0)[..40]; // valid signature, cut short
        Check.Equal("IMAGE_DECODE_FAILED", sp.Submit(Req(bad)).ErrorCode, "broken png");
        Check.Equal("FORMAT_NOT_SUPPORTED_BY_ADAPTER", sp.Submit(Req([0xFF, 0xD8, 0xFF, 0xE0])).ErrorCode, "jpeg");
        Check.Equal("FORMAT_NOT_SUPPORTED_BY_ADAPTER", sp.Submit(Req("%PDF-1.4"u8.ToArray())).ErrorCode, "pdf");
        Check.Equal(0, fake.Submissions.Count, "nothing written");
    }
}
