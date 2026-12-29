using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Plugin.Agents;
using Aiflow.Plugin.Agents.Shared;
using Aiflow.Plugin.Notifications;
using Aiflow.Plugin.Projects;
using Aiflow.Plugin.Tasks;
using Aiflow.Plugin.Tasks.Create;
using Aiflow.PluginHost;
using Aiflow.Server.Modes;
using Aiflow.Service.CliTools;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Plugins;

/// <summary>
/// The app plugins of the service: the sources and what they offer, the install and the processes. The panel calls it on its
/// request threads. Reading a source and downloading a package hold no other call; what changes the installed plugins goes one
/// after another. An <see cref="AiflowError"/> is the answer for the user.
/// </summary>
public sealed class AppPlugins : Server.Panel.IPanelPlugins, IDisposable
{
    /// <summary>The time between two readings of the sources.</summary>
    public static readonly TimeSpan RefreshEvery = TimeSpan.FromHours(6);

    /// <summary>How long a reading of events without any waits for them.</summary>
    private static readonly TimeSpan EventWait = TimeSpan.FromSeconds(30);

    private const int LogBytes = 256 * 1024;

    private readonly ServiceSeams _seams;
    private readonly string _home;
    private readonly PluginStore _store;
    private readonly Action _changed;
    private readonly Action<string> _log;
    private readonly PluginRights _rights;
    private readonly PluginAccess _access;
    private readonly PluginTasks _tasks;
    private readonly PluginAgentRuns _runs;
    private readonly PluginNotices _notices;
    private readonly PluginDecisions _decisions;

    // held while the installed plugins change: the file, the folders and the processes together
    private readonly Lock _change = new();
    private readonly ConcurrentDictionary<string, PluginRunner> _runners = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PreparedPackage> _prepared = new(StringComparer.Ordinal); // by the id of the plugin
    private readonly ConcurrentDictionary<string, SourceRead> _read = new(StringComparer.Ordinal); // by the address
    private readonly ConcurrentDictionary<string, PluginManifest> _manifests = new(StringComparer.Ordinal); // by the folder of the package

    // there while an installed plugin has the right `events`; _change guards the field
    private volatile EventJournal? _journal;
    private volatile bool _journalDue = true; // it is not in step with plugins.json: not opened yet, or that failed

    private readonly Lock _refreshGate = new();
    private Task _refresh = Task.CompletedTask;
    private Timer? _timer;
    private volatile bool _closed;

    /// <summary>
    /// <paramref name="changed"/>: the state for the panel changed. <paramref name="access"/>: the queue for the API of the
    /// plugins; null: there are no projects. <paramref name="cliState"/>: the state of a CLI for an agent
    /// (<see cref="Core.CliTools.CliStates"/>); null: it is detected.
    /// </summary>
    public AppPlugins(ServiceSeams seams, string home, Action changed, Action<string> log, PluginAccess? access = null,
        Func<CliToolSpec, string>? cliState = null)
    {
        (_seams, _home, _changed, _log) = (seams, home, changed, log);
        _store = new PluginStore(home);
        _rights = seams.PluginRights;
        _access = access ?? new PluginAccess(() => [], _ => { }, new ToastQueue(seams, new ChangeFeed()), () => new ToastPanel(string.Empty));
        _tasks = new PluginTasks(_access, seams.Clock);
        _notices = new PluginNotices(_access, home, seams.Clock);
        _decisions = new PluginDecisions(_access, seams);
        Tools = new PluginToolCalls(_store.Read, ToolsOf, _runners.GetValueOrDefault);
        Checks = new PluginCheckCalls(_store.Read, ManifestOf, _runners.GetValueOrDefault, seams.PluginTimes.CheckWait);
        var detector = new CliDetector(seams);
        _runs = new PluginAgentRuns(_tasks, _access, new AgentSources(_store.Read, ManifestOf, _store.Package, _runners.GetValueOrDefault,
            cliState ?? (spec => JsonRead.Str(detector.Row(spec, models: false)["state"]))), seams.Clock);
    }

    /// <summary>The official aiflow plugin catalog seeded once on first service startup.</summary>
    public const string OfficialCatalog = "github:tabacat/claude-plugins@app-plugins";

    /// <summary>The calls of the tools that the plugins give to agents.</summary>
    public PluginToolCalls Tools { get; }

    /// <summary>The checks of the runs of the plugins' agents.</summary>
    public PluginCheckCalls Checks { get; }

    /// <summary>The registry of installed CLI plugins.</summary>
    public CliRegistry CliRegistry { get; } = new();

    /// <summary>What a source gave at its last reading: a catalog, or why there is none.</summary>
    private sealed record SourceRead(string Kind, PluginCatalog? Catalog, string? Error);

    /// <summary>Seeds the official plugin catalog once (if not previously seeded); never re-adds it if removed.</summary>
    public void EnsureOfficialCatalog()
    {
        lock (_change)
        {
            var file = _store.Read();
            if (file.CatalogSeeded)
            {
                return;
            }

            _store.Change(f => f.CatalogSeeded
                ? f
                : f with
                {
                    CatalogSeeded = true,
                    Sources = f.Sources.Contains(OfficialCatalog, StringComparer.Ordinal)
                        ? f.Sources
                        : [.. f.Sources, OfficialCatalog],
                });
        }
    }

    /// <summary>Starts the enabled plugins and reads the sources in the background. It never throws.</summary>
    public void Start()
    {
        try
        {
            PluginPackages.Delete(_store.Prepared);
            SyncCliRegistry();
            StartEnabled();
            foreach (var plugin in _store.Read().Plugins)
            {
                DropOldVersions(plugin);
            }

            PruneOrphanedVersions();
        }
        catch (AiflowError e)
        {
            _log(e.Message);
        }

        Refresh();
        _timer = new Timer(_ => Refresh(), null, RefreshEvery, RefreshEvery);
    }

    /// <inheritdoc/>
    public JsonArray Plugins()
    {
        try
        {
            return [.. _store.Read().Plugins.Select(p =>
            {
                var plugin = new JsonObject { ["id"] = p.Id, ["name"] = p.Name.Current, ["version"] = p.Version, ["state"] = StateOf(p).State };
                if (p.Rights.Contains(PluginRights.Tab))
                {
                    plugin["tab"] = TabOf(p);
                }

                return (JsonNode)plugin;
            })];
        }
        catch (AiflowError)
        {
            return []; // the settings say what is wrong
        }
    }

    /// <summary>
    /// The settings: <c>{plugins, offered, sources}</c>. A source that was never read is waited for, not longer than
    /// <paramref name="wait"/>, and then has <c>reading</c>; a later reading holds nobody up.
    /// </summary>
    public JsonObject List(TimeSpan wait)
    {
        StartEnabled(); // the file was damaged at the start and is well now
        var file = _store.Read();
        if (!file.Sources.All(_read.ContainsKey))
        {
            Refresh().Wait(wait);
            file = _store.Read();
        }

        var offered = new JsonArray();
        var sources = new JsonArray();
        foreach (var address in file.Sources)
        {
            if (_read.GetValueOrDefault(address) is not { } read)
            {
                sources.Add(new JsonObject { ["address"] = address, ["kind"] = KindOf(address), ["count"] = 0, ["reading"] = true });
                continue;
            }

            var source = new JsonObject { ["address"] = address, ["kind"] = read.Kind, ["count"] = read.Catalog?.Plugins.Count ?? 0 };
            if (read.Error is not null)
            {
                source["error"] = read.Error;
            }

            if (read.Catalog is { Skipped.Count: > 0 } broken)
            {
                source["skipped"] = PluginStore.Texts(broken.Skipped);
            }

            sources.Add(source);
            foreach (var plugin in read.Catalog?.Plugins.Where(p => file.Find(p.Id) is null) ?? [])
            {
                var best = plugin.Best(_seams.OwnVersion);
                var offer = new JsonObject
                {
                    ["id"] = plugin.Id,
                    ["name"] = plugin.Name.Current,
                    ["description"] = plugin.Description.Current,
                    ["version"] = (best ?? plugin.Versions[0]).Version,
                    ["source"] = address,
                };
                if (best is null)
                {
                    offer["incompatible"] = plugin.Versions[0].Problem(_seams.OwnVersion);
                }

                offered.Add(offer);
            }
        }

        return new JsonObject { ["plugins"] = new JsonArray([.. file.Plugins.Select(p => (JsonNode)Row(p))]), ["offered"] = offered, ["sources"] = sources };
    }

    /// <summary>Reads every source again and waits for it.</summary>
    public void RefreshNow() => Refresh().Wait();

    public void AddSource(string address)
    {
        var source = PluginSource.Of(address, _seams, _home);
        if (_store.Read().Sources.Contains(source.Address, StringComparer.OrdinalIgnoreCase))
        {
            throw new AiflowError(L("такой источник уже есть", "this source is already there"));
        }

        _read[source.Address] = new SourceRead(source.Kind, source.Catalog(), null); // a source that cannot be read is not added
        _store.Change(f => f.Sources.Contains(source.Address) ? f : f with { Sources = [.. f.Sources, source.Address] });
    }

    /// <summary>The plugins of the source stay and run on, without updates.</summary>
    public void RemoveSource(string address)
    {
        _store.Change(f => f with { Sources = [.. f.Sources.Where(s => s != address)] });
        _read.TryRemove(address, out _);
    }

    /// <summary>
    /// Downloads and checks the newest version that this aiflow runs: → what the user has to agree to, with the
    /// <c>token</c> of the package for <see cref="Install"/>. <c>ask</c>: it is an install or something is new, so the user
    /// has to see it first.
    /// </summary>
    public JsonObject Prepare(string id, string address)
    {
        var file = _store.Read();
        if (!file.Sources.Contains(address))
        {
            throw new AiflowError(L("такого источника нет", "there is no such source"));
        }

        var installed = file.Find(id);
        CheckSource(installed, address);
        var source = PluginSource.Of(address, _seams, _home);
        var catalog = source.Catalog();
        _read[address] = new SourceRead(source.Kind, catalog, null);
        var plugin = catalog.Plugins.FirstOrDefault(p => p.Id == id)
            ?? throw new AiflowError(L($"в источнике нет плагина {id}", $"the source has no plugin {id}"));
        var version = plugin.Best(_seams.OwnVersion) ?? throw new AiflowError(plugin.Versions[0].Problem(_seams.OwnVersion)!);
        var package = PluginPackages.Prepare(source, plugin, version, _store.Prepared, _rights);
        PreparedPackage? old = null;
        _prepared.AddOrUpdate(id, package, (_, before) =>
        {
            old = before;
            return package;
        });
        Drop(old);
        _changed();

        var answer = new JsonObject
        {
            ["token"] = package.Token,
            ["id"] = id,
            ["name"] = package.Manifest.Name.Current,
            ["version"] = package.Manifest.Version,
            ["source"] = address,
            ["rights"] = PluginStore.Texts(package.Manifest.Rights),
            ["critical"] = PluginStore.Texts(_rights.Critical(package.Manifest.Rights)),
            ["touches"] = PluginStore.Texts(package.Touches),
            ["ask"] = installed is null || Asks(package, installed),
        };
        ShowTools(answer, package.Manifest.Tools);
        ShowAgents(answer, package.Manifest, installed);
        if (installed is not null)
        {
            answer["from"] = installed.Version;
            answer["added"] = PluginStore.Texts(Added(package, installed));
        }

        return answer;
    }

    /// <summary>
    /// Installs the prepared package and starts it; an update takes the place of the running version. <paramref name="critical"/>:
    /// the critical rights that the user ticked.
    /// </summary>
    public void Install(string token, IReadOnlyCollection<string> critical)
    {
        lock (_change)
        {
            var package = _prepared.Values.FirstOrDefault(p => p.Token == token)
                ?? throw new AiflowError(L("этот пакет уже не ждёт установки: откройте её снова", "this package does not wait for an install any more: open it again"));
            var manifest = package.Manifest;
            var installed = _store.Read().Find(manifest.Id);
            CheckSource(installed, package.Source);
            foreach (var right in _rights.Critical(manifest.Rights).Where(r => installed?.Rights.Contains(r) != true && !critical.Contains(r)))
            {
                throw new AiflowError(L($"на право «{right}» нужно отдельное согласие", $"the right \"{right}\" needs a consent of its own"));
            }

            if (manifest.Cli is not null && (installed?.Enabled ?? true))
            {
                var candidate = CliRegistry.ParseDescriptorFromManifest(Path.Combine(package.Folder, PluginManifest.FileName),
                    _store.Package(new InstalledPlugin(manifest.Id, manifest.Name, manifest.Description, manifest.Version, manifest.Api, manifest.Entry,
                        $"{manifest.Version}-{package.Sha256[..8]}", package.Source, package.Sha256, true, manifest.Rights, installed?.TaskLimit)),
                    manifest.Id, manifest.Version, true);
                if (candidate is not null && CliRegistry.CollisionWith(candidate) is { } collision)
                {
                    throw new AiflowError(collision);
                }
            }

            var plugin = new InstalledPlugin(manifest.Id, manifest.Name, manifest.Description, manifest.Version, manifest.Api, manifest.Entry,
                $"{manifest.Version}-{package.Sha256[..8]}", package.Source, package.Sha256, installed?.Enabled ?? true, manifest.Rights, installed?.TaskLimit)
            {
                Agents = manifest.Agents.ToDictionary(a => a.Name, a => new AcceptedAgent(a.Access, a.ForeignTools), StringComparer.Ordinal),
                RunsOn = (installed?.RunsOn ?? new Dictionary<string, PluginAgentCli>()).Where(r => manifest.Agents.Any(a => a.Name == r.Key))
                    .ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal),
            };
            var folder = _store.Package(plugin);
            if (Directory.Exists(folder))
            {
                StopRunner(plugin.Id); // the same package again: its files are in use
                PluginPackages.Delete(folder);
            }

            Move(package.Folder, folder);
            StopRunner(plugin.Id);
            // before plugins.json: after a crash between the two an installed plugin has its starting point
            SyncJournal(_store.Read().With(plugin), installed?.Rights.Contains(PluginRights.Events) == true ? null : plugin.Id);
            _store.Change(f => f.With(plugin));
            SyncCliRegistry();
            _prepared.TryRemove(KeyValuePair.Create(plugin.Id, package));
            Drop(package);
            StartRunner(plugin);
            DropOldVersions(plugin);
        }

        _changed();
    }

    public void Enable(string id, bool enabled)
    {
        lock (_change)
        {
            var plugin = Installed(id) with { Enabled = enabled };
            if (enabled)
            {
                var manifestPath = Path.Combine(_store.Package(plugin), PluginManifest.FileName);
                if (File.Exists(manifestPath)
                    && CliRegistry.ParseDescriptorFromManifest(manifestPath, _store.Package(plugin), plugin.Id, plugin.Version, true) is { } candidate
                    && CliRegistry.CollisionWith(candidate) is { } collision)
                {
                    throw new AiflowError(collision);
                }
            }

            _store.Change(f => f.With(plugin));
            SyncCliRegistry();
            StopRunner(id);
            StartRunner(plugin);
        }

        _changed();
    }

    /// <summary>The largest number of unfinished tasks and runs of the plugin; those above it go on, new ones are refused.</summary>
    public void SetTaskLimit(string id, double limit)
    {
        if (limit is not (>= 1 and <= InstalledPlugin.MaxTaskLimit) || limit % 1 != 0)
        {
            throw new AiflowError(L($"нужно целое число от 1 до {InstalledPlugin.MaxTaskLimit}", $"a whole number from 1 to {InstalledPlugin.MaxTaskLimit} is needed"));
        }

        lock (_change)
        {
            var plugin = Installed(id);
            if (!plugin.Queues)
            {
                throw new AiflowError(PluginRights.Refusal(PluginRights.TasksCreate));
            }

            _store.Change(f => f.With(plugin with { TaskLimit = (int)limit }));
        }
    }

    /// <summary>
    /// What the new runs of the agent work on; null: the plugin decides again. A CLI that is not ready is taken, that changes
    /// without this setting.
    /// </summary>
    public void SetAgentCli(string id, string agent, PluginAgentCli? value)
    {
        lock (_change)
        {
            var plugin = Installed(id);
            var manifest = ManifestOf(plugin) ?? throw new AiflowError(L($"пакет плагина {id} не читается", $"the package of the plugin {id} cannot be read"));
            var found = manifest.Agents.FirstOrDefault(a => a.Name == agent)
                ?? throw new AiflowError(L($"у плагина {id} нет агента {agent}", $"the plugin {id} has no agent {agent}"));
            if (value is not null && AgentAccess.Refusal(value.Cli, found.Access) is { } refusal)
            {
                throw new AiflowError($"{CliCatalog.Find(value.Cli)?.Name ?? value.Cli}: {refusal}");
            }

            var chosen = plugin.RunsOn.Where(r => r.Key != agent).ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal);
            if (value is not null)
            {
                chosen[agent] = value;
            }

            _store.Change(f => f.With(plugin with { RunsOn = chosen }));
        }
    }

    /// <summary>A queue pass of the project is over: its transitions go into the event journal. It never throws.</summary>
    public void Noted(string root)
    {
        try
        {
            if (_journalDue)
            {
                lock (_change)
                {
                    SyncJournal(_store.Read());
                }
            }

            if (_journal is { } journal && _access.Projects().FirstOrDefault(p => p.Id == PanelLinks.ProjectKey(root)) is { } project)
            {
                journal.Scan(project);
            }
        }
#pragma warning disable CA1031 // the journal must not stop the passes; the next one finds the same transitions
        catch (Exception e)
#pragma warning restore CA1031
        {
            _journalDue = true;
            _log($"plugins: {EventJournal.FileName}: {e.Message}");
        }
    }

    /// <summary>Starts the plugin again, with the count of its failures from zero.</summary>
    public void Restart(string id)
    {
        lock (_change)
        {
            var plugin = Installed(id);
            StopRunner(id);
            StartRunner(plugin);
        }

        _changed();
    }

    /// <summary>Removes the plugin; its data, secrets and log only with <paramref name="data"/>.</summary>
    public void Remove(string id, bool data)
    {
        lock (_change)
        {
            Installed(id);
            StopRunner(id);
            SyncJournal(_store.Change(f => f with { Plugins = [.. f.Plugins.Where(p => p.Id != id)] }));
            SyncCliRegistry();
            DeletePluginFiles(id, data);
            if (_prepared.TryRemove(id, out var package))
            {
                Drop(package);
            }
        }

        _changed();
    }

    /// <summary>The end of the log of the plugin.</summary>
    public string Log(string id) => PluginLog.Tail(_store.Log(Installed(id).Id), LogBytes);

    /// <summary>Stops all plugins at the same time. The service ends.</summary>
    public void Dispose()
    {
        _closed = true;
        _timer?.Dispose();
        lock (_change)
        {
            Task.WaitAll([.. _runners.Values.Select(r => r.StopAsync())]);
            _runners.Clear();
            _journal?.Dispose();
            _journal = null;
        }
    }

    private static List<string> Added(PreparedPackage package, InstalledPlugin installed) => [.. package.Manifest.Rights.Except(installed.Rights)];

    // the new version waits for the consent: a new right or a new part of an agent
    private static bool Asks(PreparedPackage package, InstalledPlugin installed) => Added(package, installed).Count > 0
        || package.Manifest.Agents.Any(a => AgentNews.Of(a, installed.Agents.GetValueOrDefault(a.Name)).Any);

    private static void CheckSource(InstalledPlugin? installed, string address)
    {
        if (installed is not null && installed.Source != address)
        {
            throw new AiflowError(L($"плагин установлен из {installed.Source} и обновляется только оттуда",
                $"the plugin is installed from {installed.Source} and is updated only from there"));
        }
    }

    private static void Drop(PreparedPackage? package)
    {
        if (package is not null)
        {
            PluginPackages.Delete(Path.GetDirectoryName(package.Folder)!);
        }
    }

    // a virus scanner can still hold the new files for a moment
    private static void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt == 20)
                {
                    throw new AiflowError(L($"пакет не установлен: {e.Message}", $"the package is not installed: {e.Message}"));
                }

                Thread.Sleep(100);
            }
        }
    }

    private static void ShowTools(JsonObject answer, IReadOnlyList<PluginTool> tools)
    {
        if (tools.Count > 0)
        {
            answer["tools"] = new JsonArray([.. tools.Select(t => (JsonNode)new JsonObject
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["access"] = t.Write ? "write" : "read",
                ["shared"] = t.Shared,
            })]);
        }
    }

    /// <summary>The agents and the checks of a manifest.</summary>
    /// <param name="installed">The version that an update replaces: an agent gets <c>added</c> with what is new in it.</param>
    private static void ShowAgents(JsonObject answer, PluginManifest manifest, InstalledPlugin? installed = null)
    {
        if (manifest.Agents.Count > 0)
        {
            answer["agents"] = new JsonArray([.. manifest.Agents.Select(a =>
            {
                var agent = new JsonObject
                {
                    ["name"] = a.Name,
                    ["title"] = a.Title.Current,
                    ["description"] = a.Description.Current,
                    ["access"] = a.Access,
                    ["foreign_tools"] = PluginStore.Texts(a.ForeignTools),
                    ["shared"] = a.Shared,
                };
                if (installed is not null && AgentNews.Of(a, installed.Agents.GetValueOrDefault(a.Name)) is { Any: true } news)
                {
                    agent["added"] = new JsonObject { ["access"] = news.Write, ["foreign_tools"] = PluginStore.Texts(news.Tools) };
                }

                return (JsonNode)agent;
            })]);
        }

        if (manifest.Checks.Count > 0)
        {
            answer["checks"] = new JsonArray([.. manifest.Checks.Select(c =>
                (JsonNode)new JsonObject { ["name"] = c.Name, ["description"] = c.Description.Current })]);
        }
    }

    private IReadOnlyList<PluginTool> ToolsOf(InstalledPlugin plugin) =>
        plugin.Rights.Contains(PluginRights.AgentsTools) ? ManifestOf(plugin)?.Tools ?? [] : [];

    /// <summary>The manifest of the installed version, whose files do not change; null: it cannot be read, and the start of the plugin says it.</summary>
    private PluginManifest? ManifestOf(InstalledPlugin plugin)
    {
        try
        {
            return _manifests.GetOrAdd(_store.Package(plugin), PluginManifest.Read);
        }
        catch (AiflowError)
        {
            return null;
        }
    }

    private InstalledPlugin Installed(string id) =>
        _store.Read().Find(id) ?? throw new AiflowError(L($"плагин {id} не установлен", $"the plugin {id} is not installed"));

    private string KindOf(string address)
    {
        try
        {
            return PluginSource.Of(address, _seams, _home).Kind;
        }
        catch (AiflowError)
        {
            return "folder";
        }
    }

    private JsonObject Row(InstalledPlugin plugin)
    {
        var (state, error) = StateOf(plugin);
        var row = new JsonObject
        {
            ["id"] = plugin.Id,
            ["name"] = plugin.Name.Current,
            ["description"] = plugin.Description.Current,
            ["version"] = plugin.Version,
            ["source"] = plugin.Source,
            ["enabled"] = plugin.Enabled,
            ["state"] = state,
            ["rights"] = PluginStore.Texts(plugin.Rights),
        };
        if (error.Length > 0)
        {
            row["error"] = error;
        }

        if (plugin.Queues)
        {
            row["task_limit"] = plugin.TaskLimit ?? InstalledPlugin.DefaultTaskLimit;
        }

        ShowTools(row, ToolsOf(plugin));
        if (plugin.Rights.Contains(PluginRights.Agents) && ManifestOf(plugin) is { } manifest)
        {
            ShowAgents(row, manifest);
            foreach (var (agent, shown) in manifest.Agents.Zip((row["agents"] as JsonArray ?? []).OfType<JsonObject>()))
            {
                shown["runs_on"] = new JsonArray([.. agent.RunsOn.Select(r => (JsonNode)r.Json())]);
                if (plugin.RunsOn.GetValueOrDefault(agent.Name) is { } chosen)
                {
                    shown["chosen"] = chosen.Json();
                }
            }
        }

        var newest = _read.GetValueOrDefault(plugin.Source)?.Catalog?.Plugins.FirstOrDefault(p => p.Id == plugin.Id)?.Best(_seams.OwnVersion);
        // the plugin of an author keeps its version while he works on it: there the files count
        if (newest is not null && (newest.File is null ? newest.Sha256 != plugin.Sha256 : ServiceClient.CompareVersions(newest.Version, plugin.Version) > 0))
        {
            row["latest"] = newest.Version;
        }

        return row;
    }

    private (string State, string Error) StateOf(InstalledPlugin plugin)
    {
        if (plugin.Api.Problem(PluginApi.Current) is { } old)
        {
            return ("incompatible", old);
        }

        var runner = _runners.GetValueOrDefault(plugin.Id);
        if (_prepared.GetValueOrDefault(plugin.Id) is { } next && Asks(next, plugin))
        {
            return ("consent", string.Empty);
        }

        return !plugin.Enabled || runner is null ? (PluginRunner.Off, string.Empty) : (runner.State, runner.Error);
    }

    /// <summary>
    /// The page and why there is none. Not from <see cref="StateOf"/>: a plugin that waits for the consent runs on with its old
    /// version.
    /// </summary>
    private JsonObject TabOf(InstalledPlugin plugin)
    {
        var runner = _runners.GetValueOrDefault(plugin.Id);
        var tab = new JsonObject();
        if (runner?.Page is { Length: > 0 } page)
        {
            tab["page"] = page;
        }

        if ((plugin.Api.Problem(PluginApi.Current) ?? runner?.Error) is { Length: > 0 } error)
        {
            tab["error"] = error;
        }

        return tab;
    }

    private void StartEnabled()
    {
        lock (_change)
        {
            var file = _store.Read();
            if (_journalDue)
            {
                SyncJournal(file); // before the plugins: they find what happened while the service was off
            }

            foreach (var plugin in file.Plugins.Where(p => !_runners.ContainsKey(p.Id)))
            {
                StartRunner(plugin);
            }
        }
    }

    // Under _change. The journal and its readers follow the installed plugins; fresh: the plugin gets the right only now.
    private void SyncJournal(PluginsFile file, string? fresh = null)
    {
        if (_closed)
        {
            return;
        }

        try
        {
            List<string> readers = [.. file.Plugins.Where(p => p.Rights.Contains(PluginRights.Events)).Select(p => p.Id)];
            if (readers.Count == 0)
            {
                _journal?.Dispose();
                _journal = null;
                EventJournal.Delete(_store.Root);
            }
            else
            {
                _journal ??= new EventJournal(_store.Root, _access.Projects, _seams.Clock, _log);
                _journal.SetReaders(readers, fresh);
                _journal.Scan();
            }

            _journalDue = false;
        }
#pragma warning disable CA1031 // a plugin without events is better than no plugins; the next pass tries again
        catch (Exception e)
#pragma warning restore CA1031
        {
            _journal?.Dispose();
            _journal = null;
            _journalDue = true;
            _log($"plugins: {EventJournal.FileName}: {e.Message}");
        }
    }

    // the calls of a plugin beside its secrets; the right of each is checked already
    private PluginConnection.Handler QueueCalls(InstalledPlugin plugin) => async (method, args, cancellation) =>
    {
        switch (method)
        {
            case "projects.list":
                return new JsonArray([.. _access.Projects().Select(p => (JsonNode)PluginJson.Of(new ProjectInfo { Id = p.Id, Name = p.Name, Folder = p.Root }))]);
            case "tasks.read.list":
                return PluginJson.Of(_tasks.List(plugin.Id, PluginJson.To<TaskFilter>(args)));
            case "tasks.read.get":
                return _tasks.Get(JsonRead.AsString(args["project"]), JsonRead.AsString(args["id"])) is { } task ? PluginJson.Of(task) : null;
            case "tasks.create.enqueue":
                return PluginJson.Of(await _tasks.EnqueueAsync(plugin.Id, plugin.Name.Current, PluginJson.To<NewTask>(args), () => LimitOf(plugin.Id), cancellation)
                    .ConfigureAwait(false));
            case "agents.run":
                return PluginJson.Of(await _runs.RunAsync(plugin.Id, plugin.Name.Current, PluginJson.To<NewRun>(args), () => LimitOf(plugin.Id), cancellation)
                    .ConfigureAwait(false));
            case "agents.get":
                return _runs.Get(plugin.Id, JsonRead.AsString(args["project"]), JsonRead.AsString(args["id"])) is { } run ? PluginJson.Of(run) : null;
            case "agents.shared.list":
                return new JsonArray([.. _runs.List(plugin.Id).Select(a => (JsonNode)PluginJson.Of(a))]);
            case "agents.shared.problem":
                return _runs.Problem(plugin.Id, JsonRead.AsString(args["plugin"]), JsonRead.AsString(args["agent"]));
            case "agents.shared.run":
                return PluginJson.Of(await _runs.RunAsync(plugin.Id, plugin.Name.Current, PluginJson.To<NewSharedRun>(args), () => LimitOf(plugin.Id), cancellation)
                    .ConfigureAwait(false));
            case "agents.shared.get":
                return _runs.GetShared(plugin.Id, JsonRead.AsString(args["project"]), JsonRead.AsString(args["id"])) is { } shared ? PluginJson.Of(shared) : null;
            case "events.read":
                return PluginJson.Of(await Journal().ReadAsync(plugin.Id, (int)Math.Clamp(JsonRead.Int(args["max"]) ?? 100, 1, 500), EventWait, cancellation)
                    .ConfigureAwait(false));
            case "events.confirm":
                Journal().Confirm(plugin.Id, JsonRead.Int(args["last"]) ?? 0);
                return null;
            case "notifications.show":
                _notices.Show(plugin.Id, plugin.Name.Current, PluginJson.To<Notification>(args));
                return null;
            default:
                return _decisions.Answer(method, args, new Actor(plugin.Id, plugin.Name.Current)); // the critical rights
        }
    };

    private int LimitOf(string id) => _store.Read().Find(id)?.TaskLimit ?? InstalledPlugin.DefaultTaskLimit;

    private EventJournal Journal() => _journal ?? throw PluginAccess.Failed(L("журнал событий недоступен", "the events are not available"));

    // under _change
    private void StartRunner(InstalledPlugin plugin)
    {
        if (_closed || !plugin.Enabled || plugin.Api.Problem(PluginApi.Current) is not null)
        {
            return;
        }

        var command = _seams.PluginCommand ?? [_seams.Executable ?? "aiflow", "plugin-host"];
        _runners[plugin.Id] = new PluginRunner(new PluginLaunch(command, plugin, _store.Package(plugin), _store.Data(plugin.Id),
            new PluginApiCalls(plugin.Rights, _store.Secrets(plugin.Id), QueueCalls(plugin)), new PluginLog(_store.Log(plugin.Id)), _seams.PluginTimes), _changed);
    }

    // under _change
    private void StopRunner(string id)
    {
        if (_runners.TryRemove(id, out var runner))
        {
            runner.StopAsync().GetAwaiter().GetResult();
        }
    }

    /// <summary>Calls a <c>cli.*</c> RPC method on the running plugin that provides <paramref name="cliId"/>.</summary>
    public async Task<JsonObject?> CallCliAsync(string cliId, string method, JsonObject args, CancellationToken cancellationToken = default)
    {
        var desc = CliRegistry.FindEnabled(cliId) ?? throw new AiflowError(CliRegistry.MissingPluginError(cliId));
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while (true)
        {
            if (_runners.TryGetValue(desc.PluginId, out var runner))
            {
                if (runner.Cli is { } cli)
                {
                    return await cli.CallAsync(method, args, cancellationToken).ConfigureAwait(false);
                }

                if (runner.State == PluginRunner.Failed)
                {
                    throw new AiflowError(L($"плагин {desc.PluginId} не работает: {runner.Error}",
                        $"plugin {desc.PluginId} failed: {runner.Error}"));
                }
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new AiflowError(L($"плагин {desc.PluginId} не успел запуститься",
                    $"plugin {desc.PluginId} did not start in time"));
            }

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Reloads <see cref="CliRegistry"/> from the installed plugins in <c>plugins.json</c>.</summary>
    public void SyncCliRegistry()
    {
        var loaded = new List<CliDescriptor>();
        foreach (var plugin in _store.Read().Plugins)
        {
            if (!plugin.Rights.Contains(PluginRights.Cli))
            {
                continue;
            }

            var folder = _store.Package(plugin);
            var manifestPath = Path.Combine(folder, PluginManifest.FileName);
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            try
            {
                if (CliRegistry.ParseDescriptorFromManifest(manifestPath, folder, plugin.Id, plugin.Version, plugin.Enabled) is { } desc)
                {
                    loaded.Add(desc);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or AiflowError)
            {
                _log($"cli registry ({plugin.Id}): {e.Message}");
            }
        }

        CliRegistry.ReplaceAll(loaded);
    }

    /// <summary>Removes old version directories that are no longer referenced by any active session.</summary>
    public void DropOldVersions(InstalledPlugin plugin)
    {
        if (!Directory.Exists(_store.Versions(plugin.Id)))
        {
            return;
        }

        var active = PluginStore.ActivePluginFolders(_home);
        foreach (var folder in Directory.GetDirectories(_store.Versions(plugin.Id)).Where(f => Path.GetFileName(f) != plugin.Folder))
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (active.Contains(full))
            {
                continue;
            }

            PluginPackages.Delete(folder);
        }
    }

    private void DeletePluginFiles(string id, bool data)
    {
        var active = PluginStore.ActivePluginFolders(_home);
        var versionsDir = _store.Versions(id);
        var retained = false;
        if (Directory.Exists(versionsDir))
        {
            foreach (var folder in Directory.GetDirectories(versionsDir))
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                if (active.Contains(full))
                {
                    retained = true;
                    continue;
                }

                PluginPackages.Delete(folder);
            }
        }

        if (!retained)
        {
            PluginPackages.Delete(data ? _store.Of(id) : versionsDir);
        }
        else if (data)
        {
            PluginPackages.Delete(_store.Data(id));
            if (File.Exists(_store.Secrets(id)))
            {
                File.Delete(_store.Secrets(id));
            }

            if (File.Exists(_store.Log(id)))
            {
                File.Delete(_store.Log(id));
            }
        }
    }

    /// <summary>Cleans up retained version folders of uninstalled plugins once their sessions have exited.</summary>
    public void PruneOrphanedVersions()
    {
        if (!Directory.Exists(_store.Root))
        {
            return;
        }

        var installedIds = new HashSet<string>(_store.Read().Plugins.Select(p => p.Id), StringComparer.Ordinal);
        var active = PluginStore.ActivePluginFolders(_home);
        foreach (var dir in Directory.GetDirectories(_store.Root))
        {
            var id = Path.GetFileName(dir);
            if (id.StartsWith('.') || installedIds.Contains(id))
            {
                continue;
            }

            var versionsDir = Path.Combine(dir, "versions");
            if (!Directory.Exists(versionsDir))
            {
                continue;
            }

            var anyActive = false;
            foreach (var ver in Directory.GetDirectories(versionsDir))
            {
                if (active.Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath(ver))))
                {
                    anyActive = true;
                    continue;
                }

                PluginPackages.Delete(ver);
            }

            if (!anyActive)
            {
                PluginPackages.Delete(versionsDir);
            }
        }
    }

    /// <summary>Reads the sources in the background; a reading that runs is the answer for everybody.</summary>
    private Task Refresh()
    {
        lock (_refreshGate)
        {
            return _refresh.IsCompleted ? _refresh = Task.Run(ReadSources) : _refresh;
        }
    }

    private void ReadSources()
    {
        IReadOnlyList<string> sources;
        try
        {
            sources = _store.Read().Sources;
        }
        catch (AiflowError)
        {
            return; // the list says it
        }

        Parallel.ForEach(sources, new ParallelOptions { MaxDegreeOfParallelism = 4 }, address =>
        {
            SourceRead read;
            try
            {
                var source = PluginSource.Of(address, _seams, _home);
                read = new SourceRead(source.Kind, source.Catalog(), null);
            }
#pragma warning disable CA1031 // one source must not hold up the others
            catch (Exception e)
#pragma warning restore CA1031
            {
                read = new SourceRead(KindOf(address), null, e.Message);
            }

            _read[address] = read;
        });
    }
}
