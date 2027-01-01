using System.Diagnostics;
using Aiflow.Plugin;
using Aiflow.Plugin.Agents;
using Aiflow.Plugin.Agents.Tools;
using Aiflow.Plugin.Events;
using Aiflow.Plugin.Merge;
using Aiflow.Plugin.Notifications;
using Aiflow.Plugin.Paths.Allow;
using Aiflow.Plugin.Plans.Approve;
using Aiflow.Plugin.Projects;
using Aiflow.Plugin.Secrets;
using Aiflow.Plugin.Settings.Security;
using Aiflow.Plugin.Tab;
using Aiflow.Plugin.Tasks;
using Aiflow.Plugin.Tasks.Create;

namespace Aiflow.TestPlugin;

/// <summary>
/// Does what the file <c>mode</c> of its data folder says: nothing special without it, <c>crash</c> (an exception on a thread
/// after the start), <c>fail</c> (an exception in the start), <c>hang</c> (every thread of the pool is taken after the start),
/// <c>slow-stop</c> (the stop never ends), <c>queue</c> (queues a task in the first project, tells about it and writes the file
/// <c>queued</c>), <c>listen</c> (writes each event as a line of the file <c>events</c>), <c>approve</c> (approves the first plan
/// that waits and writes into the file <c>approved</c> what the critical rights told), <c>run</c> (starts its agent in the first
/// project and writes the file <c>run</c>), <c>no-handler</c> (nobody answers the page), <c>throw</c> (every request of the page fails). <c>--check-plugin</c> has an empty data folder: there the file is in
/// the package. The file <c>started</c> gets a line with the process id at each start.
/// </summary>
public sealed class TestPlugin : IAppPlugin
{
    private readonly Lock _waiting = new();
    private IPluginContext? _context;
    private string _mode = string.Empty;

    public async Task StartAsync(IPluginContext context, CancellationToken stopping)
    {
        _context = context;
        var file = Path.Combine(context.DataFolder, "mode");
        file = File.Exists(file) ? file : Path.Combine(Path.GetDirectoryName(typeof(TestPlugin).Assembly.Location)!, "mode");
        _mode = File.Exists(file) ? (await File.ReadAllTextAsync(file, stopping)).Trim() : string.Empty;
        await File.AppendAllTextAsync(Path.Combine(context.DataFolder, "started"), $"{Environment.ProcessId}\n", stopping);

        var secrets = context.Api<ISecrets>();
        await secrets.SetAsync("token", "s3cret", stopping);
        var token = await secrets.GetAsync("token", stopping);
        var yaml = new YamlDotNet.Serialization.DeserializerBuilder().Build().Deserialize<Dictionary<string, string>>("greeting: hello");
        context.Log.Info($"{yaml["greeting"]} from {context.Id} {context.Version}, a secret of {token!.Length} characters");
        Console.WriteLine("a line of the console");

        var projects = await context.Api<IProjects>().ListAsync(stopping);
        var tasks = await context.Api<ITasks>().ListAsync(new TaskFilter { Unfinished = true }, stopping);
        context.Log.Info($"{projects.Count} projects, {tasks.Tasks.Count} tasks");

        if (_mode != "no-handler")
        {
            context.Api<ITab>().OnRequest(AnswerAsync);
        }

        context.Api<IAgentTools>().OnCall("idea", IdeaAsync);
        context.Api<IAgents>().OnCheck("fresh", FreshAsync);

        switch (_mode)
        {
            case "queue":
                await QueueAsync(context, projects[0].Id, stopping);
                break;
            case "listen":
                _ = ListenAsync(context, stopping);
                break;
            case "approve":
                await ApproveAsync(context, stopping);
                break;
            case "run":
                await RunAsync(context, projects.Count > 0 ? projects[0].Id : "webshop", stopping);
                break;
            case "fail":
                throw new InvalidOperationException("the board is closed");
            case "crash":
                new Thread(() =>
                {
                    Thread.Sleep(300);
                    throw new InvalidOperationException("the clock fell down");
                }).Start();
                break;
            case "hang":
                _ = Task.Delay(300, CancellationToken.None).ContinueWith(_ => TakeEveryThread(), TaskScheduler.Default);
                break;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_mode == "slow-stop")
        {
            await Task.Delay(Timeout.Infinite, CancellationToken.None);
        }

        await File.WriteAllTextAsync(Path.Combine(_context!.DataFolder, "stopped"), "yes", cancellationToken);
        _context.Log.Info("goodbye");
    }

    private static async Task QueueAsync(IPluginContext context, string project, CancellationToken stopping)
    {
        var task = new NewTask { Project = project, Key = "idea-1", Title = "Paint the fence", Text = "White, both sides." };
        var queued = await context.Api<ITaskQueue>().EnqueueAsync(task, stopping);
        var read = await context.Api<ITasks>().GetAsync(queued.Project, queued.Id, stopping);
        await context.Api<INotifications>().ShowAsync(new Notification { Title = "Queued", Text = task.Title, Project = project, Task = queued.Id }, stopping);
        await File.WriteAllTextAsync(Path.Combine(context.DataFolder, "queued"), $"{queued.Id} {queued.Created} {read!.State} {read.QueuedBy!.Key}", stopping);
    }

    private static async Task RunAsync(IPluginContext context, string project, CancellationToken stopping)
    {
        var agents = context.Api<IAgents>();
        var run = new NewRun { Project = project, Agent = "reader", Key = "run-1", Title = "Look at the ideas", Input = "All of them." };
        var queued = await agents.RunAsync(run, stopping);
        var read = await agents.GetAsync(queued.Project, queued.Id, stopping);
        await File.WriteAllTextAsync(Path.Combine(context.DataFolder, "run"), $"{queued.Id} {queued.Created} {read?.State} {read?.Agent} {read?.Key}", stopping);
    }

    /// <summary>
    /// The check <c>fresh</c> does what the input of the run says: <c>refuse</c>, <c>throw</c>, <c>exit</c> (the process ends),
    /// <c>exit once</c> (only the first time), <c>wait</c> (writes the file <c>checking</c> and never answers); everything else
    /// passes.
    /// </summary>
    private async Task<CheckResult> FreshAsync(CheckCall call, CancellationToken cancellation)
    {
        var exited = Path.Combine(_context!.DataFolder, "exited");
        switch (call.Input)
        {
            case "refuse":
                return CheckResult.Refuse($"{call.Phase}: nothing new in {call.Context.Task}");
            case "throw":
                throw new InvalidOperationException("the board is closed");
            case "wait":
                await File.WriteAllTextAsync(Path.Combine(_context.DataFolder, "checking"), "yes", cancellation);
                await Task.Delay(Timeout.Infinite, cancellation);
                break;
            case "exit":
            case "exit once" when !File.Exists(exited):
                File.AppendAllText(exited, "one\n");
                Environment.Exit(3);
                break;
        }

        return CheckResult.Pass();
    }

    private static async Task ApproveAsync(IPluginContext context, CancellationToken stopping)
    {
        var plans = context.Api<IPlanApproval>();
        var plan = (await plans.ListAsync(cancellationToken: stopping))[0];
        var paths = await context.Api<IProtectedPaths>().ListAsync(plan.Project, stopping);
        var merge = await context.Api<IMerge>().GetAsync(plan.Project, plan.Task, stopping);
        var settings = await context.Api<ISecuritySettings>().GetAsync(plan.Project, stopping);
        var approval = await plans.ApproveAsync(plan.Project, plan.Task, plan.PlanVersion, stopping);
        await File.WriteAllTextAsync(Path.Combine(context.DataFolder, "approved"),
            $"{plan.Task} {approval.Queued} {paths.Count} {merge.Status} {settings.Values.MaxRounds}", stopping);
    }

    private static async Task ListenAsync(IPluginContext context, CancellationToken stopping)
    {
        var events = context.Api<IEvents>();
        while (!stopping.IsCancellationRequested)
        {
            var batch = await events.ReadAsync(cancellationToken: stopping);
            await File.AppendAllLinesAsync(Path.Combine(context.DataFolder, "events"),
                batch.Events.Select(e => $"{e.Type} {e.Task} {e.QueuedBy?.Key} {batch.Missed}"), stopping);
            await events.ConfirmAsync(batch.Last, stopping);
        }
    }

    private Task<TabResponse> AnswerAsync(TabRequest request, CancellationToken cancellation) => _mode == "throw"
        ? throw new InvalidOperationException("the board is closed")
        : Task.FromResult(request.Path == "echo" ? TabResponse.Text($"{request.Method} {request.Text()}") : TabResponse.NotFound());

    /// <summary>
    /// The tool <c>idea</c> does what <c>do</c> of its input says: <c>fail</c>, <c>throw</c>, <c>exit</c> (the process ends),
    /// <c>notify</c> (shows a notification), <c>wait</c> (adds a line to the file <c>waiting</c> and does not end before there is a file <c>go</c>, whatever the token says).
    /// </summary>
    private async Task<ToolResult> IdeaAsync(ToolCall call, CancellationToken cancellation)
    {
        var data = _context!.DataFolder;
        switch (call.Json<Dictionary<string, string>>()!.GetValueOrDefault("do"))
        {
            case "fail":
                return ToolResult.Fail("there is no such idea");
            case "throw":
                throw new InvalidOperationException("the board is closed");
            case "exit":
                Environment.Exit(3);
                break;
            case "notify":
                await _context.Api<INotifications>().ShowAsync(new Notification { Title = "Idea", Text = "found" }, cancellation);
                break;
            case "wait":
                lock (_waiting)
                {
                    File.AppendAllText(Path.Combine(data, "waiting"), "one\n");
                }

                while (!File.Exists(Path.Combine(data, "go")))
                {
                    await Task.Delay(20, CancellationToken.None);
                }

                break;
            case "child":
                using (var child = Process.Start(new ProcessStartInfo("git", "--version")
                {
                    UseShellExecute = false,
                    RedirectStandardInput = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                })!)
                {
                    var stdout = child.StandardOutput.ReadToEndAsync(CancellationToken.None);
                    var stderr = child.StandardError.ReadToEndAsync(CancellationToken.None);
                    if (!child.WaitForExit(15_000))
                    {
                        try
                        {
                            child.Kill(entireProcessTree: true);
                        }
                        catch (Exception)
                        {
                        }

                        return ToolResult.Fail("child timed out");
                    }

                    var output = (await stdout).Trim();
                    await stderr;
                    return child.ExitCode == 0 ? ToolResult.Ok(output) : ToolResult.Fail($"exit {child.ExitCode}");
                }
        }

        var context = call.Context;
        return ToolResult.Ok($"{call.Tool} {context.Project} {context.ProjectFolder} {context.Task} {context.WorkFolder} {context.Plugin} {context.Agent}");
    }

    private static void TakeEveryThread()
    {
        ThreadPool.GetMinThreads(out var least, out var io);
        ThreadPool.SetMaxThreads(least, io);
        for (var i = 0; i < least * 2; i++)
        {
            ThreadPool.QueueUserWorkItem(_ => Thread.Sleep(Timeout.Infinite));
        }
    }
}
