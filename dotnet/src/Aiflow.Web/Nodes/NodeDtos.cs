using System.Text.RegularExpressions;

namespace Aiflow.Server.Nodes;

/// <summary>
/// Request and response bodies of <c>pair</c> and <c>session</c>. Requests are checked by <c>Validate</c>, which mirrors the
/// JSON schemas of the node protocol (<c>dotnet/protocol/</c>; the schemas themselves are enforced in tests). Unknown
/// request fields are ignored.
/// </summary>
public static partial class NodeDtos
{
    public const int MaxNameLength = 64;

    [GeneratedRegex("^[A-Za-z0-9_-]{43}\\z")]
    private static partial Regex Secret43();

    [GeneratedRegex("^[A-Za-z0-9_-]{11,96}\\z")]
    private static partial Regex SignatureFormat();

    [GeneratedRegex("^[A-Za-z0-9_-]{122}\\z")]
    private static partial Regex EphemeralFormat();

    [GeneratedRegex("^[0-9]+\\.[0-9]+\\.[0-9]+\\z")]
    private static partial Regex VersionFormat();

    /// <summary>A node, session, request or pairing id, a nonce or a MAC: base64url without padding of 32 bytes.</summary>
    public static bool IsId43(string? value) => value is not null && Secret43().IsMatch(value);

    public static bool IsSignature(string? value) => value is not null && SignatureFormat().IsMatch(value);

    /// <summary>The SPKI DER (91 bytes) of a P-256 key, base64url without padding.</summary>
    public static bool IsEphemeralKey(string? value) => value is not null && EphemeralFormat().IsMatch(value);

    public static bool IsPluginVersion(string? value) => value is not null && value.Length <= 32 && VersionFormat().IsMatch(value);

    /// <summary>Trims the name; 1–64 chars, no control characters.</summary>
    public static string? NormalizeName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxNameLength || trimmed.Any(char.IsControl))
        {
            return null;
        }

        return trimmed;
    }

    public sealed record PairRequest
    {
        public string? PairingId { get; init; }

        public string? Origin { get; init; }

        public string? PublicKey { get; init; }

        public string? Name { get; init; }

        public string? PluginVersion { get; init; }

        public string? Nonce { get; init; }

        public string? Signature { get; init; }

        public string? Mac { get; init; }

        public string? Validate()
        {
            if (!IsId43(PairingId))
            {
                return "pairing_id must be 43 base64url characters.";
            }

            if (string.IsNullOrWhiteSpace(Origin) || Origin.Length > 300)
            {
                return "origin is required and has at most 300 characters.";
            }

            if (string.IsNullOrWhiteSpace(PublicKey))
            {
                return "public_key is required.";
            }

            if (NormalizeName(Name) is null)
            {
                return $"name must have 1–{MaxNameLength} characters without control characters.";
            }

            if (!IsPluginVersion(PluginVersion))
            {
                return "plugin_version must be MAJOR.MINOR.PATCH.";
            }

            if (!IsId43(Nonce))
            {
                return "nonce must be 43 base64url characters.";
            }

            if (!IsSignature(Signature))
            {
                return "signature must be 11–96 base64url characters.";
            }

            return IsId43(Mac) ? null : "mac must be 43 base64url characters.";
        }
    }

    public sealed record SessionRequest
    {
        public string? NodeId { get; init; }

        public string? EphemeralKey { get; init; }

        public string? Signature { get; init; }

        public string? Validate()
        {
            if (!IsId43(NodeId))
            {
                return "node_id must be 43 base64url characters.";
            }

            if (!IsEphemeralKey(EphemeralKey))
            {
                return "ephemeral_key must be 122 base64url characters.";
            }

            return IsSignature(Signature) ? null : "signature must be 11–96 base64url characters.";
        }
    }

    public sealed record PairResponse(string ServerKey, string NodeId, string Mac);

    public sealed record PairRefusal(string Error, string Message, string Mac);

    public sealed record SessionResponse(string SessionId, string EphemeralKey, string ExpiresAt, string Signature);

    public sealed record SessionRefusal(string Error, string Message, string Signature);
}
