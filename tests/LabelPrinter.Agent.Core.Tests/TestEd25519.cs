using System.Security.Cryptography;
using BcEd25519 = Org.BouncyCastle.Math.EC.Rfc8032.Ed25519;

namespace LabelPrinter.Agent.Core.Tests;

/// <summary>
/// TEST-ONLY signer for round-trip tests, using the same pinned BouncyCastle package the program verifies with. Keys made here
/// are throw-away test keys; nothing in the program or the release workflow uses this class.
/// </summary>
internal static class TestEd25519
{
    public static (byte[] Seed, byte[] Pub, byte[] Spki) NewKey() => FromSeed(RandomNumberGenerator.GetBytes(32));

    public static (byte[] Seed, byte[] Pub, byte[] Spki) FromSeed(byte[] seed)
    {
        var pub = new byte[32];
        BcEd25519.GeneratePublicKey(seed, 0, pub, 0);
        byte[] prefix = [0x30, 0x2a, 0x30, 0x05, 0x06, 0x03, 0x2b, 0x65, 0x70, 0x03, 0x21, 0x00];
        return (seed, pub, [.. prefix, .. pub]);
    }

    public static byte[] Sign(byte[] seed, ReadOnlySpan<byte> message)
    {
        var pub = new byte[32];
        BcEd25519.GeneratePublicKey(seed, 0, pub, 0);
        var m = message.ToArray();
        var sig = new byte[64];
        BcEd25519.Sign(seed, 0, pub, 0, m, 0, m.Length, sig, 0);
        return sig;
    }

    public static string SignBase64(byte[] seed, ReadOnlySpan<byte> message) => Convert.ToBase64String(Sign(seed, message));
}
