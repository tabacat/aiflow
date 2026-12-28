using System.Text.Json.Nodes;

namespace Aiflow.Core.Tests;

public sealed class JsonSchemaCheckTests
{
    // the places that do not fit, without the words about them
    private static List<string> Places(string schema, string value)
    {
        var parsed = JsonNode.Parse(schema);
        Assert.Empty(JsonSchemaCheck.Problems(parsed));
        return [.. JsonSchemaCheck.Check(parsed, JsonNode.Parse(value)).Select(p => p[..p.IndexOf(": ", StringComparison.Ordinal)])];
    }

    [Theory]
    [InlineData("""{"type":"object"}""", "{}", "[]")]
    [InlineData("""{"type":"array"}""", "[]", "{}")]
    [InlineData("""{"type":"string"}""", "\"7\"", "7")]
    [InlineData("""{"type":"number"}""", "7.5", "\"7.5\"")]
    [InlineData("""{"type":"integer"}""", "7.0", "7.5")]
    [InlineData("""{"type":"boolean"}""", "false", "0")]
    [InlineData("""{"type":"null"}""", "null", "\"\"")]
    [InlineData("""{"type":["string","null"]}""", "null", "1")]
    [InlineData("""{"enum":["a",1,null]}""", "null", "\"b\"")]
    [InlineData("""{"const":{"a":[1]}}""", """{"a":[1]}""", """{"a":[2]}""")]
    [InlineData("""{"const":null}""", "null", "0")]
    [InlineData("""{"minLength":2}""", "\"ab\"", "\"a\"")]
    [InlineData("""{"maxLength":1}""", "\"😀\"", "\"ab\"")] // a character outside the first plane is one
    [InlineData("""{"pattern":"^a+$"}""", "\"aa\"", "\"ab\"")]
    [InlineData("""{"minimum":2}""", "2", "1.99")]
    [InlineData("""{"maximum":2}""", "2", "1e400")]
    [InlineData("""{"exclusiveMinimum":2}""", "2.1", "2")]
    [InlineData("""{"exclusiveMaximum":2}""", "1.9", "2")]
    [InlineData("""{"minItems":1}""", "[0]", "[]")]
    [InlineData("""{"maxItems":1}""", "[0]", "[0,1]")]
    [InlineData("""{"anyOf":[{"type":"string"},{"minimum":5}]}""", "5", "4")]
    [InlineData("""{"oneOf":[{"minimum":1},{"minimum":5}]}""", "4", "5")]
    [InlineData("""{"oneOf":[{"minimum":1},{"minimum":5}]}""", "1", "0")]
    [InlineData("""{"allOf":[{"minimum":1},{"maximum":5}]}""", "3", "6")]
    [InlineData("true", "{}", null)]
    [InlineData("false", null, "{}")]
    public void Each_keyword_takes_what_fits_and_names_what_does_not(string schema, string? good, string? bad)
    {
        if (good is not null)
        {
            Assert.Empty(Places(schema, good));
        }

        if (bad is not null)
        {
            Assert.Equal(["$"], Places(schema, bad));
        }
    }

    [Fact]
    public void The_places_are_named_by_their_path()
    {
        const string Schema = """
            {"type":"object","required":["title","steps"],"additionalProperties":false,"properties":{
              "title":{"type":"string"},
              "steps":{"type":"array","items":{"type":"object","required":["name"],"properties":{"name":{"type":"string"}},
                "additionalProperties":{"type":"integer"}}}}}
            """;

        Assert.Empty(Places(Schema, """{"title":"a","steps":[{"name":"b","size":3}]}"""));
        Assert.Equal(["$.title", "$.steps[0].name", "$.steps[1].name", "$.steps[1].size", "$[\"the rest\"]"],
            Places(Schema, """{"steps":[{},{"name":1,"size":"x"}],"the rest":1}"""));
    }

    [Fact]
    public void Not_more_than_ten_places_are_named()
    {
        Assert.Equal(Enumerable.Range(0, 10).Select(i => $"$[{i}]"), Places("""{"items":{"type":"string"}}""", "[1,2,3,4,5,6,7,8,9,10,11,12]"));
    }

    [Fact]
    public void A_reference_goes_to_the_defs_of_the_root_also_from_itself()
    {
        const string Schema = """
            {"$ref":"#/$defs/node","$defs":{"node":{"type":"object","required":["name"],
              "properties":{"name":{"$ref":"#/$defs/name"},"children":{"type":"array","items":{"$ref":"#/$defs/node"}}}},
              "name":{"type":"string","minLength":1}}}
            """;

        Assert.Empty(Places(Schema, """{"name":"a","children":[{"name":"b","children":[{"name":"c"}]}]}"""));
        Assert.Equal(["$.children[0].children[0].name"], Places(Schema, """{"name":"a","children":[{"name":"b","children":[{"name":""}]}]}"""));
    }

    [Theory]
    [InlineData("""{"$ref":"#/$defs/a","$defs":{"a":{"$ref":"#/$defs/a"}}}""")] // an endless circle
    [InlineData("""{"$ref":"#/$defs/a","$defs":{"a":{"anyOf":[{"$ref":"#/$defs/b"},{"$ref":"#/$defs/b"}]},"b":{"allOf":[{"$ref":"#/$defs/a"},{"$ref":"#/$defs/a"}]}}}""")]
    public void A_schema_without_an_end_is_an_answer_and_not_a_hang(string schema) => Assert.Equal(["$"], Places(schema, "1"));

    [Theory]
    [InlineData("""{"properties":{"a":{"items":{"uniqueItems":true}}}}""", "#/properties/a/items/uniqueItems")]
    [InlineData("""{"$defs":{"a":{"if":true}}}""", "#/$defs/a/if")]
    [InlineData("""{"type":"text"}""", "#/type")]
    [InlineData("""{"pattern":"("}""", "#/pattern")]
    [InlineData("""{"minLength":-1}""", "#/minLength")]
    [InlineData("""{"required":[1]}""", "#/required")]
    [InlineData("""{"enum":[]}""", "#/enum")]
    [InlineData("""{"anyOf":{}}""", "#/anyOf")]
    [InlineData("""{"oneOf":[{"not":{}}]}""", "#/oneOf/0/not")]
    [InlineData("""{"additionalProperties":1}""", "#/additionalProperties")]
    [InlineData("""{"$ref":"https://example.com/schema"}""", "#/$ref")]
    [InlineData("""{"$ref":"#/$defs/lost","$defs":{}}""", "#/$ref")]
    [InlineData("[]", "#")]
    public void A_schema_that_the_check_does_not_know_whole_is_a_problem(string schema, string place) =>
        Assert.StartsWith(place + ": ", Assert.Single(JsonSchemaCheck.Problems(JsonNode.Parse(schema))), StringComparison.Ordinal);

    [Fact]
    public void Notes_are_allowed_and_not_checked()
    {
        const string Schema = """{"$schema":"x","$id":"y","title":"T","description":"D","format":"email","default":1,"examples":[1],"$comment":"c"}""";

        Assert.Empty(Places(Schema, "\"not an email\""));
    }
}
