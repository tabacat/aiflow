using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Aiflow.Server.Nodes;

/// <summary>
/// The one-time code that pairs a node with the server: 16 characters of Crockford base32, 80 random bits. A relay sees
/// the MACs made with it and can try codes offline, so the code must stay this long.
/// </summary>
public static class PairingCode
{
    public const int Length = 16;

    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>A new code without dashes.</summary>
    public static string New() => RandomNumberGenerator.GetString(Alphabet, Length);

    /// <summary>The code as people see it: <c>XXXX-XXXX-XXXX-XXXX</c>.</summary>
    public static string Format(string code) => string.Join('-', code.Chunk(4).Select(c => new string(c)));

    /// <summary>
    /// The 16 characters of a typed code, or <c>null</c>. Case, spaces and dashes do not matter; <c>O</c> is <c>0</c>,
    /// <c>I</c> and <c>L</c> are <c>1</c>.
    /// </summary>
    public static string? Normalize(string? text)
    {
        var code = new StringBuilder(Length);
        foreach (var c in text ?? string.Empty)
        {
            if (char.IsWhiteSpace(c) || c is '-' or '–' or '—')
            {
                continue;
            }

            var letter = char.ToUpperInvariant(c) switch
            {
                'O' => '0',
                'I' or 'L' => '1',
                var other => other,
            };
            if (!Alphabet.Contains(letter) || code.Length == Length)
            {
                return null;
            }

            code.Append(letter);
        }

        return code.Length == Length ? code.ToString() : null;
    }

    /// <summary>What both sides make of a normalized code. Only the id is ever sent.</summary>
    public static PairingSecret Derive(string code)
    {
        var secret = Encoding.ASCII.GetBytes(code);
        var salt = Encoding.ASCII.GetBytes(NodeHandshake.Protocol);
        return new PairingSecret(
            Base64Url.EncodeToString(HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, salt, "pairing-id"u8.ToArray())),
            HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, salt, "pairing-mac"u8.ToArray()));
    }
}

/// <summary>The id of a pairing and the key of its MACs.</summary>
public sealed class PairingSecret(string id, byte[] macKey)
{
    public string Id { get; } = id;

    /// <summary>The MAC of a transcript, base64url without padding.</summary>
    public string Mac(byte[] transcript) => Base64Url.EncodeToString(HMACSHA256.HashData(macKey, transcript));

    /// <summary>Compares in constant time.</summary>
    public bool Verify(byte[] transcript, string? mac) => CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(Mac(transcript)), Encoding.UTF8.GetBytes(mac ?? string.Empty));
}
