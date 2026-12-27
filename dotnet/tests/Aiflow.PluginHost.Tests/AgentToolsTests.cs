using System.Diagnostics;
using System.Text.Json.Nodes;
using Aiflow.Plugin;
using Aiflow.Plugin.Agents.Tools;
using Aiflow.Testing;

namespace Aiflow.PluginHost.Tests;

/// <summary>The tools in the process of a plugin: the registered methods and the scripts.</summary>
public sealed class AgentToolsTests : IDisposable
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);

    private readonly string _dir = Directory.CreateTempSubdirectory("aiflow-tools-").FullName;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Log _log = new();

    public AgentToolsTests() => Directory.CreateDirectory(Data);

    private string Data => Path.Combine(_dir, "data");

    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
        TempDirs.Delete(_dir);
    }

    private AgentTools Tools(params JsonObject[] tools)
    {
        var manifest = new JsonObject
        {
            ["id"] = "acme",
            ["version"] = "1.0",
            ["api"] = "1.2",
            ["entry"] = "Acme.dll",
            ["rights"] = new JsonArray("agents.tools"),
            ["tools"] = new JsonArray([.. tools]),
        };
        return new AgentTools(PluginManifest.Parse(manifest.ToJsonString()).Tools, _dir, Data, _log, _stopping.Token);
    }

    private static JsonObject Method(string name) => new() { ["name"] = name, ["description"] = "A tool", ["access"] = "read" };

    /// <summary>A tool with a script for this system in the package.</summary>
    private JsonObject Script(string name, string sh, string powershell)
    {
        var tool = Method(name);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(_dir, name + ".ps1"),
                "[Console]::InputEncoding = [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false\n" + powershell);
            tool["script_windows"] = new JsonArray("powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", $"{{package}}/{name}.ps1");
        }
        else
        {
            File.WriteAllText(Path.Combine(_dir, name + ".sh"), sh);
            tool["script"] = new JsonArray("sh", $"{{package}}/{name}.sh");
        }

        return tool;
    }

    private AgentTools Registered(Func<ToolCall, CancellationToken, Task<ToolResult>> handler)
    {
        var tools = Tools(Method("idea"));
        tools.OnCall("idea", handler);
        tools.Started();
        return tools;
    }

    private static Task<ToolResult> Answer(ToolCall call, CancellationToken cancellation) => Task.FromResult(ToolResult.Ok("yes"));

    [Fact]
    public async Task A_method_gets_the_call_with_its_context()
    {
        ToolCall? got = null;
        var tools = Registered((c, _) =>
        {
            got = c;
            return Task.FromResult(ToolResult.Ok("done"));
        });
        var call = new ToolCall { Tool = "idea", Input = """{"number":7}""", Context = new ToolContext { Project = "webshop", Agent = "analyst" } };

        Assert.Equal(ToolResult.Ok("done"), await tools.CallAsync(call, Long));

        Assert.Equal(call, got);
        Assert.Equal(7, got!.Json<Dictionary<string, int>>()!["number"]);
        Assert.Null(got.Context.Task);
    }

    [Fact]
    public async Task An_error_and_an_exception_are_the_answer_and_the_log_has_the_whole_exception()
    {
        Assert.Equal(ToolResult.Fail("no such idea"),
            await Registered((_, _) => Task.FromResult(ToolResult.Fail("no such idea"))).CallAsync(new ToolCall { Tool = "idea" }, Long));
        Assert.Empty(_log.Errors);

        var thrown = await Registered((_, _) => throw new InvalidOperationException("the board is closed")).CallAsync(new ToolCall { Tool = "idea" }, Long);

        Assert.True(thrown.IsError);
        Assert.Contains("the board is closed", thrown.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", thrown.Text, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(Assert.Single(_log.Errors));
    }

    [Fact]
    public void A_tool_without_a_method_is_a_failed_start_that_names_it()
    {
        var tools = Tools(Method("idea"), Method("lost"));
        tools.OnCall("idea", Answer);

        Assert.Contains("lost", Assert.Throws<PluginLoadException>(tools.Started).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_method_is_registered_once_in_the_start_and_only_for_a_declared_tool_without_a_script()
    {
        var tools = Tools(Method("idea"), Script("publish", string.Empty, string.Empty));

        Assert.Contains("other", Assert.Throws<PluginException>(() => tools.OnCall("other", Answer)).Message, StringComparison.Ordinal);
        Assert.Contains("publish", Assert.Throws<PluginException>(() => tools.OnCall("publish", Answer)).Message, StringComparison.Ordinal);
        tools.OnCall("idea", Answer);
        var twice = Assert.Throws<PluginException>(() => tools.OnCall("idea", Answer)).Message;
        tools.Started();
        var late = Assert.Throws<PluginException>(() => tools.OnCall("idea", Answer)).Message;

        Assert.Contains("StartAsync", late, StringComparison.Ordinal);
        Assert.NotEqual(twice, late);
    }

    /// <summary>The caller has its answer at once, the place is free only when the method ends.</summary>
    [Fact]
    public async Task A_method_that_ignores_the_token_keeps_its_place()
    {
        var go = new TaskCompletionSource();
        var tools = Registered(async (_, _) =>
        {
            await go.Task;
            return ToolResult.Ok("late");
        });
        var call = new ToolCall { Tool = "idea" };
        var short_ = TimeSpan.FromMilliseconds(100);

        var answers = await Task.WhenAll(Enumerable.Range(0, PluginTool.Parallel).Select(_ => tools.CallAsync(call, short_)));
        Assert.All(answers, a => Assert.True(a.IsError));
        Assert.Contains("idea", answers[0].Text, StringComparison.Ordinal);
        Assert.True((await tools.CallAsync(call, short_)).IsError);

        go.SetResult();
        Assert.Equal(ToolResult.Ok("late"), await tools.CallAsync(call, Long));
    }

    [Fact]
    public async Task A_script_gets_its_input_unchanged_on_stdin_and_the_context_in_the_environment()
    {
        var tools = Tools(
            Script("echo", "cat", "[Console]::Out.Write([Console]::In.ReadToEnd())"),
            Script("context", """printf '%s|' "$AIFLOW_TOOL" "$AIFLOW_PROJECT" "$AIFLOW_PROJECT_FOLDER" "$AIFLOW_TASK" "$AIFLOW_WORK_FOLDER" "$AIFLOW_PLUGIN" "$AIFLOW_AGENT" "$AIFLOW_PLUGIN_DATA" "$(basename "$PWD")" """,
                """
                $all = $env:AIFLOW_TOOL, $env:AIFLOW_PROJECT, $env:AIFLOW_PROJECT_FOLDER, $env:AIFLOW_TASK, $env:AIFLOW_WORK_FOLDER, $env:AIFLOW_PLUGIN, $env:AIFLOW_AGENT, $env:AIFLOW_PLUGIN_DATA, (Split-Path -Leaf (Get-Location))
                [Console]::Out.Write(($all -join '|') + '|')
                """));
        var input = PluginTool.Arguments(new JsonObject { ["text"] = "\"Забор\" & $HOME %PATH% `id` 'x'\n" });

        Assert.Equal(ToolResult.Ok(input), await tools.CallAsync(new ToolCall { Tool = "echo", Input = input }, Long));

        var context = new ToolContext { Project = "webshop", ProjectFolder = "/work/web shop", WorkFolder = "/work/tree", Plugin = "acme-flow", Agent = "analyst" };
        Assert.Equal(ToolResult.Ok($"context|webshop|/work/web shop||/work/tree|acme-flow|analyst|{Data}|data|"),
            await tools.CallAsync(new ToolCall { Tool = "context", Context = context }, Long));
    }

    [Theory]
    [InlineData("echo half; echo 'no such board' >&2; exit 3", "'half'; [Console]::Error.WriteLine('no such board'); exit 3", "no such board")]
    [InlineData("echo half; exit 3", "'half'; exit 3", "half")]
    [InlineData("exit 3", "exit 3", "3")]
    public async Task Another_exit_code_is_an_error_with_the_reason(string sh, string powershell, string reason)
    {
        var answer = await Tools(Script("board", sh, powershell)).CallAsync(new ToolCall { Tool = "board" }, Long);

        Assert.True(answer.IsError);
        Assert.EndsWith(reason, answer.Text, StringComparison.Ordinal);
        Assert.Equal(reason == "half", answer.Text.Contains("half", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_program_that_is_not_installed_is_named()
    {
        var tool = Method("board");
        tool["script"] = new JsonArray("acme-no-such-program", "--now");

        var answer = await Tools(tool).CallAsync(new ToolCall { Tool = "board" }, Long);

        Assert.True(answer.IsError);
        Assert.Contains("acme-no-such-program", answer.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_script_past_its_time_ends_with_its_child()
    {
        var tools = Tools(Script("slow", "sleep 300 & echo $! > child; wait",
            "(Start-Process -PassThru -NoNewWindow powershell '-NoProfile','-Command','Start-Sleep 300').Id | Out-File -Encoding ascii child\nStart-Sleep 300"));

        var answer = await tools.CallAsync(new ToolCall { Tool = "slow" }, TimeSpan.FromSeconds(10));

        Assert.True(answer.IsError);
        Assert.Contains("slow", answer.Text, StringComparison.Ordinal);
        AssertEnds(int.Parse(File.ReadAllText(Path.Combine(Data, "child")).Trim()));
    }

    private static void AssertEnds(int pid)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited)
                {
                    return;
                }
            }
            catch (ArgumentException)
            {
                return;
            }

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "the child is alive");
            Thread.Sleep(50);
        }
    }

    [Fact]
    public async Task A_long_answer_is_cut_with_a_mark()
    {
        var script = Tools(Script("long", "head -c 150000 /dev/zero | tr '\\0' x", "[Console]::Out.Write('x' * 150000)"));
        var method = Registered((_, _) => Task.FromResult(ToolResult.Ok(new string('x', 150_000))));

        foreach (var answer in new[] { await script.CallAsync(new ToolCall { Tool = "long" }, Long), await method.CallAsync(new ToolCall { Tool = "idea" }, Long) })
        {
            Assert.False(answer.IsError);
            Assert.Equal(AgentTools.MaxAnswer, answer.Text.Count(c => c == 'x'));
            Assert.EndsWith("]", answer.Text, StringComparison.Ordinal);
        }
    }

    private sealed class Log : IPluginLog
    {
        public List<Exception?> Errors { get; } = [];

        public void Info(string message)
        {
        }

        public void Warning(string message)
        {
        }

        public void Error(string message, Exception? exception = null) => Errors.Add(exception);
    }
}
