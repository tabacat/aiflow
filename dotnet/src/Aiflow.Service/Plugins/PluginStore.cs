using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.PluginHost;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Plugins;

/// <summary>
/// An installed plugin. <paramref name="Folder"/>: the name of its folder in <c>versions/</c>. <paramref name="Rights"/>:
/// what the user agreed to; the process of the plugin gets these and not those of the package. <paramref name="TaskLimit"/>:
/// the largest number of its unfinished tasks that the user set; null: <see cref="DefaultTaskLimit"/>.
/// </summary>
public sealed record InstalledPlugin(string Id, PluginText Name, PluginText Description, string Version, PluginApi Api, string Entry, string Folder,
    string Source, string Sha256, bool Enabled, IReadOnlyList<string> Rights, int? TaskLimit = null)
{
    public const int DefaultTaskLimit = 10;

    public const int MaxTaskLimit = 100;

    /// <summary>What the user agreed to for each agent, by its name.</summary>
    public IReadOnlyDictionary<string, AcceptedAgent> Agents { get; init; } = new Dictionary<string, AcceptedAgent>();

    /// <summary>What the user chose for an agent to run on, by its name; no entry: the plugin decides.</summary>
    public IReadOnlyDictionary<string, PluginAgentCli> RunsOn { get; init; } = new Dictionary<string, PluginAgentCli>();

    /// <summary>It can queue: tasks, runs of agents or both. They share one limit.</summary>
    public bool Queues => Rights.Any(r => r is PluginRights.TasksCreate or PluginRights.Agents or PluginRights.AgentsShared);
}

/// <summary>What the user agreed to for one agent.</summary>
/// <param name="Access"><see cref="AgentAccess"/>.</param>
/// <param name="Tools">The tools of other plugins, as <c>&lt;plugin&gt;/&lt;tool&gt;</c>.</param>
public sealed record AcceptedAgent(string Access, IReadOnlyList<string> Tools);

/// <summary>The content of <c>plugins.json</c>.</summary>
public sealed record PluginsFile(IReadOnlyList<string> Sources, IReadOnlyList<InstalledPlugin> Plugins, bool CatalogSeeded = false)
{
    public InstalledPlugin? Find(string id) => Plugins.FirstOrDefault(p => p.Id == id);

    /// <summary>The same with <paramref name="plugin"/> in the place of the one with its id, or at the end.</summary>
    public PluginsFile With(InstalledPlugin plugin) => this with
    {
        Plugins = Find(plugin.Id) is null ? [.. Plugins, plugin] : [.. Plugins.Select(p => p.Id == plugin.Id ? plugin : p)],
    };
}

/// <summary>
/// The files of the app plugins, <c>&lt;home&gt;/app-plugins/</c>: <c>plugins.json</c> and for each id <c>versions/</c>,
/// <c>data/</c>, <c>secrets.json</c> and <c>log.txt</c>. Only the service writes them. A damaged <c>plugins.json</c> is an error
/// of every call and is never overwritten: it is read again until it is well.
/// </summary>
public sealed class PluginStore(string home)
{
    private const int Schema = 1;

    private readonly Lock _gate = new();
    private PluginsFile? _file;

    public string Root { get; } = Path.Combine(home, "app-plugins");

    /// <summary>The packages that wait for an install; nothing in it outlives the service.</summary>
    public string Prepared => Path.Combine(Root, ".prepared");

    public string FilePath => Path.Combine(Root, "plugins.json");

    public string Of(string id) => Path.Combine(Root, id);

    public string Versions(string id) => Path.Combine(Of(id), "versions");

    public string Data(string id) => Path.Combine(Of(id), "data");

    public string Secrets(string id) => Path.Combine(Of(id), "secrets.json");

    public string Log(string id) => Path.Combine(Of(id), "log.txt");

    /// <summary>The folder with the files of the installed version.</summary>
    public string Package(InstalledPlugin plugin) => Path.Combine(Versions(plugin.Id), plugin.Folder);

    /// <exception cref="AiflowError">The file is damaged.</exception>
    public PluginsFile Read()
    {
        lock (_gate)
        {
            return _file ??= Load();
        }
    }

    /// <summary>Changes the file; <paramref name="change"/> gets its content of this moment.</summary>
    /// <exception cref="AiflowError">The file is damaged or cannot be written.</exception>
    public PluginsFile Change(Func<PluginsFile, PluginsFile> change)
    {
        lock (_gate)
        {
            var next = change(_file ??= Load());
            try
            {
                AiflowJson.Write(FilePath, Json(next));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new AiflowError($"{FilePath}: {e.Message}");
            }

            return _file = next;
        }
    }

    private static JsonObject Json(PluginsFile file)
    {
        var plugins = new JsonObject();
        foreach (var p in file.Plugins)
        {
            var plugin = new JsonObject
            {
                ["name"] = p.Name.Json(),
                ["description"] = p.Description.Json(),
                ["version"] = p.Version,
                ["api"] = p.Api.ToString(),
                ["entry"] = p.Entry,
                ["folder"] = p.Folder,
                ["source"] = p.Source,
                ["sha256"] = p.Sha256,
                ["enabled"] = p.Enabled,
                ["rights"] = Texts(p.Rights),
            };
            if (p.TaskLimit is { } limit)
            {
                plugin["task_limit"] = limit;
            }

            if (p.Agents.Count > 0)
            {
                plugin["agents"] = new JsonObject(p.Agents.Select(a =>
                    KeyValuePair.Create(a.Key, (JsonNode?)new JsonObject { ["access"] = a.Value.Access, ["tools"] = Texts(a.Value.Tools) })));
            }

            if (p.RunsOn.Count > 0)
            {
                plugin["runs_on"] = new JsonObject(p.RunsOn.Select(r => KeyValuePair.Create(r.Key, (JsonNode?)r.Value.Json())));
            }

            plugins[p.Id] = plugin;
        }

        var obj = new JsonObject { ["schema"] = Schema, ["sources"] = Texts(file.Sources), ["plugins"] = plugins };
        if (file.CatalogSeeded)
        {
            obj["catalog_seeded"] = true;
        }

        return obj;
    }

    /// <summary>A JSON list of texts.</summary>
    internal static JsonArray Texts(IEnumerable<string> items) => [.. items.Select(i => (JsonNode)i)];

    private PluginsFile Load()
    {
        JsonNode? node;
        try
        {
            node = AiflowJson.Parse(System.Text.Encoding.UTF8.GetString(AiflowJson.ReadShared(FilePath)));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new PluginsFile([], []);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            throw Damaged(e.Message);
        }

        if (node is not JsonObject json || JsonRead.Int(json["schema"]) is not { } schema)
        {
            throw Damaged(L("это не список плагинов", "it is not a list of plugins"));
        }

        if (schema != Schema)
        {
            throw Damaged(L("файл записан другой версией aiflow", "another version of aiflow wrote the file"));
        }

        if (json["sources"] is not JsonArray sources || sources.Any(s => JsonRead.AsString(s) is null) || json["plugins"] is not JsonObject plugins)
        {
            throw Damaged(L("нет sources или plugins", "sources or plugins is missing"));
        }

        return new PluginsFile([.. sources.Select(s => JsonRead.AsString(s)!)],
            [.. plugins.Select(p => Plugin(p.Key, p.Value as JsonObject))],
            CatalogSeeded: JsonRead.Truthy(json["catalog_seeded"]));
    }

    private InstalledPlugin Plugin(string id, JsonObject? p)
    {
        // the names of folders and files come from here: nothing else than what an install writes
        if (p is null || !PluginManifest.IsId(id) || !PluginManifest.IsVersion(JsonRead.AsString(p["version"]))
            || !PluginApi.TryParse(JsonRead.AsString(p["api"]), out var api)
            || JsonRead.AsString(p["entry"]) is not { Length: > 0 } entry || Path.GetFileName(entry) != entry
            || JsonRead.AsString(p["folder"]) is not { Length: > 0 } folder || Path.GetFileName(folder) != folder || folder is "." or ".."
            || JsonRead.AsString(p["source"]) is not { } source || JsonRead.AsString(p["sha256"]) is not { } sha
            || p["enabled"]?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)
            || p["rights"] is not JsonArray rights || rights.Any(r => JsonRead.AsString(r) is null)
            || (p["task_limit"] is { } limit && JsonRead.Int(limit) is not (>= 1 and <= InstalledPlugin.MaxTaskLimit))
            || AgentsOf(p["agents"]) is not { } agents || RunsOnOf(p["runs_on"]) is not { } runsOn)
        {
            throw Damaged(L($"запись плагина {id}", $"the entry of the plugin {id}"));
        }

        return new InstalledPlugin(id, PluginText.Read(p["name"], id), PluginText.Read(p["description"], string.Empty),
            JsonRead.AsString(p["version"])!, api, entry, folder, source, sha, JsonRead.Truthy(p["enabled"]),
            [.. rights.Select(r => JsonRead.AsString(r)!)], (int?)JsonRead.Int(p["task_limit"]))
        { Agents = agents, RunsOn = runsOn };
    }

    // null: damaged. Only the shape: the start of a run says what of a choice does not fit
    private static Dictionary<string, PluginAgentCli>? RunsOnOf(JsonNode? node)
    {
        if (node is not (null or JsonObject))
        {
            return null;
        }

        var chosen = new Dictionary<string, PluginAgentCli>(StringComparer.Ordinal);
        foreach (var (name, entry) in node as JsonObject ?? [])
        {
            if (entry is not JsonObject choice || JsonRead.AsString(choice["cli"]) is not { Length: > 0 } cli
                || JsonRead.AsString(choice["model"]) is not { } model || JsonRead.AsString(choice["effort"]) is not { } effort)
            {
                return null;
            }

            chosen[name] = new PluginAgentCli(cli, model, effort);
        }

        return chosen;
    }

    // null: damaged. An older aiflow wrote no agents
    private static Dictionary<string, AcceptedAgent>? AgentsOf(JsonNode? node)
    {
        if (node is not (null or JsonObject))
        {
            return null;
        }

        var agents = new Dictionary<string, AcceptedAgent>(StringComparer.Ordinal);
        foreach (var (name, entry) in node as JsonObject ?? [])
        {
            if (entry is not JsonObject agent || JsonRead.AsString(agent["access"]) is not (AgentAccess.Read or AgentAccess.Write)
                || agent["tools"] is not JsonArray tools || tools.Any(t => JsonRead.AsString(t) is null))
            {
                return null;
            }

            agents[name] = new AcceptedAgent(JsonRead.AsString(agent["access"])!, [.. tools.Select(t => JsonRead.AsString(t)!)]);
        }

        return agents;
    }

    private AiflowError Damaged(string why) => new(L($"Файл {FilePath} повреждён: {why}. Плагины не запущены; исправьте или удалите файл.",
        $"The file {FilePath} is damaged: {why}. The plugins do not run; correct or delete the file."));

    /// <summary>
    /// Returns full paths of plugin version directories currently referenced by active (non-stopped) hosted sessions
    /// under <c>&lt;home&gt;/sessions/hosted/*.json</c>, so updates and removals never delete files of a live session.
    /// </summary>
    public static HashSet<string> ActivePluginFolders(string home)
    {
        var active = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var hostedDir = Path.Combine(home, "sessions", "hosted");
        if (!Directory.Exists(hostedDir))
        {
            return active;
        }

        foreach (var file in Directory.EnumerateFiles(hostedDir, "*.json"))
        {
            try
            {
                if (AiflowJson.Parse(File.ReadAllText(file)) is not JsonObject record)
                {
                    continue;
                }

                if (string.Equals(JsonRead.AsString(record["status"]), "stopped", StringComparison.Ordinal))
                {
                    continue;
                }

                if (JsonRead.AsString(record["launch"]?["plugin_folder"]) is { Length: > 0 } folder)
                {
                    active.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or AiflowError)
            {
            }
        }

        return active;
    }
}
