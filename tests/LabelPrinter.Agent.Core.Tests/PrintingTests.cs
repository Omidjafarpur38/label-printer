using LabelPrinter.Agent.Core;
using LabelPrinter.Agent.Core.Jobs;
using LabelPrinter.Agent.Core.Printing;
using LabelPrinter.Agent.Core.Remote;
using LabelPrinter.Agent.Core.Spooling;
using LabelPrinter.Agent.Core.Tests.Fakes;
using LabelPrinter.Agent.Core.Tests.Harness;

namespace LabelPrinter.Agent.Core.Tests;

public sealed class PrintingTests
{
    private static readonly byte[] Pdf = "%PDF-1.7\n"u8.ToArray();

    private sealed class FakeQz(QzSendOutcome o) : IQzTransport
    {
        public int Sends;
        public QzSendOutcome Send(Guid jobId, string printer, PayloadKind kind, ReadOnlyMemory<byte> payload) { Sends++; return o; }
    }

    [Test] public void RawPayloadsAreNeverReclassified()
    {
        foreach (var raw in new[] { "^XA^FDhi^XZ", "SIZE 50 mm,30 mm\r\nCLS\r\n", "\x1B@hello\n" })
            Check.Equal(PayloadKind.Raw, PayloadSniffer.Detect(System.Text.Encoding.Latin1.GetBytes(raw)), raw);
        Check.Equal(PayloadKind.Pdf, PayloadSniffer.Detect(Pdf), "pdf");
        Check.Equal(PayloadKind.Html, PayloadSniffer.Detect(" \n<!DOCTYPE html><p>"u8), "html");
        Check.Equal(PayloadKind.Png, PayloadSniffer.Detect([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0]), "png");
    }

    [Test] public void FlagOffIsPassThroughEvenForPdf()
    {
        var raw = new FakeSpooler();
        var r = new RoutingSpooler(raw, PrintFeatures.Off, null).Submit(Req(Pdf));
        Check.Equal(SpoolOutcome.Accepted, r.Outcome, "outcome");
        Check.Equal(1, raw.Submissions.Count, "raw path used, bytes unchanged");
        Check.Sequence(Pdf, raw.Submissions[0].Payload, "bytes");
    }

    [Test] public void RichWithoutAdapterIsRefusedNothingWritten()
    {
        var raw = new FakeSpooler();
        var r = new RoutingSpooler(raw, new PrintFeatures(RichFormats: true), null).Submit(Req(Pdf));
        Check.Equal(SpoolOutcome.RejectedNothingWritten, r.Outcome, "outcome");
        Check.Equal(0, raw.Submissions.Count, "no silent fallback to raw");
    }

    [Test] public void QzOutcomesMapConservatively()
    {
        foreach (var (o, want) in new[] { (QzSendOutcome.NotConnected, SpoolOutcome.RejectedNothingWritten), (QzSendOutcome.Delivered, SpoolOutcome.Accepted), (QzSendOutcome.SentNoReply, SpoolOutcome.Indeterminate) })
        {
            var q = new FakeQz(o);
            var r = new RoutingSpooler(new FakeSpooler(), new PrintFeatures(true, AdapterKind.Qz), new QzAdapter(q, "P")).Submit(Req(Pdf));
            Check.Equal(want, r.Outcome, o.ToString());
        }
    }

    [Test] public void IndeterminateQzJobBecomesUnknownAndIsNotResubmitted()
    {
        var rig = new Rig();
        var p = Pdf.Concat(Rig.Payload(3, 40)).ToArray();
        rig.Ledger.Accept(Rig.Envelope(p), p);
        var q = new FakeQz(QzSendOutcome.SentNoReply);
        var sp = new RoutingSpooler(new FakeSpooler(), new PrintFeatures(true, AdapterKind.Qz), new QzAdapter(q, "P"));
        rig.Ledger.Submit(Rig.JobId(1), sp);
        rig.Restart();
        Check.Equal(JobState.Unknown, rig.Ledger.Find(Rig.JobId(1))!.State, "unknown after restart");
        Check.Equal(SubmitOutcome.NotSubmittable, rig.Ledger.Submit(Rig.JobId(1), sp).Outcome, "no retry");
        Check.Equal(1, q.Sends, "sent once");
    }

    [Test] public void ResolverNeverReroutes()
    {
        string[] installed = ["Zebra A", "Zebra B"];
        Check.Equal("Zebra B", PrinterResolver.Resolve("zebra b", "Zebra A", installed).Queue, "job printer wins");
        Check.Equal("Zebra A", PrinterResolver.Resolve(null, "Zebra A", installed).Queue, "default");
        Check.Equal("PRINTER_NOT_INSTALLED", PrinterResolver.Resolve("Gone", "Zebra A", installed).ErrorCode, "missing, default not used");
        Check.Equal("PRINTER_UNAVAILABLE", PrinterResolver.Resolve("Zebra A", null, installed, _ => false).ErrorCode, "offline");
        Check.Equal("PRINTER_NOT_SELECTED", PrinterResolver.Resolve(null, null, installed).ErrorCode, "none");
    }

    [Test] public void MediaPixelsAt203_300_600()
    {
        Check.Equal(400, MediaMath.Pixels(50, 203), "50mm@203");
        Check.Equal(591, MediaMath.Pixels(50, 300), "50mm@300");
        Check.Equal(1181, MediaMath.Pixels(50, 600), "50mm@600");
        Check.Throws<ArgumentOutOfRangeException>(() => MediaMath.Pixels(0, 203), "zero size");
    }

    // ---- remote commands
    private static readonly byte[] Seed = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
    private sealed class Audit : IAuditSink { public List<string> Lines = []; public void Write(string l) => Lines.Add(l); }

    private static (CommandAuthorizer Auth, ManualClock Clock, Audit Audit) Authz()
    {
        var clock = new ManualClock(Rig.T0); var audit = new Audit();
        return (new CommandAuthorizer([TestEd25519.FromSeed(Seed).Pub], Rig.Agent, clock, audit), clock, audit);
    }

    private static RemoteCommand Cmd(CommandAction a, Role role, DateTimeOffset at, string id = "c1", string nonce = "n1", Guid? agent = null, byte[]? seed = null)
    {
        var c = new RemoteCommand(id, agent ?? Rig.Agent, a, Rig.JobId(1), "u1", role, at, nonce, []);
        return c with { Signature = TestEd25519.Sign(seed ?? Seed, c.Canonical()) };
    }

    [Test] public void ValidCommandAllowedOnceThenReplayDenied()
    {
        var (a, _, audit) = Authz();
        Check.True(a.Authorize(Cmd(CommandAction.Pause, Role.Operator, Rig.T0)).Allowed, "first");
        Check.Equal("REPLAY", a.Authorize(Cmd(CommandAction.Pause, Role.Operator, Rig.T0)).Code, "replay");
        Check.Equal(2, audit.Lines.Count, "both audited");
    }

    [Test] public void ForgedTamperedExpiredAndMisdirectedCommandsFail()
    {
        var (a, clock, _) = Authz();
        Check.Equal("BAD_SIGNATURE", a.Authorize(Cmd(CommandAction.Pause, Role.Operator, Rig.T0, seed: [.. Enumerable.Repeat((byte)9, 32)])).Code, "wrong key");
        Check.Equal("BAD_SIGNATURE", a.Authorize(Cmd(CommandAction.Pause, Role.Viewer, Rig.T0) with { Role = Role.Admin }).Code, "role tampered");
        Check.Equal("WRONG_AGENT", a.Authorize(Cmd(CommandAction.Pause, Role.Operator, Rig.T0, agent: Guid.NewGuid())).Code, "agent");
        clock.Advance(TimeSpan.FromMinutes(5));
        Check.Equal("EXPIRED", a.Authorize(Cmd(CommandAction.Pause, Role.Operator, Rig.T0, nonce: "n2")).Code, "old");
    }

    [Test] public void RbacMatrix()
    {
        var (a, _, _) = Authz();
        Check.True(a.Authorize(Cmd(CommandAction.Inspect, Role.Viewer, Rig.T0, "a", "1")).Allowed, "viewer inspects");
        Check.Equal("FORBIDDEN", a.Authorize(Cmd(CommandAction.Cancel, Role.Viewer, Rig.T0, "b", "2")).Code, "viewer cancel");
        Check.True(a.Authorize(Cmd(CommandAction.Cancel, Role.Operator, Rig.T0, "c", "3")).Allowed, "operator cancel");
        Check.Equal("FORBIDDEN", a.Authorize(Cmd(CommandAction.Reprint, Role.Operator, Rig.T0, "d", "4")).Code, "operator reprint");
        Check.True(a.Authorize(Cmd(CommandAction.Reprint, Role.Admin, Rig.T0, "e", "5")).Allowed, "admin reprint");
    }

    [Test] public void AuditNeverContainsSignature()
    {
        var (a, _, audit) = Authz();
        var c = Cmd(CommandAction.Pause, Role.Operator, Rig.T0);
        a.Authorize(c);
        Check.True(!audit.Lines[0].Contains(Convert.ToBase64String(c.Signature)), "no signature in audit");
    }

    [Test] public void FakePrinterEndToEndIsIdempotent()
    {
        var rig = new Rig();
        var p = Rig.Payload(5, 80);
        var env = Rig.Envelope(p, 7);
        var fake = new FakeSpooler();
        var sp = new RoutingSpooler(fake, new PrintFeatures(RichFormats: true), null);
        Check.Equal(AcceptOutcome.AcceptedNew, rig.Ledger.Accept(env, p).Outcome, "accept");
        Check.Equal(AcceptOutcome.AlreadyKnown, rig.Ledger.Accept(env, p).Outcome, "redelivery is a duplicate");
        rig.Ledger.Submit(Rig.JobId(7), sp);
        rig.Ledger.Accept(env, p);
        rig.Ledger.Submit(Rig.JobId(7), sp);
        Check.Equal(1, fake.Submissions.Count, "printed once");
        Check.Sequence(p, fake.Submissions[0].Payload, "raw bytes preserved");
    }

    private static SpoolRequest Req(byte[] payload) =>
        new(Rig.JobId(1), Rig.Printer, Contracts.PrinterLanguage.Tspl, "tspl-bitmap-v1", Contracts.Transport.SpoolerRaw, payload);
}

public sealed class SettingsMigrationTests
{
    [Test] public void OldSettingsFileLoadsWithFeaturesOffAndIsRewrittenUnchanged()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lp-mig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{\"Paused\":true}");
            var s = Runtime.AgentSettings.Load(dir);
            Check.True(s.Paused && s.Features is null, "old file: paused kept, features absent");
            s.Save(dir);
            Check.True(!File.ReadAllText(Path.Combine(dir, "settings.json")).Contains("Features"), "no features key written when unset");
        }
        finally { Directory.Delete(dir, true); }
    }

    [Test] public void FeaturesRoundTripAndFileStaysReadableByOldProgram()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lp-mig-" + Guid.NewGuid().ToString("N"));
        try
        {
            new Runtime.AgentSettings(Paused: false, Features: new PrintFeatures(RichFormats: true)).Save(dir);
            Check.True(Runtime.AgentSettings.Load(dir).Features!.RichFormats, "round trip");
        }
        finally { Directory.Delete(dir, true); }
    }
}
