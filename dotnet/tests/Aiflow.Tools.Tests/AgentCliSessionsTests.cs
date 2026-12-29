using System.Text.Json.Nodes;
using Aiflow.Core.CliTools;
using Aiflow.Tools.Sessions;

namespace Aiflow.Tools.Tests;

/// <summary>Legacy archival log readers and generic holder/ACP event tests.</summary>
[Collection(ProcessStateCollection.Name)]
public sealed class AgentCliSessionsTests : IDisposable
{
    private readonly TempEnv _env = new();
    private readonly string _root;

    public AgentCliSessionsTests()
    {
        _root = Path.Combine(_env.Dir, "repo");
        Directory.CreateDirectory(_root);
    }

    public void Dispose() => _env.Dispose();

    [Fact]
    public void The_log_of_an_older_antigravity_session_joins_the_chunks_and_counts_the_thinking_as_output()
    {
        var sid = OlderAgySession();

        Assert.Equal("готово, всё сделано", HostedSessions.LastWords(sid));
        var (messages, _) = Transcripts.Messages(sid);

        Assert.Equal([("user", "do it"), ("tool", "Bash: git status"), ("assistant", "готово, всё сделано")],
            messages.Select(m => (JsonRead.Str(m["who"]), JsonRead.Str(m["text"]))));
        var row = (JsonObject)HostedSessions.Totals(sid)!.Models["gemini-3-pro"]!;
        Assert.Equal((1000L, 200L, 300L), (JsonRead.Int(row["input"]), JsonRead.Int(row["cache_read"]), JsonRead.Int(row["output"])));
    }

    private string OlderAgySession()
    {
        const string sid = "antigravity-0badc0de";
        HostedSessions.Write(new JsonObject
        {
            ["sid"] = sid,
            ["tool"] = "antigravity",
            ["cwd"] = _root,
            ["model"] = "gemini-3-pro",
            ["status"] = HostedSessions.Idle,
            ["thread_id"] = "conv-1",
        });
        JsonObject Step(int step, JsonObject extra)
        {
            extra["conversation_id"] = "conv-1";
            extra["step_index"] = step;
            return new JsonObject { ["event"] = "step_update", ["step_update"] = extra };
        }

        File.WriteAllLines(HostedSessions.EventLog(sid), new[]
        {
            new JsonObject { ["aiflow"] = "turn", ["model"] = "gemini-3-pro", ["prompt_at"] = "2026-01-01T00:00:00Z", ["prompt"] = "do it" },
            new JsonObject { ["event"] = "init", ["conversation_id"] = "conv-1", ["init"] = new JsonObject { ["cwd"] = _root } },
            Step(0, new JsonObject
            {
                ["tool_info"] = new JsonObject { ["name"] = "run_command", ["parameters"] = new JsonObject { ["CommandLine"] = "git status" } },
                ["state"] = "DONE",
            }),
            Step(1, new JsonObject { ["text_delta"] = "готово, " }),
            Step(1, new JsonObject { ["text_delta"] = "всё сделано" }),
            new JsonObject
            {
                ["event"] = "result",
                ["result"] = new JsonObject
                {
                    ["conversation_id"] = "conv-1",
                    ["status"] = "SUCCESS",
                    ["usage"] = new JsonObject
                    {
                        ["input_tokens"] = 1200,
                        ["cache_read_tokens"] = 200,
                        ["output_tokens"] = 250,
                        ["thinking_tokens"] = 50,
                    },
                },
            },
        }.Select(AiflowJson.Line));
        return sid;
    }

    [Fact]
    public void The_log_of_an_older_qwen_session_stays_readable()
    {
        const string sid = "qwen-0badc0de";
        HostedSessions.Write(new JsonObject
        {
            ["sid"] = sid,
            ["tool"] = "qwen",
            ["cwd"] = _root,
            ["model"] = "qwen3-coder-plus",
            ["status"] = HostedSessions.Idle,
            ["thread_id"] = "chat-1",
        });
        File.WriteAllLines(HostedSessions.EventLog(sid), new[]
        {
            new JsonObject { ["aiflow"] = "turn", ["model"] = "qwen3-coder-plus", ["prompt_at"] = "2026-01-01T00:00:00Z", ["prompt"] = "do it" },
            new JsonObject { ["type"] = "system", ["subtype"] = "init", ["session_id"] = "chat-1" },
            new JsonObject
            {
                ["type"] = "assistant",
                ["session_id"] = "chat-1",
                ["message"] = new JsonObject
                {
                    ["content"] = new JsonArray(
                        new JsonObject
                        {
                            ["type"] = "tool_use",
                            ["name"] = "run_shell_command",
                            ["input"] = new JsonObject { ["command"] = "git status" },
                        },
                        new JsonObject { ["type"] = "text", ["text"] = "old answer" }),
                },
            },
            new JsonObject
            {
                ["type"] = "result",
                ["subtype"] = "success",
                ["is_error"] = false,
                ["session_id"] = "chat-1",
                ["usage"] = new JsonObject { ["input_tokens"] = 1200, ["cache_read_input_tokens"] = 200, ["output_tokens"] = 300 },
            },
        }.Select(AiflowJson.Line));
        var row = (JsonObject)HostedSessions.Totals(sid)!.Models["qwen3-coder-plus"]!;
        Assert.Equal((1000L, 200L, 300L), (JsonRead.Int(row["input"]), JsonRead.Int(row["cache_read"]), JsonRead.Int(row["output"])));
        Assert.Equal("old answer", HostedSessions.LastWords(sid));
    }

    [Fact]
    public void The_tools_of_an_acp_agent_show_as_commands_and_changed_files()
    {
        JsonObject Tool(string name, JsonObject input) => new()
        {
            ["v"] = 1,
            ["kind"] = "tool",
            ["id"] = name,
            ["name"] = name,
            ["title"] = "the title",
            ["status"] = "done",
            ["input"] = input,
        };

        var lines = new HolderEvents().Lines(
        [
            Tool("execute", new JsonObject { ["command"] = "git status" }),
            Tool("execute", []),
            Tool("edit", new JsonObject { ["path"] = "src/A.cs" }),
            new JsonObject { ["v"] = 1, ["kind"] = "plan", ["id"] = "plan", ["entries"] = new JsonArray() },
        ]).Select(l => l.Show).ToList();

        Assert.Equal(["$ git status", "$ the title", "✎ src/A.cs"], lines);
    }

    [Fact]
    public void The_readers_handle_a_message_split_around_a_tool_call_and_a_failed_result()
    {
        var reader = HostedEvents.For("antigravity");
        JsonObject Step(int step, JsonObject extra)
        {
            extra["step_index"] = step;
            return new JsonObject { ["event"] = "step_update", ["step_update"] = extra };
        }

        JsonObject Canceled() => new()
        {
            ["event"] = "result",
            ["result"] = new JsonObject { ["conversation_id"] = "conv-1", ["status"] = "CANCELED" },
        };

        var lines = reader.Lines(
        [
            Step(0, new JsonObject { ["text_delta"] = "смотрю " }),
            Step(0, new JsonObject { ["text_delta"] = "файлы" }),
            Step(1, new JsonObject
            {
                ["tool_info"] = new JsonObject { ["name"] = "edit_file", ["parameters"] = new JsonObject { ["Path"] = "src/A.cs" } },
                ["state"] = "DONE",
            }),
            Step(1, new JsonObject { ["tool_info"] = new JsonObject { ["name"] = "run_command" }, ["state"] = "ACTIVE" }),
            Step(2, new JsonObject { ["text_delta"] = "правлю" }),
            Canceled(),
        ]).ToList();

        Assert.Equal([("assistant", "смотрю файлы"), ("tool", "✎ src/A.cs"), ("assistant", "правлю"), ("error", "! turn canceled")],
            lines.Select(l => (l.Who, l.Show)));
        var end = reader.Signal(Canceled());
        Assert.Equal(("conv-1", "turn canceled"), (end.Thread, end.Failure));
        var init = new JsonObject { ["event"] = "init", ["conversation_id"] = "conv-2", ["init"] = new JsonObject() };
        Assert.Equal(new TurnSignal("conv-2"), reader.Signal(init));

        var qwen = HostedEvents.For("qwen");
        var signal = qwen.Signal(new JsonObject { ["type"] = "result", ["is_error"] = true, ["session_id"] = "s", ["result"] = "quota" });
        Assert.Equal(("s", false, "quota"), (signal.Thread, signal.Completed, signal.Failure));
        Assert.True(qwen.Signal(new JsonObject { ["type"] = "result", ["is_error"] = false }).Completed);
    }

    [Fact]
    public void Launching_without_a_prompt_opens_holder_sessions_idle_while_custom_cli_sends_opening_prompt()
    {
        var fake = new FakeAgentCli(CliCatalog.Opencode, _root);
        var (sid, output) = fake.Cli.Launch(new LaunchSpec { Name = "coordinator", Prompt = null });

        Assert.Equal(string.Empty, output);
        var start = Assert.Single(fake.Turns);
        Assert.Null(start["prompt"]);
        var record = HostedSessions.Read(sid!)!;
        Assert.Equal(HostedSessions.Idle, JsonRead.AsString(record["status"]));
        Assert.Empty(HolderStart.Pending(record));
        Assert.DoesNotContain(HostedSessions.Events(sid!), e => JsonRead.AsString(e["kind"]) is "user" or "turn_start");

        var custom = new FakeAgentCli(FakeAgentCli.MyCli.Id, _root, custom: FakeAgentCli.MyCli);
        var (customSid, customOutput) = custom.Cli.Launch(new LaunchSpec { Name = "coordinator", Prompt = null });
        Assert.Equal(string.Empty, customOutput);
        Assert.NotNull(customSid);
        Assert.Single(custom.Turns);
        Assert.Contains(HostedCli.OpeningPrompt, Assert.Single(custom.PromptTexts), StringComparison.Ordinal);
    }

    [Fact]
    public void Without_the_cli_the_launch_fails_with_a_message()
    {
        var fake = new FakeAgentCli(CliCatalog.Opencode, _root) { Installed = false };
        var (sid, output) = fake.Cli.Launch(new LaunchSpec { Name = "x", Prompt = "go" });
        Assert.Null(sid);
        Assert.NotEmpty(output);
        Assert.Empty(fake.Turns);
    }
}
