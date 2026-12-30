using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Plugin.Cli;

namespace CliCodex;

internal static partial class CodexHookHelper
{
    private static readonly HashSet<string> Shells = new(
        ["Bash", "shell", "local_shell", "exec_command", "container.exec", "unified_exec"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> WrapperPrograms = new(
        ["bash", "sh", "zsh", "dash", "pwsh", "powershell", "cmd", "bash.exe", "sh.exe", "pwsh.exe", "powershell.exe", "cmd.exe"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> WrapperFlags = new(
        ["-c", "-lc", "-Command", "/c", "-NoProfile"],
        StringComparer.OrdinalIgnoreCase);

    public static CliHookInResult TranslateIn(CliHookInRequest request, string? envSession = null)
    {
        var envVal = Environment.GetEnvironmentVariable("TAKT_SESSION");
        if (string.IsNullOrEmpty(envVal))
        {
            envVal = Environment.GetEnvironmentVariable("AIFLOW_SESSION");
        }

        var session = request.SessionId ?? envSession ?? envVal;
        if (request.Plugin && !string.IsNullOrEmpty(session))
        {
            return new CliHookInResult { PassThrough = true, ExitCode = 0 };
        }

        JsonObject payload;
        try
        {
            payload = JsonNode.Parse(request.PayloadJson) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return new CliHookInResult { CanonicalEvent = request.Event, CanonicalJson = request.PayloadJson };
        }

        if (!string.IsNullOrEmpty(session))
        {
            payload["session_id"] = session;
        }

        var toolName = ReadStr(payload["tool_name"]);
        var toolInput = payload["tool_input"] as JsonObject ?? [];

        if (string.Equals(toolName, "apply_patch", StringComparison.OrdinalIgnoreCase))
        {
            var patch = ReadStr(toolInput["input"])
                ?? ReadStr(toolInput["patch"])
                ?? (toolInput["command"] is JsonArray arr && arr.Count > 1 ? ReadStr(arr[^1]) : ReadStr(toolInput["command"]))
                ?? string.Empty;
            var edits = ExpandEdits(payload, patch);
            return new CliHookInResult
            {
                CanonicalEvent = request.Event,
                CanonicalJson = edits.ToJsonString(),
            };
        }

        if (toolName is not null && Shells.Contains(toolName))
        {
            var cmd = ExtractCommand(toolInput);
            if (cmd is not null && cmd.Contains("*** Begin Patch", StringComparison.Ordinal)
                && cmd.TrimStart().StartsWith("apply_patch", StringComparison.Ordinal))
            {
                var edits = ExpandEdits(payload, cmd);
                return new CliHookInResult
                {
                    CanonicalEvent = request.Event,
                    CanonicalJson = edits.ToJsonString(),
                };
            }

            payload["tool_name"] = "Bash";
            payload["tool_input"] = new JsonObject { ["command"] = cmd ?? string.Empty };
        }

        return new CliHookInResult
        {
            CanonicalEvent = request.Event,
            CanonicalJson = payload.ToJsonString(),
        };
    }

    public static CliHookOutResult TranslateOut(CliHookOutRequest request) => new()
    {
        OutputJson = request.CanonicalResultJson,
        ExitCode = 0,
    };

    private static JsonArray ExpandEdits(JsonObject basePayload, string patch)
    {
        var files = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in PatchFileRegex().Matches(patch))
        {
            var file = m.Groups[1].Value.Trim();
            if (file.Length > 0 && seen.Add(file))
            {
                files.Add(file);
            }
        }

        var result = new JsonArray();
        foreach (var file in files)
        {
            var copy = basePayload.DeepClone().AsObject();
            copy["tool_name"] = "Edit";
            copy["tool_input"] = new JsonObject { ["file_path"] = file };
            result.Add(copy);
        }

        return result;
    }

    private static string? ExtractCommand(JsonObject input)
    {
        var node = input["command"] ?? input["cmd"];
        if (node is JsonArray arr)
        {
            var words = arr.Select(ReadStr).Where(s => s is not null).OfType<string>().ToList();
            if (words.Count >= 3 && WrapperPrograms.Contains(Path.GetFileName(words[0])) && WrapperFlags.Contains(words[1]))
            {
                return words[^1];
            }

            return string.Join(' ', words);
        }

        return ReadStr(node);
    }

    private static string? ReadStr(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    [GeneratedRegex(@"^\*\*\* (?:Add File|Update File|Delete File|Move to): (.+)$", RegexOptions.Multiline)]
    private static partial Regex PatchFileRegex();
}
