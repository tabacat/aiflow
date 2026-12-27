using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Aiflow.Tools;

/// <summary>The manual start (<c>workflow_dispatch</c>) in the file of a GitHub Actions workflow.</summary>
public static class ManualTrigger
{
    private const string Dispatch = "workflow_dispatch";

    /// <summary>
    /// The inputs of the manual start in the order of the file: <c>{name, type, description, required, default, options}</c>.
    /// Null: the workflow has no such trigger, or the text is not a workflow.
    /// </summary>
    public static List<JsonObject>? Inputs(string yaml)
    {
        try
        {
            // the tree, not typed objects: there the key "on" stays a text and does not become true
            var stream = new YamlStream();
            stream.Load(new StringReader(yaml));
            var root = stream.Documents.Count > 0 ? stream.Documents[0].RootNode : null;
            return Child(root, "on") switch
            {
                YamlScalarNode one when one.Value == Dispatch => [],
                YamlSequenceNode list when list.Children.OfType<YamlScalarNode>().Any(x => x.Value == Dispatch) => [],
                YamlMappingNode map when Child(map, Dispatch) is { } trigger => InputsOf(trigger),
                _ => null,
            };
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // a file that somebody broke must not hide the other workflows, nor stop the queue pass
            return null;
        }
    }

    private static List<JsonObject> InputsOf(YamlNode trigger)
    {
        var inputs = new List<JsonObject>();
        foreach (var (key, node) in (Child(trigger, "inputs") as YamlMappingNode)?.Children ?? Enumerable.Empty<KeyValuePair<YamlNode, YamlNode>>())
        {
            if (key is not YamlScalarNode { Value: { Length: > 0 } name })
            {
                continue;
            }

            var type = Text(Child(node, "type")) is "boolean" or "choice" or "number" or "environment" ? Text(Child(node, "type")) : "string";
            var value = Text(Child(node, "default"));
            var options = type == "choice" && Child(node, "options") is YamlSequenceNode list
                ? list.Children.Select(Text).Distinct(StringComparer.Ordinal).ToList()
                : [];
            inputs.Add(new JsonObject
            {
                ["name"] = name,
                ["type"] = type,
                ["description"] = Text(Child(node, "description")).Trim(),
                ["required"] = IsTrue(Text(Child(node, "required"))),
                ["default"] = type == "boolean" && value.Length > 0 ? (IsTrue(value) ? "true" : "false") : value,
                ["options"] = new JsonArray([.. options.Select(x => (JsonNode)x)]),
            });
        }

        return inputs;
    }

    private static YamlNode? Child(YamlNode? node, string key) =>
        node is YamlMappingNode map ? map.Children.FirstOrDefault(x => x.Key is YamlScalarNode k && k.Value == key).Value : null;

    // "" for a list, a map, null and a missing value
    private static string Text(YamlNode? node) =>
        node is not YamlScalarNode { Value: { } value } scalar || (scalar.Style == ScalarStyle.Plain && value is "~" or "null" or "Null" or "NULL")
            ? string.Empty
            : value;

    private static bool IsTrue(string text) => text.Equals("true", StringComparison.OrdinalIgnoreCase);
}
