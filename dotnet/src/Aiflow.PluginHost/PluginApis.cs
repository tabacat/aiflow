using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aiflow.Plugin;
using Aiflow.Plugin.Agents.Tools;
using Aiflow.Plugin.Events;
using Aiflow.Plugin.Notifications;
using Aiflow.Plugin.Projects;
using Aiflow.Plugin.Secrets;
using Aiflow.Plugin.Tab;
using Aiflow.Plugin.Tasks;
using Aiflow.Plugin.Tasks.Create;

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
/// call to the service.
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
        [typeof(IAgentTools)] = PluginRights.AgentsTools,
    };

    /// <summary>The right of an interface; null: aiflow has no such API.</summary>
    public static string? RightOf(Type api) => Rights.GetValueOrDefault(api);

    /// <summary>The API of a right through the channel. The service checks the right again on each call.</summary>
    public static object Client(string right, PluginCall channel)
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
            _ => throw new ArgumentOutOfRangeException(nameof(right), right, null),
        };
    }

    /// <summary>The API of a right for the check of a plugin: aiflow has nothing, and nothing is changed.</summary>
    public static object StandIn(string right, TextWriter output)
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
                default:
                    return null; // tasks.read.get, events.confirm
            }
        });
    }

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
}
