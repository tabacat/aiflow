using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core.CliTools;

namespace Aiflow.Core.Tests;

/// <summary>The access levels, the files of a run and the names of its tools.</summary>
[Collection(LanguageCollection.Name)]
public sealed class AgentRunTests : IDisposable
{
    private readonly TempProject _project = new();
    private readonly CliRegistry _savedRegistry = CliRegistry.Current;

    public AgentRunTests() => CliRegistry.Current = TestCliPlugins.DefaultRegistry();

    public void Dispose()
    {
        CliRegistry.Current = _savedRegistry;
        _project.Dispose();
    }

    private AgentRunFiles Files => AgentRunFiles.Of(_project.Store, "paint");

    private static AgentRun Run(string format = AgentRun.Json) => new()
    {
        Plugin = "acme",
        Agent = "analyst",
        Access = AgentAccess.Read,
        Tools = [new AgentRunTool("idea", "acme", "idea", "Finds an idea", new JsonObject { ["type"] = "object" }, 90), new AgentRunTool("list", "acme", "list", "All", null, 20)],
        Before = ["fresh"],
        After = ["complete"],
        Format = format,
        Cli = "claude",
        Model = "haiku",
        Effort = "low",
    };

    [Theory]
    [InlineData("claude", true, true)]
    [InlineData("opencode", true, true)]
    [InlineData("codex", false, true)]
    [InlineData("custom-mycli", false, false)]
    public void A_cli_runs_only_the_levels_it_keeps_and_the_refusal_names_it(string tool, bool read, bool write)
    {
        foreach (var (level, runs) in new[] { (AgentAccess.Read, read), (AgentAccess.Write, write) })
        {
            var refusal = AgentAccess.Refusal(tool, level);
            Assert.Equal(runs, refusal is null);
            Assert.Contains(runs ? string.Empty : CliRegistry.Current.Find(tool)?.Name ?? tool, refusal ?? string.Empty, StringComparison.Ordinal);
        }

        Assert.NotNull(AgentAccess.Refusal(tool, "admin"));
        Assert.NotNull(AgentAccess.Refusal(tool, null));
    }

    [Fact]
    public void An_unknown_cli_is_not_called_an_own_one()
    {
        var unknown = AgentAccess.Refusal("newcli", AgentAccess.Write)!;

        Assert.Contains("newcli", unknown, StringComparison.Ordinal);
        Assert.NotEqual(AgentAccess.Refusal("custom-newcli", AgentAccess.Write)!.Replace("custom-newcli", "newcli", StringComparison.Ordinal), unknown);
    }

    [Fact]
    public void A_run_is_written_once_and_read_back()
    {
        Files.Create(Run(), "Look for ideas.", new JsonObject { ["type"] = "object" });

        var read = Files.Run()!;
        Assert.Equal(Run().ToJson().ToJsonString(), read.ToJson().ToJsonString());
        Assert.Equal(90, read.ToolSeconds);
        Assert.Equal("Look for ideas.", File.ReadAllText(Files.InstructionsPath));
        Assert.Equal("""{"type":"object"}""", Files.Schema()!.ToJsonString());

        Assert.Throws<AiflowError>(() => Files.Create(Run(), "Other work.", null));
        Assert.Equal("Look for ideas.", File.ReadAllText(Files.InstructionsPath));

        File.Delete(Files.InstructionsPath);
        Assert.Null(Files.Run()); // an agent without its instructions would do something else
    }

    [Fact]
    public void Each_session_has_its_own_secret_and_no_file_has_it()
    {
        Files.Create(Run(), "Work.", null);
        Assert.False(Files.Knows(null));
        Assert.False(Files.Knows(string.Empty));

        var first = Files.NewSession();
        Files.Change(s => s["server_at"] = "t");
        Assert.True(Files.Knows(first));
        Assert.False(Files.Knows(first[..^1]));
        Assert.False(Files.Knows(AgentRun.HashOf(first)));

        var second = Files.NewSession();
        Assert.False(Files.Knows(first));
        Assert.True(Files.Knows(second));
        Assert.Null(Files.State()["server_at"]); // the servers of the new session have not started
        Assert.All(Directory.GetFiles(Files.Folder), f => Assert.DoesNotContain(second, File.ReadAllText(f), StringComparison.Ordinal));
    }

    [Fact]
    public void New_attempts_keep_the_session_and_put_the_old_state_aside()
    {
        Files.Create(Run(), "Work.", null);
        var secret = Files.NewSession();
        for (var i = 1; i <= 2; i++)
        {
            Files.Change(s =>
            {
                s["server_at"] = "t";
                ((JsonArray)s["failed"]!).Add(new JsonObject { ["reason"] = $"r{i}" });
                return true;
            });
            Files.StartOver();
        }

        var state = Files.State();
        Assert.Empty((JsonArray)state["failed"]!);
        Assert.Equal("t", JsonRead.Str(state["server_at"]));
        Assert.True(Files.Knows(secret));
        foreach (var i in new[] { 1, 2 })
        {
            Assert.Equal($"r{i}", JsonRead.Str(AiflowJson.Read(Path.Combine(Files.Folder, $"state-{i}.json"))!["failed"]![0]!["reason"]));
        }
    }

    [Fact]
    public void An_outcome_is_only_that_of_its_own_check()
    {
        Assert.Null(Files.Check(1));
        Files.WriteCheck(1, AgentCheckOutcome.After, new AgentCheckOutcome(AgentCheckOutcome.Refused, "too short"), "t");

        Assert.Equal(new AgentCheckOutcome(AgentCheckOutcome.Refused, "too short"), Files.Check(1));
        Assert.Null(Files.Check(2));
    }

    [Fact]
    public void A_run_with_a_schema_that_cannot_be_checked_is_not_created()
    {
        var schema = new JsonObject { ["type"] = "array", ["uniqueItems"] = true };

        Assert.Contains("#/uniqueItems", Assert.Throws<AiflowError>(() => Files.Create(Run(), "Work.", schema)).Message, StringComparison.Ordinal);
        Assert.Null(Files.Run());

        Files.Create(Run(AgentRun.Markdown), "Work.", schema); // another format has no schema
        Assert.Null(Files.Schema());
    }

    [Fact]
    public void Secrets_have_32_bytes_and_differ()
    {
        Assert.Equal(64, AgentRun.NewSecret().Length);
        Assert.NotEqual(AgentRun.NewSecret(), AgentRun.NewSecret());
    }

    [Theory]
    [InlineData("access", "\"admin\"")]
    [InlineData("result", """{"format":"xml"}""")]
    [InlineData("schema", "2")]
    public void A_file_with_a_wrong_part_is_no_run(string key, string value)
    {
        var json = Run().ToJson();
        json[key] = JsonNode.Parse(value);

        Assert.Null(AgentRun.Of(json));
    }

    [Fact]
    public void The_state_of_a_new_run_is_empty_and_changes_do_not_lose_each_other()
    {
        Files.Create(Run(), "Work.", null);
        Assert.Equal("""{"server_at":null,"failed":[],"accepted":null}""", Files.State().ToJsonString());

        Parallel.For(0, 20, i => Files.Change(state =>
        {
            ((JsonArray)state["failed"]!).Add(i);
            return i;
        }));

        Assert.Equal(20, ((JsonArray)Files.State()["failed"]!).Count);
    }

    [Theory]
    [InlineData(AgentRun.Json, "result.json")]
    [InlineData(AgentRun.Markdown, "result.md")]
    [InlineData(AgentRun.PlainText, "result.txt")]
    public void A_result_is_kept_as_it_is_and_a_later_one_replaces_it(string format, string name)
    {
        Files.Create(Run(format), "Work.", null);
        Files.WriteResult(format, Encoding.UTF8.GetBytes("old and longer"), "t1");

        var accepted = Files.WriteResult(format, Encoding.UTF8.GetBytes("a\r\nb"), "t2");

        Assert.Equal("a\r\nb", File.ReadAllText(Path.Combine(_project.Store.Runs, "paint", name)));
        Assert.Equal($$"""{"at":"t2","file":"{{name}}","bytes":4,"sha256":"{{AgentRun.HashOf("a\r\nb")}}"}""", accepted.ToJsonString());
    }

    [Fact]
    public void The_attempts_count_over_a_new_start_and_the_result_is_there_only_when_it_is_accepted()
    {
        Assert.Equal(0, Files.Attempts());
        Files.Create(Run(), "Work.", null);
        Assert.Equal(0, Files.Attempts());
        foreach (var count in new[] { 1, 2, 3 })
        {
            Files.Change(s =>
            {
                ((JsonArray)s["failed"]!).Add(new JsonObject { ["reason"] = "r" });
                return true;
            });
            Assert.Equal(count, Files.Attempts());
            Files.StartOver();
            Assert.Equal(count, Files.Attempts());
        }

        Files.Change(s => s["accepted"] = Files.WriteResult(AgentRun.Json, "{ }"u8.ToArray(), "t"));
        Assert.Equal((4, "{ }"), (Files.Attempts(), Files.Result(AgentRun.Json)));

        Files.Change(s => s["accepted"] = null); // a check refused it
        Assert.Null(Files.Result(AgentRun.Json));
    }

    [Fact]
    public void The_last_refusal_stays_over_new_starts_and_says_only_why()
    {
        Files.Create(Run(), "Work.", null);
        Assert.Null(Files.LastRefusal());

        // the tenth state is put aside after the ninth, whatever the order of the names is
        for (var i = 1; i <= 11; i++)
        {
            Files.Change(s =>
            {
                ((JsonArray)s["failed"]!).Add(new JsonObject { ["at"] = $"t{i}", ["kind"] = "check", ["reason"] = $"r{i}", ["secret"] = "x" });
                return true;
            });
            Assert.Equal($$"""{"at":"t{{i}}","kind":"check","reason":"r{{i}}"}""", Files.LastRefusal()!.ToJsonString());
            Files.StartOver();
            Assert.Equal($"r{i}", JsonRead.Str(Files.LastRefusal()!["reason"]));
        }
    }

    [Fact]
    public void The_model_sees_short_names_that_do_not_repeat()
    {
        var names = AgentRun.Names("acme", [
            ("acme", "idea"), ("other", "idea"), ("acme", "submit_result"),
            ("other", new string('a', 60)), ("other", new string('a', 61)), ("acme", "other__idea"), ("acme", "my.tool"),
        ]);

        Assert.Equal(["idea", "other__idea", "acme__submit_result"], names.Take(3));
        Assert.All(names, n => Assert.Matches("^[A-Za-z0-9_-]{1,47}$", n));
        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.Equal([47, 47], names.Skip(3).Take(2).Select(n => n.Length));
        Assert.StartsWith("other__aaaa", names[3], StringComparison.Ordinal);
        Assert.StartsWith("my_tool_", names[6], StringComparison.Ordinal);
    }

    [Fact]
    public void The_pipe_of_the_runs_is_not_that_of_the_service()
    {
        Assert.Equal($"aiflow-run-{ServiceInstance.Key(_project.Home)}", ServiceInstance.RunPipeName(_project.Home));
        Assert.NotEqual(ServiceInstance.PipeName(_project.Home), ServiceInstance.RunPipeName(_project.Home));
    }
}
