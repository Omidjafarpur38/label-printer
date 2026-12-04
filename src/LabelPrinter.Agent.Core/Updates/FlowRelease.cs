using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LabelPrinter.Agent.Core.Updates;

public sealed record FlowArtifact(string Name, string Sha256, long Size);

public sealed record FlowManifest(
    string Arch, IReadOnlyList<FlowArtifact> Artifacts, string Channel, string? KeyId, string? MinHostVersion,
    string Product, string PublishedAt, IReadOnlyList<string> RevokedVersions, string Version)
{
    /// <summary>Index into the anchor list of the key that verified the manifest (used again for detached signatures).</summary>
    public int AnchorIndex { get; init; }
}

public sealed record FlowPolicy(string Product, string Channel, string Arch, string InstalledVersion, string? HostVersion,
    bool AllowDowngrade, Uri ManifestUrl, bool AllowLoopbackHttp = false);

/// <summary>
/// flow-release/1 (the owner's release contract, bundle flow-release-contract-handoff-v1): Ed25519 over the exact
/// canonical manifest bytes, product/channel/arch bound, revocation, downgrade refusal, per-artifact size/hash and a
/// detached artifact signature. Checks run in the contract's order (CONTRACT.md §4) and the first failure wins.
/// Nothing in the manifest is parsed before the signature verifies.
/// </summary>
public static class FlowRelease
{
    public const string Product = "flowprinter"; // contract identifier; not a display name
    public const string Architecture = "win-x64";
    public const int MaxManifestBytes = 32 * 1024;
    public const int MaxArtifacts = 16;
    public const int MaxRevoked = 256;
    private static readonly Regex Sha = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex SemVer = new(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z.-]+))?$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string ArtifactName(string version) => UpdateManifest.InstallerFileName(version);
    public static string ManifestFileName(string channel) => $"flowprinter-{channel}-manifest.json";
    public static string SignatureFileName(string channel) => ManifestFileName(channel) + ".sig";

    public static string Fingerprint(byte[] spki) => Convert.ToHexStringLower(SHA256.HashData(spki));

    private static UpdateRejectedException Fail(string code, string message = "") => new(code, string.IsNullOrEmpty(message) ? code : message);

    private static byte[] DecodeSignature(string text)
    {
        try { var s = Convert.FromBase64String(text.Trim()); return s.Length == 64 ? s : []; }
        catch (FormatException) { return []; }
    }

    public static FlowManifest VerifyManifest(byte[] manifestBytes, string signatureBase64, IReadOnlyList<byte[]> anchorsSpki, FlowPolicy policy)
    {
        // 1 transport
        var secure = policy.ManifestUrl.Scheme == Uri.UriSchemeHttps || (policy.AllowLoopbackHttp && policy.ManifestUrl.IsLoopback && policy.ManifestUrl.Scheme == Uri.UriSchemeHttp);
        if (!secure) throw Fail("TLS_REQUIRED");
        if (anchorsSpki.Count == 0) throw Fail("NO_TRUSTED_KEY", "no release signing key is anchored for this channel");
        if (manifestBytes.Length is 0 or > MaxManifestBytes) throw Fail("BAD_MANIFEST", "manifest size");

        // 2 signature under a key anchored for THIS product and channel, before any parsing
        var sig = DecodeSignature(signatureBase64);
        var anchor = -1;
        for (var i = 0; i < anchorsSpki.Count && sig.Length == 64; i++)
        {
            var raw = Ed25519.RawFromSpki(anchorsSpki[i]);
            if (raw is not null && Ed25519.Verify(raw, sig, manifestBytes)) { anchor = i; break; }
        }
        if (anchor < 0) throw Fail("BAD_SIGNATURE");

        // 3 canonical form + schema
        string text;
        try { text = new UTF8Encoding(false, true).GetString(manifestBytes); } catch (DecoderFallbackException) { throw Fail("BAD_MANIFEST", "not UTF-8"); }
        JsonDocument doc;
        string canonical;
        try { doc = JsonDocument.Parse(manifestBytes, new JsonDocumentOptions { MaxDepth = 6 }); canonical = Canonicalize(doc.RootElement); }
        catch (JsonException) { throw Fail("BAD_MANIFEST", "not valid JSON"); }
        using (doc)
        {
            if (!string.Equals(canonical, text, StringComparison.Ordinal)) throw Fail("BAD_MANIFEST", "not canonical");
            var m = Read(doc.RootElement);

            // 4-6 identity
            if (m.Product != policy.Product) throw Fail("WRONG_PRODUCT");
            if (m.Channel != policy.Channel) throw Fail("WRONG_CHANNEL");
            if (!string.IsNullOrEmpty(policy.Arch) && m.Arch != policy.Arch) throw Fail("WRONG_ARCH");
            // 7 key id
            var spki = anchorsSpki[anchor];
            if (m.KeyId is not null && m.KeyId != Fingerprint(spki)) throw Fail("KEY_ID_MISMATCH");
            // 8 version
            if (!IsSemVer(m.Version)) throw Fail("BAD_MANIFEST", "version");
            // 9 revocation
            if (m.RevokedVersions.Contains(m.Version, StringComparer.Ordinal)) throw Fail("REVOKED");
            // 10 compatibility
            if (m.MinHostVersion is not null && policy.HostVersion is not null)
            {
                if (!IsSemVer(m.MinHostVersion) || !AgentVersion.TryParse(policy.HostVersion, out var host) || host is null) throw Fail("BAD_MANIFEST", "minHostVersion");
                if (host.CompareTo(AgentVersion.Parse(m.MinHostVersion)) < 0) throw Fail("INCOMPATIBLE");
            }
            // 11 downgrade
            if (!AgentVersion.TryParse(policy.InstalledVersion, out var installed) || installed is null) throw Fail("BAD_MANIFEST", "installed version is unreadable");
            if (!policy.AllowDowngrade && AgentVersion.Parse(m.Version).CompareTo(installed) < 0) throw Fail("DOWNGRADE");
            return m with { AnchorIndex = anchor };
        }
    }

    /// <summary>Step 12 for the one artifact this program installs (the others are the release manager's to check).</summary>
    public static FlowArtifact RequireArtifact(FlowManifest m, string name)
    {
        var matches = m.Artifacts.Where(a => a.Name == name).ToList();
        if (matches.Count != 1) throw Fail("MISSING_ARTIFACT", name);
        return matches[0];
    }

    /// <summary>Step 12 comparison of measured bytes against the signed entry (codes MISSING_ARTIFACT / BAD_SIZE / BAD_CHECKSUM).</summary>
    public static void CheckArtifact(FlowManifest m, string name, long measuredSize, string measuredSha256)
    {
        var a = RequireArtifact(m, name);
        if (measuredSize != a.Size) throw Fail("BAD_SIZE");
        if (!string.Equals(measuredSha256, a.Sha256, StringComparison.OrdinalIgnoreCase)) throw Fail("BAD_CHECKSUM");
    }

    /// <summary>
    /// Step 13: the detached signature over the artifact bytes, under the same anchored key that verified the manifest.
    /// <paramref name="maxBytes"/> (the signed size, never above the installer cap) is enforced before any memory is allocated.
    /// </summary>
    public static void VerifyDetached(string artifactPath, string signatureBase64, byte[] anchorSpki, long maxBytes = UpdateManifest.MaxInstallerBytes)
    {
        var sig = DecodeSignature(signatureBase64);
        var raw = Ed25519.RawFromSpki(anchorSpki);
        if (sig.Length != 64 || raw is null) throw Fail("BAD_ARTIFACT_SIGNATURE");
        bool ok;
        try { ok = Ed25519.VerifyFile(raw, sig, artifactPath, Math.Min(maxBytes, UpdateManifest.MaxInstallerBytes)); }
        catch (InvalidDataException) { throw Fail("BAD_SIZE", "artifact is larger than its signed size or changed while being verified"); }
        if (!ok) throw Fail("BAD_ARTIFACT_SIGNATURE");
    }

    private static bool IsSemVer(string v) => SemVer.IsMatch(v) && AgentVersion.TryParse(v, out _);

    private static FlowManifest Read(JsonElement r)
    {
        if (r.ValueKind != JsonValueKind.Object) throw Fail("BAD_MANIFEST", "not an object");
        if (!r.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var sv) || sv != 1) throw Fail("BAD_MANIFEST", "schema");
        string Req(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : throw Fail("BAD_MANIFEST", n);
        string? Opt(string n) => !r.TryGetProperty(n, out var v) || v.ValueKind == JsonValueKind.Null ? null : v.ValueKind == JsonValueKind.String ? v.GetString() : throw Fail("BAD_MANIFEST", n);
        var arts = new List<FlowArtifact>();
        if (!r.TryGetProperty("artifacts", out var a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() is 0 or > MaxArtifacts) throw Fail("BAD_MANIFEST", "artifacts");
        foreach (var e in a.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) throw Fail("BAD_MANIFEST", "artifact");
            var name = e.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String ? nm.GetString()! : throw Fail("BAD_MANIFEST", "artifact name");
            var sha = e.TryGetProperty("sha256", out var sh) && sh.ValueKind == JsonValueKind.String ? sh.GetString()! : throw Fail("BAD_MANIFEST", "artifact sha256");
            if (!e.TryGetProperty("size", out var sz) || sz.ValueKind != JsonValueKind.Number || !sz.TryGetInt64(out var size) || size < 1) throw Fail("BAD_MANIFEST", "artifact size");
            if (!Sha.IsMatch(sha) || name.Length is 0 or > 200 || name.Contains('/') || name.Contains('\\') || name.Contains("..")) throw Fail("BAD_MANIFEST", "artifact entry");
            arts.Add(new FlowArtifact(name, sha, size));
        }
        var revoked = new List<string>();
        if (r.TryGetProperty("revokedVersions", out var rv))
        {
            if (rv.ValueKind != JsonValueKind.Array || rv.GetArrayLength() > MaxRevoked) throw Fail("BAD_MANIFEST", "revokedVersions");
            foreach (var x in rv.EnumerateArray()) revoked.Add(x.ValueKind == JsonValueKind.String ? x.GetString()! : throw Fail("BAD_MANIFEST", "revokedVersions"));
        }
        return new FlowManifest(Req("arch"), arts, Req("channel"), Opt("keyId"), Opt("minHostVersion"), Req("product"), Req("publishedAt"), revoked, Req("version"));
    }

    // ---- canonical JSON: keys sorted at every level, no whitespace, JSON.stringify scalars --------------------

    public static string Canonicalize(JsonElement e)
    {
        var sb = new StringBuilder();
        Write(sb, e);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                var props = e.EnumerateObject().ToList();
                if (props.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != props.Count) throw new JsonException("duplicate key");
                props.Sort((x, y) => string.CompareOrdinal(x.Name, y.Name));
                sb.Append('{');
                for (var i = 0; i < props.Count; i++) { if (i > 0) sb.Append(','); WriteString(sb, props[i].Name); sb.Append(':'); Write(sb, props[i].Value); }
                sb.Append('}'); break;
            case JsonValueKind.Array:
                sb.Append('[');
                var first = true;
                foreach (var x in e.EnumerateArray()) { if (!first) sb.Append(','); first = false; Write(sb, x); }
                sb.Append(']'); break;
            case JsonValueKind.String: WriteString(sb, e.GetString()!); break;
            case JsonValueKind.Number:
                if (!e.TryGetInt64(out var n) || e.GetRawText() != n.ToString(CultureInfo.InvariantCulture)) throw new JsonException("only plain integers are allowed");
                sb.Append(n.ToString(CultureInfo.InvariantCulture)); break;
            case JsonValueKind.True: sb.Append("true"); break;
            case JsonValueKind.False: sb.Append("false"); break;
            case JsonValueKind.Null: sb.Append("null"); break;
            default: throw new JsonException("unsupported value");
        }
    }

    /// <summary>Exactly what JavaScript's JSON.stringify does for a string: only " \ and control characters are escaped.</summary>
    private static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    var lone = char.IsSurrogate(c) && !(char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) && !(char.IsLowSurrogate(c) && i > 0 && char.IsHighSurrogate(s[i - 1]));
                    if (c < 0x20 || lone) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    /// <summary>Release-side helper (tests): canonical manifest text for the given values. The real release path is tools/release/flow-release.mjs.</summary>
    public static byte[] CreateManifest(FlowManifest m)
    {
        var node = new JsonObject
        {
            ["arch"] = m.Arch,
            ["artifacts"] = new JsonArray(m.Artifacts.Select(a => (JsonNode)new JsonObject { ["name"] = a.Name, ["sha256"] = a.Sha256, ["size"] = a.Size }).ToArray()),
            ["channel"] = m.Channel,
            ["minHostVersion"] = m.MinHostVersion,
            ["product"] = m.Product,
            ["publishedAt"] = m.PublishedAt,
            ["revokedVersions"] = new JsonArray(m.RevokedVersions.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray()),
            ["schema"] = 1,
            ["version"] = m.Version,
        };
        if (m.KeyId is not null) node["keyId"] = m.KeyId;
        using var doc = JsonDocument.Parse(node.ToJsonString());
        return Encoding.UTF8.GetBytes(Canonicalize(doc.RootElement));
    }
}
