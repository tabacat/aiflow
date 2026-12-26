using System.Net;
using System.Text.Json;
using Aiflow.Server.Nodes;

namespace Aiflow.Server.Tests.Nodes;

public sealed class ProtocolTests
{
    private static List<string> ExampleFiles() =>
        [.. Directory.GetFiles(ProtocolSchemas.ExamplesDir, "*.json").Select(f => Path.GetFileName(f)).Order()];

    public static TheoryData<string> Examples() => [.. ExampleFiles()];

    private static string SchemaOf(string exampleFile) => exampleFile[..exampleFile.IndexOf(".example", StringComparison.Ordinal)];

    [Theory]
    [InlineData(null)]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("one")]
    public async Task Missing_or_unknown_protocol_version_gets_426(string? version)
    {
        using var host = new NodeTestHost();
        foreach (var path in new[] { "/pair", "/session", "/commands/poll" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, NodeProtocol.PathPrefix + path)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
            };
            if (version is not null)
            {
                request.Headers.Add(NodeProtocol.VersionHeader, version);
            }

            using var client = host.App.CreateClient();
            var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.UpgradeRequired, response.StatusCode);
            ProtocolSchemas.AssertValid("unsupported-protocol.426", body);
            Assert.Equal([2], JsonDocument.Parse(body).RootElement.GetProperty("supported").EnumerateArray().Select(x => x.GetInt32()));
        }
    }

    [Theory]
    [InlineData("POST", "/node/v1/challenge")]
    [InlineData("POST", "/node/v1/enroll")]
    [InlineData("POST", "/node/v1/token")]
    [InlineData("GET", "/node/v1/ping")]
    [InlineData("PUT", "/node/v1/state")]
    [InlineData("GET", "/node/v1/commands?wait=25")]
    [InlineData("POST", "/node/v1/commands/c1/result")]
    public async Task Every_path_of_the_first_protocol_asks_to_update_aiflow(string method, string path)
    {
        using var host = new NodeTestHost();
        using var client = host.App.CreateClient();
        foreach (var version in new[] { "1", "2" })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            request.Headers.Add(NodeProtocol.VersionHeader, version);

            var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.UpgradeRequired, response.StatusCode);
            ProtocolSchemas.AssertValid("unsupported-protocol.426", body);
            Assert.Contains("update aiflow", JsonDocument.Parse(body).RootElement.GetProperty("message").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Healthz_does_not_need_the_protocol_header()
    {
        using var host = new NodeTestHost();
        using var client = host.App.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
    }

    [Fact]
    public void Every_schema_has_an_example()
    {
        var withExamples = ExampleFiles().Select(SchemaOf).ToHashSet();
        foreach (var schema in Directory.GetFiles(ProtocolSchemas.Dir, "*.json").Select(f => Path.GetFileNameWithoutExtension(f)))
        {
            Assert.Contains(schema, withExamples);
        }
    }

    [Theory]
    [MemberData(nameof(Examples))]
    public void Every_example_validates_against_its_schema(string exampleFile)
    {
        ProtocolSchemas.AssertValid(SchemaOf(exampleFile), File.ReadAllText(Path.Combine(ProtocolSchemas.ExamplesDir, exampleFile)));
    }

    [Fact]
    public void Request_examples_pass_the_server_validation()
    {
        var pair = Read<NodeDtos.PairRequest>("pair.request.example.json");
        Assert.Null(pair.Validate());
        Assert.True(NodeKey.TryParsePublicKey(pair.PublicKey, out var key, out var nodeId));
        key.Dispose();

        var session = Read<NodeDtos.SessionRequest>("session.request.example.json");
        Assert.Null(session.Validate());
        Assert.Equal(session.NodeId, nodeId);
    }

    [Fact]
    public void Server_response_bodies_serialize_to_the_schemas()
    {
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var secret = NodeKey.NewSecret();

        using var ephemeral = NodeHandshake.NewEphemeral();
        using var node = new TestNode();
        var signature = NodeKey.Sign(node.Key, [1]);

        AssertSerializedValid("pair.response", new NodeDtos.PairResponse(node.Pem, node.NodeId, secret));
        AssertSerializedValid("pair-refusal", new NodeDtos.PairRefusal("revoked", "x", secret));
        AssertSerializedValid(
            "session.response", new NodeDtos.SessionResponse(secret, NodeHandshake.PublicOf(ephemeral), NodeProtocol.FormatTime(now), signature));
        AssertSerializedValid("session-refusal", new NodeDtos.SessionRefusal("unknown_node", "x", signature));
        AssertSerializedValid("error", new NodeProtocol.ErrorBody("rate_limited", "x"));
        AssertSerializedValid("unsupported-protocol.426", new NodeProtocol.UnsupportedBody("unsupported_protocol", "x", NodeProtocol.Supported));
    }

    [Fact]
    public void Validator_reports_violations()
    {
        var schema = ProtocolSchemas.Load("pair-refusal");
        var mac = NodeKey.NewSecret();
        Assert.Empty(ProtocolSchemas.Validate(schema, Parse($"{{\"error\":\"revoked\",\"message\":\"x\",\"mac\":\"{mac}\"}}")));
        Assert.NotEmpty(ProtocolSchemas.Validate(schema, Parse("{\"error\":\"revoked\",\"message\":\"x\",\"mac\":\"short\"}")));
        Assert.NotEmpty(ProtocolSchemas.Validate(schema, Parse("{\"error\":\"revoked\",\"message\":\"x\"}")));
        Assert.NotEmpty(ProtocolSchemas.Validate(schema, Parse($"{{\"error\":\"revoked\",\"message\":\"x\",\"mac\":\"{mac}\",\"x\":1}}")));
        Assert.NotEmpty(ProtocolSchemas.Validate(ProtocolSchemas.Load("error"), Parse("{\"error\":\"busy\",\"message\":\"x\"}")));
    }

    [Fact]
    public void Schema_files_are_exactly_the_protocol_ones()
    {
        Assert.Equal(
            [
                "accepted.response.json", "command-result.request.json", "commands-poll.request.json", "commands.response.json",
                "error.json", "live.node.json", "live.server.json", "pair-refusal.json", "pair.request.json", "pair.response.json",
                "session-refusal.json", "session.request.json", "session.response.json", "state.request.json",
                "unsupported-protocol.426.json",
            ],
            Directory.GetFiles(ProtocolSchemas.Dir, "*.json").Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Schemas_have_headers_closed_objects_and_only_the_allowed_keywords()
    {
        foreach (var file in Directory.GetFiles(ProtocolSchemas.Dir, "*.json"))
        {
            var name = Path.GetFileName(file);
            var schema = ProtocolSchemas.Load(Path.GetFileNameWithoutExtension(file));

            Assert.Equal("https://json-schema.org/draft/2020-12/schema", schema.GetProperty("$schema").GetString());
            Assert.False(string.IsNullOrEmpty(schema.GetProperty("title").GetString()), name);
            Assert.False(string.IsNullOrEmpty(schema.GetProperty("description").GetString()), name);
            Assert.Equal(JsonValueKind.False, schema.GetProperty("additionalProperties").ValueKind);
            Assert.Equal([], UnknownKeywords(schema, name));
        }
    }

    [Fact]
    public void Every_example_belongs_to_a_schema()
    {
        var stems = Directory.GetFiles(ProtocolSchemas.Dir, "*.json").Select(f => Path.GetFileNameWithoutExtension(f)).ToList();
        foreach (var example in ExampleFiles())
        {
            Assert.True(stems.Any(s => example.StartsWith(s + ".example", StringComparison.Ordinal)), example);
        }
    }

    [Fact]
    public void Schemas_refuse_the_bad_bodies()
    {
        var pair = ProtocolSchemas.Load("pair.request");
        var good = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(ProtocolSchemas.ExamplesDir, "pair.request.example.json")))!.AsObject();
        JsonElement With(string key, System.Text.Json.Nodes.JsonNode value)
        {
            var copy = good.DeepClone().AsObject();
            copy[key] = value;
            return Parse(copy.ToJsonString());
        }

        Assert.Empty(ProtocolSchemas.Validate(pair, Parse(good.ToJsonString())));
        Assert.NotEmpty(ProtocolSchemas.Validate(pair, With("surprise", 1)));
        Assert.NotEmpty(ProtocolSchemas.Validate(pair, With("name", new string('x', 65))));
        Assert.NotEmpty(ProtocolSchemas.Validate(pair, With("name", string.Empty)));
        Assert.NotEmpty(ProtocolSchemas.Validate(pair, With("nonce", "short")));
        Assert.NotEmpty(ProtocolSchemas.Validate(ProtocolSchemas.Load("error"), Parse("""{"error": "made_up", "message": "x"}""")));
        var session = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(ProtocolSchemas.ExamplesDir, "session.response.example.json")))!.AsObject();
        session["expires_at"] = "2026-12-07T10:00:00+03:00";
        Assert.NotEmpty(ProtocolSchemas.Validate(ProtocolSchemas.Load("session.response"), Parse(session.ToJsonString())));
        var unsupported = ProtocolSchemas.Load("unsupported-protocol.426");
        Assert.NotEmpty(ProtocolSchemas.Validate(unsupported, Parse("""{"error": "unsupported_protocol", "supported": [1]}""")));
        Assert.NotEmpty(ProtocolSchemas.Validate(unsupported, Parse("""{"error": "unsupported_protocol", "supported": []}""")));
    }

    private static readonly HashSet<string> Allowed =
    [
        "type", "properties", "required", "additionalProperties", "const", "enum", "pattern", "minLength", "maxLength", "format",
        "items", "minItems", "contains", "title", "description", "$schema", "$id",
    ];

    private static List<string> UnknownKeywords(JsonElement schema, string where)
    {
        var bad = new List<string>();
        foreach (var keyword in schema.EnumerateObject())
        {
            if (!Allowed.Contains(keyword.Name))
            {
                bad.Add($"{where}: {keyword.Name}");
            }

            if (keyword.Name == "properties")
            {
                foreach (var property in keyword.Value.EnumerateObject())
                {
                    bad.AddRange(UnknownKeywords(property.Value, $"{where}.{property.Name}"));
                }
            }
            else if (keyword.Name is "items" or "contains")
            {
                bad.AddRange(UnknownKeywords(keyword.Value, $"{where}.{keyword.Name}"));
            }
        }

        return bad;
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    private static T Read<T>(string example) =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(Path.Combine(ProtocolSchemas.ExamplesDir, example)), NodeProtocol.Json)!;

    private static void AssertSerializedValid<T>(string schema, T value) =>
        ProtocolSchemas.AssertValid(schema, JsonSerializer.Serialize(value, NodeProtocol.Json));
}
