using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Plugin.Agents;
using Aiflow.Plugin.Agents.Shared;
using Aiflow.Plugin.Tasks.Create;
using Aiflow.PluginHost;
using Aiflow.Service.Plugins;

namespace Aiflow.Service.Tests;

/// <summary>The runs that a plugin starts and reads: what is queued, and what is refused before it.</summary>
public sealed class PluginAgentRunsTests : PluginQueueCase
{
    private const string Reader = """
        {"name":"reader","description":"Reads","instructions":"reader.md","access":"read","tools":["find","other/look"],
         "checks":{"before":["fresh"],"after":["polite"]},"result":{"format":"json","schema":"reader.json"},"attempts":2,"timeout_minutes":7,
         "runs_on":[{"cli":"claude","model":"opus","effort":"low"},{"cli":"opencode"}]}
        """;

    private const string Writer = """
        {"name":"writer","description":"Writes","instructions":"reader.md","access":"write","tools":["publish"],"result":{"format":"text"},
         "runs_on":[{"cli":"codex","effort":"high"}]}
        """;

    private const string OtherTools = """
        [{"name":"look","description":"Looks","access":"read","shared":true,"timeout":90},{"name":"own","description":"Own","access":"read"},
         {"name":"paint","description":"Paints","access":"write","shared":true}]
        """;

    private readonly PluginTasks _tasks;
    private readonly PluginAgentRuns _runs;
    private readonly Dictionary<string, (InstalledPlugin Plugin, PluginManifest Manifest)> _installed = [];
    private readonly Dictionary<string, PluginRunner> _runners = [];
    private readonly Dictionary<string, string> _clis = [];
    private int _limit = 10;

    public PluginAgentRunsTests()
    {
        _tasks = new PluginTasks(Access, Clock);
        _runs = new PluginAgentRuns(_tasks, Access, new AgentSources(() => new PluginsFile([], [.. _installed.Values.Select(i => i.Plugin)]),
            p => _installed[p.Id].Manifest, Folder, _runners.GetValueOrDefault, spec => _clis.GetValueOrDefault(spec.Id, CliStates.Ok)), Clock);
        Install("acme", $"[{Reader},{Writer}]");
        Install("other", "[]", OtherTools);
    }

    public override void Dispose()
    {
        Task.WaitAll([.. _runners.Values.Select(r => r.StopAsync())]);
        base.Dispose();
    }

    private string Folder(InstalledPlugin plugin) => Path.Combine(Project.Tmp, "packages", $"{plugin.Id}-{plugin.Version}");

    /// <summary>The user agrees to all that the package has.</summary>
    private void Install(string id, string agents, string tools = """
        [{"name":"find","description":"Finds","access":"read","input":{"type":"object"}},{"name":"publish","description":"Publishes","access":"write"}]
        """, string version = "1.0", string instructions = "Read.", string schema = """{"type":"object"}""", string right = "agents")
    {
        var manifest = PluginManifest.Parse($$"""
            {"id":"{{id}}","version":"{{version}}","api":"1.4","entry":"A.dll","rights":["agents","agents.tools"],"agents":{{agents}},"tools":{{tools}},
             "checks":[{"name":"fresh","description":"Fresh"},{"name":"polite","description":"Polite"}]}
            """);
        var plugin = new InstalledPlugin(id, manifest.Name, manifest.Description, version, manifest.Api, manifest.Entry, "f", "s", "h", Enabled: true, [right, "agents.tools"])
        {
            Agents = manifest.Agents.ToDictionary(a => a.Name, a => new AcceptedAgent(a.Access, a.ForeignTools)),
        };
        Directory.CreateDirectory(Folder(plugin));
        File.WriteAllText(Path.Combine(Folder(plugin), "reader.md"), instructions);
        File.WriteAllText(Path.Combine(Folder(plugin), "reader.json"), schema);
        _installed[id] = (plugin, manifest);
    }

    private void Change(string id, Func<InstalledPlugin, InstalledPlugin> change) => _installed[id] = (change(_installed[id].Plugin), _installed[id].Manifest);

    private static NewRun Run(string key = "1", string agent = "reader", string title = "Read the board") =>
        new() { Project = string.Empty, Agent = agent, Key = key, Title = title, Input = "All." };

    private Task<QueuedRun> Start(NewRun? run = null) =>
        _runs.RunAsync("acme", "Acme Board", (run ?? Run()) with { Project = run?.Project is { Length: > 0 } to ? to : First.Id }, () => _limit, default);

    private async Task<PluginCallException> Refused(string says, NewRun? run = null)
    {
        var before = Store.Tasks().Count;
        var folders = Directory.Exists(Store.Runs) ? Directory.GetDirectories(Store.Runs).Length : 0;
        var error = await Assert.ThrowsAsync<PluginCallException>(() => Start(run));
        Assert.Contains(says, error.Message, StringComparison.Ordinal);
        Assert.Equal(before, Store.Tasks().Count);
        Assert.Equal(folders, Directory.Exists(Store.Runs) ? Directory.GetDirectories(Store.Runs).Length : 0);
        return error;
    }

    [Fact]
    public async Task A_run_is_a_task_with_everything_it_needs()
    {
        var queued = await Start(Run(title: " Read\nthe board "));

        Assert.Equal((First.Id, "read-the-board", true), (queued.Project, queued.Id, queued.Created));
        var task = Store.Task(queued.Id)!;
        Assert.True(TaskStates.IsAgent(task));
        Assert.Equal(("Read the board", "All."), ((string?)task["title"], (string?)task["text"]));
        Assert.Equal("""{"plugin":"acme","key":"1"}""", task["queued_by"]!.ToJsonString());
        Assert.Equal([Root], Hurried);

        var files = AgentRunFiles.Of(Store, queued.Id);
        var run = files.Run()!;
        Assert.Equal(("acme", "reader", AgentAccess.Read, AgentRun.Json, 2, 7), (run.Plugin, run.Agent, run.Access, run.Format, run.Attempts, run.TimeoutMinutes));
        Assert.Equal(("claude", "opus", "low"), (run.Cli, run.Model, run.Effort));
        Assert.Equal([("find", "acme", "find", 60), ("other__look", "other", "look", 90)], run.Tools.Select(t => (t.Name, t.Plugin, t.Tool, t.Timeout)));
        Assert.Equal(("fresh", "polite"), (Assert.Single(run.Before), Assert.Single(run.After)));
        Assert.Equal("Read.", File.ReadAllText(files.InstructionsPath));
        Assert.Equal("""{"type":"object"}""", files.Schema()!.ToJsonString());
    }

    [Fact]
    public async Task An_update_does_not_change_a_queued_run()
    {
        var queued = await Start();
        var before = AgentRunFiles.Of(Store, queued.Id).Run()!.ToJson().ToJsonString();

        Install("acme", $"[{Reader.Replace("\"low\"", "\"high\"", StringComparison.Ordinal)}]", version: "2.0", instructions: "Other.", schema: "{}");

        var files = AgentRunFiles.Of(Store, queued.Id);
        Assert.Equal(before, files.Run()!.ToJson().ToJsonString());
        Assert.Equal("Read.", File.ReadAllText(files.InstructionsPath));
        Assert.Equal("""{"type":"object"}""", files.Schema()!.ToJsonString());

        Move(queued.Id, "done");
        var next = AgentRunFiles.Of(Store, (await Start(Run(title: "Next"))).Id);
        Assert.Equal(("high", "Other."), (next.Run()!.Effort, File.ReadAllText(next.InstructionsPath)));
    }

    [Fact]
    public async Task Tasks_and_runs_share_the_keys_and_the_limit()
    {
        _limit = 2;
        var task = await _tasks.EnqueueAsync("acme", "Acme", new NewTask { Project = SecondId, Key = "a", Title = "Paint", Text = "White." }, () => _limit, default);
        var run = await Start(Run("b"));

        var found = await Start(Run("a", agent: "lost")); // the key comes first
        Assert.Equal((task.Project, task.Id, false), (found.Project, found.Id, found.Created));
        var again = await _tasks.EnqueueAsync("acme", "Acme", new NewTask { Project = First.Id, Key = "b", Title = "t", Text = "t" }, () => _limit, default);
        Assert.Equal((run.Project, run.Id, false), (again.Project, again.Id, again.Created));

        Assert.Equal(PluginCallException.Limit, (await Refused("at most 2", Run("c"))).Code);
        Move(task.Id, "cancelled", Second);
        Assert.True((await Start(Run("c", title: "Third"))).Created);
    }

    [Fact]
    public async Task The_fields_of_a_run_are_checked()
    {
        await Refused("title", Run(title: " \n"));
        await Refused("key", Run(string.Empty));
        await Refused("key", Run(new string('k', 201)));
        await Refused("100000", Run() with { Input = new string('x', 100_001) });
        await Refused("acme-nowhere", Run() with { Project = "acme-nowhere" });
        await Refused("lost", Run(agent: "lost"));

        var largest = await Start(Run("large") with { Input = new string('x', 100_000) });
        Assert.Equal(100_000, ((string)Store.Task(largest.Id)!["text"]!).Length);
        Assert.Equal(string.Empty, (string?)Store.Task((await Start(Run("empty", title: "Empty") with { Input = string.Empty })).Id)!["text"]);
    }

    [Fact]
    public async Task The_tools_of_a_run_can_only_be_fewer()
    {
        async Task<IEnumerable<string>> Names(string key, params string[] tools) =>
            AgentRunFiles.Of(Store, (await Start(Run(key, title: key) with { Tools = tools })).Id).Run()!.Tools.Select(t => t.Name);

        Assert.Equal(["other__look"], await Names("one", "other/look"));
        Assert.Empty(await Names("none"));
        await Refused("publish", Run() with { Tools = ["publish"] });
        await Refused("look", Run() with { Tools = ["look"] }); // the manifest says other/look

        // a tool that is left out needs nobody
        _installed.Remove("other");
        Assert.Equal(["find"], await Names("own", "find"));
        await Refused("other", Run());
    }

    [Fact]
    public async Task What_the_user_has_not_agreed_to_does_not_start()
    {
        Assert.True((await Start(Run("w", "writer", "Write"))).Created);

        Change("acme", p => p with { Agents = new Dictionary<string, AcceptedAgent> { ["writer"] = new(AgentAccess.Read, []) } });
        await Refused("writer", Run(agent: "writer"));
        await Refused("other/look");
        Assert.True((await Start(Run("own", title: "Own") with { Tools = ["find"] })).Created); // a reading agent needs no consent

        Change("acme", p => p with { Rights = ["tasks.create"] });
        await Refused("agents");
    }

    [Theory]
    [InlineData("own", "own")]
    [InlineData("paint", "paint")]
    [InlineData("lost", "lost")]
    public async Task A_tool_of_another_plugin_that_the_agent_cannot_have_is_refused(string tool, string says)
    {
        Install("acme", $"[{Reader.Replace("other/look", "other/" + tool, StringComparison.Ordinal)}]");

        await Refused(says);
    }

    private void Fail(string id, params TimeSpan[] restarts)
    {
        var plugin = _installed[id].Plugin;
        var runner = new PluginRunner(new PluginLaunch(["acme-no-such-program"], plugin, Folder(plugin), Path.Combine(Project.Tmp, "data"),
            new PluginApiCalls([], Path.Combine(Project.Tmp, "secrets.json")), new PluginLog(Path.Combine(Project.Tmp, "log.txt")), new PluginTimes { Restarts = restarts }), () => { });
        Assert.True(SpinWait.SpinUntil(() => runner.Error.Length > 0, TimeSpan.FromSeconds(20)));
        _runners[id] = runner;
    }

    [Fact]
    public async Task A_plugin_that_does_not_work_gives_no_tools_and_one_that_starts_does()
    {
        Fail("other", TimeSpan.FromHours(1));
        Assert.Equal(PluginRunner.Starting, _runners["other"].State);
        Assert.True((await Start(Run("starts"))).Created);

        Fail("other");
        await Refused("stopped after failures");
        _runners.Remove("other");

        Change("other", p => p with { Api = new PluginApi(PluginApi.Current.Major + 1, 0) });
        await Refused("aiflow");
        Change("other", p => p with { Api = PluginApi.Current, Rights = ["secrets"] });
        await Refused("look");
        Change("other", p => p with { Rights = ["agents.tools"], Enabled = false });
        await Refused("off");
        _installed.Remove("other");
        await Refused("not installed");
    }

    [Fact]
    public async Task The_first_cli_that_works_runs_the_agent()
    {
        _clis["claude"] = CliStates.Login;
        var second = AgentRunFiles.Of(Store, (await Start()).Id).Run()!;
        Assert.Equal(("opencode", "", ""), (second.Cli, second.Model, second.Effort));

        foreach (var (state, says) in new[] { (CliStates.Missing, "not installed"), (CliStates.Error, "start error"), (CliStates.Off, "disabled") })
        {
            _clis["opencode"] = state;
            var error = await Refused(says, Run("none"));
            Assert.Contains("sign-in needed", error.Message, StringComparison.Ordinal);
        }

        // codex cannot only read, and an unknown CLI is passed over
        Install("acme", $"[{Reader.Replace("""{"cli":"claude","model":"opus","effort":"low"}""", """{"cli":"codex"},{"cli":"newer-cli"}""", StringComparison.Ordinal)}]");
        Assert.Contains("newer-cli", (await Refused("Codex", Run("none"))).Message, StringComparison.Ordinal);
        _clis.Clear();
        Assert.Equal("opencode", AgentRunFiles.Of(Store, (await Start(Run("over", title: "Over"))).Id).Run()!.Cli);
    }

    private void Choose(string agent, PluginAgentCli? choice) => Change("acme", p => p with
    {
        RunsOn = choice is null ? new Dictionary<string, PluginAgentCli>() : new Dictionary<string, PluginAgentCli> { [agent] = choice },
    });

    [Fact]
    public async Task The_choice_of_the_user_takes_the_place_of_the_list_for_new_runs()
    {
        async Task<(string, string, string)> Cli(string key) => AgentRunFiles.Of(Store, (await Start(Run(key, title: key))).Id).Run() is { } run ? (run.Cli, run.Model, run.Effort) : default;

        Assert.Equal(("claude", "opus", "low"), await Cli("before"));
        Choose("reader", new PluginAgentCli("opencode", "acme/large", "high"));
        Assert.Equal(("opencode", "acme/large", "high"), await Cli("after"));
        Assert.Equal("claude", AgentRunFiles.Of(Store, "before").Run()!.Cli); // a queued run keeps its own
        Assert.Equal("codex", AgentRunFiles.Of(Store, (await Start(Run("w", "writer", "Write"))).Id).Run()!.Cli); // as does another agent

        Choose("reader", null);
        Assert.Equal(("claude", "opus", "low"), await Cli("again"));
    }

    /// <summary>The first entry of <c>runs_on</c> would work each time: it is not taken.</summary>
    [Theory]
    [InlineData("opencode", "", CliStates.Login, "sign-in needed")]
    [InlineData("opencode", "", CliStates.Off, "disabled")]
    [InlineData("codex", "", CliStates.Ok, "Codex")] // it cannot only read
    [InlineData("newer-cli", "", CliStates.Ok, "newer-cli")]
    [InlineData("claude", "endless", CliStates.Ok, "effort")]
    public async Task A_choice_that_cannot_work_is_refused_and_no_other_cli_is_taken(string cli, string effort, string state, string says)
    {
        if (state != CliStates.Ok)
        {
            _clis[cli] = state;
        }

        Choose("reader", new PluginAgentCli(cli, string.Empty, effort));

        var error = await Refused("the user chose");

        Assert.Contains("reader", error.Message, StringComparison.Ordinal);
        Assert.Contains(says, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_of_the_agent_that_is_gone_refuses_the_run()
    {
        File.Delete(Path.Combine(Folder(_installed["acme"].Plugin), "reader.md"));

        await Refused("instructions");
    }

    private RunInfo Get(string id) => _runs.Get("acme", First.Id, id)!;

    [Fact]
    public async Task The_state_the_result_and_the_attempts_of_a_run()
    {
        var id = (await Start()).Id;
        var files = AgentRunFiles.Of(Store, id);
        void Fail() => files.Change(s =>
        {
            ((JsonArray)s["failed"]!).Add(new JsonObject { ["reason"] = "no JSON" });
            return true;
        });

        Assert.Equal(new RunInfo { Agent = "reader", Key = "1", Title = "Read the board", State = RunState.Queued, Format = "json" }, Get(id));

        Move(id, TaskStates.AgentWorking);
        Fail();
        Fail();
        Assert.Equal((RunState.Working, 2, null), (Get(id).State, Get(id).Attempts, Get(id).StopReason));

        Move(id, "needs_human");
        Patch(id, new JsonObject { ["human_reason"] = "two answers without JSON" });
        Assert.Equal((RunState.NeedsUser, "two answers without JSON"), (Get(id).State, Get(id).StopReason));

        files.StartOver(); // the user tries again
        Move(id, TaskStates.AgentWorking);
        Fail();
        Assert.Equal((3, null), (Get(id).Attempts, Get(id).StopReason));

        files.Change(s => s["accepted"] = files.WriteResult("json", Encoding.UTF8.GetBytes("""{"best": 7}"""), "t"));
        Move(id, TaskStates.AgentChecking); // a check can still refuse it
        Assert.Equal((RunState.Working, null, 4), (Get(id).State, Get(id).Result, Get(id).Attempts));

        Move(id, "done");
        Assert.Equal((RunState.Done, """{"best": 7}""", 4), (Get(id).State, Get(id).Result, Get(id).Attempts));

        Move(id, "cancelled");
        Assert.Equal((RunState.Cancelled, null), (Get(id).State, Get(id).Result));
    }

    [Fact]
    public async Task Only_the_own_runs_can_be_read()
    {
        var run = await Start();
        var task = await _tasks.EnqueueAsync("acme", "Acme", new NewTask { Project = First.Id, Key = "t", Title = "Paint", Text = "White." }, () => 10, default);

        Assert.Null(_runs.Get("other", First.Id, run.Id));
        Assert.Null(_runs.Get("acme", SecondId, run.Id));
        Assert.Null(_runs.Get("acme", First.Id, task.Id));
        Assert.All(new[] { "lost", "../" + run.Id, "", null }, id => Assert.Null(_runs.Get("acme", First.Id, id)));
        Assert.Throws<PluginCallException>(() => _runs.Get("acme", "acme-nowhere", run.Id));

        File.Delete(AgentRunFiles.Of(Store, run.Id).InstructionsPath); // a damaged run is still the plugin's own
        Assert.Equal((string.Empty, "1"), (Get(run.Id).Agent, Get(run.Id).Key));
    }

    private static readonly string SharedReader = Reader.Replace("\"access\"", "\"shared\":true,\"access\"", StringComparison.Ordinal);

    /// <summary>The plugin <c>other</c> starts an agent of <c>acme</c>.</summary>
    private Task<QueuedSharedRun> StartShared(string key = "1", string agent = "reader", string plugin = "acme", string input = "All.") =>
        _runs.RunAsync("other", "Other", new NewSharedRun { Project = First.Id, Plugin = plugin, Agent = agent, Key = key, Title = $"Shared {key}", Input = input },
            () => _limit, default);

    [Fact]
    public void The_list_has_the_own_agents_and_the_shared_ones_with_their_problems()
    {
        Install("acme", $"[{SharedReader},{Writer}]");
        IEnumerable<string> Names(string starter) => _runs.List(starter).Select(a => $"{a.Plugin}/{a.Name}");
        SharedAgent Shared() => Assert.Single(_runs.List("other"));

        Assert.Equal(["acme/reader", "acme/writer"], Names("acme"));
        Assert.Equal(new SharedAgent { Plugin = "acme", PluginName = "acme", Name = "reader", Title = "reader", Description = "Reads", Access = "read" }, Shared());

        _clis["claude"] = _clis["opencode"] = CliStates.Missing;
        Assert.Contains("not installed", Shared().Problem, StringComparison.Ordinal);
        _clis.Clear();
        Change("acme", p => p with { Enabled = false });
        Assert.Contains("off", Shared().Problem, StringComparison.Ordinal);
        Change("acme", p => p with { Enabled = true, Rights = ["agents.tools"] });
        Assert.Empty(_runs.List("other"));
    }

    [Fact]
    public async Task A_run_of_a_shared_agent_is_of_the_owner_and_belongs_to_the_starter()
    {
        Install("acme", $"[{SharedReader}]");
        _limit = 2;
        var queued = await StartShared(input: string.Empty);

        var task = Store.Task(queued.Id)!;
        Assert.Equal(("""{"plugin":"other","key":"1"}""", string.Empty), (task["queued_by"]!.ToJsonString(), (string?)task["text"]));
        var run = AgentRunFiles.Of(Store, queued.Id).Run()!;
        Assert.Equal(("acme", AgentAccess.Read, "fresh"), (run.Plugin, run.Access, Assert.Single(run.Before)));
        Assert.Equal([("acme", "find"), ("other", "look")], run.Tools.Select(t => (t.Plugin, t.Tool)));

        // the key and the limit are of the starter, with its tasks
        Assert.Equal((queued.Id, false), ((await StartShared()).Id, (await StartShared()).Created));
        Assert.True((await Start()).Created);
        await _tasks.EnqueueAsync("other", "Other", new NewTask { Project = SecondId, Key = "t", Title = "Paint", Text = "White." }, () => _limit, default);
        Assert.Equal(PluginCallException.Limit, (await Assert.ThrowsAsync<PluginCallException>(() => StartShared("2"))).Code);

        // only the starter reads it
        Assert.Equal(new SharedRunInfo { Plugin = "acme", Agent = "reader", Key = "1", Title = "Shared 1", State = SharedRunState.Queued, Format = "json" },
            _runs.GetShared("other", First.Id, queued.Id));
        Assert.Null(_runs.GetShared("acme", First.Id, queued.Id));
        Assert.Null(_runs.Get("acme", First.Id, queued.Id));
    }

    [Fact]
    public async Task The_choice_of_the_user_holds_for_a_start_by_another_plugin()
    {
        Install("acme", $"[{SharedReader}]");
        Choose("reader", new PluginAgentCli("opencode", "acme/large", "high"));

        var run = AgentRunFiles.Of(Store, (await StartShared()).Id).Run()!;
        Assert.Equal(("opencode", "acme/large", "high"), (run.Cli, run.Model, run.Effort));

        _clis["opencode"] = CliStates.Login;
        Assert.Contains("the user chose", _runs.Problem("other", "acme", "reader"), StringComparison.Ordinal);
    }

    /// <summary>The reason is there without a start, and a start is refused with the same words.</summary>
    [Fact]
    public async Task An_agent_that_cannot_start_says_why_before_and_at_the_start()
    {
        async Task Same(string says, string agent = "reader", string plugin = "acme")
        {
            var problem = _runs.Problem("other", plugin, agent)!;
            Assert.Contains(says, problem, StringComparison.Ordinal);
            Assert.Equal(problem, (await Assert.ThrowsAsync<PluginCallException>(() => StartShared("p", agent, plugin))).Message);
            Assert.Empty(Store.Tasks());
        }

        Install("acme", $"[{SharedReader},{Writer}]");
        Assert.Null(_runs.Problem("other", "acme", "reader"));
        Assert.Null(_runs.Problem("acme", "acme", "writer")); // an own one needs no permission

        await Same("not installed", plugin: "lost");
        await Same("no agent lost", "lost");
        await Same("not open to other plugins", "writer");
        _clis["claude"] = _clis["opencode"] = CliStates.Login;
        await Same("sign-in needed");
        _clis.Clear();
        Change("acme", p => p with { Enabled = false });
        await Same("is off");
        Change("acme", p => p with { Enabled = true, Rights = ["agents.tools"] });
        await Same("no agent reader");

        // the start of a plugin opens no closed tool of it for the agent
        Install("acme", $"[{SharedReader.Replace("other/look", "other/own", StringComparison.Ordinal)}]");
        await Same("own");
    }
}
