using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aiflow.Plugins.Shared.Acp;

internal static class AcpElicitation
{
    public const string Withdrawn =
        "The question was withdrawn, the user did not answer it: a message came meanwhile and follows. Read it and act on it. " +
        "If you still need the answer after that, ask again.";

    private sealed record Choice(string Value, string Label, string? Description);

    private sealed class Field
    {
        public required string Key { get; init; }
        public required string Type { get; init; }
        public required bool Multiple { get; init; }
        public required IReadOnlyList<Choice> Choices { get; init; }
        public required JsonObject Question { get; init; }
        public string? OtherKey { get; set; }
    }

    public static async Task<JsonNode?> HandleAsync(JsonObject paramsObj, IAcpHost host, CancellationToken cancellationToken)
    {
        var mode = Str(paramsObj["mode"]);
        if (mode.Length > 0 && mode != "form")
        {
            return new JsonObject { ["action"] = "decline" };
        }

        var message = Str(paramsObj["message"]).Trim();
        var schema = paramsObj["requestedSchema"] as JsonObject;
        var props = schema?["properties"] as JsonObject;
        var entries = props is not null ? props.ToList() : [];
        if (entries.Count == 0 && message.Length == 0)
        {
            return new JsonObject { ["action"] = "decline" };
        }

        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema?["required"] is JsonArray reqArr)
        {
            foreach (var r in reqArr)
            {
                var s = Str(r);
                if (s.Length > 0)
                {
                    required.Add(s);
                }
            }
        }

        var fields = entries.Count > 0
            ? ParseFields(entries, required, message)
            :
            [
                new Field
                {
                    Key = "answer",
                    Type = "string",
                    Multiple = false,
                    Choices = [],
                    Question = new JsonObject
                    {
                        ["key"] = "answer",
                        ["header"] = "",
                        ["text"] = message,
                        ["options"] = new JsonArray(),
                        ["multiple"] = false,
                        ["custom"] = true,
                    },
                },
            ];

        var questions = new JsonArray([.. fields.Select(f => f.Question.DeepClone())]);
        var askText = message.Length > 0
            ? message
            : string.Join('\n', fields.Select(f => Str(f.Question["text"])));
        var firstOptions = fields.Count > 0 && fields[0].Question["options"] is JsonArray opts
            ? opts.DeepClone()
            : new JsonArray();

        var ask = new JsonObject
        {
            ["kind"] = "question",
            ["text"] = askText,
            ["options"] = firstOptions,
            ["questions"] = questions,
        };

        var cancelled = new JsonObject { ["action"] = "cancel" };
        return await host.AskAsync(
            ask,
            (reply, text) =>
            {
                if (text == Withdrawn)
                {
                    return cancelled.DeepClone();
                }

                if (reply.Count == 1 && reply[0] == "reject" && string.IsNullOrEmpty(text))
                {
                    return new JsonObject { ["action"] = "decline" };
                }

                var per = PerQuestion(fields.Select(f => f.Question).ToList(), reply, text);
                var content = new JsonObject();
                for (var i = 0; i < fields.Count; i++)
                {
                    AssignValue(content, fields[i], i < per.Count ? per[i] : []);
                }

                return new JsonObject
                {
                    ["action"] = "accept",
                    ["content"] = content,
                };
            },
            cancelled,
            cancellationToken).ConfigureAwait(false);
    }

    public static List<List<string>> PerQuestion(IReadOnlyList<JsonObject> questions, IReadOnlyList<string> reply, string? text)
    {
        if (questions.Count == 0)
        {
            return [];
        }

        if (questions.Count == 1)
        {
            var single = new List<string>();
            if (!string.IsNullOrEmpty(text))
            {
                single.Add(text);
            }
            else
            {
                foreach (var r in reply)
                {
                    if (!string.IsNullOrEmpty(r))
                    {
                        single.Add(r);
                    }
                }
            }

            return [single];
        }

        var result = new List<List<string>>(questions.Count);
        for (var i = 0; i < questions.Count; i++)
        {
            if (i < reply.Count && !string.IsNullOrEmpty(reply[i]))
            {
                var q = questions[i];
                var multiple = q["multiple"]?.GetValueKind() == JsonValueKind.True;
                if (multiple)
                {
                    var items = reply[i].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    result.Add([.. items]);
                }
                else
                {
                    result.Add([reply[i]]);
                }
            }
            else
            {
                result.Add([]);
            }
        }

        return result;
    }

    private static List<Field> ParseFields(List<KeyValuePair<string, JsonNode?>> entries, HashSet<string> required, string fallbackMessage)
    {
        var parsed = entries.Select(e => ParseField(e.Key, e.Value as JsonObject ?? [])).ToList();
        var byKey = parsed.ToDictionary(f => f.Key, StringComparer.Ordinal);
        var folded = new HashSet<string>(StringComparer.Ordinal);

        foreach (var field in parsed)
        {
            if (!field.Key.EndsWith("_other", StringComparison.Ordinal)
                || field.Type != "string"
                || field.Choices.Count > 0
                || required.Contains(field.Key))
            {
                continue;
            }

            var baseKey = field.Key[..^"_other".Length];
            if (!byKey.TryGetValue(baseKey, out var primary) || primary.Choices.Count == 0 || primary.OtherKey is not null)
            {
                continue;
            }

            primary.OtherKey = field.Key;
            folded.Add(field.Key);
        }

        var fields = parsed.Where(f => !folded.Contains(f.Key)).ToList();
        foreach (var field in fields)
        {
            if (Str(field.Question["text"]).Length == 0)
            {
                field.Question["text"] = (fields.Count == 1 && fallbackMessage.Length > 0) ? fallbackMessage : field.Key;
            }
        }

        return fields;
    }

    private static Field ParseField(string key, JsonObject prop)
    {
        var type = Str(prop["type"]);
        if (type.Length == 0)
        {
            type = "string";
        }

        var header = Str(prop["title"]).Trim();
        var desc = Str(prop["description"]).Trim();
        var text = desc.Length > 0 ? desc : header;

        if (type == "boolean")
        {
            return new Field
            {
                Key = key,
                Type = type,
                Multiple = false,
                Choices = [],
                Question = new JsonObject
                {
                    ["key"] = key,
                    ["header"] = header,
                    ["text"] = text,
                    ["options"] = new JsonArray("Yes", "No"),
                    ["multiple"] = false,
                    ["custom"] = false,
                },
            };
        }

        if (type == "array")
        {
            var choices = ParseChoices(prop["items"] as JsonObject ?? []);
            var q = new JsonObject
            {
                ["key"] = key,
                ["header"] = header,
                ["text"] = text,
                ["options"] = new JsonArray([.. choices.Select(c => (JsonNode?)c.Label)]),
                ["multiple"] = true,
                ["custom"] = true,
            };
            AddExplanations(q, choices);
            return new Field { Key = key, Type = type, Multiple = true, Choices = choices, Question = q };
        }

        var singleChoices = type == "string" ? ParseChoices(prop) : [];
        var sq = new JsonObject
        {
            ["key"] = key,
            ["header"] = header,
            ["text"] = text,
            ["options"] = new JsonArray([.. singleChoices.Select(c => (JsonNode?)c.Label)]),
            ["multiple"] = false,
            ["custom"] = true,
        };
        AddExplanations(sq, singleChoices);
        return new Field { Key = key, Type = type, Multiple = false, Choices = singleChoices, Question = sq };
    }

    private static void AddExplanations(JsonObject question, IReadOnlyList<Choice> choices)
    {
        if (!choices.Any(c => !string.IsNullOrEmpty(c.Description)))
        {
            return;
        }

        var details = new JsonArray();
        foreach (var c in choices)
        {
            var obj = new JsonObject { ["label"] = c.Label };
            if (!string.IsNullOrEmpty(c.Description))
            {
                obj["description"] = c.Description;
            }

            details.Add(obj);
        }

        question["option_details"] = details;
    }

    private static List<Choice> ParseChoices(JsonObject schema)
    {
        var keyed = schema["oneOf"] as JsonArray ?? schema["anyOf"] as JsonArray;
        if (keyed is not null)
        {
            var list = new List<Choice>(keyed.Count);
            foreach (var item in keyed.OfType<JsonObject>())
            {
                var value = Str(item["const"]);
                var title = Str(item["title"]);
                var label = title.Length > 0 ? title : value;
                var description = item["description"] is JsonValue dv && dv.GetValueKind() == JsonValueKind.String
                    ? dv.GetValue<string>()
                    : null;
                list.Add(new Choice(value, label, description));
            }

            return list;
        }

        if (schema["enum"] is JsonArray enumArr)
        {
            var names = (schema["enumNames"] as JsonArray ?? []).Select(Str).ToList();
            var list = new List<Choice>(enumArr.Count);
            for (var i = 0; i < enumArr.Count; i++)
            {
                var value = Str(enumArr[i]);
                var label = i < names.Count && names[i].Length > 0 ? names[i] : value;
                list.Add(new Choice(value, label, null));
            }

            return list;
        }

        return [];
    }

    private static Choice? FindChoice(IReadOnlyList<Choice> choices, string label) =>
        choices.FirstOrDefault(c => c.Label == label) ?? choices.FirstOrDefault(c => c.Value == label);

    private static void AssignValue(JsonObject content, Field field, List<string> values)
    {
        if (values.Count == 0)
        {
            return;
        }

        if (field.OtherKey is not null)
        {
            if (field.Multiple)
            {
                var selected = new JsonArray();
                var custom = new List<string>();
                foreach (var v in values)
                {
                    if (FindChoice(field.Choices, v) is { } match)
                    {
                        selected.Add(match.Value);
                    }
                    else
                    {
                        custom.Add(v);
                    }
                }

                if (selected.Count > 0)
                {
                    content[field.Key] = selected;
                }

                if (custom.Count > 0)
                {
                    content[field.OtherKey] = string.Join(", ", custom);
                }

                return;
            }

            var raw = values[0];
            if (FindChoice(field.Choices, raw) is { } singleMatch)
            {
                content[field.Key] = singleMatch.Value;
            }
            else
            {
                content[field.OtherKey] = raw;
            }

            return;
        }

        if (field.Multiple)
        {
            content[field.Key] = new JsonArray([.. values.Select(v => (JsonNode?)(FindChoice(field.Choices, v)?.Value ?? v))]);
            return;
        }

        var first = values[0];
        if (field.Type == "boolean")
        {
            var lower = first.Trim().ToLowerInvariant();
            if (lower is "yes" or "true")
            {
                content[field.Key] = true;
            }
            else if (lower is "no" or "false")
            {
                content[field.Key] = false;
            }

            return;
        }

        if (field.Type == "integer")
        {
            if (long.TryParse(first.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var iv))
            {
                content[field.Key] = iv;
            }
            else
            {
                content[field.Key] = first;
            }

            return;
        }

        if (field.Type == "number")
        {
            if (double.TryParse(first.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dv) && double.IsFinite(dv))
            {
                content[field.Key] = dv;
            }
            else
            {
                content[field.Key] = first;
            }

            return;
        }

        content[field.Key] = FindChoice(field.Choices, first)?.Value ?? first;
    }

    internal static string Str(JsonNode? node)
    {
        if (node is null)
        {
            return string.Empty;
        }

        if (node is JsonValue v)
        {
            return v.GetValueKind() switch
            {
                JsonValueKind.String => v.GetValue<string>(),
                JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
                _ => v.ToJsonString(),
            };
        }

        return string.Empty;
    }
}
