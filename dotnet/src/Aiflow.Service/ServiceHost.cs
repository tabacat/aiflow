using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.Modes;
using Aiflow.View;

namespace Aiflow.Service;

/// <summary>
/// The loop of the aiflow service (<see cref="Serve"/>): passes over every project of the registry and the shared
/// panel. One instance holds the change feed, the projects to pass at once, the notifications and the tasks taken up
/// in the panel.
/// </summary>
public sealed partial class ServiceHost : IEventSink
{
    /// <summary>The file with the failure of the last pass of a project; the panel shows it.</summary>
    public const string TickError = "tick_error.json";

    /// <summary>A failed pass is notified from the second failure in a row.</summary>
    public const int TickErrorNotifyAfter = 2;

    /// <summary>Seconds between the checks for a newer app release (6 h). The update itself is never silent.</summary>
    public const double UpdateCheck = 6 * 3600;

    /// <summary>A panel that did not start (a busy port) is tried again after so many seconds.</summary>
    public const double PanelRetrySeconds = 30;

    private readonly object _urgentGate = new();
    private readonly SortedSet<string> _urgent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _delayedUrgent = new(StringComparer.Ordinal);
    private volatile bool _forceAll;
    private volatile bool _stopping;
    private readonly Lazy<Limits.LimitsMonitor> _limits;
    private readonly Lazy<Plugins.AppPlugins> _plugins;
    private readonly ReleaseCheck _release;
    private readonly Plugins.AgentChecks _agentChecks;
    private Node.INodeClient? _node;
    private SessionStore? _sessionStore;

    public ServiceHost(ServiceSeams? seams = null)
    {
        Seams = seams ?? new ServiceSeams();
        State = new ServiceState(Seams);
        Toasts = new ToastQueue(Seams, Feed);
        Sessions = new SessionCache(Seams);
        _limits = new Lazy<Limits.LimitsMonitor>(() => new Limits.LimitsMonitor(Seams, AiflowPaths.Home(), () => Client.Projects(),
            Hurry, () => ToastTexts.Link(new ToastPanel(ServiceState.PanelUrl(ServiceState.Info()), AppLinks: Seams.AppLinks())),
            log: LogLine, holdsChanged: NodeStateChanged, sessionStore: () => _sessionStore));
        _release = new ReleaseCheck(Seams, LogLine);
        _agentChecks = new Plugins.AgentChecks(Seams.AgentChecks ?? new Plugins.LaterChecks(() => Plugins.Checks), Hurry, LogLine, Seams.Clock);
        _plugins = new Lazy<Plugins.AppPlugins>(() => new Plugins.AppPlugins(Seams, AiflowPaths.Home(), Feed.Changed, LogLine,
            new Plugins.PluginAccess(() => [.. Client.ProjectsAdded().Select(p => Service.Plugins.PluginProject.Of(p.Root, p.AddedAt))], Hurry, Toasts,
                () => new ToastPanel(ServiceState.PanelUrl(ServiceState.Info()), AppLinks: Seams.AppLinks()))));
    }

    /// <summary>The app plugins: <c>app_plugins</c> of <c>/api/state</c>, their processes and their settings.</summary>
    public Plugins.AppPlugins Plugins => _plugins.Value;

    /// <summary>The usage limits of the subscriptions: <c>limits</c> of <c>/api/state</c>, notifications, the pause.</summary>
    public Limits.LimitsMonitor Limits => _limits.Value;

    public ServiceSeams Seams { get; }

    public ServiceState State { get; }

    /// <summary>The queue changes: each starts a new state for the open pages of the panel.</summary>
    public ChangeFeed Feed { get; } = new();

    /// <summary>The wake of the loop: a pass now (set by the panel and by events).</summary>
    public ManualResetEventSlim Wake { get; } = new(false);

    public ToastQueue Toasts { get; }

    public SessionCache Sessions { get; }

    /// <summary>The panel state cache, one for the panel and the hub node of this service.</summary>
    public Aiflow.View.StateCache StateCache { get; } = new();

    /// <summary>The failures of the last passes by project key.</summary>
    public Dictionary<string, JsonObject> Errors { get; } = new(StringComparer.Ordinal);

    /// <summary>The panel in this process, or null before <see cref="Serve"/>.</summary>
    public PanelHost? Panel { get; private set; }

    private ServiceClient Client => State.Client;

    private double Now => ToastQueue.Seconds(Seams.Clock);

    /// <summary>Ends <see cref="Serve"/> at the end of the current round.</summary>
    public void RequestStop()
    {
        _stopping = true;
        Wake.Set();
    }

    /// <summary>Forces a full pass of every registered project and wakes the loop.</summary>
    public void WakeAll()
    {
        _forceAll = true;
        Wake.Set();
    }

    /// <summary>Passes this project at once, without forcing unrelated projects.</summary>
    public void Hurry(string root)
    {
        var k = PanelLinks.ProjectKey(root);
        lock (_urgentGate)
        {
            _urgent.Add(k);
            _delayedUrgent.Remove(k);
        }

        Wake.Set();
    }

    /// <summary>Schedules this project to be hurried after <paramref name="delay"/> and wakes the loop.</summary>
    public void HurryAfter(string root, TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero)
        {
            Hurry(root);
            return;
        }

        var k = PanelLinks.ProjectKey(root);
        var at = Now + delay.TotalSeconds;
        lock (_urgentGate)
        {
            if (_urgent.Contains(k))
            {
                return;
            }

            if (!_delayedUrgent.TryGetValue(k, out var existing) || at < existing)
            {
                _delayedUrgent[k] = at;
            }
        }

        Wake.Set();
    }

    /// <summary>The user switched the chats through the server on or off.</summary>
    public void RemoteChatsChanged() => _node?.ChatsChanged();

    /// <summary>Something that the server shows changed without a queue pass: the node client sends its state now.</summary>
    public void NodeStateChanged() => _node?.Poke();

    /// <summary>The keys of the hurried projects (including any due delayed hurries), sorted; the set is emptied.</summary>
    public List<string> TakeUrgent()
    {
        var now = Now;
        lock (_urgentGate)
        {
            foreach (var (k, at) in _delayedUrgent.Where(p => p.Value <= now).ToList())
            {
                _delayedUrgent.Remove(k);
                _urgent.Add(k);
            }

            var keys = _urgent.ToList();
            _urgent.Clear();
            return keys;
        }
    }

    /// <summary>How long <see cref="Serve"/> should wait before the next round, accounting for delayed hurries.</summary>
    internal TimeSpan NextWait(TimeSpan maxWait)
    {
        var now = Now;
        lock (_urgentGate)
        {
            if (_urgent.Count > 0 || _forceAll)
            {
                return TimeSpan.Zero;
            }

            if (_delayedUrgent.Count == 0)
            {
                return maxWait;
            }

            var remaining = _delayedUrgent.Values.Min() - now;
            if (remaining <= 0)
            {
                return TimeSpan.Zero;
            }

            var wait = TimeSpan.FromSeconds(remaining);
            return wait < maxWait ? wait : maxWait;
        }
    }

    /// <summary>
    /// The delivered annotations of <c>agentation.json</c> (an earlier version) move into <c>events-seen.json</c>.
    /// </summary>
    public static void MigrateSeen()
    {
        var home = ServiceClient.Home();
        var old = Path.Combine(home, "agentation.json");
        if ((AiflowJson.Read(old) as JsonObject)?["seen"] is not JsonObject keys || keys.Count == 0)
        {
            return;
        }

        var file = Path.Combine(home, "events-seen.json");
        var data = AiflowJson.Read(file) as JsonObject ?? [];
        var seen = new JsonObject();
        foreach (var (key, value) in keys)
        {
            seen[$"agentation:{key}"] = value?.DeepClone();
        }

        foreach (var (key, value) in data["seen"] as JsonObject ?? [])
        {
            seen[key] = value?.DeepClone();
        }

        data["seen"] = seen;
        AiflowJson.Write(file, data);
        File.Delete(old);
    }

    /// <summary>
    /// The external event sources (<c>sources</c> of <c>config.json</c> of the home), by default agentation;
    /// <c>agentation_url</c> is the setting of an earlier version (empty: off).
    /// </summary>
    public static List<JsonObject> SourcesConfig()
    {
        var cfg = ServiceClient.GlobalConfig();
        if (cfg["sources"] is JsonArray list)
        {
            return [.. list.OfType<JsonObject>().Where(x => JsonRead.Truthy(x["type"]))];
        }

        if (cfg.ContainsKey("agentation_url"))
        {
            return JsonRead.Truthy(cfg["agentation_url"])
                ? [new JsonObject { ["type"] = "agentation", ["url"] = cfg["agentation_url"]!.DeepClone() }]
                : [];
        }

        return [new JsonObject { ["type"] = "agentation" }];
    }

    /// <inheritdoc cref="ReleaseCheck.NewerRelease"/>
    public string? NewerRelease => _release.NewerRelease;

    /// <inheritdoc cref="ReleaseCheck.CheckRelease"/>
    public void CheckRelease() => _release.CheckRelease();

    /// <inheritdoc cref="ServiceClient.NotifyToken"/>
    public string NotifyToken() => ServiceClient.NotifyToken();

    /// <summary>An external event becomes an amendment of a task; the loop wakes.</summary>
    public JsonObject Submit(JsonObject ev) =>
        Events.Submit(Client.Projects(), ev, ServiceClient.Home(), WakeAll, Seams.Clock);

    /// <summary><c>?source=</c> of <c>/api/notify</c>: the webhook of the adapter, null when the source has none.</summary>
    public List<JsonObject>? Webhook(string source, JsonObject body, IReadOnlyDictionary<string, string> query) =>
        EventAdapters.Of(source)?.Webhook(body, query, () => Client.Projects());

    /// <summary>Reads the session logs of the charts while nobody waits for them.</summary>
    public void WarmDaily(int days = 90)
    {
        foreach (var root in Client.Projects())
        {
            try
            {
                var st = new Store(root, Seams.Clock);
                if (st.Initialized)
                {
                    Daily.Build(st, days, clock: Seams.Clock);
                }
            }
#pragma warning disable CA1031 // the warm-up is not work: an error in it must break nothing
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }
    }

    /// <inheritdoc cref="EventRelay.RelayEvents"/>
    public int RelayEvents(Store store, TextWriter stdout) => new EventRelay(Seams, State).RelayEvents(store, stdout);

    // each known source on its own thread
    private void StartSources()
    {
        MigrateSeen();
        foreach (var cfg in SourcesConfig())
        {
            var type = JsonRead.Str(cfg["type"]);
            if (!Seams.Sources.TryGetValue(type, out var source))
            {
                LogLine($"источник событий '{type}' неизвестен");
                continue;
            }

            new Thread(() => source(cfg, Client.Projects, Submit, LogLine)) { IsBackground = true, Name = $"source-{type}" }.Start();
        }
    }

    /// <summary>One line of the service log, after the time stamp.</summary>
    public void LogLine(string line)
    {
        Seams.WriteLog(line);
    }
}
