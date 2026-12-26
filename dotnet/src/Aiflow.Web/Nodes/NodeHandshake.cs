using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Aiflow.Server.Nodes;

/// <summary>
/// The bytes that the MACs and signatures of <c>pair</c> and <c>session</c> cover, and the keys of a session. The node and
/// the server both use this class. Every transcript starts with the protocol and its own label, so a MAC or a signature
/// of one message never fits another.
/// </summary>
public static class NodeHandshake
{
    public const string Protocol = "aiflow-node-v2";

    /// <summary>Each field as its UTF-8 length (4 bytes, big endian) and its bytes: no two lists of fields give the same bytes.</summary>
    public static byte[] Transcript(string label, params ReadOnlySpan<string?> fields)
    {
        using var output = new MemoryStream();
        Add(output, Protocol);
        Add(output, label);
        foreach (var field in fields)
        {
            Add(output, field ?? string.Empty);
        }

        return output.ToArray();
    }

    /// <summary>What the node signs in <c>pair</c>.</summary>
    public static byte[] PairSigned(NodeDtos.PairRequest r) =>
        Transcript("pair-signature", r.PairingId, r.Origin, r.PublicKey, r.Name, r.PluginVersion, r.Nonce);

    /// <summary>What the MAC of a <c>pair</c> request covers.</summary>
    public static byte[] PairRequest(NodeDtos.PairRequest r) =>
        Transcript("pair-request", r.PairingId, r.Origin, r.PublicKey, r.Name, r.PluginVersion, r.Nonce, r.Signature);

    /// <summary>What the MAC of the answer covers: the whole request and the identity of the server.</summary>
    public static byte[] PairAnswer(NodeDtos.PairRequest r, string serverKey, string nodeId) =>
        Transcript(
            "pair-answer", r.PairingId, r.Origin, r.PublicKey, r.Name, r.PluginVersion, r.Nonce, r.Signature, r.Mac, serverKey, nodeId);

    /// <summary>What the MAC of a refusal covers.</summary>
    public static byte[] PairRefusal(NodeDtos.PairRequest r, int status, string error, string message) =>
        Transcript(
            "pair-refusal", r.PairingId, r.Origin, r.PublicKey, r.Name, r.PluginVersion, r.Nonce, r.Signature, r.Mac, Number(status),
            error, message);

    /// <summary>What the node signs in <c>session</c>; <paramref name="serverId"/> is the id of the server key it expects.</summary>
    public static byte[] SessionRequest(string origin, string serverId, NodeDtos.SessionRequest r) =>
        Transcript("session-request", origin, serverId, r.NodeId, r.EphemeralKey);

    /// <summary>What the server signs in the answer to <c>session</c>.</summary>
    public static byte[] SessionAnswer(string origin, string serverId, NodeDtos.SessionRequest r, NodeDtos.SessionResponse a) =>
        Transcript(
            "session-answer", origin, serverId, r.NodeId, r.EphemeralKey, r.Signature, a.SessionId, a.EphemeralKey, a.ExpiresAt);

    /// <summary>What the server signs when it refuses a <c>session</c>.</summary>
    public static byte[] SessionRefusal(
        string origin, string serverId, NodeDtos.SessionRequest r, int status, string error, string message) =>
        Transcript(
            "session-refusal", origin, serverId, r.NodeId, r.EphemeralKey, r.Signature, Number(status), error, message);

    /// <summary>A new ephemeral P-256 key.</summary>
    public static ECDiffieHellman NewEphemeral() => ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>The public part as it is sent: base64url of the SPKI DER.</summary>
    public static string PublicOf(ECDiffieHellman key) => Base64Url.EncodeToString(key.ExportSubjectPublicKeyInfo());

    /// <summary>The raw ECDH secret with the ephemeral key of the other side, or <c>null</c> when that is no P-256 key.</summary>
    public static byte[]? SharedSecret(ECDiffieHellman own, string? otherPublic)
    {
        try
        {
            using var other = ECDiffieHellman.Create();
            var der = Base64Url.DecodeFromChars(otherPublic ?? string.Empty);
            other.ImportSubjectPublicKeyInfo(der, out var read);
            using var publicKey = other.PublicKey;
            return read == der.Length && other.ExportParameters(false).Curve.Oid.Value == NodeKey.P256Oid
                ? own.DeriveRawSecretAgreement(publicKey)
                : null;
        }
        catch (Exception e) when (e is FormatException or CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The two keys of a session, bound to its whole handshake by <paramref name="answer"/> (<see cref="SessionAnswer"/>).</summary>
    public static SessionKeys DeriveKeys(byte[] sharedSecret, byte[] answer)
    {
        var salt = SHA256.HashData(answer);
        return new SessionKeys(
            HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, salt, "node-to-server"u8.ToArray()),
            HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, salt, "server-to-node"u8.ToArray()));
    }

    internal static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static void Add(MemoryStream output, string field)
    {
        var bytes = Encoding.UTF8.GetBytes(field);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        output.Write(length);
        output.Write(bytes);
    }
}

/// <summary>
/// Seals and opens the bodies of one session with AES-256-GCM, one key for each direction. A sealed body is
/// <c>nonce (12) ‖ ciphertext ‖ tag (16)</c>; its associated data names the request it belongs to, so a body cannot be
/// moved to another path, session or request.
/// </summary>
public sealed class SessionKeys(byte[] toServer, byte[] toNode)
{
    public const int NonceBytes = 12;

    public const int TagBytes = 16;

    /// <summary>What sealing adds to a body.</summary>
    public const int Overhead = NonceBytes + TagBytes;

    public byte[] SealRequest(string method, string path, string session, string request, ReadOnlySpan<byte> body) =>
        Seal(toServer, NodeHandshake.Transcript("sealed-request", method, path, session, request), body);

    public byte[]? OpenRequest(string method, string path, string session, string request, ReadOnlySpan<byte> body) =>
        Open(toServer, NodeHandshake.Transcript("sealed-request", method, path, session, request), body);

    public byte[] SealAnswer(string method, string path, string session, string request, int status, ReadOnlySpan<byte> body) =>
        Seal(toNode, AnswerData(method, path, session, request, status), body);

    public byte[]? OpenAnswer(string method, string path, string session, string request, int status, ReadOnlySpan<byte> body) =>
        Open(toNode, AnswerData(method, path, session, request, status), body);

    private static byte[] AnswerData(string method, string path, string session, string request, int status) =>
        NodeHandshake.Transcript("sealed-answer", method, path, session, request, NodeHandshake.Number(status));

    private static byte[] Seal(byte[] key, byte[] associated, ReadOnlySpan<byte> body)
    {
        var output = new byte[body.Length + Overhead];
        var nonce = output.AsSpan(0, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(nonce, body, output.AsSpan(NonceBytes, body.Length), output.AsSpan(NonceBytes + body.Length), associated);
        return output;
    }

    /// <summary>The body, or <c>null</c> when it was not sealed with this key for this request.</summary>
    private static byte[]? Open(byte[] key, byte[] associated, ReadOnlySpan<byte> sealedBody)
    {
        if (sealedBody.Length < Overhead)
        {
            return null;
        }

        var body = new byte[sealedBody.Length - Overhead];
        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(sealedBody[..NonceBytes], sealedBody[NonceBytes..^TagBytes], sealedBody[^TagBytes..], body, associated);
            return body;
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }
    }
}
