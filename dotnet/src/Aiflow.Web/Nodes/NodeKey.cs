using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace Aiflow.Server.Nodes;

/// <summary>The identity keys of nodes and servers: P-256, their ids and their signatures.</summary>
public static class NodeKey
{
    public const string P256Oid = "1.2.840.10045.3.1.7";

    /// <summary>
    /// Parses a PEM <c>PUBLIC KEY</c> (SPKI) of a P-256 key. Returns the key and the node id computed over
    /// the DER bytes exactly as they appear in the PEM. Other labels (private keys), other curves and
    /// trailing data are refused.
    /// </summary>
    public static bool TryParsePublicKey(
        string? pem, [NotNullWhen(true)] out ECDsa? key, [NotNullWhen(true)] out string? nodeId)
    {
        key = null;
        nodeId = null;
        if (string.IsNullOrWhiteSpace(pem) || pem.Length > 4096)
        {
            return false;
        }

        if (!PemEncoding.TryFind(pem, out var fields)
            || pem.AsSpan()[fields.Label].ToString() != "PUBLIC KEY"
            || !string.IsNullOrWhiteSpace(pem[fields.Location.End..])
            || !string.IsNullOrWhiteSpace(pem[..fields.Location.Start]))
        {
            return false;
        }

        var der = new byte[fields.DecodedDataLength];
        if (!Convert.TryFromBase64Chars(pem.AsSpan()[fields.Base64Data], der, out var written) || written != der.Length)
        {
            return false;
        }

        var ecdsa = ECDsa.Create();
        try
        {
            ecdsa.ImportSubjectPublicKeyInfo(der, out var read);
            if (read != der.Length || ecdsa.ExportParameters(false).Curve.Oid.Value != P256Oid)
            {
                ecdsa.Dispose();
                return false;
            }
        }
        catch (CryptographicException)
        {
            ecdsa.Dispose();
            return false;
        }

        key = ecdsa;
        nodeId = ComputeNodeId(der);
        return true;
    }

    /// <summary>base64url without padding of SHA-256 over the SPKI DER bytes.</summary>
    public static string ComputeNodeId(ReadOnlySpan<byte> spkiDer) => Base64Url.EncodeToString(SHA256.HashData(spkiDer));

    /// <summary>ECDSA with SHA-256: base64url of the DER <c>SEQUENCE{r,s}</c>.</summary>
    public static string Sign(ECDsa key, byte[] message) => Base64Url.EncodeToString(
        key.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));

    /// <summary>Verifies a signature of <see cref="Sign"/>; false for anything that is none.</summary>
    public static bool Verify(ECDsa key, string? signature, byte[] message)
    {
        try
        {
            return key.VerifyData(
                message, Base64Url.DecodeFromChars(signature ?? string.Empty), HashAlgorithmName.SHA256,
                DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            return false;
        }
    }

    /// <summary>32 random bytes, base64url without padding (43 chars).</summary>
    public static string NewSecret() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
}
