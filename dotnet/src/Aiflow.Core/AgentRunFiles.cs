using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Aiflow.Core.Lang;

namespace Aiflow.Core;

/// <summary>A tool of a run.</summary>
/// <param name="Name">The name for the model (<see cref="AgentRun.Names"/>).</param>
/// <param name="Input">The JSON Schema of the arguments; null: it takes none.</param>
/// <param name="Timeout">In seconds.</param>
public sealed record AgentRunTool(string Name, string Plugin, string Tool, string Description, JsonObject? Input, int Timeout);

/// <summary>One run of an agent of an app plugin (<c>run.json</c>): what it is and what it may do. It never changes.</summary>
public sealed partial record AgentRun
{
    /// <summary>The name of the MCP server of a run.</summary>
    public const string Server = "takt_run";

    /// <summary>The tool that takes the result.</summary>
    public const string Submit = "submit_result";

    public const string Json = "json";
    public const string Markdown = "markdown";
    public const string PlainText = "text";

    /// <summary>With <c>mcp__takt_run__</c> before it a name fits within 64 characters, the most that the models take.</summary>
    public const int MaxName = 47;

    private const int Schema = 1;

    public required string Plugin { get; init; }

    public required string Agent { get; init; }

    /// <summary><see cref="AgentAccess"/>.</summary>
    public required string Access { get; init; }

    public IReadOnlyList<AgentRunTool> Tools { get; init; } = [];

    /// <summary>The names of the checks before the work.</summary>
    public IReadOnlyList<string> Before { get; init; } = [];

    /// <summary>The names of the checks of the result.</summary>
    public IReadOnlyList<string> After { get; init; } = [];

    /// <summary><see cref="Json"/>, <see cref="Markdown"/> or <see cref="PlainText"/>.</summary>
    public required string Format { get; init; }

    public string Cli { get; init; } = string.Empty;

    public string Model { get; init; } = string.Empty;

    public string Effort { get; init; } = string.Empty;

    /// <summary>After so many failures the run accepts no result.</summary>
    public int Attempts { get; init; } = 3;

    public int TimeoutMinutes { get; init; } = 45;

    /// <summary>The largest time limit of its tools, in seconds.</summary>
    public int ToolSeconds => Tools.Count == 0 ? 0 : Tools.Max(t => t.Timeout);

    public static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public static string HashOf(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>
    /// The names of tools for the model, in their order: a tool of the own plugin keeps its name, one of another is
    /// <c>&lt;plugin&gt;__&lt;tool&gt;</c>, also an own one that is named as <see cref="Submit"/>. A name that is too long, has a
    /// character that a model does not take or is taken already ends with a short hash.
    /// </summary>
    public static IReadOnlyList<string> Names(string own, IEnumerable<(string Plugin, string Tool)> tools)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        List<string> names = [];
        foreach (var (plugin, tool) in tools)
        {
            var full = plugin == own && tool != Submit ? tool : $"{plugin}__{tool}";
            var name = Other().Replace(full, "_");
            if (name != full || name.Length > MaxName || !taken.Add(name))
            {
                var hash = "_" + HashOf($"{plugin}/{tool}")[..8];
                name = name[..Math.Min(name.Length, MaxName - hash.Length)] + hash;
                taken.Add(name);
            }

            names.Add(name);
        }

        return names;
    }

    public JsonObject ToJson() => new()
    {
        ["schema"] = Schema,
        ["plugin"] = Plugin,
        ["agent"] = Agent,
        ["access"] = Access,
        ["tools"] = new JsonArray([.. Tools.Select(t => (JsonNode?)new JsonObject
        {
            ["name"] = t.Name,
            ["plugin"] = t.Plugin,
            ["tool"] = t.Tool,
            ["description"] = t.Description,
            ["input"] = t.Input?.DeepClone(),
            ["timeout"] = t.Timeout,
        })]),
        ["checks"] = new JsonObject { ["before"] = List(Before), ["after"] = List(After) },
        ["result"] = new JsonObject { ["format"] = Format },
        ["cli"] = Cli,
        ["model"] = Model,
        ["effort"] = Effort,
        ["attempts"] = Attempts,
        ["timeout_minutes"] = TimeoutMinutes,
    };

    /// <summary>The run of a file; null: it is not one that this Takt can read.</summary>
    public static AgentRun? Of(JsonNode? node)
    {
        if (node is not JsonObject json || JsonRead.Int(json["schema"]) != Schema
            || JsonRead.AsString(json["plugin"]) is not { Length: > 0 } plugin || JsonRead.AsString(json["agent"]) is not { Length: > 0 } agent
            || JsonRead.AsString(json["access"]) is not (AgentAccess.Read or AgentAccess.Write)
            || JsonRead.AsString((json["result"] as JsonObject)?["format"]) is not (Json or Markdown or PlainText))
        {
            return null;
        }

        var checks = json["checks"] as JsonObject;
        return new AgentRun
        {
            Plugin = plugin,
            Agent = agent,
            Access = JsonRead.Str(json["access"]),
            Tools = [.. (json["tools"] as JsonArray ?? []).OfType<JsonObject>().Select(t => new AgentRunTool(JsonRead.Str(t["name"]),
                JsonRead.Str(t["plugin"]), JsonRead.Str(t["tool"]), JsonRead.AsString(t["description"]) ?? string.Empty,
                t["input"] as JsonObject, (int)(JsonRead.Int(t["timeout"]) ?? 0)))],
            Before = Texts(checks?["before"]),
            After = Texts(checks?["after"]),
            Format = JsonRead.Str(json["result"]!["format"]),
            Cli = JsonRead.AsString(json["cli"]) ?? string.Empty,
            Model = JsonRead.AsString(json["model"]) ?? string.Empty,
            Effort = JsonRead.AsString(json["effort"]) ?? string.Empty,
            Attempts = (int)(JsonRead.Int(json["attempts"]) ?? 0),
            TimeoutMinutes = (int)(JsonRead.Int(json["timeout_minutes"]) ?? 0),
        };
    }

    private static JsonArray List(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode?)v)]);

    private static List<string> Texts(JsonNode? node) => [.. (node as JsonArray ?? []).Select(JsonRead.AsString).OfType<string>()];

    [GeneratedRegex("[^A-Za-z0-9_-]")]
    private static partial Regex Other();
}

/// <summary>What the checks of a plugin gave for one run of its agent.</summary>
/// <param name="Outcome"><see cref="Passed"/>, <see cref="Refused"/> or <see cref="Broken"/>.</param>
/// <param name="Reason">Empty after <see cref="Passed"/>.</param>
public sealed record AgentCheckOutcome(string Outcome, string Reason = "")
{
    public const string Passed = "passed";

    /// <summary>The plugin does not want the start or the result.</summary>
    public const string Refused = "refused";

    /// <summary>The check itself did not work (the plugin is off, the time is over): not the fault of the agent.</summary>
    public const string Broken = "broken";

    /// <summary>The phase of a check before the work of the agent.</summary>
    public const string Before = "before";

    /// <summary>The phase of a check of the result.</summary>
    public const string After = "after";
}

/// <summary>
/// The files of a run in the folder of its task: <c>agent/run.json</c>, <c>instructions.md</c> and <c>schema.json</c>, written
/// once; <c>agent/state.json</c>, which only the service writes during a turn and the queue between turns;
/// <c>agent/check.json</c>, the outcome of the last check, written by the service; the result beside the folder.
/// </summary>
/// <param name="folder">The folder of the task, <see cref="Store.Runs"/> with its id.</param>
public sealed class AgentRunFiles(string folder)
{
    /// <summary>The largest result, in bytes.</summary>
    public const int MaxResult = 1024 * 1024;

    // the changes of the states of all runs in this process
    private static readonly Lock Changes = new();

    public string Folder { get; } = Path.Combine(folder, "agent");

    public string InstructionsPath => Path.Combine(Folder, "instructions.md");

    private string RunPath => Path.Combine(Folder, "run.json");

    private string SchemaPath => Path.Combine(Folder, "schema.json");

    private string StatePath => Path.Combine(Folder, "state.json");

    private string CheckPath => Path.Combine(Folder, "check.json");

    public static AgentRunFiles Of(Store store, string task) => new(Path.Combine(store.Runs, task));

    /// <summary>Writes the files of a new run. <paramref name="schema"/>: of a JSON result.</summary>
    /// <exception cref="AiflowError">The task has a run already, or the schema has a part that the check does not know.</exception>
    public void Create(AgentRun run, string instructions, JsonNode? schema)
    {
        CheckSchema(run, schema);
        Directory.CreateDirectory(Folder);
        lock (Changes)
        {
            if (File.Exists(RunPath))
            {
                throw new AiflowError(L("у задачи уже есть запуск агента", "the task has a run of an agent already"));
            }

            File.WriteAllText(InstructionsPath, instructions);
            if (run.Format == AgentRun.Json && schema is not null)
            {
                AiflowJson.Write(SchemaPath, schema);
            }

            AiflowJson.Write(RunPath, run.ToJson()); // the last: with it the run is there
        }
    }

    /// <summary>The schema of a new run can be used; what <see cref="Create"/> also checks.</summary>
    /// <exception cref="AiflowError">It has a part that the check does not know.</exception>
    public static void CheckSchema(AgentRun run, JsonNode? schema)
    {
        if (run.Format == AgentRun.Json && schema is not null)
        {
            Usable(schema);
        }
    }

    /// <summary>The run; null: its files are damaged or not there.</summary>
    public AgentRun? Run() => File.Exists(InstructionsPath) ? AgentRun.Of(AiflowJson.Read(RunPath)) : null;

    /// <summary>The schema of the result; null: any JSON.</summary>
    /// <exception cref="AiflowError">The file is damaged, or the schema has a part that the check does not know.</exception>
    public JsonNode? Schema() => !File.Exists(SchemaPath) ? null
        : Usable(AiflowJson.Read(SchemaPath) ?? throw new AiflowError(L("файл схемы результата повреждён", "the file with the schema of the result is damaged")));

    // a check against a schema with an unknown part would take a result that the plugin does not want
    private static JsonNode Usable(JsonNode schema) => JsonSchemaCheck.Problems(schema) is { Count: > 0 } problems
        ? throw new AiflowError(L("схему результата нельзя проверить:", "the schema of the result cannot be checked:")
            + string.Concat(problems.Take(JsonSchemaCheck.MostPlaces).Select(p => "\n- " + p)))
        : schema;

    /// <summary>
    /// <c>server_at</c>, <c>failed</c> (<c>[{at, kind, reason}]</c>, one of a check has its <c>n</c>), <c>accepted</c>
    /// (<c>{at, file, bytes, sha256}</c>) and <c>secret_sha256</c>, the hash of the secret of the session.
    /// </summary>
    public JsonObject State() => AiflowJson.Read(StatePath) as JsonObject ?? Empty();

    /// <summary>How often the agent has tried: every failure, also those before a new start of the attempts, and the accepted result.</summary>
    public int Attempts() => !Directory.Exists(Folder) ? 0
        : Directory.GetFiles(Folder, "state-*.json").Append(StatePath)
            .Sum(f => ((AiflowJson.Read(f) as JsonObject)?["failed"] as JsonArray)?.Count ?? 0) + (State()["accepted"] is JsonObject ? 1 : 0);

    /// <summary>The last failure (<c>{at, kind, reason}</c>), also from before a new start of the attempts; null: there was none.</summary>
    public JsonObject? LastRefusal()
    {
        var before = !Directory.Exists(Folder) ? [] : Directory.GetFiles(Folder, "state-*.json")
            .Select(f => (File: f, Number: int.TryParse(Path.GetFileNameWithoutExtension(f)["state-".Length..], out var k) ? k : 0))
            .OrderByDescending(f => f.Number).Select(f => f.File);
        return before.Prepend(StatePath).Select(f => ((AiflowJson.Read(f) as JsonObject)?["failed"] as JsonArray)?.LastOrDefault())
            .OfType<JsonObject>().FirstOrDefault() is not { } last ? null : new JsonObject
            {
                ["at"] = last["at"]?.DeepClone(),
                ["kind"] = last["kind"]?.DeepClone(),
                ["reason"] = last["reason"]?.DeepClone(),
            };
    }

    /// <summary>The text of the result; null: there is none.</summary>
    public string? Result(string format) =>
        Path.Combine(folder, ResultName(format)) is var path && State()["accepted"] is JsonObject && File.Exists(path) ? File.ReadAllText(path) : null;

    /// <summary>
    /// A new session of the run: it gets its own secret, and the one before it can no longer call. The hash is on disk
    /// before the session starts; the secret itself is only in the answer.
    /// </summary>
    public string NewSession()
    {
        var secret = AgentRun.NewSecret();
        Change(state =>
        {
            state["server_at"] = null;
            state["secret_sha256"] = AgentRun.HashOf(secret);
            return true;
        });
        return secret;
    }

    /// <summary>The secret is that of the session of this run; compared in fixed time.</summary>
    public bool Knows(string? secret) => secret is { Length: > 0 } && JsonRead.AsString(State()["secret_sha256"]) is { Length: > 0 } hash
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(AgentRun.HashOf(secret)), Encoding.UTF8.GetBytes(hash));

    /// <summary>
    /// Gives the same session new attempts: the state goes to <c>state-&lt;k&gt;.json</c>, the new one keeps only the secret
    /// and the start of the server.
    /// </summary>
    public void StartOver()
    {
        lock (Changes)
        {
            var old = State();
            if (File.Exists(StatePath))
            {
                var k = 1;
                while (File.Exists(Path.Combine(Folder, $"state-{k}.json")))
                {
                    k++;
                }

                File.Copy(StatePath, Path.Combine(Folder, $"state-{k}.json"));
            }

            var state = Empty();
            state["server_at"] = old["server_at"]?.DeepClone();
            state["secret_sha256"] = old["secret_sha256"]?.DeepClone();
            AiflowJson.Write(StatePath, state);
        }
    }

    /// <summary>The outcome of the check <paramref name="n"/>; null: there is none yet.</summary>
    public AgentCheckOutcome? Check(long n) => AiflowJson.Read(CheckPath) is JsonObject check && JsonRead.Int(check["n"]) == n
        && JsonRead.AsString(check["outcome"]) is { } outcome
        ? new AgentCheckOutcome(outcome, JsonRead.AsString(check["reason"]) ?? string.Empty) : null;

    /// <summary>Writes the outcome of the check <paramref name="n"/> in place of the one before it.</summary>
    public void WriteCheck(long n, string phase, AgentCheckOutcome outcome, string at) => AiflowJson.Write(CheckPath, new JsonObject
    {
        ["n"] = n,
        ["phase"] = phase,
        ["outcome"] = outcome.Outcome,
        ["reason"] = outcome.Reason,
        ["at"] = at,
    });

    private static JsonObject Empty() => new() { ["server_at"] = null, ["failed"] = new JsonArray(), ["accepted"] = null };

    /// <summary>Changes the state; no other change of this process comes between the reading and the writing.</summary>
    public T Change<T>(Func<JsonObject, T> change)
    {
        lock (Changes)
        {
            var state = State();
            if (state["failed"] is not JsonArray)
            {
                state["failed"] = new JsonArray();
            }

            var result = change(state);
            AiflowJson.Write(StatePath, state);
            return result;
        }
    }

    public static string ResultName(string format) => format switch
    {
        AgentRun.Json => "result.json",
        AgentRun.Markdown => "result.md",
        _ => "result.txt",
    };

    /// <summary>Writes the result as it is; the entry for <c>accepted</c> of the state. Call it in <see cref="Change"/>.</summary>
    public JsonObject WriteResult(string format, byte[] result, string at)
    {
        var name = ResultName(format);
        var temporary = Path.Combine(Folder, name + ".tmp");
        File.WriteAllBytes(temporary, result);
        File.Move(temporary, Path.Combine(folder, name), overwrite: true);
        return new JsonObject
        {
            ["at"] = at,
            ["file"] = name,
            ["bytes"] = result.Length,
            ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(result)),
        };
    }
}
