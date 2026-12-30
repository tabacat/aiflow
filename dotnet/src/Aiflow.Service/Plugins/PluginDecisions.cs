using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin.Merge;
using Aiflow.Plugin.Paths.Allow;
using Aiflow.Plugin.Plans.Approve;
using Aiflow.Plugin.Settings.Security;
using Aiflow.PluginHost;
using Aiflow.Queue;
using Aiflow.Service.Actions;
using Aiflow.Service.CliTools;
using Aiflow.Service.Desktop;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Plugins;

/// <summary>
/// The calls of the critical rights: what a plugin decides in place of the user. The checks and the changes are those of the
/// queue and the panel; here are only the lists, the answers and the name of the plugin in each act.
/// </summary>
internal sealed class PluginDecisions(PluginAccess access, ServiceSeams seams)
{
    // the settings of the right `settings.security`: a closed list
    private static readonly string[] SecurityKeys =
    [
        "protected_paths", "goal_keep_paths", "goal_auto_approve", "plan_check", "review_identity", "require_ci", "merge_wait_minutes",
        "wait_workflows", "max_rounds", "nit_rounds",
    ];

    /// <summary>The answer of a call; its right is checked already.</summary>
    /// <exception cref="PluginCallException">The queue refused it, or there is no such project or task.</exception>
    public JsonNode? Answer(string method, JsonObject args, Actor plugin)
    {
        var project = JsonRead.AsString(args["project"]);
        var task = JsonRead.AsString(args["task"]) ?? string.Empty;
        try
        {
            return method switch
            {
                "plans.approve.list" => List(Plans(project)),
                "plans.approve.approve" => PluginJson.Of(Approve(project, task, Text(args, "version"), plugin)),
                "paths.allow.list" => List(Paths(project)),
                "paths.allow.allow" => PluginJson.Of(Allow(project, task, Texts(args, "paths"), plugin)),
                "merge.get" => PluginJson.Of(Merge(project, task)),
                "merge.request" => PluginJson.Of(RequestMerge(project, task, Text(args, "commit"), plugin)),
                "settings.security.get" => PluginJson.Of(Security(Open(project))),
                "settings.security.change" => PluginJson.Of(ChangeSecurity(project, Text(args, "version"), args["changes"] as JsonObject ?? [],
                    Texts(args, "reset"), plugin)),
                "settings.security.auto_approval" => AutoApproval(project, task, JsonRead.Truthy(args["on"]), plugin),
                _ => throw PluginApiCalls.NoCall(method),
            };
        }
        catch (Exception e) when (e is AiflowError or IOException or UnauthorizedAccessException)
        {
            throw PluginAccess.Failed(e.Message);
        }
    }

    // -- plans

    private IEnumerable<WaitingPlan> Plans(string? project) =>
        from at in Projects(project)
        let store = StoreOf(at)
        let cfg = store.Config()
        from t in store.Tasks()
        where JsonRead.AsString(t[TaskKeys.State]) == "plan_review" && JsonRead.Truthy(t[TaskKeys.Pr]) && JsonRead.Truthy(t[TaskKeys.PlanAt])
            && !TaskStates.IsDirect(t) && !TaskStates.AutoApproves(t, cfg) && !TaskApproval.Of(t).Plan
        select new WaitingPlan
        {
            Project = at.Id,
            Task = JsonRead.Str(t[TaskKeys.Id]),
            Title = JsonRead.AsString(t[TaskKeys.Title]) ?? string.Empty,
            PullRequest = JsonRead.Int(t[TaskKeys.Pr]) ?? 0,
            PlanVersion = JsonRead.Str(t[TaskKeys.PlanAt]),
        };

    private PlanApprovalResult Approve(string? project, string task, string version, Actor plugin)
    {
        var store = Open(project);
        Task(store, task);
        return new PlanApprovalResult
        {
            Queued = TaskControl.ApprovePlan(store, task, seams.Gh(store.Root), cmd => QueueOrApply(store, cmd), version, plugin, seams.Clock),
        };
    }

    // -- protected paths

    private IEnumerable<PathRequest> Paths(string? project) =>
        from at in Projects(project)
        let store = StoreOf(at)
        let cfg = store.Config()
        from t in store.Tasks()
        let paths = ProtectedPaths.Asked(store, t, cfg)
        where paths.Count > 0
        select new PathRequest
        {
            Project = at.Id,
            Task = JsonRead.Str(t[TaskKeys.Id]),
            Title = JsonRead.AsString(t[TaskKeys.Title]) ?? string.Empty,
            PullRequest = JsonRead.Int(t[TaskKeys.Pr]),
            Paths = paths,
        };

    private PathPermission Allow(string? project, string task, IReadOnlyList<string> paths, Actor plugin)
    {
        var store = Open(project);
        var (added, queued) = TaskControl.AllowPathsByPlugin(store, task, paths, plugin, cmd => QueueOrApply(store, cmd), seams.Clock);
        return new PathPermission { Added = added, Queued = queued };
    }

    // -- the way to the merge

    private MergeInfo Merge(string? project, string task)
    {
        var store = Open(project);
        var t = Task(store, task);
        var check = TaskControl.CheckMerge(t, store.PendingCommands());
        var info = new MergeInfo
        {
            PullRequest = JsonRead.Int(t[TaskKeys.Pr]),
            Status = check.Way switch
            {
                MergeWay.Stopped => MergeStatus.Stopped,
                MergeWay.OnItsWay => MergeStatus.OnItsWay,
                _ => MergeStatus.NotPossible,
            },
            Stop = check.Stop,
            Why = check.Why,
        };
        if (info.PullRequest is null)
        {
            return info;
        }

        var (open, head) = TaskControl.PrHead(t, seams.Gh(store.Root));
        info = info with { Commit = head };
        return open || check.Way == MergeWay.NotPossible ? info : info with { Status = MergeStatus.NotPossible, Why = TaskControl.PrClosed };
    }

    private MergeRequestResult RequestMerge(string? project, string task, string commit, Actor plugin)
    {
        var store = Open(project);
        var t = Task(store, task);
        var check = TaskControl.CheckMerge(t, store.PendingCommands());
        if (check.Way == MergeWay.NotPossible)
        {
            var why = check.Why ?? string.Empty;
            throw check.LimitReached ? new PluginCallException(PluginCallException.Limit, why) : PluginAccess.Failed(why);
        }

        if (check.Way == MergeWay.Stopped)
        {
            TaskControl.RequireHead(t, seams.Gh(store.Root), commit);
            QueueOrApply(store, plugin.Sign(new JsonObject
            {
                ["cmd"] = "retry",
                ["id"] = task,
                ["stop_at"] = t[TaskKeys.StateAt]?.DeepClone(),
                ["head"] = commit,
                ["reason"] = "merge",
            }));
        }

        return new MergeRequestResult { Status = MergeStatus.OnItsWay };
    }

    // -- settings

    private static SecurityState Security(Store store)
    {
        var user = store.UserConfig() ?? [];
        var cfg = store.ConfigWith(user);
        IReadOnlyList<string> Paths(string key) => [.. (cfg[key] as JsonArray ?? []).Select(JsonRead.Str)];
        return new SecurityState
        {
            Version = Version(cfg),
            Values = new SecurityValues
            {
                ProtectedPaths = Paths("protected_paths"),
                GoalKeepPaths = Paths("goal_keep_paths"),
                GoalAutoApprove = JsonRead.Truthy(cfg["goal_auto_approve"]),
                PlanCheck = Shown(cfg["plan_check"]),
                ReviewIdentity = Shown(cfg["review_identity"]),
                RequireCi = Shown(cfg["require_ci"]),
                MergeWaitMinutes = JsonRead.Int(cfg["merge_wait_minutes"]) ?? 0,
                WaitWorkflows = JsonRead.Truthy(cfg["wait_workflows"]),
                MaxRounds = JsonRead.Int(cfg["max_rounds"]) ?? 0,
                NitRounds = JsonRead.Int(cfg["nit_rounds"]) ?? 0,
            },
            OwnKeys = [.. SecurityKeys.Where(k => ProjectOptions.IsSet(user, k))],
        };
    }

    private SecurityState ChangeSecurity(string? project, string version, JsonObject changes, IReadOnlyList<string> reset, Actor plugin)
    {
        var store = Open(project);
        var set = new JsonObject([.. changes.Where(c => c.Value is not null).Select(c => KeyValuePair.Create(c.Key, c.Value!.DeepClone()))!]);
        var named = set.Select(c => c.Key).ToList();
        if (named.Concat(reset).Except(SecurityKeys).ToList() is { Count: > 0 } foreign)
        {
            throw PluginAccess.Failed(L($"это право не меняет настройки: {string.Join(", ", foreign)}",
                $"this right does not change the settings: {string.Join(", ", foreign)}"));
        }

        if (named.Intersect(reset).ToList() is { Count: > 0 } twice)
        {
            throw PluginAccess.Failed(L($"у настройки и новое значение, и сброс: {string.Join(", ", twice)}",
                $"a setting has a new value and a reset: {string.Join(", ", twice)}"));
        }

        var tools = new ConfigTools(() => new CliDetector(seams), () => new PluginCliModels("opencode", store.Root, seams)); // no setting of the list asks them
        if (ProjectConfigSave.Check(new JsonObject { ["set"] = set, ["reset"] = PluginStore.Texts(reset.Distinct()) }, local: true, defaults: false,
            tools, new ConfigLayers(store.Config(), store.DefaultsConfig()), out var change) is { } wrong)
        {
            throw PluginAccess.Failed(string.Join("; ", wrong.Select(w => $"{w.Key}: {JsonRead.Str(w.Value)}")));
        }

        ProjectConfigSave.Write(store, change, (done, before, after) => Journal(store, done, before, after, plugin), () => access.Hurry(store.Root), user =>
        {
            var current = store.ConfigWith(user);
            if (Version(current) != version)
            {
                throw new AiflowError(L("настройки изменились: прочитайте их и повторите", "the settings have changed: read them and try again"));
            }

            // a value that applies already must not become a value of the project's own
            return new ConfigChange(change.Set.Where(s => !Same(s.Value, ProjectOptions.Get(current, s.Key))).ToDictionary(),
                [.. change.Reset.Where(k => ProjectOptions.IsSet(user, k))]);
        });
        return Security(store);
    }

    private static void Journal(Store store, ConfigChange done, JsonObject before, JsonObject after, Actor plugin)
    {
        var changes = new JsonObject();
        var lines = new List<string>();
        foreach (var key in done.Set.Keys.Concat(done.Reset))
        {
            var (old, now) = (ProjectOptions.Get(before, key), ProjectOptions.Get(after, key));
            changes[key] = new JsonObject { ["old"] = old?.DeepClone(), ["new"] = now?.DeepClone() };
            lines.Add($"{key}: {Difference(old, now)}{(done.Reset.Contains(key) ? " ↺" : string.Empty)}");
        }

        store.Event("config", null, plugin.Says("изменил настройки проекта: ", "changed the project settings: ") + string.Join("; ", lines), plugin, changes);
    }

    // a list: what came and what went; another value: before → after
    private static string Difference(JsonNode? old, JsonNode? now)
    {
        if (old is JsonArray a && now is JsonArray b)
        {
            var (was, has) = (a.Select(JsonRead.Str).ToList(), b.Select(JsonRead.Str).ToList());
            var parts = has.Except(was).Select(x => "+" + x).Concat(was.Except(has).Select(x => "−" + x)).ToList();
            if (parts.Count > 0)
            {
                return string.Join(", ", parts);
            }
        }

        return $"{Shown(old)} → {Shown(now)}";
    }

    private static string Shown(JsonNode? value) => JsonRead.AsString(value) ?? value?.ToJsonString() ?? "—";

    private static bool Same(JsonNode? a, JsonNode? b) => (a?.ToJsonString() ?? string.Empty) == (b?.ToJsonString() ?? string.Empty);

    private static string Version(JsonObject cfg)
    {
        var text = string.Join('\n', SecurityKeys.Select(k => ProjectOptions.Get(cfg, k)?.ToJsonString()));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    }

    private JsonNode? AutoApproval(string? project, string task, bool on, Actor plugin)
    {
        var store = Open(project);
        var t = Task(store, task);
        if (TaskStates.WhyNoAutoApprove(t) is { } why)
        {
            throw PluginAccess.Failed(why);
        }

        // a change that waits for the pass can be the opposite one
        var waits = store.PendingCommands().OfType<JsonObject>()
            .Any(c => JsonRead.AsString(c["cmd"]) == "auto_approve" && JsonRead.AsString(c["id"]) == task);
        if (waits || TaskStates.IsAutoApproved(t) != on)
        {
            QueueOrApply(store, plugin.Sign(new JsonObject { ["cmd"] = "auto_approve", ["id"] = task, ["on"] = on }));
        }

        return null;
    }

    // -- the projects and their queues

    private IEnumerable<PluginProject> Projects(string? project) =>
        (project is null ? access.Projects() : [access.Project(project)]).Where(p => StoreOf(p).Initialized);

    private Store StoreOf(PluginProject project) => new(project.Root, seams.Clock);

    private Store Open(string? project)
    {
        var at = access.Project(project);
        var store = StoreOf(at);
        return store.Initialized ? store : throw PluginAccess.Failed(L($"в проекте {at.Name} нет aiflow", $"the project {at.Name} has no aiflow"));
    }

    private static JsonObject Task(Store store, string task) =>
        store.Task(task) ?? throw PluginAccess.Failed(L($"задачи {task} нет в проекте", $"the project has no task {task}"));

    private void QueueOrApply(Store store, JsonObject cmd)
    {
        if (seams.QueueOrApply is { } apply)
        {
            apply(store, cmd);
            return;
        }

        store.Command(cmd);
        access.Hurry(store.Root);
    }

    private static JsonArray List<T>(IEnumerable<T> items) => new([.. items.Select(i => (JsonNode)PluginJson.Of(i))]);

    private static string Text(JsonObject args, string key) => JsonRead.AsString(args[key]) ?? string.Empty;

    private static List<string> Texts(JsonObject args, string key) =>
        [.. (args[key] as JsonArray ?? []).Select(x => JsonRead.AsString(x) ?? string.Empty)];
}
