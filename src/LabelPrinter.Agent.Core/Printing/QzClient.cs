using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LabelPrinter.Agent.Core.Printing;

/// <summary>QZ Tray connection settings. Host must be a loopback literal. Defaults follow qz-tray.js (wss 8181, ws 8182).</summary>
public sealed record QzSettings(
    string Host = "localhost",
    int Port = 8181,
    bool Secure = true,
    string? PinnedCertSha256 = null,   // hex SHA-256 of QZ's certificate; with no pin the platform trust store decides
    int TimeoutSec = 30,
    bool Rasterize = false);           // true asks QZ to rasterise at the printer DPI (loses vector output)

/// <summary>
/// Supplies the certificate and signatures QZ asks for. The private key stays in the backend; an implementation calls it.
/// Without one (<see cref="NoQzSigner"/>) requests go out unsigned, so QZ will not treat them as trusted and may prompt.
/// </summary>
public interface IQzSigner
{
    string? Certificate { get; }
    /// <summary>SHA1 | SHA256 | SHA512 (qz.security.setSignatureAlgorithm).</summary>
    string Algorithm { get; }
    /// <summary>Signature (base64) of <paramref name="toSign"/>, which is the lowercase hex SHA-256 of the call JSON.</summary>
    string Sign(string toSign);
}

public sealed class NoQzSigner : IQzSigner
{
    public string? Certificate => null;
    public string Algorithm => "SHA1"; // qz-tray.js default
    public string Sign(string toSign) => "";
}

public sealed class QzNotConnectedException(string message) : Exception(message);
public sealed class QzSignFailedException(string message) : Exception(message);
public sealed class QzReplyException(string message) : Exception(message);
public sealed class QzNoReplyException(string message) : Exception(message);

/// <summary>
/// Message construction following qz-tray.js (master, "2.3.1-SNAPSHOT", read 2026-12-05; qz.io docs were unreachable).
/// Signed text = compact JSON {"call","params","timestamp"} in that key order; what the signer receives is its lowercase hex
/// SHA-256 of the UTF-8 bytes. Not yet exercised against a running QZ Tray.
/// </summary>
public static class QzProtocol
{
    private static readonly JsonSerializerOptions Compact = new() { WriteIndented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Json(JsonNode? n) => n is null ? "null" : n.ToJsonString(Compact);

    public static string SignedJson(string call, JsonNode? prms, long timestamp) =>
        Json(new JsonObject { ["call"] = call, ["params"] = prms?.DeepClone(), ["timestamp"] = timestamp });

    public static string HashHex(string signedJson) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(signedJson)));

    /// <summary>Calls the JS client never signs.</summary>
    public static bool NeedsSigned(string call) => call is not ("printers.getStatus" or "printers.stopListening" or "usb.isClaimed"
        or "usb.closeStream" or "usb.releaseDevice" or "hid.stopListening" or "hid.isClaimed" or "hid.closeStream" or "hid.releaseDevice"
        or "file.stopListening" or "getVersion");

    public static bool IsLoopback(string host) => host is "localhost" or "127.0.0.1" or "::1" or "[::1]";

    /// <summary>Print params as qz.print builds them: printer, the complete default option set plus overrides, one data item.</summary>
    public static JsonObject PrintParams(string printer, PayloadKind kind, ReadOnlyMemory<byte> payload, string jobName, int copies,
        int dpi, double widthMm, double heightMm, RenderOptions render, bool rasterize)
    {
        var (format, flavor, data) = kind switch
        {
            PayloadKind.Pdf => ("pdf", "base64", Convert.ToBase64String(payload.Span)),
            PayloadKind.Png or PayloadKind.Jpeg => ("image", "base64", Convert.ToBase64String(payload.Span)),
            PayloadKind.Html => ("html", "plain", new UTF8Encoding(false, true).GetString(payload.Span)),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var margin = Math.Round(render.MarginMm / 25.4, 4);
        var options = new JsonObject
        {
            ["bounds"] = null, ["colorType"] = "color", ["copies"] = Math.Clamp(copies, 1, Contracts.ContractInfo.MaxCopies),
            // density 0 keeps the vector path for PDF unless rasterising was asked for; images and HTML get the declared DPI
            ["density"] = kind == PayloadKind.Pdf && !rasterize ? 0 : dpi,
            ["duplex"] = false, ["fallbackDensity"] = null, ["interpolation"] = "nearest-neighbor", ["jobName"] = jobName,
            ["legacy"] = false, ["margins"] = margin, ["orientation"] = null, ["paperThickness"] = null, ["printerTray"] = null,
            ["rasterize"] = rasterize && kind == PayloadKind.Pdf, ["rotation"] = render.Rotation, ["scaleContent"] = true,
            ["size"] = new JsonObject { ["width"] = Math.Round(widthMm / 25.4, 4), ["height"] = Math.Round(heightMm / 25.4, 4) },
            ["units"] = "in", ["forceRaw"] = false, ["encoding"] = null, ["spool"] = null,
        };
        return new JsonObject
        {
            ["printer"] = new JsonObject { ["name"] = printer },
            ["options"] = options,
            ["data"] = new JsonArray(new JsonObject { ["type"] = "pixel", ["format"] = format, ["flavor"] = flavor, ["data"] = data }),
        };
    }
}

/// <summary>Certificate decision for wss: an exact pin overrides chain errors; without a pin only a clean chain passes.</summary>
public static class QzTls
{
    public static bool Validate(byte[]? rawCert, SslPolicyErrors errors, string? pinHex)
    {
        if (string.IsNullOrEmpty(pinHex)) return errors == SslPolicyErrors.None;
        if (rawCert is null) return false;
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(rawCert), Convert.FromHexString(pinHex.Trim()));
    }
}

/// <summary>One short-lived QZ Tray connection: connect, handshake, calls correlated by uid, close.</summary>
public sealed class QzClient : IDisposable
{
    private const int MaxMessage = 1 << 20;
    private readonly QzSettings _s;
    private readonly IQzSigner _signer;
    private readonly TimeProvider _clock;
    private readonly ClientWebSocket _ws = new();
    private readonly Dictionary<string, TaskCompletionSource<JsonNode?>> _pending = [];
    private readonly object _gate = new();
    private CancellationTokenSource? _loopCts;
    private Task? _reader;

    public int StreamEventsIgnored { get; private set; }

    public QzClient(QzSettings settings, IQzSigner signer, TimeProvider clock)
    {
        if (!QzProtocol.IsLoopback(settings.Host)) throw new ArgumentException("QZ Tray host must be a loopback address", nameof(settings));
        _s = settings; _signer = signer; _clock = clock;
        if (settings.Secure)
        {
            var pin = settings.PinnedCertSha256;
            _ws.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) => QzTls.Validate(cert?.GetRawCertData(), errors, pin);
        }
    }

    public async Task ConnectAsync(CancellationToken ct)
    {
        var uri = new Uri($"{(_s.Secure ? "wss" : "ws")}://{_s.Host}:{_s.Port}");
        try { await _ws.ConnectAsync(uri, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or OperationCanceledException or IOException)
        { throw new QzNotConnectedException("connect failed: " + ex.GetType().Name); }
        _loopCts = new CancellationTokenSource();
        _reader = Task.Run(() => ReadLoop(_loopCts.Token));
        try
        {
            // same order as the JS client: version first (unsigned), then the certificate message
            await CallAsync("getVersion", new JsonObject(), ct).ConfigureAwait(false);
            await SendAsync(new JsonObject { ["certificate"] = _signer.Certificate }, ct, expectReply: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is QzReplyException or QzNoReplyException)
        { throw new QzNotConnectedException("handshake refused: " + ex.GetType().Name); } // nothing was printed
    }

    public Task<JsonNode?> CallAsync(string call, JsonNode? prms, CancellationToken ct) =>
        SendAsync(new JsonObject { ["call"] = call, ["params"] = prms }, ct, expectReply: true);

    private async Task<JsonNode?> SendAsync(JsonObject msg, CancellationToken ct, bool expectReply)
    {
        if (_ws.State != WebSocketState.Open) throw new QzNotConnectedException("socket not open");
        var ts = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var uid = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        var call = (string?)msg["call"];
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var wire = new JsonObject();
        if (call is not null) { wire["call"] = call; wire["params"] = msg["params"]?.DeepClone(); }
        else wire["certificate"] = msg["certificate"]?.DeepClone();
        wire["timestamp"] = ts; wire["uid"] = uid;
        wire["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 };
        if (call is not null && QzProtocol.NeedsSigned(call))
        {
            try
            {
                wire["signature"] = _signer.Sign(QzProtocol.HashHex(QzProtocol.SignedJson(call, msg["params"], ts)));
                wire["signAlgorithm"] = _signer.Algorithm;
            }
            catch (Exception ex) { throw new QzSignFailedException("signing failed: " + ex.GetType().Name); } // nothing sent yet
        }

        lock (_gate) _pending[uid] = tcs;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_s.TimeoutSec));
        try
        {
            try { await _ws.SendAsync(Encoding.UTF8.GetBytes(QzProtocol.Json(wire)), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
            { throw new QzNoReplyException("send did not complete: " + ex.GetType().Name); } // may or may not have been written
            return await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw new QzNoReplyException("no reply within the timeout"); }
        finally { lock (_gate) _pending.Remove(uid); }
    }

    private async Task ReadLoop(CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        try
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await _ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) { FailAll("closed by QZ Tray"); return; }
                    ms.Write(buf, 0, r.Count);
                    if (ms.Length > MaxMessage) { FailAll("oversized message"); return; }
                } while (!r.EndOfMessage);
                Dispatch(ms.ToArray());
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException) { }
        FailAll("connection closed before response received");
    }

    private void Dispatch(byte[] data)
    {
        JsonNode? n;
        try { n = JsonNode.Parse(data); } catch (JsonException) { return; }
        if (n is not JsonObject o) return;
        if (o["uid"] is not JsonValue uidv || !uidv.TryGetValue<string>(out var uid)) { StreamEventsIgnored++; return; } // stream events carry no uid
        TaskCompletionSource<JsonNode?>? tcs;
        lock (_gate) _pending.TryGetValue(uid, out tcs);
        if (tcs is null) return;
        if (o["error"] is { } err) tcs.TrySetException(new QzReplyException(err.ToString()));
        else tcs.TrySetResult(o["result"]?.DeepClone());
    }

    private void FailAll(string why)
    {
        lock (_gate) foreach (var t in _pending.Values) t.TrySetException(new QzNoReplyException(why));
    }

    public void Dispose()
    {
        try { _loopCts?.Cancel(); } catch (ObjectDisposedException) { }
        try { _ws.Abort(); } catch (ObjectDisposedException) { }
        _ws.Dispose();
        _loopCts?.Dispose();
    }
}

/// <summary>
/// Sync bridge for <see cref="QzAdapter"/>. Outcome rule: only "never connected / handshake refused / signing failed" are
/// certain non-sends. Once the print message may have left, anything but a clean result (error reply, timeout, close) is
/// <see cref="QzSendOutcome.SentNoReply"/>, which the ledger records as Unknown for operator review.
/// </summary>
public sealed class QzWebSocketTransport(QzSettings settings, IQzSigner signer, TimeProvider clock, int dpi, double widthMm, double heightMm,
    RenderOptions render, Func<Guid, int> copiesOf, Action<string>? log = null) : IQzTransport
{
    public QzSendOutcome Send(Guid jobId, string printer, PayloadKind kind, ReadOnlyMemory<byte> payload)
    {
        JsonObject prms;
        try { prms = QzProtocol.PrintParams(printer, kind, payload, "LabelPrinterAgent " + jobId.ToString("D"), copiesOf(jobId), dpi, widthMm, heightMm, render, settings.Rasterize); }
        catch (Exception ex) when (ex is ArgumentException or DecoderFallbackException) { return QzSendOutcome.RefusedBeforeSend; }

        using var client = new QzClient(settings, signer, clock);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(settings.TimeoutSec * 3));
        try
        {
            client.ConnectAsync(cts.Token).GetAwaiter().GetResult();
            client.CallAsync("print", prms, cts.Token).GetAwaiter().GetResult();
            return QzSendOutcome.Delivered;
        }
        catch (QzNotConnectedException ex) { log?.Invoke("qz: " + ex.Message); return QzSendOutcome.NotConnected; }
        catch (QzSignFailedException ex) { log?.Invoke("qz: " + ex.Message); return QzSendOutcome.RefusedBeforeSend; }
        catch (QzReplyException ex) { log?.Invoke("qz: error reply: " + ex.Message); return QzSendOutcome.SentNoReply; }
        catch (QzNoReplyException ex) { log?.Invoke("qz: " + ex.Message); return QzSendOutcome.SentNoReply; }
        catch (OperationCanceledException) { return QzSendOutcome.SentNoReply; }
    }
}
