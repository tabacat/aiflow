using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;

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

    /// <summary>
    /// The file where Claude Code keeps the account of its login: <c>$CLAUDE_CONFIG_DIR/.claude.json</c>, else
    /// <c>~/.claude.json</c>. With the variable set the one of the profile is never read: it can be of another account.
    /// </summary>
    public static string ClaudeFile(Func<string, string?> env) => Path.Combine(
        env("CLAUDE_CONFIG_DIR") is { Length: > 0 } dir ? dir : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".claude.json");

    /// <summary>The fingerprint of the <c>oauthAccount</c> in <paramref name="path"/>; null: no such login, or unreadable.</summary>
    public static string? OfClaude(string path) =>
        (AiflowJson.Read(path) as JsonObject)?["oauthAccount"] is JsonObject account
            ? Of(Subscriptions.Claude, JsonRead.AsString(account["accountUuid"]), JsonRead.AsString(account["organizationUuid"]))
            : null;
}
