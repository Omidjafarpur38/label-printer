using LabelPrinter.Agent.Core.Spooling;

namespace LabelPrinter.Agent.Core.Printing;

public enum QzSendOutcome { NotConnected, RefusedBeforeSend, Delivered, SentNoReply }

/// <summary>
/// Seam to a QZ Tray connection. The WebSocket wire protocol (message fields, signed string) is NOT implemented here:
/// it was not verified against QZ's own documentation in this work. Implementations must bind to localhost only and
/// obtain signatures from the backend; this assembly never holds a QZ private key.
/// </summary>
public interface IQzTransport
{
    QzSendOutcome Send(string printer, PayloadKind kind, ReadOnlyMemory<byte> payload);
}

/// <summary>Optional adapter. Outcome mapping keeps the ledger's rule: Rejected only when nothing was sent.</summary>
public sealed class QzAdapter(IQzTransport transport, string printer) : IRichAdapter
{
    public bool Supports(PayloadKind kind) => kind is PayloadKind.Pdf or PayloadKind.Png or PayloadKind.Jpeg or PayloadKind.Html;

    public SpoolResult Submit(SpoolRequest request, PayloadKind kind)
    {
        QzSendOutcome o;
        try { o = transport.Send(printer, kind, request.Payload); }
        catch (Exception) { return new SpoolResult(SpoolOutcome.Indeterminate, ErrorCode: "QZ_EXCEPTION"); }
        return o switch
        {
            QzSendOutcome.NotConnected => new SpoolResult(SpoolOutcome.RejectedNothingWritten, ErrorCode: "QZ_NOT_CONNECTED"),
            QzSendOutcome.RefusedBeforeSend => new SpoolResult(SpoolOutcome.RejectedNothingWritten, ErrorCode: "QZ_REFUSED"),
            QzSendOutcome.Delivered => new SpoolResult(SpoolOutcome.Accepted, "qz"),
            _ => new SpoolResult(SpoolOutcome.Indeterminate, ErrorCode: "QZ_NO_REPLY"),
        };
    }
}
