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

    /// <summary>
    /// flow-release/1 anchors (Ed25519, base64 DER SubjectPublicKeyInfo), one list per channel and never shared between
    /// channels. A channel with no anchor has its updater off and says so (stable is still empty). The contract's TEST key (fingerprint 130524219c03…) must never appear here
    /// (<c>ReleaseContractTests.ProductionAnchorsNeverContainTheTestKey</c>).
    /// </summary>
    public static readonly string[] FlowBetaSpkiBase64 =
    [
        // Beta key #1 (created 2026-12-07 on the owner's PC), fingerprint 582e45b424725ac8ca50f69ea54f97a14d9672cb822084fcb6dce5c907b80631.
        // The private half exists only as the secret RELEASE_ED25519_PRIVATE_KEY_PEM_FLOWPRINTER_BETA and the owner's offline backup.
        "MCowBQYDK2VwAyEAyxedzcRdf072d5+ltjwjZp/CjfLJyZ/TKorDXiv5qLA=",
    ];
    public static readonly string[] FlowStableSpkiBase64 = [
        // Stable key #1 (created 2026-12-18 on the owner's PC), fingerprint 1d42656bdee72a928ca23c24578c01113d559445fdc100e709fc278eba67dc3e.
        // The private half exists only as the secret RELEASE_ED25519_PRIVATE_KEY_PEM_FLOWPRINTER_STABLE and the owner's offline backup.
        "MCowBQYDK2VwAyEAowU/MEqluDlWiM+FwV77M6NU0xHVZeFEfe6lgucpzPg=",
        "MCowBQYDK2VwAyEApKl1Akccdt01lAqr/gkl2NZxJVyZNECZwb0Jao3GLlQ=",
    ];

    public static IReadOnlyList<byte[]> FlowAnchors(string channel) =>
        [.. (channel switch { "beta" => FlowBetaSpkiBase64, "stable" => FlowStableSpkiBase64, _ => [] }).Select(Convert.FromBase64String)];

    /// <summary>Legacy ECDSA anchors: used only by the bridge tooling that signs the manifest old 0.2.x programs read.</summary>
    public static IReadOnlyList<byte[]> Parsed() => [.. SpkiBase64.Select(Convert.FromBase64String)];
}
