using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Server.Modes;
using Aiflow.Service.Plugins;

namespace Aiflow.Service.Tests;

/// <summary>What the plugins get of the service, over the project of the case and a second one.</summary>
public abstract class PluginQueueCase : PanelCase
{
    protected PluginQueueCase()
        : base("en")
    {
        var second = Path.Combine(Project.Tmp, "webshop");
        AiflowJson.Write(Path.Combine(second, ".aiflow", "config.json"), new JsonObject());
        Second = new Store(second, Clock);
        First = PluginProject.Of(Root);
        Projects = [First, PluginProject.Of(second)];
        Toasts = new ToastQueue(Seams, new ChangeFeed());
        Access = new PluginAccess(() => Projects, Hurried.Add, Toasts, () => new ToastPanel("http://127.0.0.1:8765"));
    }

    protected Store Second { get; }

    protected string SecondId => PanelLinks.ProjectKey(Second.Root);

    protected PluginProject First { get; }

    protected List<PluginProject> Projects { get; set; }

    protected List<string> Hurried { get; } = [];

    protected ToastQueue Toasts { get; }

    protected PluginAccess Access { get; }

    /// <summary>The task goes into another state, as a queue pass writes it.</summary>
    protected void Move(string id, string state, Store? store = null)
    {
        store ??= Store;
        var task = store.Task(id)!;
        var from = task[TaskKeys.State]?.DeepClone();
        task[TaskKeys.State] = state;
        task[TaskKeys.StateAt] = Time.Iso(Clock);
        TaskHistory.Add(task, new JsonObject { ["at"] = Time.Iso(Clock), ["from"] = from, ["to"] = state });
        store.SaveTask(task);
    }
}
