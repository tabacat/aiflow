using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Aiflow.Server.Push;

/// <summary>
/// The body of a Web Push request: RFC 8291 over RFC 8188 (<c>aes128gcm</c>), one record. Only the browser that made the
/// subscription can read it, the push service cannot.
/// </summary>
public static class PushEncryption
{
    /// <summary>An uncompressed P-256 point: <c>04 ‖ x ‖ y</c>.</summary>
    public const int PublicBytes = 65;

    public const int AuthBytes = 16;

    private const int SaltBytes = 16;
    private const int TagBytes = 16;
    private const int RecordSize = 4096;
    private const int HeaderBytes = SaltBytes + 4 + 1 + PublicBytes;

    /// <summary>A push service takes at most 4096 bytes in all.</summary>
    public const int MaxPlaintext = RecordSize - HeaderBytes - 1 - TagBytes;

    /// <summary>The key is a point of the curve.</summary>
    public static bool IsPublicKey(byte[] key)
    {
        try
        {
            using var imported = Import(key);
            return true;
        }
        catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException) // the second one: Windows
        {
            return false;
        }
    }

    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, byte[] browserKey, byte[] auth)
    {
        using var own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return Encrypt(plaintext, browserKey, auth, own, RandomNumberGenerator.GetBytes(SaltBytes));
    }

    /// <summary>With the key and the salt of the caller: both are for one message only.</summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> plaintext, byte[] browserKey, byte[] auth, ECDiffieHellman own, byte[] salt)
    {
        if (plaintext.Length > MaxPlaintext)
        {
            throw new CryptographicException($"A push message can have at most {MaxPlaintext} bytes.");
        }

        using var browser = Import(browserKey);
        using var browserPublic = browser.PublicKey;
        var ownKey = PublicOf(own.ExportParameters(false));
        var secret = HKDF.DeriveKey(
            HashAlgorithmName.SHA256, own.DeriveRawSecretAgreement(browserPublic), 32, auth, [.. "WebPush: info\0"u8, .. browserKey, .. ownKey]);
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 16, salt, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 12, salt, "Content-Encoding: nonce\0"u8.ToArray());

        byte[] record = [.. plaintext, 0x02]; // the mark of the last record
        var output = new byte[HeaderBytes + record.Length + TagBytes];
        salt.CopyTo(output, 0);
        BinaryPrimitives.WriteInt32BigEndian(output.AsSpan(SaltBytes), RecordSize);
        output[SaltBytes + 4] = PublicBytes;
        ownKey.CopyTo(output, SaltBytes + 5);
        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(nonce, record, output.AsSpan(HeaderBytes, record.Length), output.AsSpan(HeaderBytes + record.Length));
        return output;
    }

    public static byte[] PublicOf(ECParameters key) => [0x04, .. key.Q.X!, .. key.Q.Y!];

    private static ECDiffieHellman Import(byte[] key) => key is [0x04, ..] && key.Length == PublicBytes
        ? ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = key[1..33], Y = key[33..] },
        })
        : throw new CryptographicException("not an uncompressed P-256 key");
}
