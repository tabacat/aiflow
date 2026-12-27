using System.Globalization;
using System.Text.Json.Nodes;
using Aiflow.Core;
using static Aiflow.Core.Lang;
using static Aiflow.Service.Actions.ActionReplies;

namespace Aiflow.Service.Actions;

/// <summary>The manual start of a GitHub Actions workflow.</summary>
public sealed partial class PanelActions
{
    /// <summary>
    /// <c>run_workflow</c>: <c>value</c> is <c>{path, inputs: {name: text}}</c>. Starts only a workflow of the list that the
    /// queue keeps, and only on the base branch of the project. The answer has the address of the run when gh tells it.
    /// </summary>
    private (int, JsonObject) RunWorkflow(Store store, JsonObject body)
    {
        var value = body["value"] as JsonObject;
        var path = JsonRead.AsString(value?["path"]);
        var branch = JsonRead.Str(store.Config()["base_branch"]);
        var manual = store.Queue()["manual_workflows"] as JsonObject;
        var workflow = path is null || JsonRead.AsString(manual?["branch"]) != branch ? null
            : (manual?["list"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(w => JsonRead.AsString(w["path"]) == path);
        if (workflow is null)
        {
            return Error(409, L("этот workflow сейчас нельзя запустить вручную", "this workflow cannot be started by hand now"));
        }

        if (value!["inputs"] is not (null or JsonObject))
        {
            return Error(400, L("параметры должны быть объектом", "inputs must be an object"));
        }

        var (inputs, wrong) = WorkflowInputs(workflow["inputs"] as JsonArray ?? [], value["inputs"] as JsonObject ?? []);
        if (wrong.Length > 0)
        {
            return Error(400, wrong);
        }

        string? url;
        try
        {
            url = _c.Seams.Gh(store.Root).RunWorkflow(path!, branch, inputs);
        }
        catch (AiflowError e)
        {
            return Error(502, e.Message);
        }

        var (code, answer) = Command(store, new JsonObject { ["cmd"] = "workflow_started" });
        answer["url"] = url;
        return (code, answer);
    }

    // The inputs to send, or what is wrong with them. An empty optional text is sent: the user cleared the default. The
    // other types have no empty value, so they are left out.
    private static (Dictionary<string, string> Inputs, string Wrong) WorkflowInputs(JsonArray declared, JsonObject given)
    {
        var output = new Dictionary<string, string>(StringComparer.Ordinal);
        var specs = declared.OfType<JsonObject>().ToDictionary(x => JsonRead.Str(x["name"]), StringComparer.Ordinal);
        if (given.Select(x => x.Key).FirstOrDefault(name => !specs.ContainsKey(name)) is { } unknown)
        {
            return (output, L($"неизвестный параметр {unknown}", $"unknown input {unknown}"));
        }

        foreach (var (name, spec) in specs)
        {
            var sent = given.TryGetPropertyValue(name, out var node);
            var text = JsonRead.AsString(node);
            if (sent && text is null)
            {
                return (output, L($"значение параметра {name} должно быть текстом", $"the value of the input {name} must be a text"));
            }

            if (JsonRead.Truthy(spec["required"]) && string.IsNullOrWhiteSpace(text))
            {
                return (output, L($"не заполнен обязательный параметр {name}", $"the required input {name} is empty"));
            }

            if (text is null)
            {
                continue;
            }

            var type = JsonRead.AsString(spec["type"]);
            if (text.Length == 0 && type is "choice" or "number" or "environment")
            {
                continue;
            }

            var fits = type switch
            {
                "boolean" => text is "true" or "false",
                "choice" => (spec["options"] as JsonArray ?? []).Any(x => JsonRead.AsString(x) == text),
                "number" => double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                    CultureInfo.InvariantCulture, out var n) && double.IsFinite(n),
                _ => true,
            };
            if (!fits)
            {
                return (output, L($"значение параметра {name} не подходит", $"the value of the input {name} is not valid"));
            }

            output[name] = text;
        }

        return (output, string.Empty);
    }
}
