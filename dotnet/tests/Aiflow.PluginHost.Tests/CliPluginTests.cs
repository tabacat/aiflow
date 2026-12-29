using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin;
using Aiflow.Plugin.Cli;
using Aiflow.PluginHost;
using Xunit;

namespace Aiflow.PluginHost.Tests;

public sealed class CliPluginTests
{
    [Fact]
    public void ParseCliManifest_Valid()
    {
        var manifest = PluginManifest.Parse("""
            {
              "id": "cli-sample",
              "name": { "en": "Sample CLI", "ru": "Пример CLI" },
              "version": "1.0.0",
              "api": "1.6",
              "entry": "Sample.dll",
              "rights": ["cli"],
              "cli": {
                "id": "sample",
                "name": { "en": "Sample", "ru": "Пример" },
                "abbr": "SMP",
                "default_on": true,
                "install_hint": "npm i -g sample-cli",
                "capabilities": {
                  "session": true,
                  "reviews": true,
                  "review_mode": "holder",
                  "steers_mid_turn": true,
                  "compact": true,
                  "rewind": false,
                  "resumes_crashed": true,
                  "default_window": 250000,
                  "agent_access": ["read", "write"],
                  "efforts": ["low", "medium", "high"],
                  "fixed_models": ["sample-1"],
                  "model_format": "id"
                },
                "co_author": { "name": "Sample AI", "email": "sample@example.com" },
                "preamble": "preamble.md",
                "hooks": { "events": ["PreToolUse", "PostToolUse"], "plugin_flag": true },
                "harnesses": [
                  { "id": "sample", "name": "Sample", "description": "Sample harness", "assets": "harness" }
                ],
                "limits": {
                  "provider": "sample",
                  "name": "Sample",
                  "source_label": "Sample API",
                  "windows": ["five_hour", "week"]
                }
              }
            }
            """);

        Assert.NotNull(manifest.Cli);
        Assert.Equal("sample", manifest.Cli!.Id);
        Assert.Equal("SMP", manifest.Cli.Abbr);
        Assert.True(manifest.Cli.DefaultOn);
        Assert.True(manifest.Cli.Capabilities.Session);
        Assert.True(manifest.Cli.Capabilities.Reviews);
        Assert.Equal("holder", manifest.Cli.Capabilities.ReviewMode);
        Assert.Equal(250000, manifest.Cli.Capabilities.DefaultWindow);
        Assert.Equal(["read", "write"], manifest.Cli.Capabilities.AgentAccess);
        Assert.Equal("Sample AI", manifest.Cli.CoAuthor?.Name);
        Assert.Equal("preamble.md", manifest.Cli.Preamble);
        Assert.Single(manifest.Cli.Harnesses);
        Assert.Equal("sample", manifest.Cli.Limits?.Provider);
    }

    [Theory]
    [InlineData("custom-foo")]
    [InlineData("all")]
    [InlineData("default")]
    [InlineData("UPPER")]
    [InlineData("con")]
    public void ParseCliManifest_RejectsReservedOrInvalidId(string badId)
    {
        var json = $$"""
            {
              "id": "cli-bad",
              "version": "1.0.0",
              "api": "1.6",
              "entry": "Bad.dll",
              "rights": ["cli"],
              "cli": { "id": "{{badId}}", "abbr": "BD", "capabilities": { "session": true } }
            }
            """;
        Assert.Throws<AiflowError>(() => PluginManifest.Parse(json));
    }

    [Fact]
    public void ParseCliManifest_RequiresRightAndSectionTogether()
    {
        Assert.Throws<AiflowError>(() => PluginManifest.Parse("""
            { "id": "cli-missing-section", "version": "1.0.0", "api": "1.6", "entry": "X.dll", "rights": ["cli"] }
            """));
        Assert.Throws<AiflowError>(() => PluginManifest.Parse("""
            {
              "id": "cli-missing-right",
              "version": "1.0.0",
              "api": "1.6",
              "entry": "X.dll",
              "rights": [],
              "cli": { "id": "sample", "abbr": "SM", "capabilities": { "session": true } }
            }
            """));
    }

    [Fact]
    public void Rights_CliRequiresApi16()
    {
        Assert.NotEmpty(PluginRights.App.TooNew(new PluginApi(1, 5), [PluginRights.Cli]));
        Assert.Empty(PluginRights.App.TooNew(new PluginApi(1, 6), [PluginRights.Cli]));
        Assert.Equal(PluginRights.Cli, PluginRights.App.OfAssembly("Aiflow.Plugin.Cli")?.Name);
    }

    [Fact]
    public void PackageInspector_ValidatesCliPreambleAndHarnessAssets()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"aiflow-cli-inspect-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "Sample.dll"), string.Empty);
            var manifest = PluginManifest.Parse("""
                {
                  "id": "cli-sample",
                  "version": "1.0.0",
                  "api": "1.6",
                  "entry": "Sample.dll",
                  "rights": ["cli"],
                  "cli": {
                    "id": "sample",
                    "abbr": "SM",
                    "capabilities": { "session": true },
                    "preamble": "preamble.md",
                    "harnesses": [{ "id": "sample", "name": "Sample", "assets": "harness" }]
                  }
                }
                """);

            var missing = PackageInspector.Inspect(dir, manifest, PluginRights.App);
            Assert.Contains(missing.Problems, p => p.Contains("preamble.md", StringComparison.Ordinal));
            Assert.Contains(missing.Problems, p => p.Contains("harness", StringComparison.Ordinal));

            File.WriteAllText(Path.Combine(dir, "preamble.md"), "# Preamble\n");
            Directory.CreateDirectory(Path.Combine(dir, "harness"));
            var present = PackageInspector.Inspect(dir, manifest, PluginRights.App);
            Assert.DoesNotContain(present.Problems, p => p.Contains("preamble.md", StringComparison.Ordinal));
            Assert.DoesNotContain(present.Problems, p => p.Contains("harness", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task CliAdapterHost_RoundTrip()
    {
        var adapter = new FakeAdapter();
        var inputLines = string.Join('\n',
            """{"type":"open","id":"c1","thread_id":null,"cwd":"/repo","config":{"k":"v"}}""",
            """{"type":"send","id":"c2","text":"hello","busy":false,"source":"user"}""",
            """{"type":"res","req":"r1","ok":true}""",
            """{"type":"compact","id":"c3"}""",
            """{"type":"rewind","id":"c4","thread_id":"thr-1","ref":"ref-0"}""",
            """{"type":"context_usage","id":"c5"}""",
            """{"type":"close","id":"c6"}""") + "\n";

        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes(inputLines));
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exit = await CliAdapterHost.RunLoopAsync(adapter, stdin, stdout, stderr);
        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, stderr.ToString());

        var messages = stdout.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!.AsObject())
            .ToList();

        Assert.Contains(messages, m => (string?)m["type"] == "opened" && (string?)m["thread_id"] == "thr-1");
        Assert.Contains(messages, m => (string?)m["type"] == "sent" && (string?)m["result"] == "sent");
        Assert.Contains(messages, m => (string?)m["type"] == "part" && (string?)m["event"]?["text"] == "echo:hello");
        Assert.Contains(messages, m => (string?)m["type"] == "compacted" && (int?)m["after"] == 4200);
        Assert.Contains(messages, m => (string?)m["type"] == "rewound" && (bool?)m["rewound"] == true);
        Assert.Contains(messages, m => (string?)m["type"] == "context" && (int?)m["context"]?["tokens"] == 1000);
        Assert.Contains(messages, m => (string?)m["type"] == "exited" && (string?)m["id"] == "c6");
    }

    [Fact]
    public async Task CliAdapterHost_SinkQueriesDuringOpenAndSend_DoNotDeadlock()
    {
        var adapter = new QueryingAdapter();
        using var pipeServer = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
        using var pipeClient = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, pipeServer.ClientSafePipeHandle);
        using var stdinWriter = new StreamWriter(pipeServer, new UTF8Encoding(false)) { AutoFlush = true };
        var stdinGate = new Lock();
        void WriteStdin(string line)
        {
            lock (stdinGate)
            {
                stdinWriter.WriteLine(line);
            }
        }

        var respondingWriter = new RespondingWriter(msg =>
        {
            if ((string?)msg["type"] is "logged" or "free" && (string?)msg["req"] is { } req)
            {
                WriteStdin(new JsonObject { ["type"] = "res", ["req"] = req, ["ok"] = true }.ToJsonString());
            }
        });

        using var stderr = new StringWriter();
        var loopTask = CliAdapterHost.RunLoopAsync(adapter, pipeClient, respondingWriter, stderr);

        WriteStdin("""{"type":"open","id":"c1","thread_id":null,"cwd":"/repo"}""");
        WriteStdin("""{"type":"send","id":"c2","text":"ping","busy":false,"source":"user"}""");
        WriteStdin("""{"type":"close","id":"c3"}""");

        var exit = await loopTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, exit);
        Assert.True(adapter.OpenLoggedResult);
        Assert.True(adapter.SendFreeResult);
    }

    [Fact]
    public async Task CliHostHandler_EnforcesRegistrationAndDispatchesRpc()
    {
        var unregistered = new CliHostHandler();
        Assert.Throws<PluginLoadException>(() => unregistered.Started());

        var handler = new CliHostHandler();
        var integration = new FakeCliIntegration();
        handler.Register(integration);
        Assert.Throws<PluginException>(() => handler.Register(integration));
        handler.Started();
        Assert.Throws<PluginException>(() => handler.Register(integration));

        var detect = await handler.DispatchAsync("cli.detect", new JsonObject { ["home"] = "/tmp" }, CancellationToken.None);
        Assert.True((bool?)detect?["installed"]);
        Assert.Equal("1.2.3", (string?)detect?["version"]);

        var launch = await handler.DispatchAsync("cli.prepare_session",
            new JsonObject { ["session_id"] = "s1", ["work_folder"] = "/repo", ["role"] = "worker" }, CancellationToken.None);
        Assert.Equal("acp", (string?)launch?["harness"]);

        var hookIn = await handler.DispatchAsync("cli.hook_in",
            new JsonObject { ["event"] = "search-guard", ["payload_json"] = "{}", ["plugin"] = true }, CancellationToken.None);
        Assert.False((bool?)hookIn?["pass_through"]);
        Assert.True(integration.LastHookPluginFlag);

        var hookOut = await handler.DispatchAsync("cli.hook_out",
            new JsonObject { ["event"] = "search-guard", ["canonical_result_json"] = """{"ok":true}""" }, CancellationToken.None);
        Assert.Equal("""{"ok":true}""", (string?)hookOut?["output_json"]);

        await Assert.ThrowsAsync<PluginCallException>(() => handler.DispatchAsync("cli.unknown", [], CancellationToken.None));
    }

    [Fact]
    public void PluginCheck_ValidatesCliPluginRegistrationAndManifest()
    {
        var root = Path.Combine(Path.GetTempPath(), $"aiflow-cli-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var pluginDll = typeof(IAppPlugin).Assembly.Location;
            var cliDll = typeof(ICliHost).Assembly.Location;

            File.WriteAllText(Path.Combine(root, "SampleCli.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <Nullable>enable</Nullable>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <EnableDynamicLoading>true</EnableDynamicLoading>
                  </PropertyGroup>
                  <ItemGroup>
                    <Reference Include="Aiflow.Plugin">
                      <HintPath>{pluginDll}</HintPath>
                      <Private>false</Private>
                    </Reference>
                    <Reference Include="Aiflow.Plugin.Cli">
                      <HintPath>{cliDll}</HintPath>
                      <Private>false</Private>
                    </Reference>
                    <None Update="plugin.json" CopyToOutputDirectory="PreserveNewest" />
                  </ItemGroup>
                </Project>
                """);

            File.WriteAllText(Path.Combine(root, "plugin.json"), """
                {
                  "id": "cli-check-sample",
                  "version": "1.0.0",
                  "api": "1.6",
                  "entry": "SampleCli.dll",
                  "rights": ["cli"],
                  "cli": {
                    "id": "checksample",
                    "abbr": "CS",
                    "capabilities": { "session": true }
                  }
                }
                """);

            var csPath = Path.Combine(root, "Plugin.cs");
            File.WriteAllText(csPath, """
                using Aiflow.Plugin;
                using Aiflow.Plugin.Cli;

                public sealed class SampleCliPlugin : IAppPlugin, ICliIntegration
                {
                    public Task StartAsync(IPluginContext context, CancellationToken stopping)
                    {
                        context.Api<ICliHost>().Register(this);
                        return Task.CompletedTask;
                    }

                    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

                    public Task<CliDetectResult> DetectAsync(CliDetectRequest request, CancellationToken cancellationToken) =>
                        Task.FromResult(new CliDetectResult { Installed = true, SignedIn = true });
                }
                """);

            var outDir = Path.Combine(root, "out");
            BuildTempProject(root, outDir);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var exit = PluginCheck.Run(outDir, stdout, stderr);
            Assert.True(exit == 0, $"PluginCheck failed:\nSTDOUT: {stdout}\nSTDERR: {stderr}");
            Assert.Contains("plugin: ok cli-check-sample 1.0.0", stdout.ToString(), StringComparison.Ordinal);

            // Now remove Register() and confirm PluginCheck fails cleanly
            File.WriteAllText(csPath, """
                using Aiflow.Plugin;

                public sealed class SampleCliPlugin : IAppPlugin
                {
                    public Task StartAsync(IPluginContext context, CancellationToken stopping) => Task.CompletedTask;
                    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
                }
                """);
            var outBad = Path.Combine(root, "out-bad");
            BuildTempProject(root, outBad);

            using var badOut = new StringWriter();
            using var badErr = new StringWriter();
            Assert.Equal(1, PluginCheck.Run(outBad, badOut, badErr));
            Assert.Contains("ICliHost.Register", badErr.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class RespondingWriter(Action<JsonObject> onMessage) : TextWriter
    {
        private readonly StringBuilder _buf = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            if (value == '\n')
            {
                var line = _buf.ToString().Trim();
                _buf.Clear();
                if (line.Length > 0 && JsonNode.Parse(line) is JsonObject obj)
                {
                    onMessage(obj);
                }
            }
            else
            {
                _buf.Append(value);
            }
        }

        public override void Write(string? value)
        {
            if (value is null)
            {
                return;
            }

            foreach (var ch in value)
            {
                Write(ch);
            }
        }
    }

    private static void BuildTempProject(string projectDir, string outputDir)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = projectDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("build");
        psi.ArgumentList.Add("-m:1");
        psi.ArgumentList.Add("/nodeReuse:false");
        psi.ArgumentList.Add("-o");
        psi.ArgumentList.Add(outputDir);
        using var proc = Process.Start(psi)!;
        var outText = proc.StandardOutput.ReadToEnd();
        var errText = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"dotnet build failed:\n{outText}\n{errText}");
    }

    private sealed class QueryingAdapter : ISessionAdapter
    {
        private IAdapterSink? _sink;
        public bool OpenLoggedResult { get; private set; }
        public bool SendFreeResult { get; private set; }

        public async Task<AdapterOpened> OpenAsync(AdapterOpenRequest request, IAdapterSink sink, CancellationToken cancellationToken)
        {
            _sink = sink;
            OpenLoggedResult = await sink.LoggedAsync("ev-1", cancellationToken).ConfigureAwait(false);
            return new AdapterOpened { ThreadId = "thr-q" };
        }

        public async Task<string> SendAsync(AdapterSendRequest request, CancellationToken cancellationToken)
        {
            SendFreeResult = await _sink!.FreeAsync(cancellationToken).ConfigureAwait(false);
            return "sent";
        }

        public Task InterruptAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ReplyAsync(AdapterReplyRequest request, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task CloseAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeCliIntegration : ICliIntegration
    {
        public bool LastHookPluginFlag { get; private set; }

        public Task<CliDetectResult> DetectAsync(CliDetectRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new CliDetectResult { Installed = true, SignedIn = true, Version = "1.2.3" });

        public Task<CliLaunchResult> PrepareSessionAsync(CliSessionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new CliLaunchResult { Harness = "acp", ServeArgv = ["sample", "--acp"] });

        public Task<CliHookInResult> HookInAsync(CliHookInRequest request, CancellationToken cancellationToken)
        {
            LastHookPluginFlag = request.Plugin;
            return Task.FromResult(new CliHookInResult { CanonicalEvent = request.Event, CanonicalJson = request.PayloadJson, PassThrough = false });
        }

        public Task<CliHookOutResult> HookOutAsync(CliHookOutRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new CliHookOutResult { OutputJson = request.CanonicalResultJson, ExitCode = 0 });
    }

    private sealed class FakeAdapter : ISessionAdapter
    {
        private IAdapterSink? _sink;

        public Task<AdapterOpened> OpenAsync(AdapterOpenRequest request, IAdapterSink sink, CancellationToken cancellationToken)
        {
            _sink = sink;
            return Task.FromResult(new AdapterOpened
            {
                ThreadId = "thr-1",
                MidTurn = "reported",
                SupportsCompact = true,
                SupportsRewind = true,
                SupportsContextUsage = true,
            });
        }

        public Task<string> SendAsync(AdapterSendRequest request, CancellationToken cancellationToken)
        {
            _sink!.TurnStarted("ref-1");
            _sink.Part(new JsonObject { ["kind"] = "text", ["id"] = "1:t1", ["text"] = $"echo:{request.Text}" });
            _sink.TurnEnded("stop");
            return Task.FromResult("sent");
        }

        public Task InterruptAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ReplyAsync(AdapterReplyRequest request, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<AdapterCompacted?> CompactAsync(CancellationToken cancellationToken) =>
            Task.FromResult<AdapterCompacted?>(new AdapterCompacted { After = 4200 });

        public Task<AdapterRewound?> RewindAsync(AdapterRewindRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<AdapterRewound?>(new AdapterRewound { ThreadId = "thr-2", Rewound = true });

        public Task<JsonObject?> ContextUsageAsync(CancellationToken cancellationToken) =>
            Task.FromResult<JsonObject?>(new JsonObject { ["kind"] = "context", ["tokens"] = 1000, ["window"] = 200000 });

        public Task CloseAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
