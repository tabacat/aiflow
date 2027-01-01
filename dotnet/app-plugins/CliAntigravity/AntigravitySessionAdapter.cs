using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Plugin.Cli;
using Aiflow.Plugins.Shared.Acp;

namespace CliAntigravity;

public sealed class AntigravitySessionAdapter : ISessionAdapter
{
    private readonly AcpSessionRunner _runner;

    public AntigravitySessionAdapter()
    {
        _runner = new AcpSessionRunner(new AcpAdapterOptions
        {
            Name = "Antigravity CLI",
            LoginHint = "run `agy acp --login` in a terminal",
            AuthMethod = _ => null,
            Steers = true,
            Resumes = true,
            CompactCommand = "/compact",
            GetSettings = launch => new AcpSettings(
                Mode: AsString(launch?["mode"]),
                ModeFallbacks: new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    ["auto"] = ["accept-edits", "default"],
                },
                Model: AsString(launch?["model"]),
                Effort: AsString(launch?["effort"]),
                EffortAliases: new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    ["xhigh"] = ["extra", "extra high"],
                },
                SplitEffortSuffix: true),
            Advice = error => error.Contains("trust", StringComparison.OrdinalIgnoreCase)
                ? "open this folder once in `agy` in a terminal and confirm that you trust it"
                : null,
            AllowPermission = (tool, launch) =>
                AiflowCommandAllowlist.IsAllowed(tool.Input, launch)
                || ReviewerCommandAllowlist.IsAllowed(tool.Kind, tool.Input, launch),
            ExtractUpdateUsage = update =>
            {
                var meta = update["_meta"] as JsonObject;
                var agy = meta?["antigravity"] as JsonObject;
                return AcpUsageHelper.Parse(agy?["turnUsage"]);
            },
        });
    }

    public Task<AdapterOpened> OpenAsync(AdapterOpenRequest request, IAdapterSink sink, CancellationToken cancellationToken) =>
        _runner.OpenAsync(request, sink, cancellationToken);

    public Task<string> SendAsync(AdapterSendRequest request, CancellationToken cancellationToken) =>
        _runner.SendAsync(request, cancellationToken);

    public Task InterruptAsync(CancellationToken cancellationToken) =>
        _runner.InterruptAsync(cancellationToken);

    public Task ReplyAsync(AdapterReplyRequest request, CancellationToken cancellationToken) =>
        _runner.ReplyAsync(request, cancellationToken);

    public Task<AdapterCompacted?> CompactAsync(CancellationToken cancellationToken) =>
        _runner.CompactAsync(cancellationToken);

    public Task CloseAsync(CancellationToken cancellationToken) =>
        _runner.CloseAsync(cancellationToken);

    public ValueTask DisposeAsync() => _runner.DisposeAsync();

    private static string? AsString(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}

internal static partial class AiflowCommandAllowlist
{
    private static readonly HashSet<string> AllowedSubcommands = new(StringComparer.Ordinal)
    {
        "status",
        "search",
        "projects",
        "doctor",
        "stats",
        "intake-rules",
        "enqueue",
        "after",
        "cancel",
        "amend",
        "attach",
        "auto-approve",
        "model",
        "hold",
        "unhold",
        "pause",
        "resume",
        "retry",
        "fix-base",
        "tick",
        "report",
        "start-pr",
        "review",
        "reply",
        "serve",
        "ui",
        "up",
        "session-events",
        "notify",
        "--version",
        "-h",
        "--help",
    };

    private static readonly string[] UiForbiddenFlags = ["--demo", "--scenario", "--port"];
    private static readonly string[] UpForbiddenFlags = ["--hub", "--foreground"];

    internal sealed record Token(string Raw, string Value, bool Quoted);

    public static bool IsAllowed(JsonNode? input, JsonObject? launch)
    {
        var cfg = launch?["adapter_config"] as JsonObject;
        var autoApprove = launch?["auto_approve_takt"]?.GetValueKind() == JsonValueKind.True
            || cfg?["auto_approve_takt"]?.GetValueKind() == JsonValueKind.True
            || launch?["auto_approve_aiflow"]?.GetValueKind() == JsonValueKind.True
            || cfg?["auto_approve_aiflow"]?.GetValueKind() == JsonValueKind.True;
        if (!autoApprove)
        {
            return false;
        }

        var taktExe = AsString(cfg?["takt_exe"]) ?? AsString(launch?["takt_exe"])
            ?? AsString(cfg?["aiflow_exe"]) ?? AsString(launch?["aiflow_exe"]);
        return IsAllowedCommand(CommandOf(input), taktExe);
    }

    internal static bool IsAllowedCommand(string? command, string? aiflowExe)
    {
        if (string.IsNullOrEmpty(command))
        {
            return false;
        }

        var segments = ParseSegments(command);
        if (segments is null)
        {
            return false;
        }

        var start = segments.Count > 1 && IsLeadingCd(segments[0]) ? 1 : 0;
        for (var i = start; i < segments.Count; i++)
        {
            if (!IsAllowedAiflowSegment(segments[i], aiflowExe))
            {
                return false;
            }
        }

        return true;
    }

    internal static string? CommandOf(JsonNode? input)
    {
        if (input is not JsonObject data)
        {
            return null;
        }

        foreach (var key in new[] { "CommandLine", "commandLine", "command" })
        {
            if (AsString(data[key]) is { } value)
            {
                return value;
            }
        }

        return null;
    }

    internal static List<List<Token>>? ParseSegments(string command)
    {
        if (string.IsNullOrEmpty(command) || ForbiddenCharsRegex().IsMatch(command))
        {
            return null;
        }

        var segments = new List<List<Token>>();
        var tokens = new List<Token>();
        var quote = '\0';
        var curRaw = new System.Text.StringBuilder();
        var curVal = new System.Text.StringBuilder();
        var curQuoted = false;
        var inToken = false;

        void Flush()
        {
            if (!inToken)
            {
                return;
            }

            tokens.Add(new Token(curRaw.ToString(), curVal.ToString(), curQuoted));
            curRaw.Clear();
            curVal.Clear();
            curQuoted = false;
            inToken = false;
        }

        for (var i = 0; i < command.Length; i++)
        {
            var ch = command[i];
            if (quote == '\'')
            {
                curRaw.Append(ch);
                if (ch == '\'')
                {
                    quote = '\0';
                }
                else
                {
                    curVal.Append(ch);
                }

                continue;
            }

            if (quote == '"')
            {
                if (ch == '`' || (ch == '$' && i + 1 < command.Length && command[i + 1] is '(' or '{'))
                {
                    return null;
                }

                curRaw.Append(ch);
                if (ch == '"')
                {
                    quote = '\0';
                }
                else
                {
                    curVal.Append(ch);
                }

                continue;
            }

            if (ch is '`' or '|' or '&' or '>' or '<' or '(' or ')' or '{' or '}')
            {
                return null;
            }

            if (ch == '$' && i + 1 < command.Length && command[i + 1] is '(' or '{')
            {
                return null;
            }

            if (ch == ';')
            {
                Flush();
                if (tokens.Count == 0)
                {
                    return null;
                }

                segments.Add(tokens);
                tokens = [];
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                Flush();
                continue;
            }

            if (ch is '\'' or '"')
            {
                inToken = true;
                curQuoted = true;
                curRaw.Append(ch);
                quote = ch;
                continue;
            }

            inToken = true;
            curRaw.Append(ch);
            curVal.Append(ch);
        }

        if (quote != '\0')
        {
            return null;
        }

        Flush();
        if (tokens.Count == 0)
        {
            return null;
        }

        segments.Add(tokens);
        return segments;
    }

    internal static bool IsLeadingCd(List<Token> tokens)
    {
        if (tokens.Count != 2)
        {
            return false;
        }

        var cmd = tokens[0];
        var arg = tokens[1];
        if (cmd.Quoted)
        {
            return false;
        }

        var lower = cmd.Value.ToLowerInvariant();
        return (lower is "cd" or "set-location") && arg.Value.Length > 0 && !arg.Value.StartsWith('-');
    }

    private static bool IsAiflowExe(Token token, string? aiflowExe)
    {
        if (!token.Quoted)
        {
            var lower = token.Value.ToLowerInvariant();
            if (lower is "takt" or "takt.exe" or "aiflow" or "aiflow.exe")
            {
                return true;
            }
        }

        return !string.IsNullOrEmpty(aiflowExe)
            && string.Equals(token.Value, aiflowExe, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFlagPrefix(Token token, string[] longFlags)
    {
        var lower = token.Value.ToLowerInvariant();
        var eq = lower.IndexOf('=');
        var name = eq >= 0 ? lower[..eq] : lower;
        return name.StartsWith("--", StringComparison.Ordinal)
            && name.Length >= 3
            && longFlags.Any(f => f.StartsWith(name, StringComparison.Ordinal));
    }

    private static bool IsAllowedAiflowSegment(List<Token> tokens, string? aiflowExe)
    {
        if (tokens.Count < 2)
        {
            return false;
        }

        var exe = tokens[0];
        var sub = tokens[1];
        if (!IsAiflowExe(exe, aiflowExe) || sub.Quoted)
        {
            return false;
        }

        var name = sub.Value.ToLowerInvariant();
        if (!AllowedSubcommands.Contains(name))
        {
            return false;
        }

        var rest = tokens.Skip(2).ToList();
        if (name == "ui")
        {
            return rest.Any(t => !t.Quoted && string.Equals(t.Value, "--detach", StringComparison.OrdinalIgnoreCase))
                && !rest.Any(t => IsFlagPrefix(t, UiForbiddenFlags));
        }

        if (name == "up")
        {
            return !rest.Any(t => IsFlagPrefix(t, UpForbiddenFlags));
        }

        if (name == "serve")
        {
            return IsAllowedServe(rest);
        }

        return true;
    }

    private static bool IsAllowedServe(List<Token> rest)
    {
        var hasId = false;
        for (var i = 0; i < rest.Count; i++)
        {
            var token = rest[i];
            var value = token.Value;
            if (!token.Quoted && value == "--")
            {
                return false;
            }

            if (value.StartsWith('-'))
            {
                if (token.Quoted)
                {
                    return false;
                }

                var lower = value.ToLowerInvariant();
                if (lower is "--list" or "--stop")
                {
                    continue;
                }

                var eq = lower.IndexOf('=');
                if (eq >= 0)
                {
                    var flag = lower[..eq];
                    var arg = value[(eq + 1)..];
                    if (flag is "--name" or "--port" or "--wait" && arg.Length > 0)
                    {
                        continue;
                    }

                    return false;
                }

                if (lower is "--name" or "--port" or "--wait")
                {
                    if (i + 1 >= rest.Count || rest[i + 1].Value.Length == 0 || rest[i + 1].Value.StartsWith('-'))
                    {
                        return false;
                    }

                    i++;
                    continue;
                }

                return false;
            }

            if (hasId || value.Length == 0)
            {
                return false;
            }

            hasId = true;
        }

        return hasId;
    }

    private static string? AsString(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    [GeneratedRegex(@"[\0\r\n]")]
    private static partial Regex ForbiddenCharsRegex();
}

internal static class ReviewerCommandAllowlist
{
    private static readonly HashSet<string> AllowedGitSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "diff",
        "log",
        "show",
        "status",
        "grep",
    };

    private static readonly HashSet<string> AllowedGhPrSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "view",
        "diff",
    };

    public static bool IsAllowed(string? toolKind, JsonNode? input, JsonObject? launch)
    {
        var cfg = launch?["adapter_config"] as JsonObject;
        var isReviewer = launch?["reviewer"]?.GetValueKind() == JsonValueKind.True
            || cfg?["reviewer"]?.GetValueKind() == JsonValueKind.True;
        if (!isReviewer)
        {
            return false;
        }

        if (string.Equals(toolKind, "read", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolKind, "search", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IsAllowedCommand(AiflowCommandAllowlist.CommandOf(input));
    }

    internal static bool IsAllowedCommand(string? command)
    {
        if (string.IsNullOrEmpty(command))
        {
            return false;
        }

        var segments = AiflowCommandAllowlist.ParseSegments(command);
        if (segments is null)
        {
            return false;
        }

        var start = segments.Count > 1 && AiflowCommandAllowlist.IsLeadingCd(segments[0]) ? 1 : 0;
        for (var i = start; i < segments.Count; i++)
        {
            if (!IsAllowedReviewerSegment(segments[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAllowedReviewerSegment(List<AiflowCommandAllowlist.Token> tokens)
    {
        if (tokens.Count < 2)
        {
            return false;
        }

        var exe = tokens[0];
        if (exe.Quoted)
        {
            return false;
        }

        var exeLower = exe.Value.ToLowerInvariant();
        if (exeLower is "git" or "git.exe")
        {
            return IsAllowedGit(tokens);
        }

        if (exeLower is "gh" or "gh.exe")
        {
            return IsAllowedGh(tokens);
        }

        return false;
    }

    private static bool IsAllowedGit(List<AiflowCommandAllowlist.Token> tokens)
    {
        var idx = 1;
        // Allow read-only global `-C <path>` and `--no-pager` before the subcommand.
        while (idx < tokens.Count)
        {
            var tok = tokens[idx];
            if (tok.Quoted)
            {
                return false;
            }

            if (tok.Value == "--no-pager")
            {
                idx++;
                continue;
            }

            if (tok.Value == "-C")
            {
                if (idx + 1 >= tokens.Count || tokens[idx + 1].Value.Length == 0 || tokens[idx + 1].Value.StartsWith('-'))
                {
                    return false;
                }

                idx += 2;
                continue;
            }

            break;
        }

        if (idx >= tokens.Count || tokens[idx].Quoted || !AllowedGitSubcommands.Contains(tokens[idx].Value))
        {
            return false;
        }

        for (var i = idx + 1; i < tokens.Count; i++)
        {
            var val = tokens[i].Value;
            if (val.Equals("--output", StringComparison.OrdinalIgnoreCase)
                || val.StartsWith("--output=", StringComparison.OrdinalIgnoreCase)
                || val.Equals("--ext-diff", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAllowedGh(List<AiflowCommandAllowlist.Token> tokens)
    {
        if (tokens.Count < 3 || tokens[1].Quoted || tokens[2].Quoted)
        {
            return false;
        }

        if (!tokens[1].Value.Equals("pr", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!AllowedGhPrSubcommands.Contains(tokens[2].Value))
        {
            return false;
        }

        for (var i = 3; i < tokens.Count; i++)
        {
            var val = tokens[i].Value;
            if (val.Equals("--web", StringComparison.OrdinalIgnoreCase)
                || val.Equals("-w", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }
}
