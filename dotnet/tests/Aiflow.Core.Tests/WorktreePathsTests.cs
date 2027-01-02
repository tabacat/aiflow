namespace Aiflow.Core.Tests;

/// <summary>Worktree path construction, legacy fallback and parent validation.</summary>
public sealed class WorktreePathsTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "aiflow-wtpaths-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tmp))
        {
            Directory.Delete(_tmp, recursive: true);
        }
    }

    [Fact]
    public void PathConstructionAndCandidates()
    {
        var root = Path.Combine(_tmp, "repo");
        Assert.Equal(Path.Combine(root, ".takt", "worktrees"), WorktreePaths.WorktreesDir(root));
        Assert.Equal(Path.Combine(root, ".claude", "worktrees"), WorktreePaths.LegacyWorktreesDir(root));
        Assert.Equal(Path.Combine(root, ".takt", "worktrees", "t1"), WorktreePaths.PathFor(root, "t1"));
        Assert.Equal(Path.Combine(root, ".claude", "worktrees", "t1"), WorktreePaths.LegacyPathFor(root, "t1"));
        Assert.Equal(
            [Path.Combine(root, ".takt", "worktrees", "t1"), Path.Combine(root, ".claude", "worktrees", "t1")],
            WorktreePaths.CandidateDirs(root, "t1"));
    }

    [Fact]
    public void FindExistingAndResolvePreferCanonicalOverLegacy()
    {
        var root = Path.Combine(_tmp, "repo");
        var current = WorktreePaths.PathFor(root, "t1");
        var legacy = WorktreePaths.LegacyPathFor(root, "t1");

        // neither exists
        Assert.Null(WorktreePaths.FindExisting(root, "t1"));
        Assert.Equal(current, WorktreePaths.Resolve(root, "t1"));

        // only legacy exists
        Directory.CreateDirectory(legacy);
        Assert.Equal(legacy, WorktreePaths.FindExisting(root, "t1"));
        Assert.Equal(legacy, WorktreePaths.Resolve(root, "t1"));

        // both exist: canonical wins
        Directory.CreateDirectory(current);
        Assert.Equal(current, WorktreePaths.FindExisting(root, "t1"));
        Assert.Equal(current, WorktreePaths.Resolve(root, "t1"));

        // only canonical exists
        Directory.Delete(legacy);
        Assert.Equal(current, WorktreePaths.FindExisting(root, "t1"));
        Assert.Equal(current, WorktreePaths.Resolve(root, "t1"));
    }

    [Fact]
    public void IsKnownWorktreesParentMatchesBothCanonicalAndLegacy()
    {
        var root = Path.Combine(_tmp, "repo");
        Directory.CreateDirectory(WorktreePaths.WorktreesDir(root));
        Directory.CreateDirectory(WorktreePaths.LegacyWorktreesDir(root));

        Assert.True(WorktreePaths.IsKnownWorktreesParent(root, WorktreePaths.WorktreesDir(root)));
        Assert.True(WorktreePaths.IsKnownWorktreesParent(root, WorktreePaths.LegacyWorktreesDir(root)));
        Assert.False(WorktreePaths.IsKnownWorktreesParent(root, root));
        Assert.False(WorktreePaths.IsKnownWorktreesParent(root, Path.Combine(root, ".takt")));
    }
}
