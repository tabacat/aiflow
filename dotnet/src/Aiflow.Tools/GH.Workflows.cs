using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Core;

namespace Aiflow.Tools;

/// <summary>
/// The last runs of a branch. <paramref name="OnPush"/>: for each workflow that runs on push, its newest run of push or
/// <c>workflow_dispatch</c>; <paramref name="Newest"/>: the newest run of each workflow, of any event.
/// </summary>
public sealed record BranchRuns(List<JsonObject> OnPush, List<JsonObject> Newest);

/// <summary>The workflows of GitHub Actions: their runs on a branch, the ones with a manual start, and the start.</summary>
public sealed partial class GH
{
    private const string WorkflowFolder = ".github/workflows";

    private const string WorkflowFiles = "{ ... on Tree { entries { name object { ... on Blob { text isTruncated } } } } }";

    private const string WorkflowQuery =
        "query($owner: String!, $name: String!, $base: String!, $default: String!) { repository(owner: $owner, name: $name) { "
        + $"viewerPermission base: object(expression: $base) {WorkflowFiles} default: object(expression: $default) {WorkflowFiles} }} }}";

    public List<JsonObject>? PushRuns(string branch) => Runs(branch)?.OnPush;

    public BranchRuns? Runs(string branch)
    {
        var p = Call(["run", "list", "--branch", branch, "--limit", "40",
            "--json", "conclusion,status,url,headSha,event,workflowName,workflowDatabaseId,createdAt,databaseId,attempt,displayTitle"]);
        if (p.ExitCode != 0 || !AiflowJson.TryParse(p.Stdout.Length > 0 ? p.Stdout : "[]", out var parsed))
        {
            return null;
        }

        var runs = parsed is JsonArray a ? a.OfType<JsonObject>().ToList() : [];
        var onPush = runs.Where(r => JsonRead.AsString(r["event"]) == "push").Select(r => Key(r["workflowName"])).ToHashSet();
        var latest = new List<JsonObject>();
        var newest = new List<JsonObject>();
        var taken = new HashSet<string>();
        var known = new HashSet<string>();
        foreach (var r in runs)
        {
            // gh gives the newest first
            var wf = Key(r["workflowName"]);
            if (onPush.Contains(wf) && JsonRead.AsString(r["event"]) is "push" or "workflow_dispatch" && taken.Add(wf))
            {
                latest.Add(r);
            }

            if (known.Add(Key(r["workflowDatabaseId"] ?? r["workflowName"])))
            {
                newest.Add(r);
            }
        }

        return new BranchRuns(latest, newest);
    }

    public List<JsonObject>? ManualWorkflows(string branch)
    {
        var p = Call(["workflow", "list", "--limit", "200", "--json", "id,name,path,state"]);
        if (p.ExitCode != 0 || !AiflowJson.TryParse(p.Stdout.Length > 0 ? p.Stdout : "[]", out var parsed) || parsed is not JsonArray all)
        {
            return null;
        }

        var active = all.OfType<JsonObject>().Where(w => JsonRead.AsString(w["state"]) == "active"
            && JsonRead.AsString(w["path"])?.StartsWith(WorkflowFolder + "/", StringComparison.Ordinal) == true).ToList();
        if (active.Count == 0)
        {
            return [];
        }

        _slug ??= RepoSlug();
        var (owner, name) = Partition(_slug);
        if (name.Length == 0 || _slug.Contains('{', StringComparison.Ordinal))
        {
            _slug = null; // gh could not tell the name now; the next read asks again
            return null;
        }

        p = Call([.. GraphqlArgs(WorkflowQuery, owner, name), "-f", $"base=refs/heads/{branch}:{WorkflowFolder}", "-f", $"default=HEAD:{WorkflowFolder}"]);
        if (p.ExitCode != 0 || Repository(p.Stdout) is not { } repo)
        {
            return null;
        }

        if (JsonRead.AsString(repo["viewerPermission"]) is not ("ADMIN" or "MAINTAIN" or "WRITE"))
        {
            return [];
        }

        var (onBase, onDefault) = (FilesOf(repo["base"]), FilesOf(repo["default"]));
        var output = new List<JsonObject>();
        foreach (var w in active)
        {
            // GitHub starts only what has the trigger on the default branch; the inputs are of the file that will run
            var file = FileName(JsonRead.Str(w["path"]));
            if (onDefault.TryGetValue(file, out var there) && ManualTrigger.Inputs(there) is not null
                && onBase.TryGetValue(file, out var here) && ManualTrigger.Inputs(here) is { } inputs)
            {
                output.Add(new JsonObject
                {
                    ["id"] = w["id"]?.DeepClone(),
                    ["path"] = w["path"]!.DeepClone(),
                    ["name"] = JsonRead.Str(w["name"]),
                    ["inputs"] = new JsonArray([.. inputs]),
                });
            }
        }

        return output;
    }

    public string? RunWorkflow(string path, string branch, IReadOnlyDictionary<string, string> inputs)
    {
        // -f takes the text as it is; -F would read a file for a value with "@"
        var file = FileName(path);
        var p = Call(["workflow", "run", file, "--ref", branch, .. inputs.SelectMany(x => new[] { "-f", $"{x.Key}={x.Value}" })]);
        if (p.ExitCode != 0)
        {
            var text = CommandText.Head(CommandText.Or(p.Stderr, p.Stdout).Trim(), 300);
            throw new AiflowError(text.Length > 0 ? text : $"gh workflow run {file}");
        }

        return StartedRunRegex().Match(p.Stdout) is { Success: true } m ? m.Value : null;
    }

    private static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    // the text of the files of the folder; a file that GitHub cut is left out
    private static Dictionary<string, string> FilesOf(JsonNode? folder)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in ((folder as JsonObject)?["entries"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            if (entry["object"] is JsonObject blob && JsonRead.AsString(blob["text"]) is { } text && !JsonRead.Truthy(blob["isTruncated"]))
            {
                files[JsonRead.Str(entry["name"])] = text;
            }
        }

        return files;
    }

    // gh prints the address of the run since 2.87
    [GeneratedRegex(@"https://\S+/actions/runs/\d+", RegexOptions.CultureInvariant)]
    private static partial Regex StartedRunRegex();
}
