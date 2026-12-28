using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Aiflow.Core.Lang;

namespace Aiflow.Core;

/// <summary>
/// A check of a JSON value against a JSON Schema, for a described part of its keywords: <c>type</c>, <c>properties</c>,
/// <c>required</c>, <c>additionalProperties</c>, <c>items</c>, <c>minItems</c>, <c>maxItems</c>, <c>enum</c>, <c>const</c>,
/// <c>minLength</c>, <c>maxLength</c>, <c>pattern</c>, <c>minimum</c>, <c>maximum</c>, <c>exclusiveMinimum</c>,
/// <c>exclusiveMaximum</c>, <c>anyOf</c>, <c>oneOf</c>, <c>allOf</c> and <c>$ref</c> to <c>#/$defs/…</c>. Notes are allowed and
/// not checked; any other keyword is a problem of the schema (<see cref="Problems"/>).
/// </summary>
public static class JsonSchemaCheck
{
    /// <summary>An answer names not more places.</summary>
    public const int MostPlaces = 10;

    private const string Defs = "#/$defs/";
    private const int MaxDepth = 200;

    // the comparisons of a value with a part of the schema in one check: a schema can ask for an endless number of them
    private const int MaxSteps = 200_000;

    private static readonly TimeSpan PatternTime = TimeSpan.FromSeconds(1);

    private static readonly string[] Types = ["object", "array", "string", "number", "integer", "boolean", "null"];

    private static readonly HashSet<string> Notes = new(StringComparer.Ordinal)
    {
        "$schema", "$id", "$comment", "title", "description", "default", "examples", "format", "deprecated", "readOnly", "writeOnly",
    };

    /// <summary>What is wrong with the schema itself, each with its place; empty: it can be used.</summary>
    public static IReadOnlyList<string> Problems(JsonNode? schema)
    {
        List<string> problems = [];
        Inspect(schema, "#", (schema as JsonObject)?["$defs"] as JsonObject, problems, 0);
        return problems;
    }

    /// <summary>Where <paramref name="value"/> does not fit the schema, up to <see cref="MostPlaces"/>; empty: it fits.</summary>
    public static IReadOnlyList<string> Check(JsonNode? schema, JsonNode? value)
    {
        var check = new Run((schema as JsonObject)?["$defs"] as JsonObject);
        try
        {
            List<string> places = [];
            check.Compare(schema, value, "$", places, 0);
            return [.. places.Distinct(StringComparer.Ordinal).Take(MostPlaces)];
        }
        catch (TooLargeException)
        {
            return [L("$: проверка по схеме слишком сложна для этого значения", "$: the check against the schema is too complex for this value")];
        }
    }

    private static void Inspect(JsonNode? node, string at, JsonObject? defs, List<string> problems, int depth)
    {
        if (IsBoolean(node))
        {
            return;
        }

        if (node is not JsonObject schema || depth > MaxDepth)
        {
            problems.Add($"{at}: " + (node is JsonObject ? L("слишком глубокая вложенность", "it is nested too deep") : L("схема — объект или true/false", "a schema is an object or true/false")));
            return;
        }

        void Wrong(string key, string ru, string en) => problems.Add($"{at}/{key}: {L(ru, en)}");

        foreach (var (key, value) in schema)
        {
            var fits = true;
            switch (key)
            {
                case "type":
                    var types = value is JsonArray list ? list.Select(JsonRead.AsString).ToList() : [JsonRead.AsString(value)];
                    fits = types.Count > 0 && types.All(Types.Contains);
                    break;
                case "properties" or "$defs":
                    fits = value is JsonObject;
                    foreach (var (name, child) in value as JsonObject ?? [])
                    {
                        Inspect(child, $"{at}/{key}/{name}", defs, problems, depth + 1);
                    }

                    break;
                case "required":
                    fits = value is JsonArray names && names.All(n => JsonRead.AsString(n) is not null);
                    break;
                case "additionalProperties" or "items":
                    Inspect(value, $"{at}/{key}", defs, problems, depth + 1);
                    break;
                case "anyOf" or "oneOf" or "allOf":
                    fits = value is JsonArray { Count: > 0 };
                    foreach (var (child, i) in (value as JsonArray ?? []).Select((c, i) => (c, i)))
                    {
                        Inspect(child, $"{at}/{key}/{i}", defs, problems, depth + 1);
                    }

                    break;
                case "enum":
                    fits = value is JsonArray { Count: > 0 };
                    break;
                case "const":
                    break;
                case "minItems" or "maxItems" or "minLength" or "maxLength":
                    fits = Number(value) is { } count && count >= 0 && count % 1 == 0;
                    break;
                case "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum":
                    fits = Number(value) is not null;
                    break;
                case "pattern":
                    fits = JsonRead.AsString(value) is { } pattern && IsPattern(pattern);
                    break;
                case "$ref":
                    if (Target(value, defs) is null)
                    {
                        Wrong(key, $"поддерживается только ссылка на существующее {Defs}…", $"only a reference to an existing {Defs}… is supported");
                    }

                    break;
                default:
                    if (!Notes.Contains(key))
                    {
                        Wrong(key, "это ключевое слово не поддерживается", "this keyword is not supported");
                    }

                    break;
            }

            if (!fits)
            {
                Wrong(key, "неверное значение", "the value is not valid");
            }
        }
    }

    private static bool IsPattern(string pattern)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.CultureInvariant, PatternTime);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    // the part of the schema that a `$ref` names, in a list of one: the part itself can be `null`
    private static JsonNode?[]? Target(JsonNode? reference, JsonObject? defs)
    {
        if (JsonRead.AsString(reference) is not { } text || !text.StartsWith(Defs, StringComparison.Ordinal))
        {
            return null;
        }

        var name = Uri.UnescapeDataString(text[Defs.Length..]).Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
        return defs is not null && defs.TryGetPropertyValue(name, out var target) ? [target] : null;
    }

    private static bool IsBoolean(JsonNode? node) => node?.GetValueKind() is JsonValueKind.True or JsonValueKind.False;

    // a number outside the range of `decimal` is compared by its nearest one
    private static decimal? Number(JsonNode? node)
    {
        if (node?.GetValueKind() != JsonValueKind.Number)
        {
            return null;
        }

        var text = node.ToJsonString();
        return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var exact) ? exact
            : text.StartsWith('-') ? decimal.MinValue : decimal.MaxValue;
    }

    private static string TypeOf(JsonNode? value) => value?.GetValueKind() switch
    {
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        _ => "null",
    };

    private static string Short(JsonNode? value)
    {
        var text = AiflowJson.Line(value);
        return text.Length > 80 ? text[..80] + "…" : text;
    }

    private sealed class TooLargeException : Exception;

    // one check; the schema is one without `Problems`: a part that is not valid is passed over
    private sealed class Run(JsonObject? defs)
    {
        private int _steps;

        public void Compare(JsonNode? node, JsonNode? value, string at, List<string> places, int depth)
        {
            if (++_steps > MaxSteps || depth > MaxDepth)
            {
                throw new TooLargeException();
            }

            void Wrong(string ru, string en) => places.Add($"{at}: {L(ru, en)}");

            if (IsBoolean(node))
            {
                if (node!.GetValueKind() == JsonValueKind.False)
                {
                    Wrong("здесь ничего не должно быть", "nothing is allowed here");
                }

                return;
            }

            if (node is not JsonObject schema)
            {
                return;
            }

            if (Target(schema["$ref"], defs) is [var target])
            {
                Compare(target, value, at, places, depth + 1);
            }

            if (schema["type"] is { } type)
            {
                List<string?> types = type is JsonArray list ? [.. list.Select(JsonRead.AsString)] : [JsonRead.AsString(type)];
                var is_ = TypeOf(value);
                if (!types.Contains(is_) && !(types.Contains("integer") && Number(value) is { } n && n % 1 == 0))
                {
                    var wanted = string.Join(" | ", types);
                    Wrong($"нужен {wanted}, а здесь {is_}", $"{wanted} is needed, and this is {is_}");
                    return; // the other rules of this place would only repeat it
                }
            }

            if (schema["enum"] is JsonArray values && !values.Any(v => JsonNode.DeepEquals(v, value)))
            {
                Wrong($"значения нет в списке {Short(values)}", $"the value is not one of {Short(values)}");
            }

            if (schema.TryGetPropertyValue("const", out var only) && !JsonNode.DeepEquals(only, value))
            {
                Wrong($"нужно значение {Short(only)}", $"the value has to be {Short(only)}");
            }

            switch (value)
            {
                case JsonObject obj:
                    Properties(schema, obj, at, places, depth);
                    break;
                case JsonArray array:
                    Items(schema, array, at, places, depth);
                    break;
                case not null when value.GetValueKind() == JsonValueKind.String:
                    Text(schema, JsonRead.Str(value), Wrong);
                    break;
                case not null when Number(value) is { } number:
                    Range(schema, number, Wrong);
                    break;
            }

            foreach (var part in schema["allOf"] as JsonArray ?? [])
            {
                Compare(part, value, at, places, depth + 1);
            }

            if (schema["anyOf"] is JsonArray any)
            {
                var (count, best) = Variants(any, value, at, depth);
                if (count == 0)
                {
                    Wrong($"не подходит ни один вариант anyOf; ближайший: {best}", $"no variant of anyOf fits; the nearest one: {best}");
                }
            }

            if (schema["oneOf"] is JsonArray one)
            {
                var (count, best) = Variants(one, value, at, depth);
                if (count == 0)
                {
                    Wrong($"не подходит ни один вариант oneOf; ближайший: {best}", $"no variant of oneOf fits; the nearest one: {best}");
                }
                else if (count > 1)
                {
                    Wrong($"подходит вариантов oneOf: {count}, а нужен ровно один", $"{count} variants of oneOf fit, exactly one is needed");
                }
            }
        }

        // how many variants fit, and the first problem of the one with the fewest
        private (int Count, string Best) Variants(JsonArray variants, JsonNode? value, string at, int depth)
        {
            var results = variants.Select(v =>
            {
                List<string> places = [];
                Compare(v, value, at, places, depth + 1);
                return places;
            }).ToList();
            return (results.Count(r => r.Count == 0), results.MinBy(r => r.Count)?.FirstOrDefault() ?? string.Empty);
        }

        private void Properties(JsonObject schema, JsonObject value, string at, List<string> places, int depth)
        {
            foreach (var name in (schema["required"] as JsonArray ?? []).Select(JsonRead.AsString).OfType<string>().Where(n => !value.ContainsKey(n)))
            {
                places.Add($"{Member(at, name)}: {L("обязательное поле отсутствует", "the required field is missing")}");
            }

            var known = schema["properties"] as JsonObject ?? [];
            var more = schema.TryGetPropertyValue("additionalProperties", out var rest);
            foreach (var (name, item) in value)
            {
                var place = Member(at, name);
                if (known.TryGetPropertyValue(name, out var own))
                {
                    Compare(own, item, place, places, depth + 1);
                }
                else if (more && rest?.GetValueKind() == JsonValueKind.False)
                {
                    places.Add($"{place}: {L("такого поля в схеме нет", "the schema has no such field")}");
                }
                else if (more)
                {
                    Compare(rest, item, place, places, depth + 1);
                }
            }
        }

        private void Items(JsonObject schema, JsonArray value, string at, List<string> places, int depth)
        {
            if (Number(schema["minItems"]) is { } least && value.Count < least)
            {
                places.Add($"{at}: {L($"элементов {value.Count}, а нужно не меньше {least}", $"{value.Count} items, at least {least} are needed")}");
            }

            if (Number(schema["maxItems"]) is { } most && value.Count > most)
            {
                places.Add($"{at}: {L($"элементов {value.Count}, а можно не больше {most}", $"{value.Count} items, at most {most} are allowed")}");
            }

            if (schema["items"] is { } items)
            {
                for (var i = 0; i < value.Count; i++)
                {
                    Compare(items, value[i], $"{at}[{i}]", places, depth + 1);
                }
            }
        }

        private static void Text(JsonObject schema, string value, Action<string, string> wrong)
        {
            var length = value.EnumerateRunes().Count();
            if (Number(schema["minLength"]) is { } least && length < least)
            {
                wrong($"знаков {length}, а нужно не меньше {least}", $"{length} characters, at least {least} are needed");
            }

            if (Number(schema["maxLength"]) is { } most && length > most)
            {
                wrong($"знаков {length}, а можно не больше {most}", $"{length} characters, at most {most} are allowed");
            }

            if (JsonRead.AsString(schema["pattern"]) is not { } pattern)
            {
                return;
            }

            try
            {
                if (!Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant, PatternTime))
                {
                    wrong($"текст не подходит под {pattern}", $"the text does not match {pattern}");
                }
            }
            catch (RegexMatchTimeoutException)
            {
                wrong($"сравнение с {pattern} заняло слишком много времени", $"the comparison with {pattern} took too long");
            }
        }

        private static void Range(JsonObject schema, decimal value, Action<string, string> wrong)
        {
            if (Number(schema["minimum"]) is { } least && value < least)
            {
                wrong($"число меньше {least}", $"the number is less than {least}");
            }

            if (Number(schema["maximum"]) is { } most && value > most)
            {
                wrong($"число больше {most}", $"the number is more than {most}");
            }

            if (Number(schema["exclusiveMinimum"]) is { } above && value <= above)
            {
                wrong($"число должно быть больше {above}", $"the number has to be more than {above}");
            }

            if (Number(schema["exclusiveMaximum"]) is { } below && value >= below)
            {
                wrong($"число должно быть меньше {below}", $"the number has to be less than {below}");
            }
        }

        private static string Member(string at, string name) =>
            name.Length > 0 && name.All(c => char.IsLetterOrDigit(c) || c == '_') ? $"{at}.{name}" : $"{at}[{AiflowJson.Line(name)}]";
    }
}
