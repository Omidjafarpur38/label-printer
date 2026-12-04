using BcEd25519 = Org.BouncyCastle.Math.EC.Rfc8032.Ed25519;

namespace LabelPrinter.Agent.Core.Updates;

/// <summary>
/// Ed25519 signature verification (RFC 8032 pure Ed25519) by BouncyCastle.Cryptography 2.7.0, pinned in the Core project and
/// in every packages.lock.json. This is the ONLY verifier: there is no second implementation and no fallback. Any malformed
/// input, any exception and any "false" means "not verified" and the caller refuses the release.
/// The program never signs; the release tool signs in CI.
/// Pure Ed25519 hashes the whole message before the final check, so BouncyCastle needs it in one array. The two uses are
/// therefore bounded: a manifest (a few KB, already in memory, passed as is) and one installer read ONCE into a single array
/// whose size is checked against a hard limit before anything is allocated (<see cref="VerifyFile"/>).
/// </summary>
public static class Ed25519
{
    public const int PublicKeyLength = 32;
    public const int SignatureLength = 64;

    /// <summary>True only for a valid signature over exactly <paramref name="message"/>. Never throws for malformed input.</summary>
    public static bool Verify(byte[] publicKey, byte[] signature, byte[] message)
    {
        if (publicKey is not { Length: PublicKeyLength } || signature is not { Length: SignatureLength } || message is null) return false;
        return Run(publicKey, signature, message, message.Length);
    }

    /// <summary>
    /// Verifies a detached signature over a file. The length is read from the file system and compared with
    /// <paramref name="maxBytes"/> BEFORE any buffer exists; a larger file throws <see cref="InvalidDataException"/> without
    /// allocating. The file is then read exactly once into one array of exactly that length (no second copy, no stream wrapper),
    /// and a file that is longer than it was a moment ago is refused.
    /// </summary>
    public static bool VerifyFile(byte[] publicKey, byte[] signature, string path, long maxBytes)
    {
        if (publicKey is not { Length: PublicKeyLength } || signature is not { Length: SignatureLength }) return false;
        if (maxBytes < 0 || maxBytes > Array.MaxLength) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.SequentialScan);
        var length = fs.Length;
        if (length > maxBytes) throw new InvalidDataException("file is larger than the allowed size");
        var buffer = new byte[length];
        fs.ReadExactly(buffer);
        if (fs.ReadByte() != -1) throw new InvalidDataException("file changed while it was being verified");
        return Run(publicKey, signature, buffer, buffer.Length);
    }

    private static bool Run(byte[] publicKey, byte[] signature, byte[] message, int length)
    {
        try { return BcEd25519.Verify(signature, 0, publicKey, 0, message, 0, length); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IndexOutOfRangeException) { return false; }
    }

    /// <summary>Extracts the 32-byte key from a DER SubjectPublicKeyInfo (OID 1.3.101.112); null for anything else.</summary>
    public static byte[]? RawFromSpki(ReadOnlySpan<byte> spki)
    {
        ReadOnlySpan<byte> prefix = [0x30, 0x2a, 0x30, 0x05, 0x06, 0x03, 0x2b, 0x65, 0x70, 0x03, 0x21, 0x00];
        return spki.Length == 44 && spki[..12].SequenceEqual(prefix) ? spki[12..].ToArray() : null;
    }
}
