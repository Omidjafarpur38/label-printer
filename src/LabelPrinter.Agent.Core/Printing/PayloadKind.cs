namespace LabelPrinter.Agent.Core.Printing;

public enum PayloadKind { Raw, Pdf, Png, Jpeg, Html }

public static class PayloadSniffer
{
    /// <summary>
    /// Magic-number detection. Anything not positively identified is <see cref="PayloadKind.Raw"/>, so TSPL/ZPL/ESC-POS
    /// bytes are never reinterpreted. Only the first bytes are examined; HTML needs a leading doctype or html tag.
    /// </summary>
    public static PayloadKind Detect(ReadOnlySpan<byte> p)
    {
        if (p.StartsWith("%PDF-"u8)) return PayloadKind.Pdf;
        if (p.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return PayloadKind.Png;
        if (p.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF })) return PayloadKind.Jpeg;
        var head = p[..Math.Min(p.Length, 64)];
        var i = 0;
        while (i < head.Length && head[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') i++;
        var t = head[i..];
        if (t.Length >= 5 && (StartsIgnoreCase(t, "<!doctype html") || StartsIgnoreCase(t, "<html"))) return PayloadKind.Html;
        return PayloadKind.Raw;
    }

    private static bool StartsIgnoreCase(ReadOnlySpan<byte> s, string prefix)
    {
        if (s.Length < prefix.Length) return false;
        for (var i = 0; i < prefix.Length; i++)
            if ((s[i] | 0x20) != (prefix[i] | 0x20) && s[i] != prefix[i]) return false;
        return true;
    }
}

/// <summary>Pixel arithmetic for a label at a given DPI. Pure; says nothing about what a printer supports.</summary>
public static class MediaMath
{
    public static readonly IReadOnlyList<int> CommonDpi = [203, 300, 600];

    public static int Pixels(double mm, int dpi)
    {
        if (mm <= 0 || double.IsNaN(mm) || dpi < 72 || dpi > 1200) throw new ArgumentOutOfRangeException(nameof(mm));
        return (int)Math.Round(mm / 25.4 * dpi, MidpointRounding.AwayFromZero);
    }
}
