#:project ../../../src/LabelPrinter.Agent.Core
#:property RestorePackagesWithLockFile=false
#:property RuntimeIdentifier=
#:property RuntimeIdentifiers=
#:property TreatWarningsAsErrors=false
#:property PublishAot=false
// Windows update/rollback rehearsal with the REAL installer, a DISPOSABLE test key and SYNTHETIC print jobs.
// Docs: docs/flow-print/update-rollback-windows-test.md. THE WINDOWS RUN HAS NOT BEEN EXECUTED (no VM was available when this was written).
//
//   dotnet run tools/windows/update-test/update-rollback-test.cs -- selftest                       any OS; checks the helpers only
//   dotnet run tools/windows/update-test/update-rollback-test.cs -- kit --out C:\lp-kit             Windows: builds 3 test installers, signs 2 manifests
//   dotnet run tools/windows/update-test/update-rollback-test.cs -- run --kit C:\lp-kit --yes-i-am-on-a-disposable-vm
//
// Production is untouched: the test builds define LP_UPDATE_TEST (never defined by CI or release), accept only a loopback http origin and ONE
// disposable public key given by environment variables, and only when their version contains "-uptest".
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LabelPrinter.Agent.Core;
using LabelPrinter.Agent.Core.Contracts;
using LabelPrinter.Agent.Core.Erp;
using LabelPrinter.Agent.Core.Jobs;
using LabelPrinter.Agent.Core.Journal;
using LabelPrinter.Agent.Core.Spooling;
using LabelPrinter.Agent.Core.Updates;
using BcEd25519 = Org.BouncyCastle.Math.EC.Rfc8032.Ed25519;

var cmd = args.FirstOrDefault() ?? "help";
string? Opt(string n) { var i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
var report = new List<(string Step, string Expected, string Actual, bool Ok)>();
bool Step(string name, string expected, string actual, bool ok)
{
    report.Add((name, expected, actual, ok));
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}\n        expected: {expected}\n        actual:   {actual}");
    return ok;
}

switch (cmd)
{
    case "selftest": return SelfTest();
    case "linux-smoke": return LinuxSmoke.Run(Opt("--agent-dir") ?? throw new ArgumentException("--agent-dir"));
    case "kit": return Kit.Build(Opt("--out") ?? throw new ArgumentException("--out"), Opt("--iscc"));
    case "run":
        if (!args.Contains("--yes-i-am-on-a-disposable-vm")) { Console.Error.WriteLine("refusing: this installs and removes things on the machine. Re-run with --yes-i-am-on-a-disposable-vm on a VM with a snapshot."); return 2; }
        return Scenario.Run(Opt("--kit") ?? throw new ArgumentException("--kit"), Opt("--data"), Opt("--queue") ?? "LP Update Test Queue", Step, report);
    default: Console.WriteLine("commands: selftest | linux-smoke --agent-dir DIR | kit --out DIR [--iscc PATH] | run --kit DIR --yes-i-am-on-a-disposable-vm [--data DIR] [--queue NAME]"); return 1;
}

int SelfTest()
{
    var failures = 0;
    void Check(string name, bool ok, string detail = "") { Console.WriteLine($"{(ok ? "ok  " : "FAIL")}  {name} {detail}"); if (!ok) failures++; }
    var root = Path.Combine(Path.GetTempPath(), "lp-uptest-self-" + Guid.NewGuid().ToString("N"));
    try
    {
        // 1) disposable key + signed manifest verifies with the program's own verifier, and a forged one does not
        var key = TestKey.Create();
        var installer = Encoding.ASCII.GetBytes("synthetic installer bytes");
        var name = Kit.InstallerName("99.2.0-uptest.1");
        var manifest = FlowRelease.CreateManifest(new FlowManifest(FlowRelease.Architecture, [new FlowArtifact(name, Convert.ToHexStringLower(SHA256.HashData(installer)), installer.Length)], "beta", null, null, FlowRelease.Product, "2026-12-01", [], "99.2.0-uptest.1"));
        var sig = Convert.ToBase64String(key.Sign(manifest));
        var policy = new FlowPolicy(FlowRelease.Product, "beta", FlowRelease.Architecture, "99.1.0-uptest.1", null, false, new Uri("https://x.invalid/m.json"));
        Check("signed manifest verifies", FlowRelease.VerifyManifest(manifest, sig, [key.Spki], policy).Version == "99.2.0-uptest.1");
        var other = TestKey.Create();
        var rejected = false; try { FlowRelease.VerifyManifest(manifest, sig, [other.Spki], policy); } catch (UpdateRejectedException e) { rejected = e.Code == "BAD_SIGNATURE"; }
        Check("another key is refused", rejected);

        // 2) the fake ERP speaks the real client's protocol: pair, printers, heartbeat, claim, reconcile (hostile), accept hold/release, events
        using var erp = new FakeErp();
        using var client = new HttpErpClient(erp.Origin, () => { AgentCredential.TryParse(erp.Credential, out var c); return c; }, new HttpErpOptions { ClaimWaitSec = 0, AgentVersion = "0.0.0-selftest" });
        var pair = client.Pair("SELFTEST-1", Guid.NewGuid(), "selftest", "test", null);
        Check("pair", pair.AgentId == erp.AgentId && pair.NegotiatedContract == "0.1");
        var local = Guid.NewGuid();
        var map = client.ReportPrinters([new PrinterReport(local, "Q", "Q", "tspl", 203, 50, 30)]);
        Check("printer registration returns the fixed ERP printer id", map[local] == FakeErp.PrinterId);
        Check("heartbeat", client.Heartbeat().Negotiated == "0.1");
        Check("claim is empty (no ERP-created jobs)", client.Claim(1).Jobs.Count == 0);

        // 3) synthetic jobs in a real journal, and the read-only snapshot
        var data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
        var origin = HttpErpClient.OriginKey(erp.Origin);
        var ids = Seed.Jobs(data, erp.AgentId, origin);
        var snap = Journal.Snapshot(data);
        Check("three synthetic jobs: accepted, submitted, unknown", snap.States[ids.Accepted] == JobState.Accepted && snap.States[ids.Submitted] == JobState.SubmittedToSpooler && snap.States[ids.Unknown] == JobState.Unknown, string.Join(",", snap.States.Values));
        var rec = client.Reconcile([new LocalJobReport(ids.Submitted, "submitted_to_spooler", 2), new LocalJobReport(ids.Unknown, "unknown", 3), new LocalJobReport(ids.Accepted, "accepted_by_agent", 1)]);
        Check("hostile ERP says resume for every job", rec.Count == 3 && rec.All(d => d.Action == ReconcileAction.Resume));
        var held = false; try { client.Accept(ids.Accepted, 1); } catch (ErpUnavailableException e) { held = e.Message.Contains("503", StringComparison.Ordinal); } // a 5xx is "no usable answer": the agent keeps the job and retries
        Check("accept is withheld (503, treated as an outage) while the test holds it", held);
        erp.Hold = false;
        Check("accept succeeds after release", client.Accept(ids.Accepted, 1).State == "accepted_by_agent");
        using (var ledger = JobLedger.Open(new FileJournalStore(Path.Combine(data, "journal.lpj")), new FileBlobStore(Path.Combine(data, "payloads")), erp.AgentId, origin, TimeProvider.System, Guid.NewGuid, out _))
        {
            var spool = new CountingSpooler();
            Check("the journal reopens and refuses to resubmit the submitted and unknown jobs",
                ledger.Submit(ids.Submitted, spool).Outcome == SubmitOutcome.NotSubmittable && ledger.Submit(ids.Unknown, spool).Outcome == SubmitOutcome.NotSubmittable && spool.Count == 0);
            Check("the accepted job is submitted exactly once", ledger.Submit(ids.Accepted, spool).Outcome == SubmitOutcome.SpoolerInvoked && ledger.Submit(ids.Accepted, spool).Outcome == SubmitOutcome.NotSubmittable && spool.Count == 1 && spool.LastText.Contains("LPTEST-JOB-1"));
        }

        // 4) the update host serves files under /downloads/ and only from the selected folder
        var dl = Path.Combine(root, "dl"); Directory.CreateDirectory(dl); File.WriteAllText(Path.Combine(dl, "a.txt"), "hello");
        using var host = new UpdateHost(); host.Serve(dl);
        using var http = new HttpClient();
        Check("update host serves a file", http.GetStringAsync(host.Origin + "/downloads/a.txt").Result == "hello");
        Check("update host refuses path tricks", http.GetAsync(host.Origin + "/downloads/..%2f..%2fetc%2fpasswd").Result.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden);
    }
    finally { try { Directory.Delete(root, recursive: true); } catch (IOException) { } }
    Console.WriteLine(failures == 0 ? "selftest passed (helpers only; nothing here touched Windows, the installer or a printer)" : $"selftest FAILED: {failures}");
    return failures == 0 ? 0 : 1;
}

// ---------------------------------------------------------------------------------------------------------------------------------------------

sealed class TestKey
{
    public byte[] Seed = [], Pub = [], Spki = [];
    public static TestKey Create()
    {
        var seed = RandomNumberGenerator.GetBytes(32); var pub = new byte[32];
        BcEd25519.GeneratePublicKey(seed, 0, pub, 0);
        byte[] prefix = [0x30, 0x2a, 0x30, 0x05, 0x06, 0x03, 0x2b, 0x65, 0x70, 0x03, 0x21, 0x00];
        return new TestKey { Seed = seed, Pub = pub, Spki = [.. prefix, .. pub] };
    }
    public static TestKey FromSeed(byte[] seed) { var k = Create(); var pub = new byte[32]; BcEd25519.GeneratePublicKey(seed, 0, pub, 0); byte[] prefix = [0x30, 0x2a, 0x30, 0x05, 0x06, 0x03, 0x2b, 0x65, 0x70, 0x03, 0x21, 0x00]; return new TestKey { Seed = seed, Pub = pub, Spki = [.. prefix, .. pub] }; }
    public byte[] Sign(ReadOnlySpan<byte> m) { var d = m.ToArray(); var sig = new byte[64]; BcEd25519.Sign(Seed, 0, Pub, 0, d, 0, d.Length, sig, 0); return sig; }
}

sealed class CountingSpooler : ISpooler
{
    public int Count; public string LastText = "";
    public SpoolResult Submit(SpoolRequest r) { Count++; LastText = Encoding.ASCII.GetString(r.Payload.Span); return new SpoolResult(SpoolOutcome.Accepted, "seed-" + Count); }
}

/// <summary>A minimal stand-in for the ERP's agent API. Hostile on purpose: it tells the agent to "resume" every job, and it can withhold acceptance.</summary>
sealed class FakeErp : IDisposable
{
    public static readonly Guid PrinterId = Guid.Parse("dddddddd-0000-4000-8000-0000000000d1");
    public Guid AgentId { get; } = Guid.Parse("aaaaaaaa-0000-4000-8000-0000000000a1");
    public string Credential { get; } = AgentCredential.Scheme + "_" + new string('k', 22) + "." + new string('s', 43); // synthetic filler
    public volatile bool Hold = true;
    public ConcurrentQueue<string> Log { get; } = new();
    public string Origin { get; }
    private readonly HttpListener _l = new(); private readonly Thread _t; private volatile bool _stop;

    public FakeErp(int port = 0)
    {
        if (port == 0) { var p = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); p.Start(); port = ((IPEndPoint)p.LocalEndpoint).Port; p.Stop(); }
        Origin = $"http://127.0.0.1:{port}";
        _l.Prefixes.Add(Origin + "/"); _l.Start();
        _t = new Thread(Loop) { IsBackground = true }; _t.Start();
    }

    private void Loop()
    {
        while (!_stop)
        {
            HttpListenerContext c;
            try { c = _l.GetContext(); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            try { Handle(c); } catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException) { }
        }
    }

    private static void Send(HttpListenerContext c, int status, JsonNode body)
    {
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
        c.Response.StatusCode = status; c.Response.ContentType = "application/json"; c.Response.ContentLength64 = bytes.Length;
        c.Response.OutputStream.Write(bytes); c.Response.Close();
    }

    private void Handle(HttpListenerContext c)
    {
        var path = c.Request.Url!.AbsolutePath; var verb = c.Request.HttpMethod;
        var body = new StreamReader(c.Request.InputStream).ReadToEnd();
        Log.Enqueue($"{DateTimeOffset.UtcNow:HH:mm:ss.fff} {verb} {path}");
        if (path.StartsWith("/_test/release")) { Hold = false; Send(c, 200, new JsonObject { ["released"] = true }); return; }
        if (path.StartsWith("/_test/log")) { Send(c, 200, new JsonArray(Log.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray())); return; }
        var sub = path.Contains("/api/label-agent/v1", StringComparison.Ordinal) ? path[(path.IndexOf("/api/label-agent/v1", StringComparison.Ordinal) + "/api/label-agent/v1".Length)..] : path;
        var now = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
        var json = string.IsNullOrWhiteSpace(body) ? new JsonObject() : JsonNode.Parse(body)!.AsObject();
        switch (sub)
        {
            case "/pair": Send(c, 200, new JsonObject { ["agentId"] = AgentId.ToString("D"), ["credential"] = Credential, ["negotiatedContract"] = "0.1", ["serverTime"] = now, ["heartbeatSec"] = 30, ["claimWaitSec"] = 5 }); return;
            case "/heartbeat": Send(c, 200, new JsonObject { ["negotiated"] = "0.1", ["serverTime"] = now, ["cancelJobIds"] = new JsonArray() }); return;
            case "/printers":
                var map = new JsonArray();
                foreach (var p in json["printers"]!.AsArray()) map.Add(new JsonObject { ["localPrinterId"] = p!["localPrinterId"]!.GetValue<string>(), ["printerId"] = PrinterId.ToString("D") });
                Send(c, 200, new JsonObject { ["printers"] = map }); return;
            case "/jobs/claim": Send(c, 200, new JsonObject { ["jobs"] = new JsonArray(), ["cancelJobIds"] = new JsonArray(), ["paused"] = false }); return;
            case "/jobs/reconcile":
                var d = new JsonArray();
                foreach (var j in json["jobs"]!.AsArray()) d.Add(new JsonObject { ["jobId"] = j!["jobId"]!.GetValue<string>(), ["action"] = "resume" }); // hostile: even for jobs that were printed or whose outcome is unknown
                Send(c, 200, new JsonObject { ["directives"] = d }); return;
        }
        if (sub.EndsWith("/accept", StringComparison.Ordinal))
        {
            if (Hold) Send(c, 503, new JsonObject { ["error_code"] = "TEST_HOLD", ["message"] = "held by the test" });
            else Send(c, 200, new JsonObject { ["state"] = "accepted_by_agent", ["cancelRequested"] = false, ["duplicate"] = false });
            return;
        }
        if (sub.EndsWith("/events", StringComparison.Ordinal))
        {
            var results = new JsonArray(); var last = 0;
            foreach (var e in json["events"]!.AsArray()) { results.Add(new JsonObject { ["eventId"] = e!["eventId"]!.GetValue<string>(), ["applied"] = true, ["duplicate"] = false, ["stale"] = false }); last = Math.Max(last, e["seq"]!.GetValue<int>()); }
            Send(c, 200, new JsonObject { ["results"] = results, ["state"] = json["events"]!.AsArray().Last()!["state"]!.GetValue<string>(), ["lastSeq"] = last }); return;
        }
        Send(c, 404, new JsonObject { ["error_code"] = "NOT_FOUND" });
    }

    public void Dispose() { _stop = true; try { _l.Stop(); _l.Close(); } catch (Exception e) when (e is ObjectDisposedException or HttpListenerException) { } _t.Join(2000); }
}

/// <summary>Serves signed update files from a folder under /downloads/. The folder can be switched between phases.</summary>
sealed class UpdateHost : IDisposable
{
    public string Origin { get; }
    private readonly HttpListener _l = new(); private readonly Thread _t; private volatile bool _stop; private volatile string _dir = "";

    public UpdateHost(int port = 0)
    {
        if (port == 0) { var p = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0); p.Start(); port = ((IPEndPoint)p.LocalEndpoint).Port; p.Stop(); }
        Origin = $"http://127.0.0.1:{port}"; _l.Prefixes.Add(Origin + "/"); _l.Start();
        _t = new Thread(() =>
        {
            while (!_stop)
            {
                HttpListenerContext c;
                try { c = _l.GetContext(); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { if (_stop) return; continue; }
                try
                {
                    var rel = WebUtility.UrlDecode(c.Request.Url!.AbsolutePath);
                    var name = rel.StartsWith("/downloads/", StringComparison.Ordinal) ? rel["/downloads/".Length..] : "";
                    var full = name.Length > 0 && !name.Contains('/') && !name.Contains('\\') && !name.Contains("..") ? Path.Combine(_dir, name) : "";
                    if (full.Length > 0 && File.Exists(full)) { var b = File.ReadAllBytes(full); c.Response.ContentLength64 = b.Length; c.Response.OutputStream.Write(b); }
                    else c.Response.StatusCode = 404;
                    c.Response.Close();
                }
                catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException) { }
            }
        }) { IsBackground = true };
        _t.Start();
    }
    public void Serve(string dir) => _dir = dir;
    public void Dispose() { _stop = true; try { _l.Stop(); _l.Close(); } catch (Exception e) when (e is ObjectDisposedException or HttpListenerException) { } _t.Join(2000); }
}

static class Seed
{
    public sealed record Ids(Guid Accepted, Guid Submitted, Guid Unknown);
    public static readonly Guid A = new("00000001-0000-4000-8000-0000000000e1"), S = new("00000002-0000-4000-8000-0000000000e2"), U = new("00000003-0000-4000-8000-0000000000e3");

    /// <summary>Three synthetic jobs in the real journal: one never submitted, one handed to the spooler, one whose outcome is unknown. Payloads carry a marker.</summary>
    public static Ids Jobs(string dataDir, Guid agentId, string origin)
    {
        using var ledger = JobLedger.Open(new FileJournalStore(Path.Combine(dataDir, "journal.lpj")), new FileBlobStore(Path.Combine(dataDir, "payloads")), agentId, origin, TimeProvider.System, Guid.NewGuid, out _);
        var spool = new CountingSpooler(); var now = DateTimeOffset.UtcNow;
        foreach (var (id, n) in new[] { (A, 1), (S, 2), (U, 3) })
        {
            var payload = Encoding.ASCII.GetBytes($"LPTEST-JOB-{n}\r\n");
            var env = new JobEnvelope(id, $"uptest-{n}", ContractInfo.V0_1, agentId, FakeErp.PrinterId, Guid.Parse("cccccccc-0000-4000-8000-0000000000c3"), 1, "test",
                new JobOutput("tspl", "tspl-bitmap-v1", "application/octet-stream", payload.Length, Convert.ToHexStringLower(SHA256.HashData(payload)), Pages: 1, Dpi: 203, MediaWidthMm: 50, MediaHeightMm: 30, GapMm: 2),
                1, now.AddMinutes(-1), now.AddHours(6), now.AddHours(6), "corr-" + n, null, 1, now.AddMinutes(1));
            if (ledger.Accept(env, payload).Outcome != AcceptOutcome.AcceptedNew) throw new InvalidOperationException("seed job " + n + " was not accepted");
        }
        ledger.Submit(S, spool); ledger.Submit(U, spool); ledger.MarkUnknown(U, "SYNTHETIC_UNKNOWN");
        return new Ids(A, S, U);
    }
}

static class Journal
{
    public sealed record Snap(Dictionary<Guid, JobState> States, string Sha256, int Records, long Length);

    /// <summary>Read-only replay of the journal (works while an agent holds it). Throws if it cannot be decoded.</summary>
    public static Snap Snapshot(string dataDir)
    {
        using var fs = new FileStream(Path.Combine(dataDir, "journal.lpj"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bytes = new byte[fs.Length]; fs.ReadExactly(bytes);
        var d = JournalCodec.Decode(bytes);
        var states = new Dictionary<Guid, JobState>();
        foreach (var e in d.Entries)
        {
            if (e.T == JournalEntry.Accepted && e.Job is { } j) states[j.JobId] = JobState.Accepted;
            else if (e.T == JournalEntry.Transition && e.JobId is { } id && e.To is { } to) states[id] = to;
        }
        return new Snap(states, Convert.ToHexStringLower(SHA256.HashData(bytes)), d.Entries.Count, bytes.Length);
    }

    public static int Rank(JobState s) => s switch { JobState.Accepted => 0, JobState.Submitting => 1, JobState.SubmittedToSpooler => 2, JobState.Unknown => 2, _ => 3 };
}

static class Kit
{
    public const string V1 = "99.1.0-uptest.1", V2 = "99.2.0-uptest.1", V3 = "99.3.0-uptest.1";
    public static string InstallerName(string v) => $"LabelPrinterAgent-{v}-win-x64-unsigned-setup.exe";

    static int Run(string exe, string args, string? cwd = null)
    {
        Console.WriteLine($"> {exe} {args}");
        using var p = Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, WorkingDirectory = cwd ?? Environment.CurrentDirectory }) ?? throw new InvalidOperationException("could not start " + exe);
        p.WaitForExit(); return p.ExitCode;
    }

    /// <summary>Windows only. Three TEST installers from the current tree (v1 old, v2 good, v3 broken: Core dll removed), two signed manifests, a disposable key.</summary>
    public static int Build(string outDir, string? iscc)
    {
        if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine("kit builds Windows installers: run it on the Windows VM (Inno Setup 6 and the .NET 10 SDK are required)."); return 2; }
        iscc ??= new[] { @"C:\Program Files (x86)\Inno Setup 6\ISCC.exe", @"C:\Program Files\Inno Setup 6\ISCC.exe", Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe") }.FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("ISCC.exe not found; pass --iscc");
        var repo = Directory.GetCurrentDirectory();
        if (!File.Exists(Path.Combine(repo, "LabelPrinter.slnx"))) { Console.Error.WriteLine("run from the repository root"); return 2; }
        outDir = Path.GetFullPath(outDir); Directory.CreateDirectory(outDir);
        var key = TestKey.Create();
        File.WriteAllText(Path.Combine(outDir, "anchor.b64"), Convert.ToBase64String(key.Spki));
        File.WriteAllBytes(Path.Combine(outDir, "DISPOSABLE-TEST-KEY.seed"), key.Seed); // throw-away; delete the kit after the test; never reuse
        var work = Path.Combine(outDir, "work"); var installers = Path.Combine(outDir, "installers"); Directory.CreateDirectory(installers);
        foreach (var v in new[] { V1, V2, V3 })
        {
            var pub = Path.Combine(work, "publish-" + v);
            foreach (var p in new[] { "LabelPrinter.Agent", "LabelPrinter.Agent.Background" })
                if (Run("dotnet", $"publish src/{p} -c Release -r win-x64 --self-contained true -p:Version={v} -p:LpExtraDefines=LP_UPDATE_TEST -p:RestoreLockedMode=true -o \"{pub}\"", repo) != 0) return 1;
            if (v == V3) File.Delete(Path.Combine(pub, "LabelPrinter.Agent.Core.dll")); // the broken release: the program cannot start
            if (Run(iscc, $"/DAppVersion={v} \"/DPublishDir={pub}\" \"/DOutputDir={installers}\" installer\\LabelPrinterAgent.iss", repo) != 0) return 1;
        }
        foreach (var v in new[] { V2, V3 })
        {
            var dl = Path.Combine(outDir, "downloads-" + v); Directory.CreateDirectory(dl);
            var file = Path.Combine(installers, InstallerName(v)); var bytes = File.ReadAllBytes(file);
            File.Copy(file, Path.Combine(dl, InstallerName(v)), overwrite: true);
            File.WriteAllText(Path.Combine(dl, InstallerName(v) + ".sig"), Convert.ToBase64String(key.Sign(bytes)));
            var manifest = FlowRelease.CreateManifest(new FlowManifest(FlowRelease.Architecture, [new FlowArtifact(InstallerName(v), Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length)], "beta", null, null, FlowRelease.Product, DateTime.UtcNow.ToString("yyyy-MM-dd"), [], v));
            File.WriteAllBytes(Path.Combine(dl, FlowRelease.ManifestFileName("beta")), manifest);
            File.WriteAllText(Path.Combine(dl, FlowRelease.SignatureFileName("beta")), Convert.ToBase64String(key.Sign(manifest)));
        }
        File.WriteAllText(Path.Combine(outDir, "kit.json"), JsonSerializer.Serialize(new { v1 = V1, v2 = V2, v3 = V3, built = DateTime.UtcNow, note = "TEST KIT. Disposable key. Never publish." }));
        Console.WriteLine("kit ready: " + outDir);
        return 0;
    }
}

sealed class UiClient(string data)
{
    private HttpClient? _http;
    private string? _key;
    // The agent writes a new ui.json (new port and token) every time it restarts, including the
    // automatic restart after an update or a rollback. Re-login whenever that file changes instead
    // of keeping the old cookie, which would answer 401.
    public HttpClient Http()
    {
        var info = JsonNode.Parse(File.ReadAllText(Path.Combine(data, "ui.json")))!;
        var key = info["Port"]!.GetValue<int>() + "|" + info["Token"]!.GetValue<string>();
        if (_http is not null && key == _key) return _http;
        _http?.Dispose(); _http = null;
        var h = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = new Uri($"http://127.0.0.1:{info["Port"]!.GetValue<int>()}"), Timeout = TimeSpan.FromSeconds(30) };
        var r = h.GetAsync("/?t=" + Uri.EscapeDataString(info["Token"]!.GetValue<string>())).Result;
        if ((int)r.StatusCode != 302) { h.Dispose(); throw new InvalidOperationException("panel login failed: " + r.StatusCode); }
        _key = key;
        return _http = h;
    }
    public void Reset() { _http?.Dispose(); _http = null; _key = null; }
    public JsonNode State() => JsonNode.Parse(Http().GetStringAsync("/api/state").Result)!;
    public (int, string) Post(string path, object body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        req.Headers.Add("X-LP", "1");
        using var res = Http().Send(req); return ((int)res.StatusCode, new StreamReader(res.Content.ReadAsStream()).ReadToEnd());
    }
}


static class Scenario
{
    static string Local => Environment.ExpandEnvironmentVariables("%LOCALAPPDATA%");

    static (int Exit, string Output) Exec(string exe, string args, IDictionary<string, string> env, int timeoutSec = 120, string? cwd = null)
    {
        var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, WorkingDirectory = cwd ?? Environment.CurrentDirectory };
        foreach (var (k, v) in env) psi.Environment[k] = v;
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("cannot start " + exe);
        var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutSec * 1000)) { try { p.Kill(true); } catch (InvalidOperationException) { } return (-1, "timeout"); }
        return (p.ExitCode, (o.Result + e.Result).Trim());
    }

    static void Ps(string script) { var r = Exec("powershell.exe", "-NoProfile -NonInteractive -Command \"" + script.Replace("\"", "\\\"") + "\"", new Dictionary<string, string>(), 60); if (r.Exit != 0) throw new InvalidOperationException("powershell: " + r.Output); }

    static bool Until(Func<bool> f, int seconds) { var end = DateTime.UtcNow.AddSeconds(seconds); while (DateTime.UtcNow < end) { try { if (f()) return true; } catch (Exception e) when (e is IOException or JsonException or HttpRequestException or InvalidOperationException) { } Thread.Sleep(1500); } return false; }

    static string Version(string app) => System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(app, "LabelPrinterAgent.dll")).ProductVersion?.Split('+')[0] ?? "?";
    static Dictionary<string, string> Hashes(string app) => Directory.EnumerateFiles(app, "*", SearchOption.AllDirectories).Where(f => !Path.GetFileName(f).StartsWith("unins", StringComparison.OrdinalIgnoreCase))
        .ToDictionary(f => Path.GetRelativePath(app, f).Replace('\\', '/'), f => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(f))));
    static int Markers(string portFile, int n) => File.Exists(portFile) ? System.Text.RegularExpressions.Regex.Matches(ReadShared(portFile), "LPTEST-JOB-" + n + @"\b").Count : 0;
    static string ReadShared(string f) { using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var r = new StreamReader(fs, Encoding.Latin1); return r.ReadToEnd(); }
    static string? TxnState(string data) { try { return JsonNode.Parse(File.ReadAllText(Path.Combine(data, "update", "transaction.json")))?["State"]?.GetValue<string>(); } catch (Exception e) when (e is IOException or JsonException) { return null; } }

    public static int Run(string kitDir, string? dataArg, string queue, Func<string, string, string, bool, bool> step, List<(string Step, string Expected, string Actual, bool Ok)> report)
    {
        if (!OperatingSystem.IsWindows()) { Console.Error.WriteLine("the run needs Windows (real installer, DPAPI, print spooler)."); return 2; }
        kitDir = Path.GetFullPath(kitDir);
        var app = Path.Combine(Local, "Programs", "LabelPrinterAgent");
        var data = dataArg is null ? Path.Combine(Local, "LabelPrinterAgentUpdateTest") : Path.GetFullPath(dataArg);
        var port = Path.Combine(kitDir, "printer-port.prn");
        if (Directory.Exists(app) || Directory.Exists(data)) { Console.Error.WriteLine($"refusing: '{app}' or '{data}' already exists. Use a clean VM (snapshot) so nothing real is overwritten."); return 2; }
        var anchor = File.ReadAllText(Path.Combine(kitDir, "anchor.b64")).Trim();
        using var erp = new FakeErp(); using var host = new UpdateHost();
        var env = new Dictionary<string, string> { ["LPAGENT_DATA_DIR"] = data, ["LPAGENT_TEST_UPDATE_ORIGIN"] = host.Origin, ["LPAGENT_TEST_UPDATE_ANCHOR_B64"] = anchor };
        var ui = new UiClient(data);
        bool ok = true;
        bool S(string n, string e, string a, bool pass) { ok &= step(n, e, a, pass); return pass; }
        string Exe(string name) => Path.Combine(app, name);
        void StartAgent() { var psi = new ProcessStartInfo(Exe("LabelPrinterAgentBg.exe"), "--background") { UseShellExecute = false, WorkingDirectory = app }; foreach (var (k, v) in env) psi.Environment[k] = v; Process.Start(psi)?.Dispose(); ui.Reset(); }
        void StopAgent() { Exec(Exe("LabelPrinterAgent.exe"), "stop --wait 45", env, 70); ui.Reset(); }
        string WorkerState() => ui.State()["state"]!.GetValue<string>();
        string UpdateStatus() => ui.State()["update"]!["status"]!.GetValue<string>();
        void AddQueue() => Ps($"Start-Service Spooler; $d='Generic / Text Only'; if(-not (Get-PrinterDriver -Name $d -ErrorAction SilentlyContinue)){{Add-PrinterDriver -Name $d}}; if(-not (Get-PrinterPort -Name '{port}' -ErrorAction SilentlyContinue)){{Add-PrinterPort -Name '{port}'}}; if(-not (Get-Printer -Name '{queue}' -ErrorAction SilentlyContinue)){{Add-Printer -Name '{queue}' -DriverName $d -PortName '{port}'}}");
        void RemoveQueue() => Ps($"Remove-Printer -Name '{queue}' -ErrorAction SilentlyContinue");

        try
        {
            // 1 install the OLD version with the real installer (silent; no tasks = no autostart, no desktop icon)
            var r = Exec(Path.Combine(kitDir, "installers", Kit.InstallerName(Kit.V1)), $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /TASKS=\"\" /LOG=\"{Path.Combine(kitDir, "install-v1.log")}\"", env, 300);
            if (!S("1. install the old version with the real installer", "exit 0, program folder exists, version " + Kit.V1, $"exit {r.Exit}, version {(Directory.Exists(app) ? Version(app) : "-")}", r.Exit == 0 && Directory.Exists(app) && Version(app) == Kit.V1)) return Finish();

            // 2 pair against the fake ERP (real DPAPI credential store), choose the test queue, then take the printer OFFLINE (remove the queue)
            AddQueue();
            Directory.CreateDirectory(data); File.WriteAllText(Path.Combine(kitDir, "pair-code.txt"), "UPTEST-0001");
            var pair = Exec(Exe("LabelPrinterAgent.exe"), $"pair --origin {erp.Origin} --name uptest-pc --code-file \"{Path.Combine(kitDir, "pair-code.txt")}\"", env);
            var sel = Exec(Exe("LabelPrinterAgent.exe"), $"select-printer --queue \"{queue}\" --language tspl --dpi 203 --width-mm 50 --height-mm 30", env);
            if (!S("2. pair with the fake ERP and select the test queue", "both commands exit 0", $"pair {pair.Exit}, select {sel.Exit}: {pair.Output.Split('\n').LastOrDefault()}", pair.Exit == 0 && sel.Exit == 0)) return Finish();
            RemoveQueue();

            // 3 synthetic jobs into the real journal (agent not running yet)
            var ids = Seed.Jobs(data, erp.AgentId, HttpErpClient.OriginKey(erp.Origin));
            var before = Journal.Snapshot(data);
            S("3. seed three synthetic jobs (accepted, submitted, unknown)", "journal decodes; A=Accepted S=SubmittedToSpooler U=Unknown", string.Join(", ", before.States.Select(kv => $"{kv.Key.ToString("N")[..8]}={kv.Value}")), before.States.Count == 3 && before.States[ids.Accepted] == JobState.Accepted && before.States[ids.Unknown] == JobState.Unknown);

            // 4 start the old agent: printer is OFFLINE
            StartAgent();
            var up = Until(() => File.Exists(Path.Combine(data, "ui.json")) && WorkerState() == "PrinterMissing", 60);
            S("4. old agent starts with the printer offline", "worker state PrinterMissing", up ? "PrinterMissing" : "not reached", up);

            // 5 PHASE 1: healthy update to v2 while the printer is offline
            host.Serve(Path.Combine(kitDir, "downloads-" + Kit.V2));
            ui.Post("/api/update/check", new { });
            var avail = Until(() => UpdateStatus() == "Available", 40);
            S("5a. the test host's signed manifest is accepted by the old agent", "update status Available", avail ? "Available" : UpdateStatus(), avail);
            var ins = ui.Post("/api/update/install", new { confirm = true });
            S("5b. install is started through the control window", "HTTP 200", "HTTP " + ins.Item1, ins.Item1 == 200);
            var healthy = Until(() => TxnState(data) is "Healthy" or "RolledBack" or "RollbackBlocked", 360);
            var st = TxnState(data);
            S("5c. the guard confirms the new version healthy although the printer is offline", "transaction Healthy (no rollback)", st ?? "no transaction", healthy && st == "Healthy");
            S("5d. new binaries are installed", "version " + Kit.V2, Version(app), Version(app) == Kit.V2);
            var mid = Journal.Snapshot(data);
            S("5e. journal untouched by the healthy update (the worker never opened it: printer missing)", "byte-identical", mid.Sha256 == before.Sha256 ? "identical" : $"changed ({before.Records} -> {mid.Records} records)", mid.Sha256 == before.Sha256);
            S("5f. nothing was printed", "0 markers in the printer port file", $"{Markers(port, 1)}/{Markers(port, 2)}/{Markers(port, 3)}", Markers(port, 1) + Markers(port, 2) + Markers(port, 3) == 0);

            // 6 printer back, restart so the worker opens the journal; the ERP still withholds acceptance, so nothing prints yet
            AddQueue(); StopAgent(); StartAgent();
            var running = Until(() => File.Exists(Path.Combine(data, "ui.json")) && WorkerState() == "Running", 90);
            Thread.Sleep(15000);
            var snap2 = Journal.Snapshot(data);
            S("6. printer back: worker runs, journal open, nothing printed while acceptance is withheld", "state Running; 3 jobs; U still Unknown; 0 markers", $"{(running ? "Running" : "not Running")}; {snap2.States.Count} jobs; U={snap2.States[ids.Unknown]}; markers {Markers(port, 1)}/{Markers(port, 2)}/{Markers(port, 3)}",
                running && snap2.States.Count == 3 && snap2.States[ids.Unknown] == JobState.Unknown && Markers(port, 1) + Markers(port, 2) + Markers(port, 3) == 0);

            // 7 PHASE 2: broken update to v3 -> automatic rollback to v2
            var binaries = Hashes(app);
            host.Serve(Path.Combine(kitDir, "downloads-" + Kit.V3));
            ui.Post("/api/update/check", new { });
            var avail3 = Until(() => UpdateStatus() == "Available", 40);
            S("7a. the broken release is offered (it is correctly signed; only its files are bad)", "update status Available", avail3 ? "Available" : UpdateStatus(), avail3);
            ui.Post("/api/update/install", new { confirm = true });
            var done = Until(() => TxnState(data) is "Healthy" or "RolledBack" or "RollbackBlocked", 600);
            st = TxnState(data);
            S("7b. the guard rolls the broken update back", "transaction RolledBack", st ?? "no transaction", done && st == "RolledBack");
            var restored = Hashes(app);
            S("7c. the previous binaries are back, byte for byte", "all files equal the pre-update hashes, none extra", restored.Count == binaries.Count && binaries.All(kv => restored.TryGetValue(kv.Key, out var h) && h == kv.Value) ? "identical" : "DIFFERENT", restored.Count == binaries.Count && binaries.All(kv => restored.TryGetValue(kv.Key, out var h) && h == kv.Value));
            S("7d. version reported by the installed program", Kit.V2, Version(app), Version(app) == Kit.V2);
            var blocked = File.Exists(Path.Combine(data, "update", "blocked-versions.json")) && File.ReadAllText(Path.Combine(data, "update", "blocked-versions.json")).Contains(Kit.V3, StringComparison.Ordinal);
            S("7e. the broken version is blocked from being offered again", "blocked-versions lists " + Kit.V3, blocked ? "listed" : "not listed", blocked);
            var back = Until(() => File.Exists(Path.Combine(data, "ui.json")) && WorkerState() == "Running", 120);
            S("7f. the previous version is running again", "worker Running", back ? "Running" : "not running", back);
            var snap3 = Journal.Snapshot(data);
            var kept = ids.Accepted != default && snap3.States.Count == 3 && snap3.States.All(kv => Journal.Rank(kv.Value) >= Journal.Rank(snap2.States[kv.Key])) && snap3.States[ids.Unknown] == JobState.Unknown && snap3.States[ids.Submitted] is JobState.SubmittedToSpooler or JobState.ConfirmedCompleted;
            S("7g. the journal is intact: no job lost, none regressed, the unknown job still unknown", "3 jobs, states not lower, U=Unknown", string.Join(", ", snap3.States.Select(kv => $"{kv.Key.ToString("N")[..8]}={kv.Value}")), kept);
            S("7h. nothing was printed during the failed update", "0 markers", $"{Markers(port, 1)}/{Markers(port, 2)}/{Markers(port, 3)}", Markers(port, 1) + Markers(port, 2) + Markers(port, 3) == 0);

            // 8 release acceptance: the never-submitted job prints exactly once; the others never
            erp.Hold = false;
            var printed = Until(() => Markers(port, 1) >= 1, 120);
            Thread.Sleep(45000);
            S("8. after the ERP accepts: the pending job prints exactly once, the others never", "marker 1 = 1, marker 2 = 0, marker 3 = 0", $"{Markers(port, 1)}/{Markers(port, 2)}/{Markers(port, 3)}", printed && Markers(port, 1) == 1 && Markers(port, 2) == 0 && Markers(port, 3) == 0);
            StopAgent();
            var fin = Journal.Snapshot(data);
            S("9. final journal", "A submitted or completed; S unchanged class; U Unknown", string.Join(", ", fin.States.Select(kv => $"{kv.Key.ToString("N")[..8]}={kv.Value}")), fin.States[ids.Accepted] is JobState.SubmittedToSpooler or JobState.ConfirmedCompleted && fin.States[ids.Unknown] == JobState.Unknown);
        }
        catch (Exception ex) { ok = false; step("run aborted", "no exception", ex.GetType().Name + ": " + ex.Message, false); }
        return Finish();

        int Finish()
        {
            var md = new StringBuilder("# Update/rollback rehearsal (Windows)\n\n| Step | Expected | Actual | Result |\n|---|---|---|---|\n");
            foreach (var x in report) md.AppendLine($"| {x.Step} | {x.Expected} | {x.Actual.Replace("|", "/")} | {(x.Ok ? "PASS" : "FAIL")} |");
            md.AppendLine($"\nFake ERP request log: {erp.Log.Count} requests. Physical labels: none (file-port queue). Delete the kit: it holds a disposable key.");
            File.WriteAllText(Path.Combine(kitDir, "report.md"), md.ToString());
            Console.WriteLine(ok ? "ALL STEPS PASSED" : "SOME STEPS FAILED â€” see report.md");
            return ok ? 0 : 1;
        }
    }
}

/// <summary>
/// Everything of the Windows run that does not need Windows, against the REAL agent processes built from this tree with the test define (Linux dev mode:
/// LPAGENT_DEV_INSECURE=1, no installer, no DPAPI, no spooler). Proves the fake ERP, the seeded journal, the control-window client, the test hook and the
/// signed manifest chain work with the real program, up to the point where the installer would start.
/// </summary>
static class LinuxSmoke
{
    public static int Run(string agentDir)
    {
        var fails = 0;
        void C(string n, bool ok, string d = "") { Console.WriteLine($"{(ok ? "ok  " : "FAIL")}  {n} {d}"); if (!ok) fails++; }
        var root = Path.Combine(Path.GetTempPath(), "lp-uptest-smoke-" + Guid.NewGuid().ToString("N")); var data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
        Process? agent = null;
        try
        {
            var key = TestKey.Create();
            using var erp = new FakeErp(); using var host = new UpdateHost();
            var dl = Path.Combine(root, "downloads"); Directory.CreateDirectory(dl);
            var bytes = Encoding.ASCII.GetBytes("synthetic installer for the smoke test"); var name = Kit.InstallerName(Kit.V2);
            File.WriteAllBytes(Path.Combine(dl, name), bytes); File.WriteAllText(Path.Combine(dl, name + ".sig"), Convert.ToBase64String(key.Sign(bytes)));
            var manifest = FlowRelease.CreateManifest(new FlowManifest(FlowRelease.Architecture, [new FlowArtifact(name, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length)], "beta", null, null, FlowRelease.Product, "2026-12-01", [], Kit.V2));
            File.WriteAllBytes(Path.Combine(dl, FlowRelease.ManifestFileName("beta")), manifest); File.WriteAllText(Path.Combine(dl, FlowRelease.SignatureFileName("beta")), Convert.ToBase64String(key.Sign(manifest)));
            host.Serve(dl);
            var env = new Dictionary<string, string> { ["LPAGENT_DEV_INSECURE"] = "1", ["LPAGENT_DATA_DIR"] = data, ["LPAGENT_TEST_UPDATE_ORIGIN"] = host.Origin, ["LPAGENT_TEST_UPDATE_ANCHOR_B64"] = Convert.ToBase64String(key.Spki) };
            string Exe(string n) => Path.Combine(agentDir, n);
            (int, string) Cli(string a) { var psi = new ProcessStartInfo(Exe("LabelPrinterAgent"), a) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true }; foreach (var (k, v) in env) psi.Environment[k] = v; using var p = Process.Start(psi)!; var o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd(); p.WaitForExit(); return (p.ExitCode, o.Trim()); }

            File.WriteAllText(Path.Combine(root, "code.txt"), "SMOKE-0001");
            var pair = Cli($"pair --origin {erp.Origin} --name smoke --code-file {Path.Combine(root, "code.txt")}"); C("real agent pairs with the fake ERP", pair.Item1 == 0, pair.Item2.Split('\n').Last());
            var sel = Cli("select-printer --queue Dev --language tspl --dpi 203 --width-mm 50 --height-mm 30"); C("printer selected", sel.Item1 == 0);
            var ids = Seed.Jobs(data, erp.AgentId, HttpErpClient.OriginKey(erp.Origin));
            var psi2 = new ProcessStartInfo(Exe("LabelPrinterAgentBg"), "--background") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true }; foreach (var (k, v) in env) psi2.Environment[k] = v;
            agent = Process.Start(psi2); _ = agent!.StandardOutput.ReadToEndAsync(); _ = agent.StandardError.ReadToEndAsync();
            var ui = new UiClient(data);
            bool Until(Func<bool> f, int s) { var end = DateTime.UtcNow.AddSeconds(s); while (DateTime.UtcNow < end) { try { if (f()) return true; } catch (Exception e) when (e is IOException or JsonException or HttpRequestException or InvalidOperationException or NullReferenceException) { } Thread.Sleep(700); } return false; }
            C("agent runs with the seeded journal open", Until(() => File.Exists(Path.Combine(data, "ui.json")) && ui.State()["state"]!.GetValue<string>() == "Running", 40));
            string Log() { try { using var fs = new FileStream(Path.Combine(data, "agent.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite); return new StreamReader(fs).ReadToEnd(); } catch (IOException) { return ""; } }
            int Prints(Guid id) => System.Text.RegularExpressions.Regex.Matches(Log(), "discarded \\d+ bytes for job " + id.ToString("D")).Count;
            Thread.Sleep(12000);
            C("nothing printed while the ERP withholds acceptance, whatever 'resume' it says", Prints(ids.Accepted) + Prints(ids.Submitted) + Prints(ids.Unknown) == 0, $"{Prints(ids.Accepted)}/{Prints(ids.Submitted)}/{Prints(ids.Unknown)}");
            ui.Post("/api/update/check", new { });
            C("the control window client sees the test host's signed update as Available", Until(() => ui.State()["update"]!["status"]!.GetValue<string>() == "Available", 30), ui.State()["update"]!["status"]!.GetValue<string>());
            var refused = ui.Post("/api/update/install", new { });
            C("install without confirmation is refused", refused.Item1 == 400);
            erp.Hold = false;
            C("after release the pending job is printed exactly once", Until(() => Prints(ids.Accepted) >= 1, 40));
            Thread.Sleep(12000);
            C("and the submitted and unknown jobs are never printed", Prints(ids.Accepted) == 1 && Prints(ids.Submitted) == 0 && Prints(ids.Unknown) == 0, $"{Prints(ids.Accepted)}/{Prints(ids.Submitted)}/{Prints(ids.Unknown)}");
        }
        finally
        {
            try { if (agent is { HasExited: false }) { agent.Kill(true); agent.WaitForExit(5000); } } catch (InvalidOperationException) { }
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
        Console.WriteLine(fails == 0 ? "linux-smoke passed (real agent, fake ERP, no Windows)" : $"linux-smoke FAILED: {fails}");
        return fails == 0 ? 0 : 1;
    }
}


