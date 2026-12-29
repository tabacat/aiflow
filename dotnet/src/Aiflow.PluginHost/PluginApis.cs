using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aiflow.Plugin;
using Aiflow.Plugin.Agents;
using Aiflow.Plugin.Agents.Shared;
using Aiflow.Plugin.Agents.Tools;
using Aiflow.Plugin.Cli;
using Aiflow.Plugin.Events;
using Aiflow.Plugin.Merge;
using Aiflow.Plugin.Notifications;
using Aiflow.Plugin.Paths.Allow;
using Aiflow.Plugin.Plans.Approve;
using Aiflow.Plugin.Projects;
using Aiflow.Plugin.Secrets;
using Aiflow.Plugin.Settings.Security;
using Aiflow.Plugin.Tab;
using Aiflow.Plugin.Tasks;
using Aiflow.Plugin.Tasks.Create;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>The data types of the contracts as JSON in the channel; both sides use it.</summary>
public static class PluginJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static JsonObject Of<T>(T value) => (JsonObject)JsonSerializer.SerializeToNode(value, Options)!;

    /// <exception cref="PluginCallException">The JSON is not a <typeparamref name="T"/>.</exception>
    public static T To<T>(JsonNode? node)
        where T : class
    {
        try
        {
            return node.Deserialize<T>(Options) ?? throw new PluginCallException(PluginCallException.Failed, $"no {typeof(T).Name}");
        }
        catch (JsonException e)
        {
            throw new PluginCallException(PluginCallException.Failed, $"{typeof(T).Name}: {e.Message}");
        }
    }
}

/// <summary>A call to the service: the method <c>&lt;right&gt;.&lt;name&gt;</c> and its arguments.</summary>
internal delegate Task<JsonNode?> PluginCall(string method, JsonObject args, CancellationToken cancellation);

/// <summary>
/// The interface of each right, and what implements it in the plugin process and in <c>--check-plugin</c>. The tab and
/// the tools are not here: their handlers (<see cref="TabHandler"/>, <see cref="AgentTools"/>) stay in the process and make no
/// call to the service. The agents are both: the runs go to the service, the methods of the checks stay
/// (<see cref="PluginChecks"/>).
/// </summary>
internal static class PluginApis
{
    private static readonly Dictionary<Type, string> Rights = new()
    {
        [typeof(ISecrets)] = PluginRights.Secrets,
        [typeof(IProjects)] = PluginRights.Projects,
        [typeof(ITasks)] = PluginRights.TasksRead,
        [typeof(ITaskQueue)] = PluginRights.TasksCreate,
        [typeof(IEvents)] = PluginRights.Events,
        [typeof(INotifications)] = PluginRights.Notifications,
        [typeof(ITab)] = PluginRights.Tab,
        [typeof(IPlanApproval)] = PluginRights.PlansApprove,
        [typeof(IProtectedPaths)] = PluginRights.PathsAllow,
        [typeof(IMerge)] = PluginRights.Merge,
        [typeof(ISecuritySettings)] = PluginRights.SettingsSecurity,
        [typeof(IAgentTools)] = PluginRights.AgentsTools,
        [typeof(IAgents)] = PluginRights.Agents,
        [typeof(ISharedAgents)] = PluginRights.AgentsShared,
        [typeof(ICliHost)] = PluginRights.Cli,
    };

    /// <summary>The right of an interface; null: aiflow has no such API.</summary>
    public static string? RightOf(Type api) => Rights.GetValueOrDefault(api);

    /// <summary>The API of a right through the channel. The service checks the right again on each call.</summary>
    /// <param name="checks">Takes the methods of the checks; only for <see cref="PluginRights.Agents"/>.</param>
    public static object Client(string right, PluginCall channel, PluginChecks? checks = null)
    {
        async Task<JsonNode?> Call(string method, JsonObject args, CancellationToken cancellation)
        {
            try
            {
                return await channel(method, args, cancellation).ConfigureAwait(false);
            }
            catch (PluginCallException e)
            {
                throw e.Code switch
                {
                    PluginCallException.Right => new PluginRightException(e.Message, e),
                    PluginCallException.Limit => new PluginLimitException(e.Message, e),
                    _ => new PluginException(e.Message, e),
                };
            }
        }

        return right switch
        {
            PluginRights.Secrets => new SecretsClient(Call),
            PluginRights.Projects => new ProjectsClient(Call),
            PluginRights.TasksRead => new TasksClient(Call),
            PluginRights.TasksCreate => new TaskQueueClient(Call),
            PluginRights.Events => new EventsClient(Call),
            PluginRights.Notifications => new NotificationsClient(Call),
            PluginRights.PlansApprove => new PlansClient(Call),
            PluginRights.PathsAllow => new PathsClient(Call),
            PluginRights.Merge => new MergeClient(Call),
            PluginRights.SettingsSecurity => new SecurityClient(Call),
            PluginRights.Agents => new AgentsClient(Call, checks!),
            PluginRights.AgentsShared => new SharedAgentsClient(Call),
            _ => throw new ArgumentOutOfRangeException(nameof(right), right, null),
        };
    }

    /// <summary>The API of a right for the check of a plugin: aiflow has nothing, and nothing is changed.</summary>
    public static object StandIn(string right, TextWriter output, PluginManifest manifest, PluginChecks checks)
    {
        if (right == PluginRights.Secrets)
        {
            return new MemorySecrets();
        }

        return Client(right, async (method, args, cancellation) =>
        {
            switch (method)
            {
                case "projects.list":
                    return new JsonArray();
                case "tasks.read.list":
                    return PluginJson.Of(new TaskList());
                case "tasks.create.enqueue":
                    var task = PluginJson.To<NewTask>(args);
                    output.WriteLine($"[check] a task for {task.Project}: {task.Title} ({task.Key})");
                    return PluginJson.Of(new QueuedTask { Project = task.Project, Id = "check", Created = true });
                case "events.read":
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellation).ConfigureAwait(false); // a plugin reads in a loop
                    return PluginJson.Of(new EventBatch());
                case "notifications.show":
                    var shown = PluginJson.To<Notification>(args);
                    output.WriteLine($"[check] a notification: {shown.Title}: {shown.Text}");
                    return null;
                case "plans.approve.list" or "paths.allow.list":
                    return new JsonArray();
                case "plans.approve.approve":
                    output.WriteLine($"[check] the plan of {args["project"]}/{args["task"]} is approved");
                    return PluginJson.Of(new PlanApprovalResult());
                case "paths.allow.allow":
                    var paths = PluginJson.To<string[]>(args["paths"]);
                    output.WriteLine($"[check] {args["project"]}/{args["task"]} gets the protected paths {string.Join(", ", paths)}");
                    return PluginJson.Of(new PathPermission { Added = paths });
                case "merge.get":
                    return PluginJson.Of(new MergeInfo { Status = MergeStatus.NotPossible, Why = "a check has no tasks" });
                case "merge.request":
                    output.WriteLine($"[check] {args["project"]}/{args["task"]} goes on to the merge");
                    return PluginJson.Of(new MergeRequestResult { Status = MergeStatus.OnItsWay });
                case "settings.security.get":
                    return PluginJson.Of(BuiltInSecurity());
                case "settings.security.change":
                    var changed = PluginJson.Of(PluginJson.To<SecurityChanges>(args["changes"])).Select(c => $"{c.Key} = {c.Value?.ToJsonString()}")
                        .Concat(PluginJson.To<string[]>(args["reset"]).Select(k => $"{k} = the default"));
                    output.WriteLine($"[check] the settings of {args["project"]}: {string.Join(", ", changed)}");
                    return PluginJson.Of(BuiltInSecurity());
                case "settings.security.auto_approval":
                    output.WriteLine($"[check] automatic approval of {args["project"]}/{args["task"]}: {((bool?)args["on"] == true ? "on" : "off")}");
                    return null;
                case "agents.run":
                    var run = PluginJson.To<NewRun>(args);
                    if (NotInManifest(run, manifest) is { } wrong)
                    {
                        throw new PluginCallException(PluginCallException.Failed, wrong);
                    }

                    output.WriteLine($"[check] a run of the agent {run.Agent} for {run.Project}: {run.Title} ({run.Key})");
                    return PluginJson.Of(new QueuedRun { Project = run.Project, Id = "check", Created = true });
                case "agents.shared.list":
                    return new JsonArray();
                case "agents.shared.problem":
                    return L($"плагин {args["plugin"]} не установлен", $"the plugin {args["plugin"]} is not installed");
                case "agents.shared.run":
                    var shared = PluginJson.To<NewSharedRun>(args);
                    output.WriteLine($"[check] a run of the agent {shared.Plugin}/{shared.Agent} for {shared.Project}: {shared.Title} ({shared.Key})");
                    return PluginJson.Of(new QueuedSharedRun { Project = shared.Project, Id = "check", Created = true });
                default:
                    return null; // tasks.read.get, events.confirm, agents.get, agents.shared.get
            }
        }, checks);
    }

    /// <summary>The refusal of a run whose agent or tools the manifest does not have, or null.</summary>
    public static string? NotInManifest(NewRun run, PluginManifest manifest) => manifest.Agents.FirstOrDefault(a => a.Name == run.Agent) is not { } agent
        ? L($"в {PluginManifest.FileName} нет агента {run.Agent}", $"{PluginManifest.FileName} has no agent {run.Agent}")
        : run.Tools?.FirstOrDefault(t => !agent.Tools.Contains(t)) is { } tool
            ? L($"у агента {agent.Name} нет инструмента {tool}", $"the agent {agent.Name} has no tool {tool}")
            : null;

    // the settings of a project that sets nothing itself
    private static SecurityState BuiltInSecurity()
    {
        var cfg = Core.Settings.DefaultConfig();
        var values = new JsonObject();
        foreach (var key in PluginJson.Of(new SecurityValues()).Select(v => v.Key))
        {
            values[key] = cfg[key]?.DeepClone();
        }

        return new SecurityState { Version = "check", Values = PluginJson.To<SecurityValues>(values) };
    }

    private sealed class PlansClient(PluginCall call) : IPlanApproval
    {
        public async Task<IReadOnlyList<WaitingPlan>> ListAsync(string? project = null, CancellationToken cancellationToken = default) =>
            PluginJson.To<WaitingPlan[]>(await call("plans.approve.list", new JsonObject { ["project"] = project }, cancellationToken).ConfigureAwait(false));

        public async Task<PlanApprovalResult> ApproveAsync(string project, string task, string planVersion, CancellationToken cancellationToken = default) =>
            PluginJson.To<PlanApprovalResult>(await call("plans.approve.approve",
                new JsonObject { ["project"] = project, ["task"] = task, ["version"] = planVersion }, cancellationToken).ConfigureAwait(false));
    }

    private sealed class PathsClient(PluginCall call) : IProtectedPaths
    {
        public async Task<IReadOnlyList<PathRequest>> ListAsync(string? project = null, CancellationToken cancellationToken = default) =>
            PluginJson.To<PathRequest[]>(await call("paths.allow.list", new JsonObject { ["project"] = project }, cancellationToken).ConfigureAwait(false));

        public async Task<PathPermission> AllowAsync(string project, string task, IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
            PluginJson.To<PathPermission>(await call("paths.allow.allow",
                new JsonObject { ["project"] = project, ["task"] = task, ["paths"] = Texts(paths) }, cancellationToken).ConfigureAwait(false));
    }

    private sealed class MergeClient(PluginCall call) : IMerge
    {
        public async Task<MergeInfo> GetAsync(string project, string task, CancellationToken cancellationToken = default) =>
            PluginJson.To<MergeInfo>(await call("merge.get", new JsonObject { ["project"] = project, ["task"] = task }, cancellationToken)
                .ConfigureAwait(false));

        public async Task<MergeRequestResult> RequestAsync(string project, string task, string commit, CancellationToken cancellationToken = default) =>
            PluginJson.To<MergeRequestResult>(await call("merge.request",
                new JsonObject { ["project"] = project, ["task"] = task, ["commit"] = commit }, cancellationToken).ConfigureAwait(false));
    }

    private sealed class SecurityClient(PluginCall call) : ISecuritySettings
    {
        public async Task<SecurityState> GetAsync(string project, CancellationToken cancellationToken = default) =>
            PluginJson.To<SecurityState>(await call("settings.security.get", new JsonObject { ["project"] = project }, cancellationToken).ConfigureAwait(false));

        public async Task<SecurityState> ChangeAsync(string project, string version, SecurityChanges changes, IReadOnlyList<string>? reset = null,
            CancellationToken cancellationToken = default) =>
            PluginJson.To<SecurityState>(await call("settings.security.change", new JsonObject
            {
                ["project"] = project,
                ["version"] = version,
                ["changes"] = PluginJson.Of(changes),
                ["reset"] = Texts(reset ?? []),
            }, cancellationToken).ConfigureAwait(false));

        public Task SetAutoApprovalAsync(string project, string task, bool on, CancellationToken cancellationToken = default) =>
            call("settings.security.auto_approval", new JsonObject { ["project"] = project, ["task"] = task, ["on"] = on }, cancellationToken);
    }

    private static JsonArray Texts(IEnumerable<string> items) => new([.. items.Select(i => (JsonNode?)i)]);

    private sealed class ProjectsClient(PluginCall call) : IProjects
    {
        public async Task<IReadOnlyList<ProjectInfo>> ListAsync(CancellationToken cancellationToken = default) =>
            PluginJson.To<ProjectInfo[]>(await call("projects.list", [], cancellationToken).ConfigureAwait(false));
    }

    private sealed class TasksClient(PluginCall call) : ITasks
    {
        public async Task<TaskList> ListAsync(TaskFilter? filter = null, CancellationToken cancellationToken = default) =>
            PluginJson.To<TaskList>(await call("tasks.read.list", PluginJson.Of(filter ?? new TaskFilter()), cancellationToken).ConfigureAwait(false));

        public async Task<TaskInfo?> GetAsync(string project, string id, CancellationToken cancellationToken = default) =>
            await call("tasks.read.get", new JsonObject { ["project"] = project, ["id"] = id }, cancellationToken).ConfigureAwait(false) is { } task
                ? PluginJson.To<TaskInfo>(task)
                : null;
    }

    private sealed class TaskQueueClient(PluginCall call) : ITaskQueue
    {
        public async Task<QueuedTask> EnqueueAsync(NewTask task, CancellationToken cancellationToken = default) =>
            PluginJson.To<QueuedTask>(await call("tasks.create.enqueue", PluginJson.Of(task), cancellationToken).ConfigureAwait(false));
    }

    private sealed class EventsClient(PluginCall call) : IEvents
    {
        public async Task<EventBatch> ReadAsync(int max = 100, CancellationToken cancellationToken = default) =>
            PluginJson.To<EventBatch>(await call("events.read", new JsonObject { ["max"] = max }, cancellationToken).ConfigureAwait(false));

        public Task ConfirmAsync(long last, CancellationToken cancellationToken = default) =>
            call("events.confirm", new JsonObject { ["last"] = last }, cancellationToken);
    }

    private sealed class NotificationsClient(PluginCall call) : INotifications
    {
        public Task ShowAsync(Notification notification, CancellationToken cancellationToken = default) =>
            call("notifications.show", PluginJson.Of(notification), cancellationToken);
    }

    private sealed class AgentsClient(PluginCall call, PluginChecks checks) : IAgents
    {
        public async Task<QueuedRun> RunAsync(NewRun run, CancellationToken cancellationToken = default) =>
            PluginJson.To<QueuedRun>(await call("agents.run", PluginJson.Of(run), cancellationToken).ConfigureAwait(false));

        public async Task<RunInfo?> GetAsync(string project, string id, CancellationToken cancellationToken = default) =>
            await call("agents.get", new JsonObject { ["project"] = project, ["id"] = id }, cancellationToken).ConfigureAwait(false) is { } run
                ? PluginJson.To<RunInfo>(run)
                : null;

        public void OnCheck(string name, Func<CheckCall, CancellationToken, Task<CheckResult>> handler) => checks.OnCheck(name, handler);
    }

    private sealed class SharedAgentsClient(PluginCall call) : ISharedAgents
    {
        public async Task<IReadOnlyList<SharedAgent>> ListAsync(CancellationToken cancellationToken = default) =>
            PluginJson.To<SharedAgent[]>(await call("agents.shared.list", [], cancellationToken).ConfigureAwait(false));

        public async Task<string?> ProblemAsync(string plugin, string agent, CancellationToken cancellationToken = default) =>
            (string?)await call("agents.shared.problem", new JsonObject { ["plugin"] = plugin, ["agent"] = agent }, cancellationToken).ConfigureAwait(false);

        public async Task<QueuedSharedRun> RunAsync(NewSharedRun run, CancellationToken cancellationToken = default) =>
            PluginJson.To<QueuedSharedRun>(await call("agents.shared.run", PluginJson.Of(run), cancellationToken).ConfigureAwait(false));

        public async Task<SharedRunInfo?> GetAsync(string project, string id, CancellationToken cancellationToken = default) =>
            await call("agents.shared.get", new JsonObject { ["project"] = project, ["id"] = id }, cancellationToken).ConfigureAwait(false) is { } run
                ? PluginJson.To<SharedRunInfo>(run)
                : null;
    }
}
