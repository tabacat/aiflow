using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;

namespace Aiflow.Tools.Sessions;

/// <summary>
/// Pure read-only, format-keyed readers for archived pre-<c>aiflow-events/1</c> session logs (and logs marked
/// <c>legacy_log: true</c>). Decoupled from <see cref="CliCatalog"/> and installed plugins so historical transcripts
/// remain readable even after a CLI plugin is removed.
/// </summary>
public static class LegacyEvents
{
    /// <summary>Returns the legacy event reader for a historical log format key.</summary>
    public static HostedEvents ForFormat(string? format, string? sessionRe = null) => format switch
    {
        "qwen" => new QwenEvents(),
        "antigravity" => new AntigravityEvents(),
        "opencode" => new OpencodeEvents(),
        "cursor" => new CursorEvents(),
        _ when format?.StartsWith(CliCatalog.CustomPrefix, StringComparison.Ordinal) == true => new CustomEvents(sessionRe),
        _ => new CodexEvents(),
    };

    /// <summary>Returns the appropriate event reader for a session record (modern <c>aiflow-events/1</c> or legacy).</summary>
    public static HostedEvents For(JsonObject record)
    {
        if (HolderEvents.IsFormat(record) && !JsonRead.Truthy(record[HolderCli.LegacyLog]))
        {
            return new HolderEvents();
        }

        var legacyKey = JsonRead.AsString(record["legacy_format"]) ?? JsonRead.AsString(record["tool"]);
        var cli = ForFormat(legacyKey, JsonRead.AsString(record["session_re"]));
        return HolderEvents.IsFormat(record) ? new MixedEvents(cli) : cli;
    }
}
