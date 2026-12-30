using System.Text.Json.Nodes;
using Aiflow.Core;

namespace Aiflow.Tools.Sessions;

/// <summary>
/// The session belongs to a run of an agent of an app plugin (<see cref="AgentRun"/>): the block <c>run</c> of its record,
/// written when the session is created and never changed. Each start of the session builds its rights and its MCP server
/// (<see cref="AgentRun.Server"/>) from it.
/// </summary>
/// <param name="Access"><see cref="AgentAccess"/>.</param>
/// <param name="Task">The id of the task of the run.</param>
/// <param name="Secret">Proves to the service that a call comes from this session; never in a log or in the state of the panel.</param>
/// <param name="ToolSeconds">The largest time limit of the tools of the run.</param>
public sealed record SessionRun(string Access, string Task, string Secret, int ToolSeconds)
{
    /// <summary>The hidden command of Takt with the MCP server of a run.</summary>
    public const string Command = "agent-mcp";

    // what that command reads; an agent CLI can clean the environment of its servers, so the home is among them
    public const string HomeVariable = "TAKT_HOME";
    public const string RootVariable = "TAKT_RUN_ROOT";
    public const string TaskVariable = "TAKT_RUN_TASK";
    public const string SecretVariable = "TAKT_RUN_SECRET";

    public const string LegacyHomeVariable = "AIFLOW_HOME";
    public const string LegacyRootVariable = "AIFLOW_RUN_ROOT";
    public const string LegacyTaskVariable = "AIFLOW_RUN_TASK";
    public const string LegacySecretVariable = "AIFLOW_RUN_SECRET";

    private const string Field = "run";

    /// <summary>The time a call of the MCP server may take: the server itself answers a little earlier.</summary>
    public int CallSeconds => ToolSeconds + 35;

    // a record printed by mistake must not show the secret
    public override string ToString() => $"{Access} {Task}";

    /// <summary>The run of a record; null: the session has none. A damaged one has an access level that every CLI refuses.</summary>
    public static SessionRun? Of(JsonObject record) => record[Field] is JsonObject run
        ? new SessionRun(JsonRead.AsString(run["access"]) ?? string.Empty, JsonRead.AsString(run["task"]) ?? string.Empty,
            JsonRead.AsString(run["secret"]) ?? string.Empty, (int)(JsonRead.Int(run["tool_seconds"]) ?? 0))
        : null;

    internal void Write(JsonObject record) => record[Field] = new JsonObject
    {
        ["access"] = Access,
        ["task"] = Task,
        ["secret"] = Secret,
        ["tool_seconds"] = ToolSeconds,
    };

    /// <summary>
    /// Why the session of <paramref name="record"/> cannot go on as <paramref name="wanted"/>; null: it can, also when the
    /// caller names no run, then the session keeps its own.
    /// </summary>
    internal static string? Mismatch(JsonObject record, SessionRun? wanted) =>
        wanted is null ? null
        : Of(record) is not { } own ? NoRun()
        : own.Access == wanted.Access && own.Task == wanted.Task && own.Secret == wanted.Secret ? null
        : Lang.L("эта сессия — другого запуска агента или с другим уровнем прав", "this session is of another run of an agent or has another access level");

    internal static string NoRun() =>
        Lang.L("у этой сессии нет уровня прав агента: запустите новую", "this session has no access level of an agent: start a new one");
}

/// <summary>The program of the MCP server of a run, as the config of an agent CLI takes it.</summary>
/// <param name="Milliseconds">The time limit of a call.</param>
public sealed record RunServer(IReadOnlyList<string> Argv, IReadOnlyList<KeyValuePair<string, string>> Env, long Milliseconds)
{
    public JsonArray Args() => new([.. Argv.Skip(1).Select(a => (JsonNode?)a)]);

    public JsonObject EnvObject() => new(Env.Select(e => KeyValuePair.Create(e.Key, (JsonNode?)e.Value)));
}
