using System.Text.Json;
using System.Text.Json.Nodes;

namespace CliClaude;

internal static class ClaudeTrustHelper
{
    public const string Refusal = "workspace not trusted";

    public static string Refused(string folder) =>
        $"{Refusal}: open claude in {folder} and accept the trust prompt";

    public static bool Accepted(string folder, string? configDir = null, string? profileDir = null)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return false;
        }

        var wanted = Key(Path.GetFullPath(folder));
        foreach (var file in ConfigFiles(configDir, profileDir))
        {
            if (HasAccepted(file, wanted))
            {
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<string> ConfigFiles(string? configDir = null, string? profileDir = null)
    {
        var files = new List<string>(2);
        var cfg = configDir ?? Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(cfg))
        {
            files.Add(Path.Combine(cfg.Trim(), ".claude.json"));
        }

        var profile = profileDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            var path = Path.Combine(profile, ".claude.json");
            if (!files.Contains(path, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
            {
                files.Add(path);
            }
        }

        return files;
    }

    public static string Key(string path)
    {
        var normalized = path.Replace('\\', '/').TrimEnd('/');
        return OperatingSystem.IsWindows() ? normalized.ToLowerInvariant() : normalized;
    }

    private static bool HasAccepted(string file, string wanted)
    {
        if (!File.Exists(file))
        {
            return false;
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject root || root["projects"] is not JsonObject projects)
            {
                return false;
            }

            foreach (var (key, value) in projects)
            {
                if (Key(key) == wanted && value is JsonObject entry
                    && entry["hasTrustDialogAccepted"] is JsonValue v
                    && v.GetValueKind() == JsonValueKind.True)
                {
                    return true;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }

        return false;
    }
}
