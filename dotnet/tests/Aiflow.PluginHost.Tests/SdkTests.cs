using System.Diagnostics;
using Aiflow.Testing;

namespace Aiflow.PluginHost.Tests;

/// <summary>An empty project of an author with the package of the contracts from a local folder (docs/plugins.md).</summary>
public sealed class SdkTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aiflow-sdk-").FullName;

    public void Dispose() => TempDirs.Delete(_dir);

    private void Write(string name, string text) => File.WriteAllText(Path.Combine(_dir, name), text);

    private const string OldCode = """
        using Aiflow.Plugin;
        using Aiflow.Plugin.Secrets;

        public sealed class Hello : IAppPlugin
        {
            public async Task StartAsync(IPluginContext context, CancellationToken stopping) =>
                context.Log.Info($"{(await context.Api<ISecrets>().NamesAsync(stopping)).Count} secrets");

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }
        """;

    private const string QueueCode = """
        using Aiflow.Plugin;
        using Aiflow.Plugin.Events;
        using Aiflow.Plugin.Notifications;
        using Aiflow.Plugin.Projects;
        using Aiflow.Plugin.Tasks;
        using Aiflow.Plugin.Tasks.Create;

        public sealed class Hello : IAppPlugin
        {
            public async Task StartAsync(IPluginContext context, CancellationToken stopping)
            {
                var projects = await context.Api<IProjects>().ListAsync(stopping);
                var tasks = await context.Api<ITasks>().ListAsync(cancellationToken: stopping);
                context.Log.Info($"{projects.Count} projects, {tasks.Tasks.Count} tasks");
                await context.Api<ITaskQueue>().EnqueueAsync(new NewTask { Project = "webshop", Key = "1", Title = "Paint", Text = "White" }, stopping);
                var batch = await context.Api<IEvents>().ReadAsync(cancellationToken: stopping);
                await context.Api<IEvents>().ConfirmAsync(batch.Last, stopping);
                await context.Api<INotifications>().ShowAsync(new Notification { Title = "Ready", Text = "All painted" }, stopping);
            }

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }
        """;

    private const string TabCode = """
        using Aiflow.Plugin;
        using Aiflow.Plugin.Secrets;
        using Aiflow.Plugin.Tab;

        public sealed class Hello : IAppPlugin
        {
            public async Task StartAsync(IPluginContext context, CancellationToken stopping)
            {
                var names = await context.Api<ISecrets>().NamesAsync(stopping);
                context.Api<ITab>().OnRequest(async (request, cancellation) =>
                {
                    await Task.Yield();
                    return request.Path == "names" ? TabResponse.Json(names) : TabResponse.NotFound();
                });
            }

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }
        """;

    private const string DecisionCode = """
        using Aiflow.Plugin;
        using Aiflow.Plugin.Merge;
        using Aiflow.Plugin.Paths.Allow;
        using Aiflow.Plugin.Plans.Approve;
        using Aiflow.Plugin.Settings.Security;

        public sealed class Hello : IAppPlugin
        {
            public async Task StartAsync(IPluginContext context, CancellationToken stopping)
            {
                var plans = context.Api<IPlanApproval>();
                var paths = context.Api<IProtectedPaths>();
                context.Log.Info($"{(await plans.ListAsync(cancellationToken: stopping)).Count} plans, {(await paths.ListAsync(cancellationToken: stopping)).Count} requests");
                await plans.ApproveAsync("webshop", "paint", "1", stopping);
                await paths.AllowAsync("webshop", "paint", ["infra/a.yml"], stopping);
                var merge = await context.Api<IMerge>().GetAsync("webshop", "paint", stopping);
                context.Log.Info($"merge {merge.Status == MergeStatus.NotPossible}");
                var settings = context.Api<ISecuritySettings>();
                var state = await settings.GetAsync("webshop", stopping);
                await settings.ChangeAsync("webshop", state.Version, new SecurityChanges { MaxRounds = 5 }, cancellationToken: stopping);
                await settings.SetAutoApprovalAsync("webshop", "paint", true, stopping);
            }

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }
        """;

    private const string ToolCode = """
        using Aiflow.Plugin;
        using Aiflow.Plugin.Agents.Tools;

        public sealed class Hello : IAppPlugin
        {
            public async Task StartAsync(IPluginContext context, CancellationToken stopping)
            {
                await Task.Yield();
                try
                {
                    context.Api<IAgentTools>().OnCall("find", (call, cancellation) => Task.FromResult(
                        call.Context.Task is null ? ToolResult.Fail("there is no task") : ToolResult.Ok(call.Input)));
                }
                catch (PluginException e)
                {
                    context.Log.Info($"refused: {e.Message}");
                }
            }

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }
        """;

    private const string AgentCode = """
        using Aiflow.Plugin;
        using Aiflow.Plugin.Agents;

        public sealed class Hello : IAppPlugin
        {
            public async Task StartAsync(IPluginContext context, CancellationToken stopping)
            {
                var agents = context.Api<IAgents>();
                try
                {
                    agents.OnCheck("fresh", (call, cancellation) => Task.FromResult(
                        call.Phase == CheckPhase.Before ? CheckResult.Pass() : CheckResult.Refuse("the result is old")));
                }
                catch (PluginException e)
                {
                    context.Log.Info($"no check: {e.Message}");
                }

                try
                {
                    await agents.RunAsync(new NewRun { Project = "webshop", Agent = "reader", Key = "1", Title = "Read" }, stopping);
                }
                catch (PluginException e)
                {
                    context.Log.Info($"no run: {e.Message}");
                }

                context.Log.Info($"nothing {await agents.GetAsync("webshop", "read", stopping) is null}");
            }

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }
        """;

    private const string SharedCode = """
        using Aiflow.Plugin;
        using Aiflow.Plugin.Agents.Shared;

        public sealed class Hello : IAppPlugin
        {
            public async Task StartAsync(IPluginContext context, CancellationToken stopping)
            {
                var agents = context.Api<ISharedAgents>();
                context.Log.Info($"{(await agents.ListAsync(stopping)).Count} agents, {await agents.ProblemAsync("acme-board", "reader", stopping)}");
                var run = await agents.RunAsync(new NewSharedRun { Project = "webshop", Plugin = "acme-board", Agent = "reader", Key = "1", Title = "Read" }, stopping);
                context.Log.Info($"nothing {await agents.GetAsync(run.Project, run.Id, stopping) is null}");
            }

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }
        """;

    /// <summary>
    /// A plugin for the first API, one with every right of the queue in the check, where nothing is changed, one with a tab, one
    /// with the critical rights, those with the rights to tools and to agents that declare none, and one that starts the agents of
    /// others.
    /// </summary>
    [Theory]
    [InlineData("1.0", """["secrets"]""", OldCode, "0 secrets")]
    [InlineData("1.1", """["projects","tasks.read","tasks.create","events","notifications"]""", QueueCode,
        "0 projects, 0 tasks", "a task for webshop: Paint (1)", "a notification: Ready: All painted")]
    [InlineData("1.1", """["secrets","tab"]""", TabCode)]
    [InlineData("1.3", """["plans.approve","paths.allow","merge","settings.security"]""", DecisionCode,
        "0 plans, 0 requests", "the plan of webshop/paint", "infra/a.yml", "merge True", "max_rounds = 5", "automatic approval of webshop/paint: on")]
    [InlineData("1.2", """["agents.tools"]""", ToolCode, "refused: ")]
    [InlineData("1.4", """["agents"]""", AgentCode, "no check: ", "no run: ", "nothing True")]
    [InlineData("1.5", """["agents.shared"]""", SharedCode, "0 agents, ", "a run of the agent acme-board/reader for webshop: Read (1)", "nothing True")]
    public void A_plugin_builds_with_the_package_and_has_no_contract_in_its_output(string api, string rights, string code, params string[] says)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var feed = Path.Combine(RepoPaths.Root, "dotnet", "src", "Aiflow.Plugin.Sdk", "bin", configuration);
        var package = new FileInfo(Assert.Single(Directory.GetFiles(feed, "Aiflow.Plugin.Sdk.*.nupkg")));
        var version = package.Name["Aiflow.Plugin.Sdk.".Length..^".nupkg".Length];
        Write("nuget.config", $"""
            <configuration>
              <config><add key="globalPackagesFolder" value="packages" /></config>
              <packageSources><clear /><add key="aiflow" value="{feed}" /></packageSources>
            </configuration>
            """);
        Write("Acme.Hello.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Aiflow.Plugin.Sdk" Version="{version}" />
                <None Update="plugin.json;tab/**" CopyToOutputDirectory="PreserveNewest" />
              </ItemGroup>
            </Project>
            """);
        Write("plugin.json", $$"""{"id":"acme-hello","version":"1.0.0","api":"{{api}}","entry":"Acme.Hello.dll","rights":{{rights}}}""");
        Write("Hello.cs", code);
        Directory.CreateDirectory(Path.Combine(_dir, "tab"));
        Write("tab/index.html", "<!doctype html><script src=\"aiflow.js\"></script>");

        Build();

        var output = Path.Combine(_dir, "bin", "Debug", "net10.0");
        Assert.Equal(["Acme.Hello.dll"], Directory.GetFiles(output, "*.dll").Select(Path.GetFileName));
        var stderr = new StringWriter();
        var stdout = new StringWriter();
        Assert.True(PluginCheck.Run(output, stdout, stderr) == 0, stderr.ToString());
        Assert.All(says, line => Assert.Contains(line, stdout.ToString(), StringComparison.Ordinal));
    }

    private void Build()
    {
        var info = new ProcessStartInfo("dotnet", ["build", "--nologo", "-nodeReuse:false", "-warnaserror"])
        {
            WorkingDirectory = _dir,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        foreach (var name in info.Environment.Keys.Where(k => k.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            info.Environment.Remove(name); // of the build that runs these tests
        }

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        Assert.True(process.WaitForExit(TimeSpan.FromMinutes(5)), "the build does not end");
        Assert.True(process.ExitCode == 0, output.Result);
    }
}
