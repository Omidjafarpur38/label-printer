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

    /// <summary>Printed at a slow speed (TSPL SPEED 3, ZPL ^PR2) for the sharpest edges; darkness stays the printer's own calibrated value.
    /// When <paramref name="columns"/> &gt; 1 (multi-up roll), draws one calibration frame per column across the full roll width.</summary>
    public static byte[] Build(string language, int dpi, double widthMm, double heightMm, double gapMm = MediaRules.DefaultGapMm, int columns = 1, double gapXMm = MediaRules.DefaultGapMm)
    {
        var c = CultureInfo.InvariantCulture;
        int cols = Math.Clamp(columns, 1, 6);
        double gx = cols > 1 ? Math.Max(0, gapXMm) : 0;
        double totalWidthMm = Math.Round(widthMm * cols + gx * (cols - 1), 2);
        int totalW = Dots(totalWidthMm, dpi), w = Dots(widthMm, dpi), h = Dots(heightMm, dpi), inset = Math.Max(4, dpi / 50), line = Math.Max(2, dpi / 100);
        var size = cols > 1
            ? string.Format(c, "{0:0.#}x{1:0.#} x{2} {3}dpi", widthMm, heightMm, cols, dpi)
            : string.Format(c, "{0:0.#}x{1:0.#} mm {2}dpi", widthMm, heightMm, dpi);
        // Text must stay inside the frame on narrow labels (a 30 mm label is 240 dots): pick the largest font whose line fits.
        int room = w - 6 * inset;
        string Font(int chars) => room >= chars * 16 ? "3" : room >= chars * 12 ? "2" : "1";
        int zh = Math.Max(10, Math.Min(dpi / 8, (int)(room / (15 * 0.62)))), zs = Math.Max(8, Math.Min(dpi / 10, (int)(room / (size.Length * 0.62))));
        var sb = new StringBuilder();
        if (language == "zpl")
        {
            sb.Append(c, $"^XA^MN{(gapMm <= 0 ? 'N' : 'Y')}^PW{totalW}^LL{h}^LH0,0^PR2");
            for (int col = 0; col < cols; col++)
            {
                int ox = Dots(col * (widthMm + gx), dpi);
                sb.Append(c, $"^FO{ox + inset},{inset}^GB{w - 2 * inset},{h - 2 * inset},{line}^FS");
                sb.Append(c, $"^FO{ox + inset * 3},{inset * 3}^A0N,{zh},{zh}^FDFLOW PRINT TEST^FS");
                if (h > dpi / 2) sb.Append(c, $"^FO{ox + inset * 3},{inset * 3 + zh + inset}^A0N,{zs},{zs}^FD{size}^FS");
            }
            sb.Append("^PQ1^XZ\n");
        }
        else if (language == "tspl")
        {
            sb.Append(c, $"SIZE {totalWidthMm:0.##} mm,{heightMm:0.##} mm\r\nGAP {Math.Max(0, gapMm):0.##} mm,0 mm\r\nSPEED 3\r\nOFFSET 0 mm\r\nREFERENCE 0,0\r\nSHIFT 0\r\nSET TEAR ON\r\nDIRECTION 1,0\r\n");
            if (gapMm > 0) sb.Append("HOME\r\n");
            sb.Append("CLS\r\n");
            string big = Font(15), small = Font(size.Length);
            for (int col = 0; col < cols; col++)
            {
                int ox = Dots(col * (widthMm + gx), dpi);
                sb.Append(c, $"BOX {ox + inset},{inset},{ox + w - inset},{h - inset},{line}\r\n");
                sb.Append(c, $"TEXT {ox + inset * 3},{inset * 3},\"{big}\",0,1,1,\"FLOW PRINT TEST\"\r\n");
                if (h > dpi / 2) sb.Append(c, $"TEXT {ox + inset * 3},{inset * 3 + (big == "3" ? 24 : big == "2" ? 20 : 12) + inset},\"{small}\",0,1,1,\"{size}\"\r\n");
            }
            sb.Append("PRINT 1,1\r\n");
        }
        else throw new ArgumentOutOfRangeException(nameof(language), language, "tspl or zpl");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}

/// <summary>
/// Best-effort guess of a label printer's language from its Windows driver name. Null means "cannot tell". Brands are listed only where their
/// label printers use it natively: TSPL for TSC and the TSC-compatible 4BARCODE (4B-2054TF and others) and iDPRT; ZPL for Zebra. Brands that
/// also sell receipt (ESC/POS) or multi-language models (Xprinter, Gprinter, HPRT) stay unknown, as do EPL, DPL, EZPL (Godex), PPLA/PPLB (Argox)
/// and SBPL (Sato) drivers. A guess is only a starting point: the test print confirms it.
/// </summary>
public static class PrinterLanguageGuess
{
    private static readonly string[] TsplBrands = ["TSPL", "TSC ", "TSC-", "4BARCODE", "4B-", "IDPRT"];
    private static readonly string[] ZplBrands = ["ZDESIGNER", " ZPL", "ZEBRA"];
    private static readonly string[] OtherLanguages = ["EPL", "EPL2", "DPL", "EZPL", "GODEX", "ARGOX", "PPLA", "PPLB", "SATO", "SBPL", "DATAMAX"];

    public static string? FromDriverName(string? driver)
    {
        if (string.IsNullOrWhiteSpace(driver)) return null;
        var d = " " + driver.ToUpperInvariant().Replace('_', ' ').Replace('(', ' ').Replace(')', ' ') + " ";
        bool Has(string t) => d.Contains(t.EndsWith(' ') || t.EndsWith('-') ? " " + t : t, StringComparison.Ordinal); // "TSC ", "4B-": word start only
        // A driver for another language (e.g. "ZDesigner LP 2844 EPL", "Godex EZPL") is not guessed from its brand.
        if (OtherLanguages.Any(t => d.Contains(" " + t + " ", StringComparison.Ordinal)) && !d.Contains(" ZPL", StringComparison.Ordinal) && !d.Contains("TSPL", StringComparison.Ordinal)) return null;
        bool zpl = ZplBrands.Any(Has), tspl = TsplBrands.Any(Has);
        return zpl == tspl ? null : zpl ? "zpl" : "tspl"; // both or neither: inconclusive
    }
}
