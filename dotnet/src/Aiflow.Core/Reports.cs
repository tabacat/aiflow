using System.Text.Json.Nodes;

namespace Aiflow.Core;

/// <summary>Session reports, <c>.aiflow/&lt;id&gt;/report.json</c>.</summary>
public static class Reports
{
    /// <summary>
    /// Writes the report of a session and adds it to the task log. <paramref name="model"/>, <paramref name="effort"/>
    /// and <paramref name="context"/> are those of an interactive session, checked as the worker settings.
    /// <paramref name="paths"/> are the protected paths the session asks for, only with <c>blocked</c> and
    /// <c>plan_ready</c>. A wrong one writes no report.
    /// </summary>
    public static JsonObject WriteReport(string root, string tid, string role, string status, long? pr = null,
        string summary = "", string details = "", string? complexity = null, string? model = null,
        string? effort = null, TimeProvider? clock = null, string? context = null, IReadOnlyList<string>? paths = null)
    {
        var store = new Store(root, clock);
        if (!JsonRead.Truthy(store.Task(tid)))
        {
            throw new AiflowError(Lang.L($"задача {tid} не найдена в {store.Runs}", $"task {tid} not found in {store.Runs}"));
        }

        var rep = new JsonObject
        {
            ["rid"] = Guid.NewGuid().ToString("N"),
            ["at"] = Time.Iso(clock),
            ["role"] = role,
            ["status"] = status,
            ["pr"] = pr,
            ["summary"] = summary.Trim(),
            ["details"] = details.Trim(),
        };
        if (!string.IsNullOrEmpty(complexity))
        {
            rep["complexity"] = complexity;
        }

        foreach (var (field, value) in new[] { ("model", model), ("effort", effort), ("context", context) })
        {
            if (Models.CheckModelField($"worker_{field}", value) is { Length: > 0 } checkedValue)
            {
                rep[field] = checkedValue;
            }
        }

        if (paths is not null)
        {
            if (status is not ("blocked" or "plan_ready"))
            {
                throw new AiflowError(Lang.L("--paths можно указать только с --status blocked или --status plan_ready",
                    "--paths goes only with --status blocked or --status plan_ready"));
            }

            rep["paths"] = new JsonArray([.. ProtectedPaths.CleanPaths(paths).Select(p => (JsonNode)p)]);
        }

        AiflowJson.Write(Path.Combine(store.Runs, tid, "report.json"), rep);
        store.Log(tid, new JsonObject { ["report"] = rep.DeepClone() });
        return rep;
    }
}
