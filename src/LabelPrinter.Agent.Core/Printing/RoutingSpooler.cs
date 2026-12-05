using LabelPrinter.Agent.Core.Spooling;

namespace LabelPrinter.Agent.Core.Printing;

/// <summary>
/// Decorator in front of the existing spooler. With <see cref="PrintFeatures.RichFormats"/> off (default) it is a
/// pass-through: byte-identical behaviour. With it on, payloads detected as PDF/PNG/JPEG/HTML go to the selected
/// rich adapter; Raw always goes to the Raw path. A rich payload with no capable adapter is refused with nothing written.
/// </summary>
public sealed class RoutingSpooler(ISpooler raw, PrintFeatures features, IRichAdapter? rich) : ISpooler
{
    public SpoolResult Submit(SpoolRequest request)
    {
        if (!features.RichFormats) return raw.Submit(request);
        var kind = PayloadSniffer.Detect(request.Payload.Span);
        if (kind == PayloadKind.Raw) return raw.Submit(request);
        if (rich is null || !rich.Supports(kind))
            return new SpoolResult(SpoolOutcome.RejectedNothingWritten, ErrorCode: "FORMAT_NOT_SUPPORTED_BY_ADAPTER");
        return rich.Submit(request, kind);
    }
}

public interface IRichAdapter
{
    bool Supports(PayloadKind kind);
    SpoolResult Submit(SpoolRequest request, PayloadKind kind);
}
