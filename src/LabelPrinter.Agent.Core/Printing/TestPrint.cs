using System.Globalization;
using System.Text;

namespace LabelPrinter.Agent.Core.Printing;

/// <summary>Paper sizes a page printer can be set to. The driver decides the printable area; nothing here assumes margins.</summary>
public static class PaperSizes
{
    public const string A4 = "a4", A5 = "a5";
    /// <summary>Portrait width × height in mm, or null for an unknown name.</summary>
    public static (double WidthMm, double HeightMm)? Mm(string? paper) => paper switch
    {
        A4 => (210, 297),
        A5 => (148, 210),
        _ => null,
    };
}

/// <summary>A fixed calibration label: a border at the label edge and two text lines, in the printer's own language.</summary>
public static class TestLabel
{
    public static int Dots(double mm, int dpi) => (int)Math.Round(mm / 25.4 * dpi, MidpointRounding.AwayFromZero);

    public static byte[] Build(string language, int dpi, double widthMm, double heightMm)
    {
        var c = CultureInfo.InvariantCulture;
        int w = Dots(widthMm, dpi), h = Dots(heightMm, dpi), inset = Math.Max(4, dpi / 50), line = Math.Max(2, dpi / 100);
        var size = string.Format(c, "{0:0.#}x{1:0.#} mm {2}dpi", widthMm, heightMm, dpi);
        var sb = new StringBuilder();
        if (language == "zpl")
        {
            sb.Append(c, $"^XA^PW{w}^LL{h}^LH0,0");
            sb.Append(c, $"^FO{inset},{inset}^GB{w - 2 * inset},{h - 2 * inset},{line}^FS");
            sb.Append(c, $"^FO{inset * 3},{inset * 3}^A0N,{dpi / 8},{dpi / 8}^FDFLOW PRINT TEST^FS");
            if (h > dpi / 2) sb.Append(c, $"^FO{inset * 3},{inset * 3 + dpi / 6}^A0N,{dpi / 10},{dpi / 10}^FD{size}^FS");
            sb.Append("^PQ1^XZ\n");
        }
        else if (language == "tspl")
        {
            sb.Append(c, $"SIZE {widthMm:0.##} mm,{heightMm:0.##} mm\r\nGAP 2 mm,0 mm\r\nDIRECTION 1\r\nCLS\r\n");
            sb.Append(c, $"BOX {inset},{inset},{w - inset},{h - inset},{line}\r\n");
            sb.Append(c, $"TEXT {inset * 3},{inset * 3},\"3\",0,1,1,\"FLOW PRINT TEST\"\r\n");
            if (h > dpi / 2) sb.Append(c, $"TEXT {inset * 3},{inset * 3 + dpi / 6},\"2\",0,1,1,\"{size}\"\r\n");
            sb.Append("PRINT 1,1\r\n");
        }
        else throw new ArgumentOutOfRangeException(nameof(language), language, "tspl or zpl");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}

/// <summary>Best-effort guess of a label printer's language from its Windows driver name. Null means "cannot tell".</summary>
public static class PrinterLanguageGuess
{
    public static string? FromDriverName(string? driver)
    {
        if (string.IsNullOrWhiteSpace(driver)) return null;
        var d = driver.ToUpperInvariant();
        bool zpl = d.Contains("ZDESIGNER") || d.Contains("ZPL") || d.StartsWith("ZEBRA", StringComparison.Ordinal);
        bool tspl = d.Contains("TSPL") || d.StartsWith("TSC ", StringComparison.Ordinal) || d.Contains(" TSC ") || d.StartsWith("TSC-", StringComparison.Ordinal);
        return zpl == tspl ? null : zpl ? "zpl" : "tspl"; // both or neither: inconclusive
    }
}
