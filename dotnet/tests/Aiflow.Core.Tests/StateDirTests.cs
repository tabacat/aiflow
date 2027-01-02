using System.Text.Json.Nodes;

namespace Aiflow.Core.Tests;

/// <summary>The state folder of a project: legacy <c>.aiflow/</c> and <c>runs/</c> work and move to <c>.takt/</c>.</summary>
public sealed class StateDirTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "aiflow-statedir-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    [Fact]
    public void OldFolderWorksUntilTheProjectMoves()
    {
        var root = Legacy("runs");
        Assert.Equal("runs", Path.GetFileName(new Store(root).Runs));

        var legacyAiflow = Legacy(".aiflow", "old-aiflow");
        Assert.Equal(".aiflow", Path.GetFileName(new Store(legacyAiflow).Runs));

        var fresh = Path.Combine(_tmp, "new");
        Directory.CreateDirectory(fresh);
        Assert.Equal(".takt", Path.GetFileName(new Store(fresh).Runs));
    }

    [Theory]
    [InlineData("runs")]
    [InlineData(".aiflow")]
    public void MoveWaitsForRunningTasks(string legacyDirName)
    {
        var root = Legacy(legacyDirName, "migrate-" + legacyDirName.TrimStart('.'));
        var store = new Store(root);
        var t = TaskIntake.NormalizeTask(new JsonObject { ["id"] = "a", ["text"] = "x" });
        store.SaveTask(t);
        Assert.Null(Store.MigrateStateDir(root));
        Assert.True(Directory.Exists(Path.Combine(root, legacyDirName)));

        t["state"] = "merged";
        store.SaveTask(t);
        Assert.False(string.IsNullOrEmpty(Store.MigrateStateDir(root)));
        Assert.False(Directory.Exists(Path.Combine(root, legacyDirName)));
        var moved = new Store(root);
        Assert.Equal(".takt", Path.GetFileName(moved.Runs));
        Assert.Equal("merged", (string)moved.Task("a")!["state"]!);
        Assert.Equal("bin/\n.takt/\n", File.ReadAllText(Path.Combine(root, ".gitignore")));
        var paths = moved.Config()["protected_paths"]!.AsArray().Select(p => (string)p!).ToList();
        Assert.Contains(".takt/**", paths);
        Assert.DoesNotContain(legacyDirName + "/**", paths);
        var keepPaths = moved.Config()["goal_keep_paths"]!.AsArray().Select(p => (string)p!).ToList();
        Assert.Contains(".takt/**", keepPaths);
        Assert.Contains("docs/notes/**", keepPaths);
        Assert.DoesNotContain(legacyDirName + "/**", keepPaths);
        Assert.Null(Store.MigrateStateDir(root));
    }

    [Theory]
    [InlineData("runs")]
    [InlineData(".aiflow")]
    public void LegacyStateDirWorksAndMigratesWhenTaktWorktreesAlreadyExists(string legacyDirName)
    {
        var root = Legacy(legacyDirName, "with-wt-" + legacyDirName.TrimStart('.'));
        var wt = WorktreePaths.PathFor(root, "t1");
        Directory.CreateDirectory(wt);
        File.WriteAllText(Path.Combine(wt, "keep.txt"), "ok");

        // StateDir must still see the legacy state folder while .takt/config.json is absent
        Assert.Equal(legacyDirName, Path.GetFileName(Store.StateDir(root)));
        var store = new Store(root);
        var t = TaskIntake.NormalizeTask(new JsonObject { ["id"] = "a", ["text"] = "x" });
        t["state"] = "merged";
        store.SaveTask(t);

        Assert.False(string.IsNullOrEmpty(Store.MigrateStateDir(root)));
        Assert.False(Directory.Exists(Path.Combine(root, legacyDirName)));
        Assert.Equal(".takt", Path.GetFileName(Store.StateDir(root)));
        Assert.Equal("merged", (string)new Store(root).Task("a")!["state"]!);
        Assert.Equal("ok", File.ReadAllText(Path.Combine(wt, "keep.txt")));
    }

    private string Legacy(string dirName, string folderName = "old")
    {
        var root = Path.Combine(_tmp, folderName);
        Directory.CreateDirectory(Path.Combine(root, dirName));
        AiflowJson.Write(Path.Combine(root, dirName, "config.json"),
            new JsonObject
            {
                ["protected_paths"] = new JsonArray(".github/**", dirName + "/**"),
                ["goal_keep_paths"] = new JsonArray("docs/notes/**", dirName + "/**"),
            });
        File.WriteAllText(Path.Combine(root, ".gitignore"), $"bin/\n{dirName}/\n");
        return root;
    }
}
