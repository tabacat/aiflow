using System.Text.Json.Nodes;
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
        _ => [data],
    };

    /// <summary>The answer of a hook (in the shape of Claude Code's) for <paramref name="cli"/>.</summary>
    public static JsonObject? Answer(string? cli, JsonObject? answer) => answer;
}
