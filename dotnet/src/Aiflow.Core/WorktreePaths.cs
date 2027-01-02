namespace Aiflow.Core;

/// <summary>
/// Paths for task git worktrees: <c>.takt/worktrees/&lt;id&gt;</c>, with backwards-compatible fallback to legacy
/// <c>.claude/worktrees/&lt;id&gt;</c> for already-existing worktrees.
/// </summary>
public static class WorktreePaths
{
    /// <summary>The worktrees folder name inside <c>.takt/</c> (and legacy <c>.claude/</c>).</summary>
    public const string DirName = "worktrees";

    /// <summary>The directory that holds new task worktrees: <c>&lt;root&gt;/.takt/worktrees</c>.</summary>
    public static string WorktreesDir(string root) => Path.Combine(root, Store.StateDirName, DirName);

    /// <summary>The legacy directory that held task worktrees: <c>&lt;root&gt;/.claude/worktrees</c>.</summary>
    public static string LegacyWorktreesDir(string root) => Path.Combine(root, ".claude", DirName);

    /// <summary>The canonical worktree path for <paramref name="id"/>: <c>&lt;root&gt;/.takt/worktrees/&lt;id&gt;</c>.</summary>
    public static string PathFor(string root, string id) => Path.Combine(WorktreesDir(root), id);

    /// <summary>The legacy worktree path for <paramref name="id"/>: <c>&lt;root&gt;/.claude/worktrees/&lt;id&gt;</c>.</summary>
    public static string LegacyPathFor(string root, string id) => Path.Combine(LegacyWorktreesDir(root), id);

    /// <summary>
    /// The existing worktree directory for <paramref name="id"/>, preferring <c>.takt/worktrees/&lt;id&gt;</c> over
    /// legacy <c>.claude/worktrees/&lt;id&gt;</c>; null when neither exists on disk.
    /// </summary>
    public static string? FindExisting(string root, string id)
    {
        var current = PathFor(root, id);
        if (Directory.Exists(current))
        {
            return current;
        }

        var legacy = LegacyPathFor(root, id);
        return Directory.Exists(legacy) ? legacy : null;
    }

    /// <summary>
    /// The existing worktree path for <paramref name="id"/> if one is present on disk, otherwise the canonical
    /// <see cref="PathFor"/> location.
    /// </summary>
    public static string Resolve(string root, string id) => FindExisting(root, id) ?? PathFor(root, id);

    /// <summary>Both candidate worktree paths for <paramref name="id"/>, canonical first.</summary>
    public static IReadOnlyList<string> CandidateDirs(string root, string id) =>
        [PathFor(root, id), LegacyPathFor(root, id)];

    /// <summary>True when <paramref name="parentDir"/> is either the canonical or legacy worktrees parent directory.</summary>
    public static bool IsKnownWorktreesParent(string root, string parentDir) =>
        RealPath.Same(parentDir, WorktreesDir(root)) || RealPath.Same(parentDir, LegacyWorktreesDir(root));
}
