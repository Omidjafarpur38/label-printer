using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using LabelPrinter.Agent.Core.Printing;
using LabelPrinter.Agent.Core.Tests.Fakes;
using LabelPrinter.Agent.Core.Tests.Harness;

namespace LabelPrinter.Agent.Core.Tests;

public sealed class QzTests
{
    private sealed class FakeQzServer : IDisposable
    {
        public enum Mode { Ok, ErrorReply, Silent, CloseOnPrint, DenyCertificate }
        private readonly HttpListener _l = new();
        public int Port { get; }
        public Mode Behaviour { get; set; } = Mode.Ok;
        public List<JsonObject> Received { get; } = [];
        public FakeQzServer()
        {
            using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start(); Port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            _l.Prefixes.Add($"http://127.0.0.1:{Port}/"); _l.Start();
            _ = Task.Run(Accept);
        }
        private async Task Accept()
        {
            while (_l.IsListening)
            {
                HttpListenerContext c;
                try { c = await _l.GetContextAsync(); } catch (Exception) { return; }
                _ = Task.Run(() => Serve(c));
            }
        }
        private async Task Serve(HttpListenerContext c)
        {
            var ws = (await c.AcceptWebSocketAsync(null)).WebSocket;
            var buf = new byte[1 << 20];
            try
            {
                while (ws.State == WebSocketState.Open)
                {
                    var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    var msg = (JsonObject)JsonNode.Parse(buf.AsSpan(0, r.Count))!;
                    lock (Received) Received.Add(msg);
                    var uid = (string)msg["uid"]!;
                    var call = (string?)msg["call"];
                    object? reply = call switch
                    {
                        "getVersion" => new { uid, result = "2.3.1" },
                        null => Behaviour == Mode.DenyCertificate ? new { uid, error = "Connection blocked by user" } : (object)new { uid, result = (string?)null },
                        _ => Behaviour switch
                        {
                            Mode.ErrorReply => new { uid, error = "printer not found" },
                            Mode.Silent => null,
                            Mode.CloseOnPrint => null,
                            _ => new { uid, result = (string?)null },
                        },
                    };
                    if (call == "print" && Behaviour == Mode.CloseOnPrint) { ws.Abort(); return; }
                    if (reply is not null) await ws.SendAsync(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(reply)), WebSocketMessageType.Text, true, CancellationToken.None);
                }
            }
            catch (Exception) { }
        }
        public void Dispose() { try { _l.Stop(); _l.Close(); } catch (Exception) { } }
    }

    private sealed class Signer : IQzSigner
    {
        public string? Certificate => "-----BEGIN CERTIFICATE-----\nTEST\n-----END CERTIFICATE-----";
        public string Algorithm => "SHA512";
        public bool Fail;
        public List<string> Signed = [];
        public string Sign(string toSign) { if (Fail) throw new InvalidOperationException("backend down"); Signed.Add(toSign); return "sig:" + toSign; }
    }

    private static readonly byte[] Pdf = [.. "%PDF-1.7\n"u8, .. new byte[40]];

    private static QzWebSocketTransport Transport(FakeQzServer s, Signer sg, int timeoutSec = 5, int port = 0) =>
        new(new QzSettings("127.0.0.1", port == 0 ? s.Port : port, Secure: false, TimeoutSec: timeoutSec), sg, new ManualClock(Rig.T0), 300, 50, 30, new RenderOptions(), _ => 2);

    [Test] public void SignedTextAndHashMatchTheJsClientFormat()
    {
        var json = QzProtocol.SignedJson("printers.find", new JsonObject { ["query"] = "Zebra" }, 1450000000);
        Check.Equal("{\"call\":\"printers.find\",\"params\":{\"query\":\"Zebra\"},\"timestamp\":1450000000}", json, "compact, key order call/params/timestamp");
        Check.Equal("f92f90b961f08a93ba29107da266ac5a4694bb2423aeb43eb4aa3fcd9d6027a0", QzProtocol.HashHex(json), "sha256 hex (sha256sum reference)");
        Check.True(!QzProtocol.NeedsSigned("getVersion") && QzProtocol.NeedsSigned("print"), "unsigned list");
        Check.True(QzProtocol.SignedJson("x", new JsonObject { ["n"] = "فارسی <&>" }, 1).Contains("فارسی <&>"), "no \\u escaping, like JSON.stringify");
    }

    [Test] public void OnlyLoopbackHostsAreAccepted()
    {
        foreach (var host in new[] { "example.com", "192.168.1.5", "localhost.qz.io", "0.0.0.0" })
            Check.Throws<ArgumentException>(() => new QzClient(new QzSettings(host), new NoQzSigner(), TimeProvider.System), host);
        foreach (var host in new[] { "localhost", "127.0.0.1", "::1" }) new QzClient(new QzSettings(host), new NoQzSigner(), TimeProvider.System).Dispose();
    }

    [Test] public void TlsPinOverridesChainErrorsAndNoPinRequiresACleanChain()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=qz-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var raw = cert.RawData; var pin = Convert.ToHexString(SHA256.HashData(raw));
        Check.True(QzTls.Validate(raw, SslPolicyErrors.RemoteCertificateChainErrors, pin), "pinned self-signed accepted");
        Check.True(!QzTls.Validate([1, 2, 3], SslPolicyErrors.None, pin), "other certificate refused even with a clean chain");
        Check.True(!QzTls.Validate(raw, SslPolicyErrors.RemoteCertificateChainErrors, null), "no pin + chain error refused");
        Check.True(QzTls.Validate(raw, SslPolicyErrors.None, null), "clean chain accepted");
    }

    [Test] public void SuccessfulPrintSendsHandshakeThenSignedPrintCall()
    {
        using var srv = new FakeQzServer(); var sg = new Signer();
        var outcome = Transport(srv, sg).Send(Rig.JobId(1), "Zebra A", PayloadKind.Pdf, Pdf);
        Check.Equal(QzSendOutcome.Delivered, outcome, "outcome");
        Check.Equal(3, srv.Received.Count, "getVersion, certificate, print");
        Check.Equal("getVersion", (string?)srv.Received[0]["call"], "first");
        Check.True(srv.Received[0]["signature"] is null, "getVersion is not signed");
        Check.True(((string?)srv.Received[1]["certificate"])!.Contains("BEGIN CERTIFICATE"), "certificate message");
        var p = srv.Received[2];
        Check.Equal("print", (string?)p["call"], "call");
        Check.Equal("Zebra A", (string?)p["params"]!["printer"]!["name"], "printer");
        var d = p["params"]!["data"]![0]!;
        Check.True((string?)d["type"] == "pixel" && (string?)d["format"] == "pdf" && (string?)d["flavor"] == "base64", "pdf item");
        Check.Sequence(Pdf, Convert.FromBase64String((string)d["data"]!), "pdf bytes untouched");
        var o = p["params"]!["options"]!;
        Check.Equal(2, (int)o["copies"]!, "copies from job"); Check.Equal(0, (int)o["density"]!, "pdf keeps vector path");
        Check.Equal("in", (string?)o["units"], "units"); Check.Equal(1.9685, (double)o["size"]!["width"]!, "50 mm in inches");
        Check.Equal("SHA512", (string?)p["signAlgorithm"], "algorithm"); Check.Equal(1, sg.Signed.Count, "one signature");
        var expected = QzProtocol.HashHex(QzProtocol.SignedJson("print", p["params"], (long)p["timestamp"]!));
        Check.Equal("sig:" + expected, (string?)p["signature"], "signature covers call+params+timestamp");
    }

    [Test] public void ImageAndHtmlMapping()
    {
        var png = QzProtocol.PrintParams("P", PayloadKind.Png, new byte[] { 1, 2, 3 }, "j", 1, 300, 50, 30, new RenderOptions(Rotation: 90, MarginMm: 2.54), false);
        var item = png["data"]![0]!;
        Check.True((string?)item["format"] == "image" && (string?)item["flavor"] == "base64", "image");
        Check.Equal(300, (int)png["options"]!["density"]!, "image gets declared dpi"); Check.Equal(90, (int)png["options"]!["rotation"]!, "rotation");
        Check.Equal(0.1, (double)png["options"]!["margins"]!, "margin in inches");
        var html = QzProtocol.PrintParams("P", PayloadKind.Html, "<html>سلام</html>"u8.ToArray(), "j", 1, 203, 50, 30, new RenderOptions(), false)["data"]![0]!;
        Check.True((string?)html["format"] == "html" && (string?)html["flavor"] == "plain" && ((string?)html["data"])!.Contains("سلام"), "html plain");
        Check.True((bool)QzProtocol.PrintParams("P", PayloadKind.Pdf, Pdf, "j", 1, 300, 50, 30, new RenderOptions(), true)["options"]!["rasterize"]!, "rasterize only when asked");
    }

    [Test] public void NothingSentOutcomesAreCertain()
    {
        var dead = new FakeQzServer(); var deadPort = dead.Port; dead.Dispose();
        Check.Equal(QzSendOutcome.NotConnected, Transport(dead, new Signer(), port: deadPort).Send(Rig.JobId(1), "P", PayloadKind.Pdf, Pdf), "nothing listening");
        using var srv = new FakeQzServer { Behaviour = FakeQzServer.Mode.DenyCertificate };
        Check.Equal(QzSendOutcome.NotConnected, Transport(srv, new Signer()).Send(Rig.JobId(1), "P", PayloadKind.Pdf, Pdf), "connection denied in handshake");
        Check.True(!srv.Received.Any(m => (string?)m["call"] == "print"), "no print call after denial");
        using var srv2 = new FakeQzServer();
        Check.Equal(QzSendOutcome.RefusedBeforeSend, Transport(srv2, new Signer { Fail = true }).Send(Rig.JobId(1), "P", PayloadKind.Pdf, Pdf), "signer failure");
        Check.True(!srv2.Received.Any(m => (string?)m["call"] == "print"), "print never sent");
    }

    [Test] public void AfterTheCallLeftEverythingButCleanSuccessIsUncertain()
    {
        foreach (var mode in new[] { FakeQzServer.Mode.ErrorReply, FakeQzServer.Mode.Silent, FakeQzServer.Mode.CloseOnPrint })
        {
            using var srv = new FakeQzServer { Behaviour = mode };
            Check.Equal(QzSendOutcome.SentNoReply, Transport(srv, new Signer(), timeoutSec: 1).Send(Rig.JobId(1), "P", PayloadKind.Pdf, Pdf), mode.ToString());
            Check.Equal(1, srv.Received.Count(m => (string?)m["call"] == "print"), mode + ": print was sent exactly once");
        }
    }
}
