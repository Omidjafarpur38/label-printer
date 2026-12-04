using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LabelPrinter.Agent.Core.Tests.Harness;
using LabelPrinter.Agent.Core.Updates;

namespace LabelPrinter.Agent.Core.Tests;

/// <summary>
/// Conformance with the owner's flow-release/1 contract. The contract bundle's fixtures are NOT copied into this
/// (public) repository: set LP_RELEASE_FIXTURES to the extracted bundle's fixtures directory to run the fixture cases.
/// The RFC 8032 vectors and the rule tests below run everywhere.
/// </summary>
public sealed class ReleaseContractTests
{
    private static byte[] Hex(string h) => Convert.FromHexString(h);

    [Test] public void Ed25519MatchesRfc8032Vectors()
    {
        // RFC 8032 §7.1 TEST 1 (empty message) and TEST 2 (one byte 0x72)
        Check.True(Ed25519.Verify(Hex("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a"),
            Hex("e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b"), []), "test 1");
        var pk2 = Hex("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c");
        var sig2 = Hex("92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00");
        Check.True(Ed25519.Verify(pk2, sig2, [0x72]), "test 2");
        Check.True(!Ed25519.Verify(pk2, sig2, [0x73]), "other message");
        var bad = (byte[])sig2.Clone(); bad[5] ^= 1;
        Check.True(!Ed25519.Verify(pk2, bad, [0x72]), "flipped bit in R");
        var bad2 = (byte[])sig2.Clone(); bad2[40] ^= 1;
        Check.True(!Ed25519.Verify(pk2, bad2, [0x72]), "flipped bit in S");
    }

    [Test] public void Ed25519RefusesMalformedInput()
    {
        var pk = Hex("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c");
        var sig = Hex("92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00");
        Check.True(!Ed25519.Verify(pk[..31], sig, [0x72]) && !Ed25519.Verify(pk, sig[..63], [0x72]), "lengths");
        // S >= L (add L to S): malleable signature must be refused
        var order = System.Numerics.BigInteger.Pow(2, 252) + System.Numerics.BigInteger.Parse("27742317777372353535851937790883648493");
        var s = new System.Numerics.BigInteger(sig.AsSpan(32), isUnsigned: true) + order;
        var mall = (byte[])sig.Clone(); s.TryWriteBytes(mall.AsSpan(32), out _, isUnsigned: true);
        Check.True(!Ed25519.Verify(pk, mall, [0x72]), "non-canonical S");
        Check.True(!Ed25519.Verify(new byte[32].Select((_, i) => (byte)(i == 0 ? 2 : 0xFF)).ToArray(), sig, [0x72]), "key that is not a curve point");
    }

    private static string? FixturesDir()
    {
        var d = Environment.GetEnvironmentVariable("LP_RELEASE_FIXTURES");
        return !string.IsNullOrEmpty(d) && Directory.Exists(d) ? d : null;
    }

    [Test] public void BundleFixturesProduceExactlyTheExpectedResults()
    {
        var dir = FixturesDir() ?? throw new SkipException("LP_RELEASE_FIXTURES not set (contract fixtures are not stored in this repository)");
        using var spec = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "cases.json")));
        var root = spec.RootElement;
        var pem = File.ReadAllText(Path.Combine(dir, root.GetProperty("trustAnchor").GetString()!));
        var spki = Convert.FromBase64String(string.Concat(pem.Split('\n').Where(l => !l.StartsWith("-----", StringComparison.Ordinal))).Trim());
        var pol = root.GetProperty("policy");
        Check.Equal(File.ReadAllText(Path.Combine(dir, "test-fingerprint.txt")).Trim(), FlowRelease.Fingerprint(spki), "fingerprint of the test key");
        var seen = 0;
        foreach (var c in root.GetProperty("cases").EnumerateArray())
        {
            var url = pol.GetProperty("manifestUrl").GetString()!;
            if (c.TryGetProperty("policyOverride", out var ov) && ov.TryGetProperty("manifestUrl", out var u)) url = u.GetString()!;
            var policy = new FlowPolicy(pol.GetProperty("product").GetString()!, pol.GetProperty("channel").GetString()!, pol.GetProperty("arch").GetString()!,
                pol.GetProperty("currentVersion").GetString()!, null, false, new Uri(url));
            var artifactName = c.TryGetProperty("artifactName", out var an) ? an.GetString()! : "Flow-harmless-test-artifact.txt";
            var art = File.ReadAllBytes(Path.Combine(dir, c.GetProperty("artifact").GetString()!));
            var got = "OK";
            try
            {
                var m = FlowRelease.VerifyManifest(File.ReadAllBytes(Path.Combine(dir, c.GetProperty("manifest").GetString()!)),
                    File.ReadAllText(Path.Combine(dir, c.GetProperty("sig").GetString()!)), [spki], policy);
                FlowRelease.CheckArtifact(m, artifactName, art.Length, Convert.ToHexStringLower(SHA256.HashData(art)));
            }
            catch (UpdateRejectedException ex) { got = ex.Code; }
            Check.Equal(c.GetProperty("expect").GetString()!, got, c.GetProperty("name").GetString()!);
            seen++;
        }
        Check.Equal(9, seen, "all nine manifest cases ran");
        // detached artifact signature: valid for the artifact, invalid for the tampered file
        var detached = File.ReadAllText(Path.Combine(dir, "artifact.sig"));
        FlowRelease.VerifyDetached(Path.Combine(dir, "Flow-harmless-test-artifact.txt"), detached, spki);
        Check.Equal("BAD_ARTIFACT_SIGNATURE", CodeOf(() => FlowRelease.VerifyDetached(Path.Combine(dir, "negative", "tampered-artifact.txt"), detached, spki)), "tampered file");
    }

    /// <summary>
    /// Interop with the release tool: LP_RELEASE_INTEROP = a directory holding what `flow-release.mjs build` wrote for a
    /// throw-away key (manifest, .sig, installer, installer .sig) plus anchor.pub.pem. Proves the node signer and the
    /// in-program verifier agree on canonical bytes and on Ed25519.
    /// </summary>
    [Test] public void ReleaseToolOutputVerifiesInsideTheProgram()
    {
        var dir = Environment.GetEnvironmentVariable("LP_RELEASE_INTEROP");
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) throw new SkipException("LP_RELEASE_INTEROP not set");
        var pem = File.ReadAllText(Path.Combine(dir, "anchor.pub.pem"));
        var spki = Convert.FromBase64String(string.Concat(pem.Split('\n').Where(l => !l.StartsWith("-----", StringComparison.Ordinal))).Trim());
        var bytes = File.ReadAllBytes(Path.Combine(dir, "flowprinter-beta-manifest.json"));
        var sig = File.ReadAllText(Path.Combine(dir, "flowprinter-beta-manifest.json.sig"));
        var m = FlowRelease.VerifyManifest(bytes, sig, [spki], new FlowPolicy("flowprinter", "beta", "win-x64", "0.2.5-exp.1", null, false, new Uri("https://x.invalid/m.json")));
        var art = FlowRelease.RequireArtifact(m, FlowRelease.ArtifactName(m.Version));
        var file = Path.Combine(dir, art.Name);
        FlowRelease.CheckArtifact(m, art.Name, new FileInfo(file).Length, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))));
        FlowRelease.VerifyDetached(file, File.ReadAllText(file + ".sig"), spki);
        Check.Equal(FlowRelease.Fingerprint(spki), m.KeyId!, "keyId in the manifest is the anchor's fingerprint");
    }

    private static string CodeOf(Action a)
    {
        try { a(); } catch (UpdateRejectedException ex) { return ex.Code; }
        return "ACCEPTED";
    }

    [Test] public void CanonicalFormMatchesJavaScriptJsonStringify()
    {
        string C(string json) { using var d = JsonDocument.Parse(json); return FlowRelease.Canonicalize(d.RootElement); }
        Check.Equal("{\"a\":1,\"b\":[true,null,\"x\"],\"c\":{\"d\":\"é\",\"e\":\"\\u0001\\n\"}}", C("{ \"c\" : {\"e\":\"\\u0001\\n\",\"d\":\"\\u00e9\"}, \"b\":[true,null,\"x\"], \"a\":1 }"), "sorted keys, no spaces, only controls escaped");
        Check.Equal("{\"k\":\"</script>&'\"}", C("{\"k\":\"</script>&'\"}"), "no HTML-safe escaping, like JSON.stringify");
        Check.True(CodeOfJson(() => C("{\"a\":1.5}")), "floats refused");
        Check.True(CodeOfJson(() => C("{\"a\":1,\"a\":2}")), "duplicate keys refused");
    }

    private static bool CodeOfJson(Action a) { try { a(); } catch (JsonException) { return true; } return false; }

    [Test] public void ProductionAnchorsNeverContainTheTestKey()
    {
        const string testFingerprint = "130524219c0329f293ee131c1c8a3839c5f09afb291d3835ba5de79bc94504aa";
        foreach (var ch in new[] { "beta", "stable" })
            foreach (var k in TrustedKeys.FlowAnchors(ch))
                Check.True(FlowRelease.Fingerprint(k) != testFingerprint, ch + " channel anchors the contract's TEST key");
        var beta = TrustedKeys.FlowAnchors("beta").Select(FlowRelease.Fingerprint).ToHashSet();
        Check.True(!TrustedKeys.FlowAnchors("stable").Select(FlowRelease.Fingerprint).Any(beta.Contains), "stable and beta never share an anchor");
        Check.Equal("flowprinter", FlowRelease.Product, "contract product id");
    }

    private static string RepoFile(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "LabelPrinter.slnx"))) dir = Path.GetDirectoryName(dir);
        if (dir is null) throw new SkipException("repository root not found");
        return File.ReadAllText(Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar)));
    }

    [Test] public void TheOnlyVerifierIsTheExactlyPinnedBouncyCastlePackageWithNoFallback()
    {
        var src = RepoFile("src/LabelPrinter.Agent.Core/Updates/Ed25519.cs");
        Check.True(src.Contains("Org.BouncyCastle.Math.EC.Rfc8032.Ed25519"), "verification is BouncyCastle's");
        Check.True(!src.Contains("BigInteger") && !src.Contains("InHouse") && !src.Contains("Fallback(") && !src.Contains("SHA512"), "no handwritten curve code, no second verifier, no fallback in the production class");
        Check.True(RepoFile("src/LabelPrinter.Agent.Core/LabelPrinter.Agent.Core.csproj").Contains("Include=\"BouncyCastle.Cryptography\" Version=\"[2.7.0]\""), "exact version pin, not a range");
        foreach (var lf in new[] { "src/LabelPrinter.Agent.Core", "src/LabelPrinter.Agent", "src/LabelPrinter.Agent.Background", "tests/LabelPrinter.Agent.Core.Tests" })
        {
            var lock_ = RepoFile(lf + "/packages.lock.json");
            Check.True(lock_.Contains("\"resolved\": \"2.7.0\"") && lock_.Contains("U+12df8UEWHgBi04YVf/Lgi2dy3SItlIYvHjjEVa/BngCQIzDCDRBk50DDByCfDvSbe5pRNFr3b7UrVK2kMcLw=="), lf + " lock file pins 2.7.0 with the reviewed content hash");
        }
        var notices = RepoFile("THIRD-PARTY-NOTICES.txt");
        Check.True(notices.Contains("BouncyCastle.Cryptography 2.7.0") && notices.Contains("MIT License") && !notices.Contains("no NuGet package dependencies"), "third-party notice names the package, version and licence");
    }

    [Test] public void AnOversizedFileIsRefusedBeforeAnyBufferIsAllocated()
    {
        var path = Path.Combine(Path.GetTempPath(), "lp-oversize-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var fs = File.Create(path)) fs.SetLength(64L * 1024 * 1024); // sparse: no real I/O
            var k = TestEd25519.NewKey();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var code = CodeOf(() => FlowRelease.VerifyDetached(path, TestEd25519.SignBase64(k.Seed, []), k.Spki, maxBytes: 1024 * 1024));
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Check.Equal("BAD_SIZE", code, "a file above the signed size is refused");
            Check.True(allocated < 1024 * 1024, $"nothing near the 64 MB file size was allocated before refusing (allocated {allocated} bytes)");
        }
        finally { File.Delete(path); }
    }

    [Test] public void VerifyingAFileUsesOneFullSizeBufferAndNoSecondCopy()
    {
        var path = Path.Combine(Path.GetTempPath(), "lp-onebuffer-" + Guid.NewGuid().ToString("N"));
        try
        {
            const int size = 24 * 1024 * 1024;
            var data = RandomNumberGenerator.GetBytes(size);
            File.WriteAllBytes(path, data);
            var k = TestEd25519.NewKey();
            var sig = TestEd25519.Sign(k.Seed, data);
            data = null!; GC.Collect();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var ok = Ed25519.VerifyFile(k.Pub, sig, path, size);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Check.True(ok, "valid detached signature over the file");
            Check.True(allocated >= size && allocated < size + 1024 * 1024, $"exactly one file-sized array (+<1 MB overhead): allocated {allocated} bytes for {size}");
            File.AppendAllText(path, "x");
            Check.True(CodeOf(() => FlowRelease.VerifyDetached(path, Convert.ToBase64String(sig), k.Spki, maxBytes: size)) == "BAD_SIZE", "a file that grew beyond the signed size is refused");
            var tampered = RandomNumberGenerator.GetBytes(size); File.WriteAllBytes(path, tampered);
            Check.True(!Ed25519.VerifyFile(k.Pub, sig, path, size), "different bytes of the same size do not verify");
        }
        finally { File.Delete(path); }
    }

    /// <summary>Peak memory of verifying an installer-sized file. Run alone in a fresh process: LP_PERF_DIR = a directory with the release tool's output for an ~80 MB installer.</summary>
    [Test] public void MeasuredPeakMemoryForAnInstallerSizedFile()
    {
        var dir = Environment.GetEnvironmentVariable("LP_PERF_DIR");
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) throw new SkipException("LP_PERF_DIR not set");
        var file = Directory.GetFiles(dir, "LabelPrinterAgent-*-setup.exe").Single();
        var pem = File.ReadAllText(Path.Combine(dir, "anchor.pub.pem"));
        var spki = Convert.FromBase64String(string.Concat(pem.Split('\n').Where(l => !l.StartsWith("-----", StringComparison.Ordinal))).Trim());
        var size = new FileInfo(file).Length;
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        var wsBefore = proc.WorkingSet64; var allocBefore = GC.GetTotalAllocatedBytes(true);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        FlowRelease.VerifyDetached(file, File.ReadAllText(file + ".sig"), spki, size);
        sw.Stop();
        proc.Refresh();
        var alloc = GC.GetTotalAllocatedBytes(true) - allocBefore;
        Console.WriteLine($"      file {size / 1048576.0:F1} MB: verified in {sw.ElapsedMilliseconds} ms; allocated {alloc / 1048576.0:F1} MB; working set before {wsBefore / 1048576.0:F0} MB, peak {proc.PeakWorkingSet64 / 1048576.0:F0} MB, peak-over-baseline {(proc.PeakWorkingSet64 - wsBefore) / 1048576.0:F0} MB");
        Check.True(alloc < size + 4L * 1024 * 1024, "one buffer: allocations stay within the file size plus 4 MB");
    }
}
