using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin.Agents.Tools;
using Aiflow.Service.Plugins;

namespace Aiflow.Service.Tests;

/// <summary>What the service does with a request of the MCP server of a run: the checks, their order and the result.</summary>
public sealed class AgentRunCallsTests : ServiceCase
{
    private const string Task = "paint";

    private string _secret = "none";

    private AgentRunFiles Files => AgentRunFiles.Of(Store, Task);

    private AgentRunCalls Calls(IReadOnlyList<string>? roots) => new(() => roots, new PluginToolCalls(() => new PluginsFile([], []), _ => [], _ => null), Clock);

    private void Run(string format = AgentRun.PlainText, string? schema = null, int attempts = 3)
    {
        Store.SaveTask(new JsonObject { ["id"] = Task, ["state"] = TaskStates.AgentWorking });
        Files.Create(new AgentRun
        {
            Plugin = "acme",
            Agent = "analyst",
            Access = AgentAccess.Read,
            Tools = [new AgentRunTool("idea", "acme", "idea", "Finds an idea", null, 20)],
            Format = format,
            Attempts = attempts,
        }, "Work.", schema is null ? null : JsonNode.Parse(schema));
        _secret = Files.NewSession();
    }

    private Task<ToolResult> AskAsync(string cmd = AgentRunCalls.Call, string? tool = "idea", JsonNode? arguments = null, string? secret = null,
        string task = Task, string? root = null) =>
        Calls([Root]).AnswerAsync(AgentRunCalls.Request(cmd, root ?? Root, task, secret ?? _secret, tool, arguments));

    private Task<ToolResult> SubmitAsync(JsonNode? result) => AskAsync(tool: AgentRun.Submit, arguments: new JsonObject { ["result"] = result });

    private static void Refused(string says, ToolResult answer)
    {
        Assert.True(answer.IsError, answer.Text);
        Assert.Contains(says, answer.Text, StringComparison.Ordinal);
    }

    private string Result(string name) => File.ReadAllText(Path.Combine(Store.Runs, Task, name));

    [Fact]
    public async Task Each_check_refuses_before_the_next_one()
    {
        // everything is wrong at first; each step repairs what was named
        Refused("проекта", await AskAsync(root: Path.Combine(Project.Tmp, "other"), task: "lost", secret: "x", tool: "lost"));
        Refused("проекта", await Calls(null).AnswerAsync(AgentRunCalls.Request(AgentRunCalls.Call, Root, Task, _secret)));
        Refused("проекта", await Calls([Root]).AnswerAsync([]));
        Refused("такой задачи нет", await AskAsync(task: "lost", secret: "x", tool: "lost"));
        Refused("такой задачи нет", await AskAsync(task: "../repo", secret: "x", tool: "lost"));

        Store.SaveTask(new JsonObject { ["id"] = Task, ["state"] = "merged" });
        Refused("нет запуска", await AskAsync(secret: "x", tool: "lost"));
        Run();
        Store.SaveTask(new JsonObject { ["id"] = Task, ["state"] = "merged" });
        Refused("не от сессии", await AskAsync(secret: "x", tool: "lost"));
        Refused("не от сессии", await AskAsync(secret: AgentRun.HashOf(_secret), tool: "lost"));
        Refused("закончена", await AskAsync(tool: "lost"));
        Refused("закончена", await AskAsync(tool: AgentRun.Submit, arguments: new JsonObject { ["result"] = "late" }));

        foreach (var state in new[] { "new", TaskStates.AgentChecking, "needs_human" })
        {
            Store.SaveTask(new JsonObject { ["id"] = Task, ["state"] = state });
            Refused("не работает", await AskAsync(tool: "lost"));
            Refused("не работает", await AskAsync(tool: AgentRun.Submit, arguments: new JsonObject { ["result"] = "late" }));
        }

        Store.SaveTask(new JsonObject { ["id"] = Task, ["state"] = TaskStates.AgentWorking });
        Refused("нет инструмента lost", await AskAsync(tool: "lost"));
        Refused("acme не установлен", await AskAsync()); // the last word is that of the plugins
        Assert.Empty((JsonArray)Files.State()["failed"]!);
        Assert.Null(Files.State()["server_at"]);
    }

    [Fact]
    public async Task The_start_of_the_server_is_in_the_state_and_needs_the_secret()
    {
        Run();
        Refused("не от сессии", await AskAsync(AgentRunCalls.Started, secret: "x"));
        Assert.Null(Files.State()["server_at"]);

        Assert.False((await AskAsync(AgentRunCalls.Started)).IsError);

        Assert.Equal(Time.Iso(Clock), JsonRead.Str(Files.State()["server_at"]));
    }

    [Theory]
    [InlineData("new")]
    [InlineData(TaskStates.AgentChecking)]
    [InlineData("needs_human")]
    public async Task The_server_says_once_that_it_started_so_every_open_state_takes_it(string state)
    {
        Run();
        Store.SaveTask(new JsonObject { ["id"] = Task, ["state"] = state });

        Assert.False((await AskAsync(AgentRunCalls.Started)).IsError);
        Assert.NotNull(Files.State()["server_at"]);
    }

    [Fact]
    public async Task A_session_that_was_replaced_can_no_longer_call()
    {
        Run();
        var old = _secret;
        _secret = Files.NewSession();

        Refused("не от сессии", await AskAsync(AgentRunCalls.Started, secret: old));
        Refused("не от сессии", await AskAsync(tool: AgentRun.Submit, arguments: new JsonObject { ["result"] = "x" }, secret: old));
        Assert.Null(Files.State()["accepted"]);
        Assert.False((await SubmitAsync("x")).IsError);
    }

    [Theory]
    [InlineData(AgentRun.Markdown, "result.md")]
    [InlineData(AgentRun.PlainText, "result.txt")]
    public async Task A_text_is_kept_as_it_is_and_the_last_one_counts(string format, string name)
    {
        Run(format);
        Assert.False((await SubmitAsync("first")).IsError);
        Assert.False((await SubmitAsync("# A\r\n\r\nb ")).IsError);

        Assert.Equal("# A\r\n\r\nb ", Result(name));
        var accepted = Files.State()["accepted"]!;
        Assert.Equal((name, 9L), (JsonRead.Str(accepted["file"]), JsonRead.Int(accepted["bytes"])));

        Refused("текст", await SubmitAsync(new JsonObject { ["a"] = 1 }));
        Refused("пустой", await SubmitAsync(" \n"));
        Assert.Equal("# A\r\n\r\nb ", Result(name)); // a refusal leaves the accepted one
        Assert.Equal(["format", "format"], ((JsonArray)Files.State()["failed"]!).Select(f => JsonRead.Str(f!["kind"])));
    }

    [Fact]
    public async Task A_json_result_fits_the_schema_or_the_agent_hears_where_not()
    {
        Run(AgentRun.Json, """{"type":"object","required":["items"],"properties":{"items":{"type":"array","items":{"$ref":"#/$defs/item"}}},"$defs":{"item":{"type":"string"}}}""");

        Refused("$.items[1]", await SubmitAsync(JsonNode.Parse("""{"items":["a",2]}""")));
        Assert.Contains("$.items[1]", JsonRead.Str(Files.State()["failed"]![0]!["reason"]), StringComparison.Ordinal);
        Assert.False((await SubmitAsync(JsonNode.Parse("""{"items":["я"]}"""))).IsError);
        Assert.Equal("{\n  \"items\": [\n    \"я\"\n  ]\n}\n", Result("result.json").ReplaceLineEndings("\n"));

        // the model gives the JSON as a text
        Assert.False((await SubmitAsync("""{"items":["b"]}""")).IsError);
        Assert.Contains("\"b\"", Result("result.json"), StringComparison.Ordinal);
        Refused("JSON", await SubmitAsync("""{"items":["b" """));
        Refused("попыток больше нет", await SubmitAsync("words"));
    }

    [Fact]
    public async Task A_text_that_the_schema_takes_is_not_read_as_json()
    {
        Run(AgentRun.Json, """{"type":["string","number"]}""");

        Assert.False((await SubmitAsync("7")).IsError);

        Assert.Equal("\"7\"", Result("result.json").Trim());
    }

    [Fact]
    public async Task A_result_has_at_most_a_megabyte()
    {
        Run();
        Refused("1 МБ", await SubmitAsync(new string('я', (AgentRunFiles.MaxResult / 2) + 1)));
        Assert.False((await SubmitAsync(new string('я', AgentRunFiles.MaxResult / 2))).IsError);
    }

    [Fact]
    public async Task After_the_last_attempt_nothing_is_accepted()
    {
        Run(attempts: 2);

        Refused("Осталось попыток: 1", await AskAsync(tool: AgentRun.Submit, arguments: new JsonObject()));
        Refused("попыток больше нет", await SubmitAsync(null));
        Refused("попыток больше нет", await SubmitAsync("good"));

        Assert.Equal(2, ((JsonArray)Files.State()["failed"]!).Count); // the refused call is not one more failure
        Assert.Null(Files.State()["accepted"]);
        Assert.False(File.Exists(Path.Combine(Store.Runs, Task, "result.txt")));
    }

    [Fact]
    public async Task A_damaged_schema_is_an_error_and_not_a_free_pass()
    {
        Run(AgentRun.Json, """{"type":"object"}""");
        await File.WriteAllTextAsync(Path.Combine(Files.Folder, "schema.json"), "{");

        Refused("схемы", await SubmitAsync(1));
        Assert.Empty((JsonArray)Files.State()["failed"]!);
    }

    [Fact]
    public async Task A_schema_with_an_unknown_keyword_takes_no_result_and_costs_no_attempt()
    {
        Run(AgentRun.Json, """{"type":"array"}""");
        await File.WriteAllTextAsync(Path.Combine(Files.Folder, "schema.json"), """{"type":"array","uniqueItems":true}""");

        Refused("#/uniqueItems", await SubmitAsync(new JsonArray(1, 1)));
        Assert.Empty((JsonArray)Files.State()["failed"]!);
        Assert.Null(Files.State()["accepted"]);
    }
}
