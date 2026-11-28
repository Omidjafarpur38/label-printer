namespace LabelPrinter.Agent.Core.Updates;

/// <summary>
/// Public keys (base64 SubjectPublicKeyInfo, ECDSA P-256) whose signatures on the update manifest are accepted.
/// With no key the update check is switched off and says so; it can never accept an unsigned or unknown-key
/// manifest. Two slots allow rotating
/// the key without stranding installed copies: ship a release that trusts both, then retire the old one.
/// </summary>
public static class TrustedKeys
{
    public static readonly string[] SpkiBase64 =
    [
        // Update signing key #1 (created 2026-11-28). The private half exists only as the repository secret UPDATE_SIGNING_KEY
        // and in the owner's offline backup. A second slot is kept free for rotation (docs/auto-update.md).
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAElxvriK8k58q7HtQLVAbg01zsM7YZjjDeNHdBg0Gdhx4JeRQI0QwQFIMhBRQIvTyP4f7uOyyXBA710mRUbarGgg==",
    ];

    public static IReadOnlyList<byte[]> Parsed() => [.. SpkiBase64.Select(Convert.FromBase64String)];
}
