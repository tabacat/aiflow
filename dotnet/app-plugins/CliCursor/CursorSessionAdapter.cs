using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;
using Aiflow.Plugins.Shared.Acp;

namespace CliCursor;

public sealed class CursorSessionAdapter : ISessionAdapter
{
    public const int InlinePrompt = 6000;

    private static readonly string[] PlanStatuses = ["pending", "in_progress", "completed", "cancelled"];

    private readonly AcpSessionRunner _runner;
    private readonly Lock _todoGate = new();
    private List<JsonObject> _todos = [];

    public CursorSessionAdapter()
    {
        _runner = new AcpSessionRunner(new AcpAdapterOptions
        {
            Name = "Cursor CLI",
            LoginHint = "run `agent login`",
            AuthMethod = methods => methods
                .Select(m => AsString(m["id"]))
                .FirstOrDefault(id => id == "cursor_login"),
            FormatPrompt = ThroughFile,
            Steers = false,
            Resumes = false,
            Extensions = new Dictionary<string, Func<JsonObject, IAcpHost, CancellationToken, Task<JsonNode?>>>(StringComparer.Ordinal)
            {
                ["cursor/ask_question"] = AskQuestionAsync,
                ["cursor/create_plan"] = CreatePlanAsync,
                ["cursor/update_todos"] = UpdateTodosAsync,
            },
        });
    }

    public Task<AdapterOpened> OpenAsync(AdapterOpenRequest request, IAdapterSink sink, CancellationToken cancellationToken) =>
        _runner.OpenAsync(request, sink, cancellationToken);

    public Task<string> SendAsync(AdapterSendRequest request, CancellationToken cancellationToken) =>
        _runner.SendAsync(request, cancellationToken);

    public Task InterruptAsync(CancellationToken cancellationToken) =>
        _runner.InterruptAsync(cancellationToken);

    public Task ReplyAsync(AdapterReplyRequest request, CancellationToken cancellationToken) =>
        _runner.ReplyAsync(request, cancellationToken);

    public Task CloseAsync(CancellationToken cancellationToken) =>
        _runner.CloseAsync(cancellationToken);

    public ValueTask DisposeAsync() => _runner.DisposeAsync();

    internal static string ThroughFile(string text, JsonObject? launch)
    {
        var promptDir = AsString(launch?["prompt_dir"]);
        if (text.Length <= InlinePrompt || string.IsNullOrEmpty(promptDir))
        {
            return text;
        }

        Directory.CreateDirectory(promptDir);
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        var hex = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        var path = Path.Combine(promptDir, $"prompt-{stamp}-{hex}.md");
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return $"Your message is in the file {path}. Read the whole file first and act on it.";
    }

    private static Task<JsonNode?> AskQuestionAsync(JsonObject paramsObj, IAcpHost host, CancellationToken cancellationToken)
    {
        var asked = (paramsObj["questions"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var title = AsString(paramsObj["title"]) ?? string.Empty;
        var questions = new List<JsonObject>(asked.Count);
        foreach (var q in asked)
        {
            var opts = new JsonArray();
            foreach (var o in (q["options"] as JsonArray ?? []).OfType<JsonObject>())
            {
                opts.Add(AsString(o["label"]) ?? string.Empty);
            }

            questions.Add(new JsonObject
            {
                ["key"] = AsString(q["id"]) ?? string.Empty,
                ["header"] = title,
                ["text"] = AsString(q["prompt"]) ?? string.Empty,
                ["options"] = opts,
                ["multiple"] = q["allowMultiple"]?.GetValueKind() == JsonValueKind.True,
                ["custom"] = true,
            });
        }

        var textJoined = string.Join('\n', questions.Select(q => AsString(q["text"]) ?? string.Empty));
        var firstOpts = questions.Count > 0 && questions[0]["options"] is JsonArray fo
            ? fo.DeepClone()
            : new JsonArray();
        var ask = new JsonObject
        {
            ["kind"] = "question",
            ["text"] = textJoined.Length > 0 ? textJoined : title,
            ["options"] = firstOpts,
            ["questions"] = new JsonArray([.. questions.Select(q => q.DeepClone())]),
        };

        return host.AskAsync(
            ask,
            (reply, text) =>
            {
                if (!string.IsNullOrEmpty(text))
                {
                    return Outcome(new JsonObject { ["outcome"] = "skipped", ["reason"] = text });
                }

                var labels = reply.Where(r => !string.IsNullOrEmpty(r)).ToList();
                var given = AcpElicitation.PerQuestion(questions, reply, null);
                var answers = new JsonArray();
                for (var i = 0; i < asked.Count; i++)
                {
                    var selected = ChosenOptionIds(asked[i], i < given.Count ? given[i] : []);
                    if (selected.Count > 0)
                    {
                        answers.Add(new JsonObject
                        {
                            ["questionId"] = AsString(asked[i]["id"]) ?? string.Empty,
                            ["selectedOptionIds"] = new JsonArray([.. selected.Select(s => (JsonNode?)s)]),
                        });
                    }
                }

                if (answers.Count > 0)
                {
                    return Outcome(new JsonObject { ["outcome"] = "answered", ["answers"] = answers });
                }

                return labels.Count > 0
                    ? Outcome(new JsonObject { ["outcome"] = "skipped", ["reason"] = string.Join(", ", labels) })
                    : Outcome(new JsonObject { ["outcome"] = "cancelled" });
            },
            Outcome(new JsonObject { ["outcome"] = "cancelled" }),
            cancellationToken);
    }

    private static List<string> ChosenOptionIds(JsonObject question, List<string> labels)
    {
        var options = (question["options"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var ids = new List<string>();
        foreach (var label in labels)
        {
            var match = options.FirstOrDefault(o => AsString(o["label"]) == label)
                ?? options.FirstOrDefault(o => AsString(o["id"]) == label);
            if (match is not null && AsString(match["id"]) is { Length: > 0 } id)
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    private static Task<JsonNode?> CreatePlanAsync(JsonObject paramsObj, IAcpHost host, CancellationToken cancellationToken)
    {
        var plan = (AsString(paramsObj["plan"]) ?? string.Empty).Trim();
        var steps = PlanEntries((paramsObj["todos"] as JsonArray ?? []).OfType<JsonObject>());
        host.Plan(steps, plan.Length > 0 ? plan : null);

        var parts = new[]
        {
            (AsString(paramsObj["name"]) ?? string.Empty).Trim(),
            (AsString(paramsObj["overview"]) ?? string.Empty).Trim(),
            plan,
        }.Where(s => s.Length > 0);
        var text = string.Join("\n\n", parts);

        return host.AskAsync(
            new JsonObject
            {
                ["kind"] = "permission",
                ["text"] = $"approve the plan: {text}",
                ["options"] = new JsonArray("once", "always", "reject"),
            },
            (reply, reason) =>
            {
                var choice = reply.Count > 0 ? reply[0] : "reject";
                if (choice is "once" or "always")
                {
                    return Outcome(new JsonObject { ["outcome"] = "accepted" });
                }

                var rejected = new JsonObject { ["outcome"] = "rejected" };
                if (!string.IsNullOrEmpty(reason))
                {
                    rejected["reason"] = reason;
                }

                return Outcome(rejected);
            },
            Outcome(new JsonObject { ["outcome"] = "cancelled" }),
            cancellationToken);
    }

    private Task<JsonNode?> UpdateTodosAsync(JsonObject paramsObj, IAcpHost host, CancellationToken cancellationToken)
    {
        var changed = (paramsObj["todos"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(t => (JsonObject)t.DeepClone()).ToList();
        var merge = paramsObj["merge"]?.GetValueKind() == JsonValueKind.True;

        JsonArray entries;
        lock (_todoGate)
        {
            _todos = merge ? MergeTodos(_todos, changed) : changed;
            entries = PlanEntries(_todos);
        }

        host.Plan(entries);
        return Task.FromResult<JsonNode?>(new JsonObject());
    }

    private static JsonArray PlanEntries(IEnumerable<JsonObject> todos)
    {
        var arr = new JsonArray();
        foreach (var t in todos)
        {
            var status = AsString(t["status"]) ?? string.Empty;
            arr.Add(new JsonObject
            {
                ["content"] = AsString(t["content"]) ?? string.Empty,
                ["status"] = PlanStatuses.Contains(status, StringComparer.Ordinal) ? status : "pending",
            });
        }

        return arr;
    }

    private static List<JsonObject> MergeTodos(List<JsonObject> existing, List<JsonObject> changed)
    {
        var result = existing.Select(t => (JsonObject)t.DeepClone()).ToList();
        foreach (var todo in changed)
        {
            var id = AsString(todo["id"]) ?? string.Empty;
            var at = result.FindIndex(t => (AsString(t["id"]) ?? string.Empty) == id);
            if (at >= 0)
            {
                foreach (var (k, v) in todo)
                {
                    result[at][k] = v?.DeepClone();
                }
            }
            else
            {
                result.Add(todo);
            }
        }

        return result;
    }

    private static JsonObject Outcome(JsonObject value) => new() { ["outcome"] = value };

    private static string? AsString(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}
