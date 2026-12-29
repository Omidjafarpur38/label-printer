using System.Globalization;
using System.Text;
using LabelPrinter.Agent.Core.Contracts;
using LabelPrinter.Agent.Core.Spooling;

namespace LabelPrinter.Agent.Core.Printing;

/// <summary>One label stock: size and the gap between labels. A gap of 0 is a continuous roll (no gap, no mark).</summary>
public sealed record MediaSpec(double WidthMm, double HeightMm, double GapMm)
{
    public bool Continuous => GapMm <= 0;
    public string Describe() => string.Format(CultureInfo.InvariantCulture, "{0:0.#}x{1:0.#} mm, {2}", WidthMm, HeightMm,
        Continuous ? "continuous" : string.Format(CultureInfo.InvariantCulture, "gap {0:0.#} mm", GapMm));
}

/// <summary>
/// Where a label printer's media comes from. <see cref="Studio"/>: every ERP job carries the label size and gap of its Flow Studio design
/// (<c>output.mediaMm</c>, <c>output.gapMm</c>) and the agent follows it. <see cref="Fixed"/>: the operator states the loaded stock and a job
/// designed for another stock is refused before anything is downloaded or printed.
/// </summary>
public static class MediaSource
{
    public const string Studio = "studio", Fixed = "fixed";
}

public static class MediaRules
{
    /// <summary>Differences up to this are rounding (a design in inches, dots at 203 dpi), not another stock.</summary>
    public const double ToleranceMm = 0.5;
    public const double DefaultGapMm = 2;

    /// <summary>The job's media; a field the envelope leaves out is taken from <paramref name="fallback"/>.</summary>
    public static MediaSpec ForJob(JobOutput o, MediaSpec fallback) =>
        new(o.MediaWidthMm ?? fallback.WidthMm, o.MediaHeightMm ?? fallback.HeightMm, o.GapMm ?? fallback.GapMm);

    public static bool Same(MediaSpec a, MediaSpec b) =>
        Math.Abs(a.WidthMm - b.WidthMm) <= ToleranceMm && Math.Abs(a.HeightMm - b.HeightMm) <= ToleranceMm
        && a.Continuous == b.Continuous && (a.Continuous || Math.Abs(a.GapMm - b.GapMm) <= ToleranceMm);

    /// <summary>Reason code when a job designed for <paramref name="job"/> would be printed on <paramref name="loaded"/>, or null.
    /// A continuous roll takes any label length, so only the width must match it.</summary>
    public static string? Mismatch(MediaSpec job, MediaSpec loaded)
    {
        if (Math.Abs(job.WidthMm - loaded.WidthMm) > ToleranceMm) return "MEDIA_WIDTH_MISMATCH";
        if (job.Continuous != loaded.Continuous) return "MEDIA_MODE_MISMATCH";
        if (loaded.Continuous) return null;
        if (Math.Abs(job.HeightMm - loaded.HeightMm) > ToleranceMm) return "MEDIA_HEIGHT_MISMATCH";
        if (Math.Abs(job.GapMm - loaded.GapMm) > ToleranceMm) return "MEDIA_GAP_MISMATCH";
        return null;
    }

    /// <summary>
    /// Media set-up commands, printing nothing: size, gap or continuous mode, and with <paramref name="calibrate"/> the printer's own
    /// gap-sensor calibration (it feeds a few labels to measure the real label and gap; this is what stops the red "gap not found" light).
    /// Commands follow the TSC TSPL and Zebra ZPL manuals; they are not yet observed on hardware by this project.
    /// </summary>
    public static byte[] Setup(string language, MediaSpec m, int dpi, bool calibrate)
    {
        var c = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        if (language == "zpl")
        {
            int w = TestLabel.Dots(m.WidthMm, dpi), h = TestLabel.Dots(m.HeightMm, dpi);
            sb.Append(c, $"^XA^MN{(m.Continuous ? 'N' : 'Y')}^PW{w}^LL{h}^XZ\n");
            if (calibrate && !m.Continuous) sb.Append("~JC\n");
        }
        else if (language == "tspl")
        {
            sb.Append(c, $"SIZE {m.WidthMm:0.##} mm,{m.HeightMm:0.##} mm\r\n");
            sb.Append(m.Continuous ? "GAP 0 mm,0 mm\r\n" : string.Format(c, "GAP {0:0.##} mm,0 mm\r\n", m.GapMm));
            if (calibrate && !m.Continuous) sb.Append("OFFSET 0 mm\r\nREFERENCE 0,0\r\nSHIFT 0\r\nSET TEAR ON\r\nGAPDETECT\r\nHOME\r\n");
        }
        else throw new ArgumentOutOfRangeException(nameof(language), language, "tspl or zpl");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}

/// <summary>
/// "Follow Flow Studio": in front of the job spooler. When a job's label size or gap differs from the stock the printer was last set up for,
/// the set-up (with calibration) is queued first on the same Windows queue, then the job. If Windows refuses the set-up, the job is not
/// written at all (a certain "nothing printed" failure, never a guess). Jobs with the same media go straight through, byte for byte.
/// </summary>
public sealed class MediaFollowingSpooler(
    ISpooler inner, ISpooler setup, Func<Guid, JobOutput?> outputOf, MediaSpec current, string language, int dpi,
    Action<MediaSpec> adopted, Action<string> log) : ISpooler
{
    private MediaSpec _current = current;

    public MediaSpec Current => _current;

    public SpoolResult Submit(SpoolRequest request)
    {
        if (outputOf(request.JobId) is { } output)
        {
            var media = MediaRules.ForJob(output, _current);
            if (!MediaRules.Same(media, _current))
            {
                var r = setup.Submit(new SpoolRequest(Guid.NewGuid(), Guid.Empty, request.Language, "media-setup", Transport.SpoolerRaw,
                    MediaRules.Setup(language, media, dpi, calibrate: true)));
                log($"job {request.JobId}: label stock {_current.Describe()} -> {media.Describe()}; set-up and calibration {r.Outcome} {r.ErrorCode}");
                if (r.Outcome != SpoolOutcome.Accepted)
                    return new SpoolResult(SpoolOutcome.RejectedNothingWritten, ErrorCode: "MEDIA_SETUP_FAILED");
                _current = media;
                adopted(media);
            }
        }
        return inner.Submit(request);
    }
}
