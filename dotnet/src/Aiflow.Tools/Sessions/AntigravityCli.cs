using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Core;
using Aiflow.Core.CliTools;

namespace Aiflow.Tools.Sessions;

/// <summary>
/// Antigravity CLI (<c>agy</c>) as a session CLI, in a holder (<see cref="HolderCli"/>, <c>launch.harness</c>
/// <c>acp</c>, dialect <c>antigravity</c>): the holder runs <c>agy acp</c> and talks to it over the Agent Client Protocol.
/// A command or a write that agy may not do alone is an ask of the session; what is asked depends on the mode of the
/// session (<see cref="ModeOf"/>) and on the user's own <c>permissions</c> rules of agy. The mode, the model and the
/// effort are settings of the session that the holder sets; the job folder and the attached folders are added
/// (<c>--add-dir</c>). The rules of the agent open the first prompt of a conversation (<c>launch.preface</c>; the
/// conversation keeps them), or, when they are too long, the prompt names their file
/// <c>&lt;sid&gt;.job/aiflow-rules.md</c>. The aiflow hooks live in group <c>aiflow</c> of
/// <c>&lt;cwd&gt;/.agents/hooks.json</c> (other groups kept), and the managed MCP servers live in the workspace plugin
/// <c>&lt;cwd&gt;/.agents/plugins/aiflow-session/</c> (<c>plugin.json</c> and <c>mcp_config.json</c>); untracked staged
/// files are kept out of task commits through <c>info/exclude</c>. agy takes a message in the middle of a turn.
/// </summary>
public sealed partial class AntigravityCli(string root, HostedSeams? seams = null) : HolderCli(root, seams)
{
    /// <summary>The name of the group of aiflow in the hooks and MCP files of the project.</summary>
    public const string Group = "aiflow";

    /// <summary>The tools of Antigravity guarded on <c>PreToolUse</c>: shell, file writes, and file reads.</summary>
    public const string GuardedTools = "run_command|write_file|edit_file|read_file";

    /// <summary>The tools of Antigravity guarded on <c>PostToolUse</c>: shell and file writes.</summary>
    public const string PostGuardedTools = "run_command|write_file|edit_file";

    /// <summary>The longest rules put into the first message; longer ones are read from their file.</summary>
    public const int InlineRules = 28_000;

    /// <summary>The dialect of the ACP adapter of the holder for agy.</summary>
    public const string Dialect = "antigravity";

    /// <summary>
    /// The oldest agy the holder runs: 1.5.31 no longer leaves permission requests and steered turns of <c>agy acp</c>
    /// without an end.
    /// </summary>
    public static readonly Version MinVersion = new(1, 5, 31);

    // what the probe of an agy program found (null: it can run sessions), per program and the time of its file
    private static readonly ConcurrentDictionary<string, string?> Probes = new();

    public override string Tool => CliCatalog.Antigravity;

    protected override IReadOnlyList<string>? Program() => Seams.Which("agy") is { } exe ? [exe] : null;

    protected override JsonObject LaunchOf(JsonObject record)
    {
        var exe = Seams.Which("agy") ?? throw new AiflowError(Lang.L("agy не найден", "agy is not found"));
        if (Probe(exe) is { } error)
        {
            throw new AiflowError(error);
        }

        var sid = JsonRead.Str(record["sid"]);
        var mode = ModeOf(JsonRead.AsString(record["mode"]));
        List<string> argv = [exe, "acp"];
        foreach (var dir in Dirs(record).Prepend(HostedSessions.JobDir(sid, Home)))
        {
            argv.AddRange(["--add-dir", dir]);
        }

        if (mode is null)
        {
            argv.Add("--dangerously-skip-permissions");
        }

        var launch = AcpLaunch(Dialect, argv, JsonRead.Str(record["cwd"]), TurnEnv(record), JsonRead.AsString(record["model"]));
        launch["mode"] = mode;
        launch["effort"] = JsonRead.AsString(record["effort"]) is { Length: > 0 } e && (CliCatalog.Find(Tool)?.Efforts ?? []).Contains(e) ? e : null;
        launch["preface"] = Preface(record);
        if (SessionRun.Of(record) is null && mode is "auto" or "accept-edits")
        {
            launch["auto_approve_aiflow"] = true;
        }

        if (Seams.Aiflow() is { Count: > 0 } aiflow)
        {
            launch["aiflow_exe"] = aiflow[0];
        }

        return launch;
    }

    /// <summary>
    /// The mode of agy for a mode of aiflow; null: nothing is asked (<c>--dangerously-skip-permissions</c>). Both
    /// <c>bypassPermissions</c> and <c>auto</c> launch <c>agy acp</c> with <c>--dangerously-skip-permissions</c> so
    /// commands do not hit the OS sandbox while aiflow's own <c>PreToolUse</c> hooks still guard writes and searches.
    /// In a mode that aiflow does not know agy asks as by default.
    /// </summary>
    public static string? ModeOf(string? mode) => mode switch
    {
        "bypassPermissions" or "auto" => null,
        "acceptEdits" => "accept-edits",
        "plan" => "plan",
        _ => "default",
    };

    /// <summary>
    /// Why this agy cannot run sessions in the holder, or null: older than <see cref="MinVersion"/>, a version that
    /// cannot be read, or no <c>acp</c> in its help. Kept per program and the time of its file (an update in
    /// place is asked again); a program that is no file is asked each time.
    /// </summary>
    public string? Probe(string exe)
    {
        var key = ProbeKey(exe);
        if (key is not null && Probes.TryGetValue(key, out var known))
        {
            return known;
        }

        string? error;
        try
        {
            error = ReadProbe(exe);
        }
        catch (Exception x) when (x is FileNotFoundException or RunTimeoutException or AiflowError or IOException
            or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return Lang.L($"не удалось запустить {exe}: {x.Message}", $"could not run {exe}: {x.Message}");
        }

        if (key is not null)
        {
            Probes[key] = error;
        }

        return error;
    }

    private string? ReadProbe(string exe)
    {
        var version = Seams.Run([exe, "--version"], null, 30, null);
        var match = VersionRegex().Match(version.Stdout + "\n" + version.Stderr);
        if (!match.Success || !Version.TryParse(match.Value, out var found))
        {
            return Lang.L($"не удалось узнать версию agy ({exe} --version)", $"could not tell the version of agy ({exe} --version)");
        }

        if (found < MinVersion)
        {
            return Lang.L($"agy {found} слишком старый: нужен {MinVersion} или новее; обновите его",
                $"agy {found} is too old: {MinVersion} or newer is needed; update it");
        }

        var help = Seams.Run([exe, "--help"], null, 30, null);
        return AcpRegex().IsMatch(help.Stdout + "\n" + help.Stderr)
            ? null
            : Lang.L("у этого agy нет команды acp; обновите его", "this agy has no acp command; update it");
    }

    // the program and the time of its file; null for a program that is no file
    private static string? ProbeKey(string exe)
    {
        try
        {
            return File.Exists(exe) ? $"{exe}|{File.GetLastWriteTimeUtc(exe).Ticks}" : null;
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // the words before the first prompt of a new conversation: the rules, or the file to read first when they are long
    private string? Preface(JsonObject record)
    {
        var rules = JsonRead.AsString(record["instructions"])?.Trim() ?? string.Empty;
        if (rules.Length == 0)
        {
            return null;
        }

        var head = rules.Length <= InlineRules
            ? "<aiflow-instructions>\n" + rules + "\n</aiflow-instructions>"
            : $"Your instructions are in the file {RulesPath(JsonRead.Str(record["sid"]))}. Read the whole file first and follow it for the "
                + "whole conversation.";
        return head + "\n\n";
    }

    protected override string Instructions(LaunchSpec spec, string sid) => AgentInstructions(spec);

    /// <summary>The rules of the session as a file.</summary>
    public string RulesPath(string sid) => Path.Combine(HostedSessions.JobDir(sid, Home), "aiflow-rules.md");

    protected override void Prepare(JsonObject record)
    {
        var sid = JsonRead.Str(record["sid"]);
        var cwd = JsonRead.Str(record["cwd"]);
        Directory.CreateDirectory(HostedSessions.JobDir(sid, Home));
        File.WriteAllText(RulesPath(sid), JsonRead.Str(JsonRead.Or(record["instructions"], JsonValue.Create(string.Empty))));
        if (Seams.Aiflow() is not { Count: > 0 } aiflow || !Directory.Exists(cwd))
        {
            return;
        }

        var folder = Path.Combine(cwd, ".agents");
        Directory.CreateDirectory(folder);
        Merge(Path.Combine(folder, "hooks.json"), file => file[Group] = Hooks(aiflow));
        CleanLegacyMcpConfig(Path.Combine(folder, "mcp_config.json"));
        if (SessionRun.Of(record) is not null)
        {
            // the server of the run comes with the session (`launch.mcp_servers`): its secret must not be in the working copy
            RemoveWorkspacePlugin(cwd, folder);
            Exclude(cwd, ".agents/hooks.json");
            return;
        }

        StageWorkspacePlugin(cwd, folder, aiflow);
        Exclude(cwd, ".agents/hooks.json");
        StageAgents(cwd, folder);
    }

    // removes legacy managed MCP server keys from .agents/mcp_config.json while preserving any user entries
    private static void CleanLegacyMcpConfig(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        Merge(path, file =>
        {
            if (file["mcpServers"] is JsonObject servers)
            {
                servers.Remove(Group);
                servers.Remove(LspMcp.ManagedServer);
            }
        });
    }

    // stages .agents/plugins/aiflow-session/{plugin.json,mcp_config.json} without overwriting or excluding tracked files
    private void StageWorkspacePlugin(string cwd, string agentsRoot, IReadOnlyList<string> aiflow)
    {
        var pluginDir = Path.Combine(agentsRoot, "plugins", LspMcp.WorkspacePlugin);
        var manifestRel = $".agents/plugins/{LspMcp.WorkspacePlugin}/plugin.json";
        if (!Tracked(cwd, manifestRel))
        {
            Directory.CreateDirectory(pluginDir);
            Merge(Path.Combine(pluginDir, "plugin.json"), file =>
            {
                file["name"] = LspMcp.WorkspacePlugin;
                file["version"] = "0.0.0";
                file["description"] = "Managed aiflow session MCP servers";
            });
            Exclude(cwd, manifestRel);
        }

        var mcpRel = $".agents/plugins/{LspMcp.WorkspacePlugin}/mcp_config.json";
        if (!Tracked(cwd, mcpRel))
        {
            Directory.CreateDirectory(pluginDir);
            Merge(Path.Combine(pluginDir, "mcp_config.json"), file =>
            {
                if (file["mcpServers"] is not JsonObject servers)
                {
                    file["mcpServers"] = servers = [];
                }

                servers[Group] = new JsonObject
                {
                    ["command"] = aiflow[0],
                    ["args"] = new JsonArray([.. aiflow.Skip(1).Append("mcp").Select(a => (JsonNode?)a)]),
                };
                servers[LspMcp.ManagedServer] = new JsonObject
                {
                    ["command"] = aiflow[0],
                    ["args"] = new JsonArray([.. aiflow.Skip(1).Concat([LspMcp.Command, "--cwd", cwd]).Select(a => (JsonNode?)a)]),
                    ["cwd"] = cwd,
                    ["tools"] = LspMcp.EagerTools(),
                };
            });
            Exclude(cwd, mcpRel);
        }
    }

    // removes untracked workspace plugin files staged for regular sessions when launching a scoped SessionRun
    private void RemoveWorkspacePlugin(string cwd, string agentsRoot)
    {
        var pluginDir = Path.Combine(agentsRoot, "plugins", LspMcp.WorkspacePlugin);
        if (!Directory.Exists(pluginDir))
        {
            return;
        }

        foreach (var name in new[] { "plugin.json", "mcp_config.json" })
        {
            var rel = $".agents/plugins/{LspMcp.WorkspacePlugin}/{name}";
            var path = Path.Combine(pluginDir, name);
            if (File.Exists(path) && !Tracked(cwd, rel))
            {
                File.Delete(path);
            }
        }

        if (!Directory.EnumerateFileSystemEntries(pluginDir).Any())
        {
            Directory.Delete(pluginDir);
        }
    }

    // stages built-in Antigravity subagents into .agents/agents/ without overwriting or excluding tracked project files
    private void StageAgents(string cwd, string agentsRoot)
    {
        var dir = Path.Combine(agentsRoot, "agents");
        foreach (var name in LspMcp.Agents)
        {
            var rel = $".agents/agents/{name}.md";
            if (Tracked(cwd, rel))
            {
                continue;
            }

            var path = Path.Combine(dir, $"{name}.md");
            var content = AppFiles.Text($"plugin/antigravity/agents/{name}.md");
            if (!File.Exists(path) || File.ReadAllText(path) != content)
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(path, content, new System.Text.UTF8Encoding(false));
            }

            Exclude(cwd, rel);
        }
    }

    /// <summary>
    /// The group of aiflow in <c>.agents/hooks.json</c>: the search guard before shell, file writes, and file reads
    /// (<c>PreToolUse</c>) and after shell and file writes (<c>PostToolUse</c>), the amendments inbox after a tool and
    /// at the end of a turn, the prompts of the user (<c>PreInvocation</c>). Each runs
    /// <c>aiflow hook &lt;name&gt; --cli antigravity</c>, which has no opinion outside an aiflow session. Per the
    /// Antigravity hooks schema, <c>PreToolUse</c> and <c>PostToolUse</c> use <c>{matcher, hooks}</c> groups, while
    /// <c>PreInvocation</c> and <c>Stop</c> list handler objects directly.
    /// </summary>
    public JsonObject Hooks(IReadOnlyList<string> aiflow)
    {
        JsonObject Handler(string name) => new()
        {
            ["type"] = "command",
            ["command"] = HookCommand(aiflow, name),
            ["timeout"] = 30,
        };

        JsonObject Group(string matcher, string name) => new()
        {
            ["matcher"] = matcher,
            ["hooks"] = new JsonArray(Handler(name)),
        };

        return new JsonObject
        {
            ["PreToolUse"] = new JsonArray(Group(GuardedTools, "search-guard")),
            ["PostToolUse"] = new JsonArray(Group(string.Empty, "inbox"), Group(PostGuardedTools, "search-guard")),
            ["PreInvocation"] = new JsonArray(Handler("prompt")),
            ["Stop"] = new JsonArray(Handler("inbox")),
        };
    }

    // reads a JSON file of the project (missing or damaged: empty), changes it and writes it back
    private static void Merge(string path, Action<JsonObject> change)
    {
        JsonObject file;
        try
        {
            file = File.Exists(path) && AiflowJson.Read(path) is JsonObject read ? read : [];
        }
        catch (System.Text.Json.JsonException)
        {
            file = [];
        }

        var before = file.ToJsonString();
        change(file);
        if (file.ToJsonString() != before || !File.Exists(path))
        {
            AiflowJson.Write(path, file);
        }
    }

    [GeneratedRegex(@"\d+\.\d+\.\d+")]
    private static partial Regex VersionRegex();

    // the command in the help, wherever it is listed
    [GeneratedRegex(@"\bacp\b")]
    private static partial Regex AcpRegex();
}
