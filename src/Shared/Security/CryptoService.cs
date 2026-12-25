using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Fly;

/// <summary>
/// Key agreement and key derivation. Pure functions, no I/O.
/// The "FlickFile ..." labels are from the app's first name. They are part of the protocol: changing them breaks pairings.
/// </summary>
internal static class CryptoService
{
    public const int KeySize = 32, NonceSize = 32, TagSize = 16;

    public static ECDiffieHellman NewEphemeral() => ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    public static byte[] PublicKey(ECDiffieHellman key) => key.PublicKey.ExportSubjectPublicKeyInfo();

    public static byte[] Agree(ECDiffieHellman mine, byte[] theirSpki)
    {
        using var other = ECDiffieHellman.Create();
        other.ImportSubjectPublicKeyInfo(theirSpki, out int read);
        if (read != theirSpki.Length || other.KeySize != 256) throw new CryptographicException("Unexpected public key.");
        return mine.DeriveRawSecretAgreement(other.PublicKey);
    }

    /// <summary>Hashes length-prefixed parts, so that part boundaries cannot be shifted.</summary>
    public static byte[] Hash(params byte[][] parts)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> len = stackalloc byte[4];
        foreach (var p in parts)
        {
            BinaryPrimitives.WriteInt32BigEndian(len, p.Length);
            h.AppendData(len);
            h.AppendData(p);
        }
        return h.GetHashAndReset();
    }

    /// <summary>Fresh keys for each connection: needs the pairing key and the ephemeral secret.</summary>
    public static (byte[] ClientToServer, byte[] ServerToClient) SessionKeys(byte[] shared, byte[] pairKey, byte[] transcript)
    {
        var k = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 64, pairKey, [.. "FlickFile session v1"u8, .. transcript]);
        return (k[..32], k[32..]);
    }

    public static (byte[] PairKey, byte[] ClientToServer, byte[] ServerToClient) PairingKeys(byte[] shared, byte[] transcript)
    {
        var k = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 96, transcript, "FlickFile pairing v1"u8.ToArray());
        return (k[..32], k[32..64], k[64..]);
    }

    /// <summary>For the datagrams next to a connection, so that no number is ever used twice with the same key.</summary>
    public static byte[] LaneKey(byte[] channelKey) => HKDF.DeriveKey(HashAlgorithmName.SHA256, channelKey, KeySize, info: "Fly input lane v1"u8.ToArray());

    /// <summary>The six digits shown on both screens.</summary>
    public static string PairingCode(byte[] transcript)
    {
        var h = Hash("FlickFile code v1"u8.ToArray(), transcript);
        return (BinaryPrimitives.ReadUInt64BigEndian(h) % 1_000_000).ToString("D6");
    }
}
