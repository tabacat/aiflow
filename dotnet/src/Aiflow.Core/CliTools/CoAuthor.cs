using System.Text.RegularExpressions;

namespace Aiflow.Core.CliTools;

/// <summary>
/// Verified GitHub co-author identities for non-Claude agent CLIs and commit-message trailer insertion.
/// Claude Code adds its own <c>Co-Authored-By:</c> trailer natively, and custom CLIs have no verified GitHub profile,
/// so both return <c>null</c>.
/// </summary>
public static partial class CoAuthor
{
    /// <summary>Environment variable carrying the single-line <c>&lt;DisplayName&gt; &lt;&lt;email&gt;&gt;</c> value for git hooks.</summary>
    public const string EnvVariable = "TAKT_COAUTHOR";

    /// <summary>Legacy environment variable for <see cref="EnvVariable"/>.</summary>
    public const string LegacyEnvVariable = "AIFLOW_COAUTHOR";

    /// <summary>Environment variable that suppresses automatic <c>Co-Authored-By:</c> insertion when set to <c>1</c>.</summary>
    public const string SkipEnvVariable = "TAKT_SKIP_COAUTHOR";

    /// <summary>Legacy environment variable for <see cref="SkipEnvVariable"/>.</summary>
    public const string LegacySkipEnvVariable = "AIFLOW_SKIP_COAUTHOR";

    /// <summary>Reads <see cref="EnvVariable"/>, falling back to <see cref="LegacyEnvVariable"/>.</summary>
    public static string? ReadEnv(Func<string, string?>? getEnv = null)
    {
        var read = getEnv ?? Environment.GetEnvironmentVariable;
        return read(EnvVariable) is { Length: > 0 } v ? v : read(LegacyEnvVariable);
    }

    /// <summary>True when <see cref="SkipEnvVariable"/> or <see cref="LegacySkipEnvVariable"/> is <c>1</c>.</summary>
    public static bool IsSkipped(Func<string, string?>? getEnv = null)
    {
        var read = getEnv ?? Environment.GetEnvironmentVariable;
        return read(SkipEnvVariable) == "1" || read(LegacySkipEnvVariable) == "1";
    }

    private sealed record Identity(string Name, string Email);

    private static readonly IReadOnlyDictionary<string, Identity> Identities = new Dictionary<string, Identity>(StringComparer.Ordinal)
    {
        [CliCatalog.Codex] = new("Codex", "267193182+codex@users.noreply.github.com"),
        [CliCatalog.Opencode] = new("opencode", "219766164+opencode-agent[bot]@users.noreply.github.com"),
    };

    /// <summary>
    /// Formats the co-author value (<c>&lt;DisplayName&gt; &lt;&lt;email&gt;&gt;</c>, without the <c>Co-Authored-By:</c>
    /// prefix) for <paramref name="toolId"/> and optional <paramref name="model"/>. Returns <c>null</c> for Claude Code,
    /// custom CLIs, and unknown tools.
    /// </summary>
    public static string? Format(string? toolId, string? model = null)
    {
        if (string.IsNullOrEmpty(toolId))
        {
            return null;
        }

        Identity? identity = CliRegistry.Current.Find(toolId)?.CoAuthor is { } pluginCoAuthor
            ? new Identity(pluginCoAuthor.Name, pluginCoAuthor.Email)
            : Identities.TryGetValue(toolId, out var builtIn) ? builtIn : null;
        if (identity is null)
        {
            return null;
        }

        var cleanModel = SanitizeModel(model);
        return cleanModel.Length > 0
            ? $"{identity.Name} ({cleanModel}) <{identity.Email}>"
            : $"{identity.Name} <{identity.Email}>";
    }

    /// <summary>Extracts the email inside <c>&lt;...&gt;</c> from a formatted co-author string, or <c>null</c>.</summary>
    public static string? EmailOf(string? coAuthor)
    {
        if (string.IsNullOrWhiteSpace(coAuthor))
        {
            return null;
        }

        var open = coAuthor.LastIndexOf('<');
        var close = coAuthor.LastIndexOf('>');
        if (open < 0 || close <= open + 1)
        {
            return null;
        }

        var email = coAuthor[(open + 1)..close].Trim();
        return email.Length > 0 ? email : null;
    }

    /// <summary>
    /// Inserts <c>Co-Authored-By: &lt;coAuthor&gt;</c> into a commit message before trailing comments or git scissor
    /// lines. Leaves empty/comment-only messages and messages that already contain a <c>Co-Authored-By:</c> trailer for
    /// the same email (case-insensitive) unchanged.
    /// </summary>
    public static string AppendTrailer(string message, string? coAuthor)
    {
        if (string.IsNullOrEmpty(message) || string.IsNullOrWhiteSpace(coAuthor))
        {
            return message;
        }

        var cleanCoAuthor = coAuthor.Trim();
        if (cleanCoAuthor.IndexOfAny(['\r', '\n']) >= 0 || EmailOf(cleanCoAuthor) is not { } email)
        {
            return message;
        }

        var nl = message.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var normalized = message.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (normalized.EndsWith('\n'))
        {
            normalized = normalized[..^1];
        }

        var lines = normalized.Split('\n');
        var scissorIndex = lines.Length;
        for (var i = 0; i < lines.Length; i++)
        {
            if (IsScissor(lines[i]))
            {
                scissorIndex = i;
                break;
            }
        }

        var bodyEnd = scissorIndex;
        while (bodyEnd > 0 && (string.IsNullOrWhiteSpace(lines[bodyEnd - 1]) || lines[bodyEnd - 1].StartsWith('#')))
        {
            bodyEnd--;
        }

        if (bodyEnd == 0)
        {
            return message;
        }

        var emailTag = $"<{email}>";
        for (var i = 0; i < bodyEnd; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("Co-Authored-By:", StringComparison.OrdinalIgnoreCase)
                && trimmed.Contains(emailTag, StringComparison.OrdinalIgnoreCase))
            {
                return message;
            }
        }

        var result = new List<string>(lines.Length + 2);
        for (var i = 0; i < bodyEnd; i++)
        {
            result.Add(lines[i]);
        }

        if (!EndsWithTrailerBlock(lines, bodyEnd))
        {
            result.Add(string.Empty);
        }

        result.Add($"Co-Authored-By: {cleanCoAuthor}");
        for (var i = bodyEnd; i < lines.Length; i++)
        {
            result.Add(lines[i]);
        }

        return string.Join(nl, result) + nl;
    }

    private static string SanitizeModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return string.Empty;
        }

        return model.Replace("<", string.Empty, StringComparison.Ordinal)
            .Replace(">", string.Empty, StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal)
            .Trim();
    }

    private static bool IsScissor(string line) => ScissorLine().IsMatch(line);

    private static bool EndsWithTrailerBlock(string[] lines, int bodyEnd)
    {
        var paraStart = bodyEnd - 1;
        while (paraStart > 0 && !string.IsNullOrWhiteSpace(lines[paraStart - 1]))
        {
            paraStart--;
        }

        // The subject line (first paragraph) is never a trailer block, even if it contains a colon.
        if (paraStart == 0)
        {
            return false;
        }

        var hasTrailer = false;
        for (var i = paraStart; i < bodyEnd; i++)
        {
            var line = lines[i];
            if (TrailerLine().IsMatch(line))
            {
                hasTrailer = true;
            }
            else if (hasTrailer && line.Length > 0 && (line[0] == ' ' || line[0] == '\t'))
            {
                // Folded continuation line of a trailer value.
            }
            else
            {
                return false;
            }
        }

        return hasTrailer;
    }

    [GeneratedRegex(@"^#\s*-{4,}\s*>8\s*-{4,}\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ScissorLine();

    [GeneratedRegex(@"^[A-Za-z0-9-]+:\s+\S", RegexOptions.CultureInvariant)]
    private static partial Regex TrailerLine();
}
