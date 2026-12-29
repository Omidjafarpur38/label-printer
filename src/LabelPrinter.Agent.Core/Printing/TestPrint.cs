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
    /// Prints centered text on every column across the roll with no outer border box.</summary>
    public static byte[] Build(string language, int dpi, double widthMm, double heightMm, double gapMm = MediaRules.DefaultGapMm, int columns = 1, double gapXMm = MediaRules.DefaultGapMm)
    {
        var c = CultureInfo.InvariantCulture;
        int cols = Math.Clamp(columns, 1, 6);
        double gx = cols > 1 ? Math.Max(0, gapXMm) : 0;
        double totalWidthMm = Math.Round(widthMm * cols + gx * (cols - 1), 2);
        int totalW = Dots(totalWidthMm, dpi), w = Dots(widthMm, dpi), h = Dots(heightMm, dpi), inset = Math.Max(8, dpi / 25);
        const string title = "FLOW PRINT TEST";
        string Line2(int col) => cols > 1
            ? string.Format(c, "{0:0.#}x{1:0.#} #{2}/{3} {4}dpi", widthMm, heightMm, col + 1, cols, dpi)
            : string.Format(c, "{0:0.#}x{1:0.#} mm {2}dpi", widthMm, heightMm, dpi);
        // Pick the largest font whose line fits cleanly inside the sticker width with comfortable margins.
        int room = w - 2 * inset;
        string Font(int chars) => room >= chars * 16 ? "3" : room >= chars * 12 ? "2" : "1";
        static int CharW(string f) => f == "3" ? 16 : f == "2" ? 12 : 8;
        static int CharH(string f) => f == "3" ? 24 : f == "2" ? 20 : 12;
        int zh = Math.Max(12, Math.Min(dpi / 8, (int)(room / (title.Length * 0.62))));
        int zs = Math.Max(10, Math.Min(dpi / 10, (int)(room / (Line2(0).Length * 0.62))));
        var sb = new StringBuilder();
        if (language == "zpl")
        {
            sb.Append(c, $"^XA^MN{(gapMm <= 0 ? 'N' : 'Y')}^PW{totalW}^LL{h}^LH0,0^PR2");
            bool show2 = h > dpi / 2;
            int totalH = zh + (show2 ? inset + zs : 0);
            int y1 = Math.Max(inset, (h - totalH) / 2);
            for (int col = 0; col < cols; col++)
            {
                int ox = Dots(col * (widthMm + gx), dpi);
                sb.Append(c, $"^FO{ox + inset},{y1}^A0N,{zh},{zh}^FB{Math.Max(1, w - 2 * inset)},1,0,C^FD{title}^FS");
                if (show2) sb.Append(c, $"^FO{ox + inset},{y1 + zh + inset}^A0N,{zs},{zs}^FB{Math.Max(1, w - 2 * inset)},1,0,C^FD{Line2(col)}^FS");
            }
            sb.Append("^PQ1^XZ\n");
        }
        else if (language == "tspl")
        {
            sb.Append(c, $"SIZE {totalWidthMm:0.##} mm,{heightMm:0.##} mm\r\nGAP {Math.Max(0, gapMm):0.##} mm,0 mm\r\nSPEED 3\r\nOFFSET 0 mm\r\nREFERENCE 0,0\r\nSHIFT 0\r\nSET TEAR ON\r\nDIRECTION 1,0\r\n");
            if (gapMm > 0) sb.Append("HOME\r\n");
            sb.Append("CLS\r\n");
            string big = Font(title.Length), small = Font(Line2(0).Length);
            bool show2 = h > dpi / 2;
            int bigH = CharH(big), smallH = CharH(small);
            int totalH = bigH + (show2 ? inset + smallH : 0);
            int y1 = Math.Max(inset, (h - totalH) / 2);
            int y2 = y1 + bigH + inset;
            for (int col = 0; col < cols; col++)
            {
                int ox = Dots(col * (widthMm + gx), dpi);
                int x1 = ox + Math.Max(inset, (w - title.Length * CharW(big)) / 2);
                sb.Append(c, $"TEXT {x1},{y1},\"{big}\",0,1,1,\"{title}\"\r\n");
                if (show2)
                {
                    var l2 = Line2(col);
                    int x2 = ox + Math.Max(inset, (w - l2.Length * CharW(small)) / 2);
                    sb.Append(c, $"TEXT {x2},{y2},\"{small}\",0,1,1,\"{l2}\"\r\n");
                }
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
