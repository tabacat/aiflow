using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Aiflow.Core;

/// <summary>What Takt answered to a request for protected paths: the new permissions and the paths it does not give.</summary>
public sealed record PathGrant(IReadOnlyList<string> Added, IReadOnlyList<string> Refused);

/// <summary>Protected paths a task asks for.</summary>
public static partial class ProtectedPaths
{
    /// <summary>How many paths one permission gives.</summary>
    public const int MaxPaths = 20;

    /// <summary>
    /// The task is past planning and waiting for the worker to start: allowing protected paths must not wake the
    /// planner session (the worker receives <c>allowed_protected_paths</c> when it starts).
    /// </summary>
    public static bool WaitsForWorker(JsonObject t) =>
        JsonRead.AsString(t[TaskKeys.State]) is "plan_review" or "plan_check" or "approved";

    /// <summary>
    /// Protected paths the task needs and does not have yet: the protected files of the last review's findings and the
    /// session's own request. A finished task needs none.
    /// </summary>
    public static List<string> WantedPaths(JsonObject t, JsonObject? review, JsonObject cfg)
    {
        if (JsonRead.AsString(t["state"]) is { } state && TaskStates.Terminal.Contains(state))
        {
            return [];
        }

        var protectedPaths = Strings(cfg["protected_paths"]);
        var output = new List<string>();
        foreach (var c in (JsonRead.Or(review?["comments"], null) as JsonArray ?? []).OfType<JsonObject>())
        {
            var f = (JsonRead.Truthy(c["file"]) ? JsonRead.Str(c["file"]) : string.Empty).Replace('\\', '/');
            if (f.Length > 0 && Globs.PathMatches(f, protectedPaths) && !Allows(t, cfg, f) && !output.Contains(f))
            {
                output.Add(f);
            }
        }

        foreach (var f in Strings(t["path_request"]))
        {
            if (!Allows(t, cfg, f) && !output.Contains(f))
            {
                output.Add(f);
            }
        }

        return output;
    }

    /// <summary>
    /// The task may change this file although it is protected: a person allowed it, or aiflow itself allowed it
    /// (<see cref="ApplyGoalPaths"/>) and the file is not one that only a person allows (<c>goal_keep_paths</c>). Checked for each file, so a wide
    /// glob that aiflow allowed does not open such a file.
    /// </summary>
    public static bool Allows(JsonObject? t, JsonObject cfg, string file) =>
        t is not null
        && (Globs.PathMatches(file, Strings(t["allowed_protected_paths"]))
            || (Globs.PathMatches(file, Strings(t["goal_allowed_paths"]))
                && !Globs.PathMatches(file, Strings(cfg["goal_keep_paths"]))));

    /// <summary>
    /// The globs of a permission without quotes and "./": relative to the repository root, no "..", not everything at
    /// once, 1 to <see cref="MaxPaths"/> of them. Anything else is an <see cref="AiflowError"/>.
    /// </summary>
    public static List<string> CleanPaths(IEnumerable<string> paths)
    {
        var clean = new List<string>();
        foreach (var raw in paths)
        {
            var g = raw.Trim().Trim('`', '\'', '"').Replace('\\', '/');
            while (g.StartsWith("./", StringComparison.Ordinal))
            {
                g = g[2..];
            }

            if (g.Length == 0)
            {
                continue;
            }

            if (g.Length > 200 || g.StartsWith('/') || DriveRegex().IsMatch(g) || g.Split('/').Contains(".."))
            {
                throw new AiflowError(Lang.L($"некорректный путь: {raw} (нужен glob относительно корня репозитория)",
                    $"bad path: {raw} (a glob relative to the repository root is needed)"));
            }

            if (g is "**" or "*" or "**/*")
            {
                throw new AiflowError(Lang.L("разрешать все пути разом нельзя — укажите конкретную папку или файлы",
                    "all paths at once cannot be allowed: give a folder or files"));
            }

            clean.Add(g);
        }

        return clean.Count is > 0 and <= MaxPaths
            ? clean
            : throw new AiflowError(Lang.L($"укажите от 1 до {MaxPaths} путей", $"give 1 to {MaxPaths} paths"));
    }

    /// <summary>
    /// aiflow itself allows a task of a goal, or one with automatic approval, the paths it asks for (under the queue pass
    /// lock), by the limits of
    /// <see cref="CleanPaths"/> and without the paths that only a person allows. The permission is kept apart from the
    /// person's (<c>goal_allowed_paths</c>). The granted paths leave the open request; what is refused stays in it.
    /// </summary>
    public static PathGrant ApplyGoalPaths(Store store, JsonObject t, IReadOnlyList<string> paths, JsonObject cfg,
        TimeProvider? clock = null)
    {
        var kept = Strings(cfg["goal_keep_paths"]);
        var added = new List<string>();
        var refused = new List<string>();
        foreach (var raw in paths)
        {
            string glob;
            try
            {
                glob = CleanPaths([raw])[0];
            }
            catch (AiflowError)
            {
                refused.Add(raw);
                continue;
            }

            if (Allows(t, cfg, glob) || added.Contains(glob))
            {
                continue;
            }

            if (added.Count == MaxPaths || Globs.PathMatches(glob, kept))
            {
                refused.Add(glob);
                continue;
            }

            added.Add(glob);
        }

        if (added.Count == 0)
        {
            return new PathGrant(added, refused);
        }

        if (t["goal_allowed_paths"] is not JsonArray allowed)
        {
            t["goal_allowed_paths"] = allowed = [];
        }

        foreach (var g in added)
        {
            allowed.Add(g);
        }

        var open = Strings(t["path_request"]).Where(f => !Allows(t, cfg, f)).ToList();
        if (open.Count > 0)
        {
            t["path_request"] = new JsonArray([.. open.Select(x => (JsonNode)x)]);
        }
        else
        {
            t.Remove("path_request");
        }

        if (t["history"] is not JsonArray history)
        {
            t["history"] = history = [];
        }

        var joined = string.Join(", ", added);
        var ofGoal = JsonRead.Truthy(t["goal"]);
        history.Add(new JsonObject
        {
            ["at"] = Time.Iso(clock),
            ["from"] = t["state"]?.DeepClone(),
            ["to"] = t["state"]?.DeepClone(),
            ["note"] = (ofGoal
                ? Lang.L("Takt разрешил защищённые пути (задача цели): ", "Takt allowed protected paths (a task of a goal): ")
                : Lang.L("Takt разрешил защищённые пути (автоодобрение): ", "Takt allowed protected paths (automatic approval): ")) + joined,
        });
        if (JsonRead.AsString(t["state"]) == "needs_human")
        {
            // for the session: always in Russian, not translated
            t["retry_note"] = "Takt (не человек) разрешил этой задаче защищённые пути: " + joined
                + (refused.Count > 0 ? ". Не разрешил, это может только человек: " + string.Join(", ", refused) : string.Empty);
        }

        store.SaveTask(t);
        var id = JsonRead.Str(t["id"]);
        store.Event("config", id, (ofGoal
            ? Lang.L($"{id}: Takt разрешил защищённые пути задаче цели — ", $"{id}: Takt allowed protected paths to a task of the goal: ")
            : Lang.L($"{id}: Takt разрешил защищённые пути (автоодобрение) — ",
                $"{id}: Takt allowed protected paths (automatic approval): ")) + joined);
        return new PathGrant(added, refused);
    }

    /// <summary>
    /// Records the allowed protected paths of the task (under the queue pass lock). True when the task waits for a
    /// person and must be retried after the permission. The same paths again (a repeated command) with no open request
    /// add nothing to the history and the journal.
    /// </summary>
    public static bool ApplyAllowedPaths(Store store, JsonObject t, IReadOnlyList<string> paths, TimeProvider? clock = null)
    {
        if (t["allowed_protected_paths"] is not JsonArray allowed)
        {
            t["allowed_protected_paths"] = allowed = [];
        }

        var changed = JsonRead.Truthy(t["path_request"]);
        foreach (var g in paths)
        {
            if (!allowed.Any(a => JsonRead.AsString(a) == g))
            {
                allowed.Add(g);
                changed = true;
            }
        }

        t.Remove("path_request");
        if (t[TaskKeys.PathsBy] is JsonObject byPlugin)
        {
            foreach (var g in paths)
            {
                byPlugin.Remove(g); // the user allows it now
            }

            if (byPlugin.Count == 0)
            {
                t.Remove(TaskKeys.PathsBy);
            }
        }

        var joined = string.Join(", ", paths);
        if (changed)
        {
            if (t["history"] is not JsonArray history)
            {
                t["history"] = history = [];
            }

            history.Add(new JsonObject
            {
                ["at"] = Time.Iso(clock),
                ["from"] = t["state"]?.DeepClone(),
                ["to"] = t["state"]?.DeepClone(),
                ["note"] = Lang.L("разрешены защищённые пути: ", "protected paths allowed: ") + joined,
            });
        }

        var waits = JsonRead.AsString(t["state"]) == "needs_human";
        if (waits)
        {
            t["retry_note"] = AllowedNote(t);
        }

        store.SaveTask(t);
        if (changed)
        {
            var id = JsonRead.Str(t["id"]);
            store.Event("config", id, Lang.L($"{id}: разрешены защищённые пути — ", $"{id}: protected paths allowed: ") + joined);
        }

        return waits;
    }

    /// <summary>What the task asks for now, as <see cref="CleanPaths"/> writes it: a plugin gives only these paths.</summary>
    public static List<string> Asked(Store store, JsonObject t, JsonObject cfg)
    {
        var output = new List<string>();
        foreach (var raw in WantedPaths(t, store.Review(JsonRead.Str(t[TaskKeys.Id])) as JsonObject, cfg))
        {
            try
            {
                output.Add(CleanPaths([raw])[0]);
            }
            catch (AiflowError)
            {
                // nobody can allow it
            }
        }

        return [.. output.Distinct()];
    }

    /// <summary>
    /// The paths of <paramref name="paths"/> (cleaned) that the task does not have yet; <see cref="AiflowError"/> when it does
    /// not ask for one of them.
    /// </summary>
    public static List<string> NewForPlugin(Store store, JsonObject t, IReadOnlyList<string> paths, JsonObject cfg)
    {
        var fresh = paths.Where(p => !Allows(t, cfg, p)).Distinct().ToList();
        var asked = Asked(store, t, cfg);
        return fresh.Where(p => !asked.Contains(p)).ToList() is { Count: > 0 } foreign
            ? throw new AiflowError(Lang.L($"задача не просит эти пути: {string.Join(", ", foreign)}",
                $"the task does not ask for these paths: {string.Join(", ", foreign)}"))
            : fresh;
    }

    /// <summary>
    /// A plugin allows paths in place of the user (under the queue pass lock), only those that the task asks for. What is still
    /// asked for stays in the request. Returns the new paths; with none of them nothing is written.
    /// </summary>
    public static List<string> ApplyPluginPaths(Store store, JsonObject t, IReadOnlyList<string> paths, JsonObject cfg, Actor plugin,
        TimeProvider? clock = null)
    {
        var added = NewForPlugin(store, t, paths, cfg);
        if (added.Count == 0)
        {
            return added;
        }

        if (t[TaskKeys.AllowedProtectedPaths] is not JsonArray allowed)
        {
            t[TaskKeys.AllowedProtectedPaths] = allowed = [];
        }

        if (t[TaskKeys.PathsBy] is not JsonObject by)
        {
            t[TaskKeys.PathsBy] = by = [];
        }

        foreach (var g in added)
        {
            allowed.Add(g);
            by[g] = plugin.Name;
        }

        var open = Strings(t[TaskKeys.PathRequest]).Where(f => !Allows(t, cfg, f)).ToList();
        if (open.Count > 0)
        {
            t[TaskKeys.PathRequest] = new JsonArray([.. open.Select(x => (JsonNode)x)]);
        }
        else
        {
            t.Remove(TaskKeys.PathRequest);
        }

        if (JsonRead.AsString(t[TaskKeys.State]) == "needs_human")
        {
            t[TaskKeys.RetryNote] = AllowedNote(t);
        }

        var joined = string.Join(", ", added);
        plugin.Record(store, t, $"разрешил защищённые пути: {joined}", $"allowed protected paths: {joined}", clock);
        return added;
    }

    // for the session, who allowed its paths: always in Russian, not translated
    private static string AllowedNote(JsonObject t)
    {
        var by = t[TaskKeys.PathsBy] as JsonObject;
        return string.Join("; ", Strings(t[TaskKeys.AllowedProtectedPaths]).GroupBy(g => JsonRead.AsString(by?[g]))
            .OrderBy(g => g.Key is not null)
            .Select(g => (g.Key is null ? "человек" : $"плагин «{g.Key}»") + " разрешил защищённые пути: " + string.Join(", ", g)));
    }

    /// <summary>Claude Code itself refused (the auto mode classifier, a permission rule): no path helps.</summary>
    [GeneratedRegex(@"classifier (?:denied|blocked)|auto[- ]mode classifier|permission (?:rule )?denied|"
        + @"denied (?:the|this) (?:write|edit|bash|command)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    public static partial Regex DeniedRegex();

    private static List<string> Strings(JsonNode? node) =>
        (JsonRead.Or(node, null) as JsonArray ?? []).Select(JsonRead.Str).ToList();

    [GeneratedRegex("^[A-Za-z]:", RegexOptions.CultureInvariant)]
    private static partial Regex DriveRegex();
}
