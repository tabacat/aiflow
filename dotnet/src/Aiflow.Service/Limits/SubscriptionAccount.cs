using System.Security.Cryptography;
using System.Text;

namespace Aiflow.Service.Limits;

/// <summary>
/// The <c>account</c> of a limit provider: a one-way fingerprint by which the server tells that two computers use the same
/// subscription. The ids and keys behind it are not stored, logged or sent.
/// </summary>
public static class SubscriptionAccount
{
    private const string Label = "aiflow-subscription-v1";

    /// <summary>
    /// The first 32 hex characters of SHA-256 over the label, the provider and every part of the identity. Null when a part
    /// is missing: half an identity could join two accounts.
    /// </summary>
    public static string? Of(string provider, params string?[] identity) =>
        identity.Length == 0 || identity.Any(string.IsNullOrWhiteSpace)
            ? null
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', [Label, provider, .. identity]))))[..32];
}
