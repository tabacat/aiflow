using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;

namespace Aiflow.Hooks;

/// <summary>
/// The hooks of the CLIs aiflow hosts (<c>aiflow hook &lt;name&gt; --cli &lt;tool&gt;</c>): the payload of the CLI in the
/// shape of Claude Code's, and the answer back in the shape the CLI takes. One row per CLI: the dispatch stays a table.
/// </summary>
public static class AgentCliHooks
{
    /// <summary>The payloads of a hook call of <paramref name="cli"/> (null: Claude Code itself).</summary>
    public static List<JsonObject> Payloads(string? cli, JsonObject data, string? session, bool plugin = false) => cli switch
    {
        CliCatalog.Codex => CodexHook.Payloads(data, session),
        CliCatalog.Qwen => QwenHook.Payloads(data, session),
        CliCatalog.Antigravity => AntigravityHook.Payloads(data, session, plugin),
        _ => [data],
    };

    /// <summary>The answer of a hook (in the shape of Claude Code's) for <paramref name="cli"/>.</summary>
    public static JsonObject? Answer(string? cli, JsonObject? answer) =>
        cli == CliCatalog.Antigravity ? AntigravityHook.Answer(answer) : answer;
}

/// <summary>
/// The payload of a Qwen Code hook (<c>--cli qwen</c>). Qwen Code sends the shape of Claude Code (<c>hook_event_name</c>,
/// <c>tool_name</c>, <c>tool_input</c>) and takes its answers; only its tools have other names: the shell
/// (<c>run_shell_command</c>) becomes <c>Bash</c>, <c>write_file</c> <c>Write</c>, <c>edit</c> and <c>replace</c>
/// <c>Edit</c>. The session is the aiflow one (<c>AIFLOW_SESSION</c>).
/// </summary>
public static class QwenHook
{
    public static List<JsonObject> Payloads(JsonObject data, string? session)
    {
        var copy = (JsonObject)data.DeepClone();
        if (!string.IsNullOrEmpty(session))
        {
            copy["session_id"] = session;
        }

        var input = copy["tool_input"] as JsonObject ?? [];
        switch (JsonRead.AsString(copy["tool_name"]))
        {
            case "run_shell_command" or "shell":
                copy["tool_name"] = "Bash";
                copy["tool_input"] = new JsonObject { ["command"] = CodexHook.Command(input) ?? string.Empty };
                break;
            case "write_file":
                copy["tool_name"] = "Write";
                copy["tool_input"] = new JsonObject { ["file_path"] = FilePath(input) };
                break;
            case "edit" or "replace":
                copy["tool_name"] = "Edit";
                copy["tool_input"] = new JsonObject { ["file_path"] = FilePath(input) };
                break;
        }

        return [copy];
    }

    private static string FilePath(JsonObject input) =>
        JsonRead.AsString(input["file_path"]) ?? JsonRead.AsString(input["absolute_path"]) ?? JsonRead.AsString(input["path"]) ?? string.Empty;
}

/// <summary>
/// The payload of an Antigravity CLI hook (<c>--cli antigravity</c>): camelCase (<c>conversationId</c>, <c>cwd</c>,
/// <c>hookEventName</c>, <c>toolCall{name,args}</c>). <c>run_command</c> (<c>CommandLine</c>) becomes <c>Bash</c>,
/// <c>write_file</c>, <c>edit_file</c>, and <c>read_file</c> (<c>Path</c>) become <c>Write</c>, <c>Edit</c>, and
/// <c>Read</c>, <c>PreInvocation</c> becomes <c>UserPromptSubmit</c> (at <c>invocationNum == 0</c>), and
/// <c>conversationId</c> is forwarded as <c>conversation_id</c>. The project's <c>.agents/hooks.json</c>
/// (<c>plugin: false</c>) has no opinion outside an aiflow session (<c>AIFLOW_SESSION</c>); the installed plugin
/// (<c>--plugin</c>) handles manual sessions using <c>conversationId</c>.
/// </summary>
public static class AntigravityHook
{
    public static List<JsonObject> Payloads(JsonObject data, string? session, bool plugin = false)
    {
        var sid = !string.IsNullOrEmpty(session)
            ? session
            : plugin ? First(data, "conversationId", "session_id") : null;
        if (string.IsNullOrEmpty(sid))
        {
            return [];
        }

        var evt = JsonRead.AsString(data["hookEventName"]) ?? JsonRead.AsString(data["hook_event_name"]) ?? string.Empty;
        if (evt == "PreInvocation" && NonZeroInvocation(data["invocationNum"]))
        {
            return [];
        }

        var payload = new JsonObject
        {
            ["session_id"] = sid,
            ["cwd"] = data["cwd"]?.DeepClone() ?? data["workspace"]?.DeepClone(),
            ["hook_event_name"] = evt switch
            {
                "PreInvocation" => "UserPromptSubmit",
                "PostInvocation" => "Stop",
                _ => evt,
            },
        };
        if (First(data, "conversationId", "conversation_id") is { } conversationId)
        {
            payload["conversation_id"] = conversationId;
        }

        if (First(data, "lastUserInput", "prompt", "userPrompt", "input") is { } prompt)
        {
            payload["prompt"] = prompt;
        }

        if (data["toolCall"] is JsonObject call)
        {
            var name = JsonRead.AsString(call["name"]) ?? string.Empty;
            var args = call["args"] as JsonObject ?? call["parameters"] as JsonObject ?? [];
            (payload["tool_name"], payload["tool_input"]) = name switch
            {
                "run_command" => ((JsonNode?)"Bash", (JsonNode?)new JsonObject { ["command"] = First(args, "CommandLine", "commandLine", "command") ?? string.Empty }),
                "write_file" => ("Write", new JsonObject { ["file_path"] = First(args, "Path", "path", "TargetFile") ?? string.Empty }),
                "edit_file" => ("Edit", new JsonObject { ["file_path"] = First(args, "Path", "path", "TargetFile") ?? string.Empty }),
                "read_file" => ("Read", new JsonObject { ["file_path"] = First(args, "Path", "path", "AbsolutePath") ?? string.Empty }),
                _ => (name, args.DeepClone()),
            };
        }

        return [payload];
    }

    private static bool NonZeroInvocation(JsonNode? node) => node is JsonValue v
        && ((v.TryGetValue<int>(out var i) && i != 0) || (v.TryGetValue<long>(out var l) && l != 0));

    /// <summary>
    /// The answer for Antigravity: a refusal (<c>permissionDecision: deny</c>) becomes <c>{"decision":"deny","reason"}</c>
    /// (the CLI blocks only on exit 0 with that answer), Claude-only <c>PostToolUse</c> <c>additionalContext</c>
    /// envelopes are omitted (Antigravity's strict protojson parser rejects <c>hookSpecificOutput</c>), and other
    /// answers pass through unchanged.
    /// </summary>
    public static JsonObject? Answer(JsonObject? answer)
    {
        if (answer?["hookSpecificOutput"] is JsonObject specific)
        {
            if (JsonRead.AsString(specific["permissionDecision"]) == "deny")
            {
                return new JsonObject
                {
                    ["decision"] = "deny",
                    ["reason"] = specific["permissionDecisionReason"]?.DeepClone() ?? "aiflow",
                };
            }

            if (JsonRead.AsString(specific["hookEventName"]) == "PostToolUse" && specific.ContainsKey("additionalContext"))
            {
                return null;
            }
        }

        return answer;
    }

    private static string? First(JsonObject o, params string[] keys) =>
        keys.Select(k => JsonRead.AsString(o[k])).FirstOrDefault(v => !string.IsNullOrEmpty(v));
}
