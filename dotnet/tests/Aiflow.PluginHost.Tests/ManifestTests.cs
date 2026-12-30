using Aiflow.Core;

namespace Aiflow.PluginHost.Tests;

public sealed class ManifestTests
{
    private const string Good = """{"id":"acme-board","version":"1.2.0","api":"1.0","entry":"Acme.dll","rights":["secrets","secrets"]}""";

    [Fact]
    public void Reads_a_manifest_and_fills_what_is_optional()
    {
        var manifest = PluginManifest.Parse(Good);

        Assert.Equal(("acme-board", new PluginText("acme-board"), new PluginText(string.Empty), "1.2.0", new PluginApi(1, 0), "Acme.dll"),
            (manifest.Id, manifest.Name, manifest.Description, manifest.Version, manifest.Api, manifest.Entry));
        Assert.Equal(["secrets"], manifest.Rights);
    }

    [Theory]
    [InlineData("\"acme-board\"", "\"../up\"", "id")]
    [InlineData("\"acme-board\"", "\"Acme\"", "id")]
    [InlineData("\"acme-board\"", "\"com1\"", "id")]
    [InlineData("\"1.2.0\"", "\"1.2/3\"", "version")]
    [InlineData("\"1.2.0\"", "\"1.2.0-..\"", "version")]
    [InlineData("\"1.0\"", "1", "api")]
    [InlineData("\"Acme.dll\"", "\"lib/Acme.dll\"", "entry")]
    [InlineData("\"Acme.dll\"", "\"Acme.exe\"", "entry")]
    [InlineData("[\"secrets\",\"secrets\"]", "\"secrets\"", "rights")]
    public void A_broken_field_is_named(string from, string to, string field)
    {
        var error = Assert.Throws<AiflowError>(() => PluginManifest.Parse(Good.Replace(from, to, StringComparison.Ordinal)));

        Assert.StartsWith($"plugin.json: {field} ", error.Message, StringComparison.Ordinal);
    }

    private const string GoodTool = """{"name":"find_idea","description":"Finds","access":"read"}""";

    private static PluginManifest WithTools(string tools, string rights = "\"agents.tools\"") => PluginManifest.Parse(
        $$"""{"id":"acme","version":"1.0","api":"1.2","entry":"Acme.dll","rights":[{{rights}}],"tools":{{tools}}}""");

    [Fact]
    public void Reads_the_tools_and_fills_what_is_optional()
    {
        var tools = WithTools($$"""
            [{{GoodTool}}, {"name":"publish","description":"Publishes","access":"write","shared":true,"timeout":300,
              "input":{"type":"object"},"script":["node","{package}/publish.js"],"script_windows":["{package}\\publish.exe"]}]
            """).Tools;

        Assert.Equal((false, false, 60, null, null, null), (tools[0].Write, tools[0].Shared, tools[0].Timeout, tools[0].Input, tools[0].Script, tools[0].ScriptWindows));
        Assert.Equal(("publish", true, true, 300, "object"), (tools[1].Name, tools[1].Write, tools[1].Shared, tools[1].Timeout, (string?)tools[1].Input!["type"]));
        Assert.Equal(["node", "{package}/publish.js"], tools[1].Script!);
        Assert.Equal(["{package}\\publish.exe"], tools[1].ScriptWindows!);
        Assert.Empty(PluginManifest.Parse(Good).Tools);
        Assert.Empty(WithTools("[]").Tools);
    }

    [Theory]
    [InlineData("\"find_idea\"", "\"Find\"", "name")]
    [InlineData("\"find_idea\"", "\"a23456789012345678901234567890123\"", "name")]
    [InlineData("\"Finds\"", "\" \"", "description")]
    [InlineData("\"read\"", "\"all\"", "access")]
    [InlineData("\"read\"", "\"read\",\"input\":{\"type\":\"string\"}", "input")]
    [InlineData("\"read\"", "\"read\",\"input\":[]", "input")]
    [InlineData("\"read\"", "\"read\",\"shared\":\"yes\"", "shared")]
    [InlineData("\"read\"", "\"read\",\"timeout\":0", "timeout")]
    [InlineData("\"read\"", "\"read\",\"timeout\":301", "timeout")]
    [InlineData("\"read\"", "\"read\",\"timeout\":1.5", "timeout")]
    [InlineData("\"read\"", "\"read\",\"timeout\":\"60\"", "timeout")]
    [InlineData("\"read\"", "\"read\",\"script\":\"run.sh\"", "script")]
    [InlineData("\"read\"", "\"read\",\"script\":[]", "script")]
    [InlineData("\"read\"", "\"read\",\"script\":[\"tools/run.sh\"]", "script")]
    [InlineData("\"read\"", "\"read\",\"script_windows\":[1]", "script_windows")]
    public void A_broken_field_of_a_tool_is_named(string from, string to, string field)
    {
        var error = Assert.Throws<AiflowError>(() => WithTools($"[{GoodTool.Replace(from, to, StringComparison.Ordinal)}]"));

        Assert.Matches($@"^plugin\.json: tools: (find_idea: )?{field} ", error.Message);
    }

    [Fact]
    public void The_limits_of_the_tools()
    {
        static string Tool(int number, string description = "Finds", string schema = "") =>
            $$"""{"name":"t{{number}}","description":"{{description}}","access":"read","input":{"type":"object","title":"{{schema}}"} }""";
        static string Many(int count) => $"[{string.Join(',', Enumerable.Range(0, count).Select(i => Tool(i)))}]";

        Assert.Equal(50, WithTools(Many(50)).Tools.Count);
        Assert.Throws<AiflowError>(() => WithTools(Many(51)));
        Assert.Equal(1000, WithTools($"[{Tool(1, new string('я', 1000))}]").Tools[0].Description.Length);
        Assert.Throws<AiflowError>(() => WithTools($"[{Tool(1, new string('я', 1001))}]"));
        WithTools($"[{Tool(1, schema: new string('x', 32_000))}]");
        Assert.Throws<AiflowError>(() => WithTools($"[{Tool(1, schema: new string('x', 33_000))}]"));
        Assert.Contains("find_idea", Assert.Throws<AiflowError>(() => WithTools($"[{GoodTool},{GoodTool}]")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Tools_without_the_right_are_refused_with_its_name() =>
        Assert.Matches("[«\"]agents.tools[»\"]", Assert.Throws<AiflowError>(() => WithTools($"[{GoodTool}]", "\"secrets\"")).Message);

    private const string GoodAgent = """
        {"name":"reader","description":"Reads","instructions":"reader.md","access":"read","result":{"format":"json"},"runs_on":[{"cli":"claude"}]}
        """;

    private const string GoodCheck = """{"name":"polite","description":"Polite"}""";

    private static PluginManifest WithAgents(string agents, string checks = $"[{GoodCheck}]", string rights = "\"agents\",\"agents.tools\"") => PluginManifest.Parse(
        $$"""
        {"id":"acme","version":"1.0","api":"1.4","entry":"Acme.dll","rights":[{{rights}}],"agents":{{agents}},"checks":{{checks}},
         "tools":[{"name":"find","description":"Finds","access":"read"},{"name":"publish","description":"Publishes","access":"write"}]}
        """);

    [Fact]
    public void Reads_the_agents_and_the_checks_and_fills_what_is_optional()
    {
        var manifest = WithAgents($$"""
            [{{GoodAgent}}, {"name":"writer","title":{"en":"Writer","ru":"Писатель"},"description":"Writes","instructions":"agents/writer.md","access":"write",
              "tools":["publish","other-plugin/find"],"checks":{"before":["fresh"],"after":["polite","fresh"]},"result":{"format":"json","schema":"a.json"},
              "runs_on":[{"cli":"claude","model":"opus","effort":"HIGH"},{"cli":"newer-cli","effort":"huge"}],"attempts":5,"timeout_minutes":240}]
            """, $$"""[{{GoodCheck}},{"name":"fresh","description":"Fresh","timeout":600,"script":["sh"],"script_windows":["cmd"]}]""");

        var plain = manifest.Agents[0];
        Assert.Equal((new PluginText("reader"), "read", "json", null, 3, 45), (plain.Title, plain.Access, plain.Format, plain.Schema, plain.Attempts, plain.TimeoutMinutes));
        Assert.Empty(plain.Tools.Concat(plain.Before).Concat(plain.After).Concat(plain.ForeignTools));
        Assert.Equal([new PluginAgentCli("claude", "", "")], plain.RunsOn);

        var full = manifest.Agents[1];
        Assert.Equal(("agents/writer.md", "write", "a.json", 5, 240), (full.Instructions, full.Access, full.Schema, full.Attempts, full.TimeoutMinutes));
        Assert.Equal(["publish", "other-plugin/find"], full.Tools);
        Assert.Equal(["other-plugin/find"], full.ForeignTools);
        Assert.Equal("fresh; polite, fresh", $"{string.Join(", ", full.Before)}; {string.Join(", ", full.After)}");
        Assert.Equal([("claude", "high"), ("newer-cli", "huge")], full.RunsOn.Select(r => (r.Cli, r.Effort))); // a CLI of a newer aiflow is no error

        Assert.Equal([(60, null), (600, "sh")], manifest.Checks.Select(c => (c.Timeout, c.Script?[0])));
        Assert.Empty(PluginManifest.Parse(Good).Agents);
        Assert.Empty(PluginManifest.Parse(Good).Checks);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(",\"shared\":false", false)]
    [InlineData(",\"shared\":true", true)]
    public void An_agent_is_open_to_other_plugins_only_when_it_says_so(string field, bool shared) =>
        Assert.Equal(shared, Assert.Single(WithAgents($"[{GoodAgent.Replace("\"read\"", "\"read\"" + field, StringComparison.Ordinal)}]").Agents).Shared);

    [Theory]
    [InlineData("\"reader\"", "\"Reader\"", "name")]
    [InlineData("\"Reads\"", "\" \"", "description")]
    [InlineData("\"reader.md\"", "\"reader.txt\"", "instructions")]
    [InlineData("\"reader.md\"", "null", "instructions")]
    [InlineData("\"read\"", "\"admin\"", "access")]
    [InlineData("\"read\"", "null", "access")]
    [InlineData("{\"format\":\"json\"}", "null", "result")]
    [InlineData("\"json\"", "\"xml\"", "result")]
    [InlineData("\"json\"", "\"text\",\"schema\":\"a.json\"", "result.schema")]
    [InlineData("\"json\"", "\"json\",\"schema\":{}", "result.schema")]
    [InlineData("\"read\"", "\"read\",\"tools\":\"find\"", "tools")]
    [InlineData("\"read\"", "\"read\",\"tools\":[\"lost\"]", "tools")]
    [InlineData("\"read\"", "\"read\",\"tools\":[\"find\",\"find\"]", "tools")]
    [InlineData("\"read\"", "\"read\",\"tools\":[\"publish\"]", "tools")]
    [InlineData("\"read\"", "\"read\",\"tools\":[\"acme/find\"]", "tools")]
    [InlineData("\"read\"", "\"read\",\"tools\":[\"../up/find\"]", "tools")]
    [InlineData("\"read\"", "\"read\",\"checks\":[\"polite\"]", "checks")]
    [InlineData("\"read\"", "\"read\",\"checks\":{\"before\":[\"lost\"]}", "checks.before")]
    [InlineData("\"read\"", "\"read\",\"checks\":{\"after\":[\"lost\"]}", "checks.after")]
    [InlineData("[{\"cli\":\"claude\"}]", "[]", "runs_on")]
    [InlineData("[{\"cli\":\"claude\"}]", "[\"claude\"]", "runs_on")]
    [InlineData("{\"cli\":\"claude\"}", "{\"model\":\"opus\"}", "runs_on")]
    [InlineData("\"claude\"", "\"claude\",\"effort\":\"huge\"", "runs_on")]
    [InlineData("\"claude\"", "\"claude\",\"model\":\"--danger\"", "runs_on: model")]
    [InlineData("\"read\"", "\"read\",\"attempts\":0", "attempts")]
    [InlineData("\"read\"", "\"read\",\"attempts\":6", "attempts")]
    [InlineData("\"read\"", "\"read\",\"timeout_minutes\":241", "timeout_minutes")]
    [InlineData("\"read\"", "\"read\",\"shared\":\"yes\"", "shared")]
    public void A_broken_field_of_an_agent_is_named(string from, string to, string field)
    {
        var saved = Aiflow.Core.CliTools.CliRegistry.Current;
        Aiflow.Core.CliTools.CliRegistry.Current = Aiflow.Testing.TestCliPlugins.DefaultRegistry();
        try
        {
            Assert.Contains(from, GoodAgent, StringComparison.Ordinal);
            var error = Assert.Throws<AiflowError>(() => WithAgents($"[{GoodAgent.Replace(from, to, StringComparison.Ordinal)}]"));

            Assert.Matches($@"^plugin\.json: agents: (reader: )?{System.Text.RegularExpressions.Regex.Escape(field)} ", error.Message);
        }
        finally
        {
            Aiflow.Core.CliTools.CliRegistry.Current = saved;
        }
    }

    [Theory]
    [InlineData("\"polite\"", "\"Polite!\"", "name")]
    [InlineData("\"Polite\"", "\"\"", "description")]
    [InlineData("\"Polite\"", "\"Polite\",\"timeout\":601", "timeout")]
    [InlineData("\"Polite\"", "\"Polite\",\"script\":[\"checks/run.sh\"]", "script")]
    public void A_broken_field_of_a_check_is_named(string from, string to, string field)
    {
        var error = Assert.Throws<AiflowError>(() => WithAgents("[]", $"[{GoodCheck.Replace(from, to, StringComparison.Ordinal)}]"));

        Assert.Matches($@"^plugin\.json: checks: (polite: )?{field} ", error.Message);
    }

    [Fact]
    public void The_limits_of_the_agents_and_the_checks()
    {
        static string Agents(int count) => $"[{string.Join(',', Enumerable.Range(0, count).Select(i => GoodAgent.Replace("\"reader\"", $"\"a{i}\"", StringComparison.Ordinal)))}]";
        static string Checks(int count) => $"[{string.Join(',', Enumerable.Range(0, count).Select(i => GoodCheck.Replace("\"polite\"", $"\"c{i}\"", StringComparison.Ordinal)))}]";
        static string RunsOn(int count) =>
            $"[{GoodAgent.Replace("{\"cli\":\"claude\"}", string.Join(',', Enumerable.Repeat("{\"cli\":\"claude\"}", count)), StringComparison.Ordinal)}]";
        static string Foreign(int count) =>
            $"[{GoodAgent.Replace("\"read\"", $"\"read\",\"tools\":[{string.Join(',', Enumerable.Range(0, count).Select(i => $"\"other/t{i}\""))}]", StringComparison.Ordinal)}]";

        Assert.Equal(20, WithAgents(Agents(20)).Agents.Count);
        Assert.Throws<AiflowError>(() => WithAgents(Agents(21)));
        Assert.Equal(50, WithAgents("[]", Checks(50)).Checks.Count);
        Assert.Throws<AiflowError>(() => WithAgents("[]", Checks(51)));
        Assert.Equal(10, WithAgents(RunsOn(10)).Agents[0].RunsOn.Count);
        Assert.Throws<AiflowError>(() => WithAgents(RunsOn(11)));
        Assert.Equal(50, WithAgents(Foreign(50)).Agents[0].Tools.Count);
        Assert.Throws<AiflowError>(() => WithAgents(Foreign(51)));
        Assert.Contains("reader", Assert.Throws<AiflowError>(() => WithAgents($"[{GoodAgent},{GoodAgent}]")).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData($"[{GoodAgent}]", "[]")]
    [InlineData("[]", $"[{GoodCheck}]")]
    public void Agents_and_checks_without_the_right_are_refused_with_its_name(string agents, string checks) =>
        Assert.Matches("[«\"]agents[»\"]", Assert.Throws<AiflowError>(() => WithAgents(agents, checks, "\"agents.tools\"")).Message);

    [Theory]
    [InlineData("1.0", null)]
    [InlineData("1.2", null)]
    [InlineData("1.3", "aiflow")]
    [InlineData("2.0", "aiflow")]
    [InlineData("0.9", "plugin")]
    public void The_api_version_says_which_side_to_update(string api, string? update)
    {
        Assert.True(PluginApi.TryParse(api, out var version));

        var problem = version.Problem(new PluginApi(1, 2));

        if (update is null)
        {
            Assert.Null(problem);
            return;
        }

        var updateAiflow = problem!.Contains("Обновите aiflow", StringComparison.Ordinal) || problem.Contains("Update aiflow", StringComparison.Ordinal);
        Assert.Equal(update == "aiflow", updateAiflow);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("1.0.0")]
    [InlineData("1.x")]
    [InlineData("-1.0")]
    [InlineData(null)]
    public void Not_an_api_version(string? text) => Assert.False(PluginApi.TryParse(text, out _));

    [Fact]
    public void The_contracts_have_the_version_of_the_api_and_not_of_the_app()
    {
        foreach (var contract in InspectorTests.Contracts.Select(row => (Type)row[1]).Append(typeof(Plugin.IAppPlugin)))
        {
            Assert.Equal(new Version(PluginApi.Current.Major, 0, 0, 0), contract.Assembly.GetName().Version);
        }
    }
}
