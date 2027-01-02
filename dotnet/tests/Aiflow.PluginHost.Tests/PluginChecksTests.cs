using System.IO.Pipes;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin;
using Aiflow.Plugin.Agents;
using Aiflow.Testing;

namespace Aiflow.PluginHost.Tests;

/// <summary>The checks in the process of a plugin, and the result of a run on its way through the channel.</summary>
public sealed class PluginChecksTests : IDisposable
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(60);
    private static readonly AgentCheckOutcome Passed = new(AgentCheckOutcome.Passed);

    private readonly string _dir = Directory.CreateTempSubdirectory("aiflow-checks-").FullName;
    private readonly CancellationTokenSource _stopping = new();
    private readonly AgentToolsTests.Log _log = new();

    public PluginChecksTests() => Directory.CreateDirectory(Data);

    private string Data => Path.Combine(_dir, "data");

    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
        TempDirs.Delete(_dir);
    }

    private static JsonObject Method(string name) => new() { ["name"] = name, ["description"] = "A check" };

    private PluginChecks Checks(params JsonObject[] checks)
    {
        var manifest = new JsonObject
        {
            ["id"] = "acme",
            ["version"] = "1.0",
            ["api"] = "1.4",
            ["entry"] = "Acme.dll",
            ["rights"] = new JsonArray("agents"),
            ["checks"] = new JsonArray([.. checks]),
        };
        return new PluginChecks(PluginManifest.Parse(manifest.ToJsonString()).Checks, _dir, Data, _log, _stopping.Token);
    }

    private PluginChecks Script(string sh, string powershell) => Checks(Packages.WithScript(Method("polite"), _dir, sh, powershell));

    private PluginChecks Registered(Func<CheckCall, CancellationToken, Task<CheckResult>> handler)
    {
        var checks = Checks(Method("polite"));
        checks.OnCheck("polite", handler);
        checks.Started();
        return checks;
    }

    private static CheckCall Call(string? result = null) => new()
    {
        Check = "polite",
        Phase = result is null ? CheckPhase.Before : CheckPhase.After,
        Input = "\"Забор\" & $HOME",
        Format = "json",
        Result = result,
        Context = new CheckContext { Project = "webshop", ProjectFolder = "/work/web shop", Task = "paint", WorkFolder = "/work/tree", Plugin = "acme", Agent = "reader" },
    };

    [Fact]
    public async Task A_method_gets_the_call_and_says_the_outcome()
    {
        CheckCall? got = null;
        var checks = Registered((c, _) =>
        {
            got = c;
            return Task.FromResult(c.Result is null ? CheckResult.Pass() : CheckResult.Refuse("too short"));
        });

        Assert.Equal(Passed, await checks.CallAsync(Call(), Long));
        Assert.Equal(Call(), got);
        Assert.Equal(new AgentCheckOutcome(AgentCheckOutcome.Refused, "too short"), await checks.CallAsync(Call("/runs/result.json"), Long));
    }

    [Fact]
    public async Task An_exception_and_a_missing_answer_are_a_broken_check_and_no_refusal()
    {
        var thrown = await Registered((_, _) => throw new InvalidOperationException("the board is closed")).CallAsync(Call(), Long);
        Assert.Equal(AgentCheckOutcome.Broken, thrown.Outcome);
        Assert.Contains("the board is closed", thrown.Reason, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(Assert.Single(_log.Errors));

        Assert.Equal(AgentCheckOutcome.Broken, (await Registered((_, _) => Task.FromResult<CheckResult>(null!)).CallAsync(Call(), Long)).Outcome);
        Assert.Equal(AgentCheckOutcome.Broken, (await Checks().CallAsync(Call(), Long)).Outcome); // not in the manifest
    }

    [Fact]
    public async Task A_script_gets_the_run_on_stdin_and_in_the_environment()
    {
        const string Names = "AIFLOW_CHECK AIFLOW_PHASE AIFLOW_RESULT_FILE AIFLOW_TOOL AIFLOW_PROJECT AIFLOW_PROJECT_FOLDER AIFLOW_TASK AIFLOW_WORK_FOLDER AIFLOW_PLUGIN AIFLOW_AGENT AIFLOW_PLUGIN_DATA TAKT_PLUGIN_DATA";
        var checks = Script($"cat > input; for n in {Names}; do eval \"printf '%s|' \\\"\\$$n\\\"\" >> env; done",
            $$"""
            [IO.File]::WriteAllText("$pwd/input", [Console]::In.ReadToEnd())
            [IO.File]::WriteAllText("$pwd/env", ((-split '{{Names}}' | ForEach-Object { [Environment]::GetEnvironmentVariable($_) + '|' }) -join ''))
            """);

        Assert.Equal(Passed, await checks.CallAsync(Call("/runs/result.json"), Long));

        Assert.Equal("""{"check":"polite","phase":"after","input":"\"Забор\" & $HOME","format":"json","result":"/runs/result.json"}""",
            File.ReadAllText(Path.Combine(Data, "input")));
        Assert.Equal($"polite|after|/runs/result.json||webshop|/work/web shop|paint|/work/tree|acme|reader|{Data}|{Data}|", File.ReadAllText(Path.Combine(Data, "env")));
        File.Delete(Path.Combine(Data, "env"));

        await checks.CallAsync(Call(), Long);
        Assert.Contains("\"phase\":\"before\"", File.ReadAllText(Path.Combine(Data, "input")), StringComparison.Ordinal);
        Assert.EndsWith("\"result\":null}", File.ReadAllText(Path.Combine(Data, "input")), StringComparison.Ordinal);
        Assert.StartsWith("polite|before||", File.ReadAllText(Path.Combine(Data, "env")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("echo half; echo 'no list of sources' >&2; exit 3", "'half'; [Console]::Error.WriteLine('no list of sources'); exit 3", "no list of sources")]
    [InlineData("echo half; exit 3", "'half'; exit 3", "half")]
    [InlineData("exit 3", "exit 3", "3")]
    public async Task Another_exit_code_is_a_refusal_with_its_reason(string sh, string powershell, string reason)
    {
        var outcome = await Script(sh, powershell).CallAsync(Call(), Long);

        Assert.Equal(AgentCheckOutcome.Refused, outcome.Outcome);
        Assert.EndsWith(reason, outcome.Reason, StringComparison.Ordinal);
        Assert.Equal(reason == "half", outcome.Reason.Contains("half", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Time_that_is_over_and_a_program_that_is_not_there_are_a_broken_check()
    {
        var slow = await Script("sleep 300", "Start-Sleep 300").CallAsync(Call(), TimeSpan.FromSeconds(2));
        Assert.Equal(AgentCheckOutcome.Broken, slow.Outcome);
        Assert.Contains("polite", slow.Reason, StringComparison.Ordinal);

        var method = await Registered(async (_, time) =>
        {
            await Task.Delay(Timeout.Infinite, time);
            return CheckResult.Pass();
        }).CallAsync(Call(), TimeSpan.FromMilliseconds(250));
        Assert.Equal(slow, method);

        var lost = Method("polite");
        lost["script"] = new JsonArray("acme-no-such-program");
        var missing = await Checks(lost).CallAsync(Call(), Long);
        Assert.Equal(AgentCheckOutcome.Broken, missing.Outcome);
        Assert.Contains("acme-no-such-program", missing.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_check_during_the_stop_of_the_plugin_has_no_outcome(bool refuses)
    {
        var began = new TaskCompletionSource();
        var checks = Registered(async (_, time) =>
        {
            began.SetResult();
            await Task.Delay(Timeout.Infinite, time).ContinueWith(_ => { }, TaskScheduler.Default);
            return refuses ? CheckResult.Refuse("stopped") : throw new OperationCanceledException(time);
        });
        var outcome = checks.CallAsync(Call(), Long);
        await began.Task;
        await _stopping.CancelAsync();

        Assert.Equal(PluginCallException.Closed, (await Assert.ThrowsAsync<PluginCallException>(() => outcome)).Code);
    }

    [Fact]
    public async Task A_long_reason_is_cut_and_an_empty_one_is_replaced()
    {
        var reason = new string('x', PluginChecks.MaxReason - 1) + "😀 and more";
        Assert.Equal(reason[..(PluginChecks.MaxReason - 1)], (await Registered((_, _) => Task.FromResult(CheckResult.Refuse(reason))).CallAsync(Call(), Long)).Reason);

        var empty = await Registered((_, _) => Task.FromResult(CheckResult.Refuse(" "))).CallAsync(Call(), Long);
        Assert.Equal(AgentCheckOutcome.Refused, empty.Outcome);
        Assert.Contains("polite", empty.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_check_has_one_method_or_a_script()
    {
        var checks = Checks(Method("polite"), Packages.WithScript(Method("fresh"), _dir, string.Empty, string.Empty));
        static Task<CheckResult> Pass(CheckCall call, CancellationToken time) => Task.FromResult(CheckResult.Pass());

        Assert.Contains("lost", Assert.Throws<PluginException>(() => checks.OnCheck("lost", Pass)).Message, StringComparison.Ordinal);
        Assert.Contains("fresh", Assert.Throws<PluginException>(() => checks.OnCheck("fresh", Pass)).Message, StringComparison.Ordinal);
        Assert.Contains("polite", Assert.Throws<PluginLoadException>(Checks(Method("polite")).Started).Message, StringComparison.Ordinal);

        checks.OnCheck("polite", Pass);
        Assert.Throws<PluginException>(() => checks.OnCheck("polite", Pass));
        checks.Started();
    }

    /// <summary>JSON makes each of these characters longer; all of them fit into one line of the channel.</summary>
    [Theory]
    [InlineData('"')]
    [InlineData('\u0001')]
    public async Task The_largest_result_goes_through_the_channel(char character)
    {
        var result = new string(character, AgentRunFiles.MaxResult);
        var name = "aiflow-test-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await Task.WhenAll(server.WaitForConnectionAsync(), client.ConnectAsync());
        using var service = new PluginConnection(new JsonLines(server), (_, _, _) => Task.FromResult<JsonNode?>(PluginJson.Of(new RunInfo { State = RunState.Done, Result = result })));
        using var plugin = new PluginConnection(new JsonLines(client), (_, _, _) => Task.FromResult<JsonNode?>(null));

        Assert.True(PluginJson.To<RunInfo>(await plugin.CallAsync("agents.get", [])).Result == result);
    }

    [Fact]
    public async Task CallAsync_accepts_parented_args_object()
    {
        var name = "aiflow-test-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await Task.WhenAll(server.WaitForConnectionAsync(), client.ConnectAsync());
        using var service = new PluginConnection(new JsonLines(server), (_, args, _) => Task.FromResult<JsonNode?>(new JsonObject { ["echo"] = args["key"]?.GetValue<string>() }));
        using var plugin = new PluginConnection(new JsonLines(client), (_, _, _) => Task.FromResult<JsonNode?>(null));

        var outer = new JsonObject { ["payload"] = new JsonObject { ["key"] = "val" } };
        var reply = await plugin.CallAsync("cli.detect", outer["payload"]!.AsObject());
        Assert.Equal("val", reply?["echo"]?.GetValue<string>());
    }
}
