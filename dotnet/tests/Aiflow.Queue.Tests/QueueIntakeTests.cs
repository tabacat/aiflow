using System.Text.Json.Nodes;
using Aiflow.Core;

namespace Aiflow.Queue.Tests;

/// <summary><see cref="QueueIntake"/> guards against reserved task IDs colliding with <c>.takt/worktrees/</c>.</summary>
public sealed class QueueIntakeTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "aiflow-intake-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tmp))
        {
            Directory.Delete(_tmp, recursive: true);
        }
    }

    [Fact]
    public void EnqueueRejectsWorktreesIdWithoutTouchingExistingWorktreesDirectory()
    {
        var root = Path.Combine(_tmp, "repo");
        Directory.CreateDirectory(Path.Combine(root, ".takt"));
        AiflowJson.Write(Path.Combine(root, ".takt", "config.json"), Settings.DefaultConfig());
        var wt = WorktreePaths.PathFor(root, "t1");
        Directory.CreateDirectory(wt);
        File.WriteAllText(Path.Combine(wt, "marker.txt"), "safe");

        var store = new Store(root);

        Assert.Throws<AiflowError>(() => QueueIntake.Enqueue(new IntakeCall(store,
            () => [TaskIntake.NormalizeTask(new JsonObject { ["id"] = "worktrees", ["text"] = "should be rejected" })])));
        Assert.Throws<AiflowError>(() => QueueIntake.Enqueue(new IntakeCall(store,
            () => [new JsonObject { ["id"] = "worktrees", ["text"] = "raw task bypassed normalize" }])));
        Assert.True(Directory.Exists(wt));
        Assert.Equal("safe", File.ReadAllText(Path.Combine(wt, "marker.txt")));
        Assert.False(Directory.Exists(Path.Combine(store.Runs, ".archive")));
    }

    [Fact]
    public void TaskIdForSkipsReservedWorktreesId()
    {
        var root = Path.Combine(_tmp, "repo-id");
        Directory.CreateDirectory(Path.Combine(root, ".takt"));
        AiflowJson.Write(Path.Combine(root, ".takt", "config.json"), Settings.DefaultConfig());
        var store = new Store(root);

        Assert.Equal("worktrees-2", QueueIntake.TaskIdFor(store, "worktrees"));
        Assert.Equal("worktrees-2", QueueIntake.TaskIdFor(store, "Worktrees"));
    }
}
