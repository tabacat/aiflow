using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Commands;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Hooks;
using Xunit;

namespace Aiflow.Tests;

[Collection(ProcessStateCollection.Name)]
public sealed class CliPluginBridgeHookTests : IDisposable
{
    private readonly CliRegistry _prevRegistry = CliRegistry.Current;
    private readonly ICliPluginBridge? _prevBridge = CliBridge.Current;

    public void Dispose()
    {
        CliRegistry.Current = _prevRegistry;
        CliBridge.Current = _prevBridge;
    }

    private sealed class FakeBridge(Func<string, string, JsonObject?, JsonObject?> handler) : ICliPluginBridge
    {
        public List<(string PluginId, string Method, JsonObject? Payload)> Calls { get; } = [];

        public Task<JsonObject?> CallAsync(string pluginId, string method, JsonObject? payload = null, CancellationToken ct = default)
        {
            Calls.Add((pluginId, method, payload?.DeepClone().AsObject()));
            return Task.FromResult(handler(pluginId, method, payload));
        }
    }

    [Fact]
    public async Task CliChannelBridge_routes_cli_call_when_service_responds()
    {
        JsonObject? sent = null;
        var bridge = new CliChannelBridge(
            home: Path.GetTempPath(),
            sendToService: (_, req, _) =>
            {
                sent = req;
                return new JsonObject { ["ok"] = true, ["result"] = new JsonObject { ["installed"] = true } };
            });

        var res = await bridge.CallAsync("cli-pi", "cli.detect", new JsonObject { ["home"] = "/tmp" });
        Assert.NotNull(res);
        Assert.True(JsonRead.Truthy(res!["installed"]));
        Assert.Equal("cli_call", JsonRead.AsString(sent?["cmd"]));
        Assert.Equal("cli-pi", JsonRead.AsString(sent?["plugin_id"]));
        Assert.Equal("cli.detect", JsonRead.AsString(sent?["method"]));

        // Running service returning ok:false must NOT fall back to spawning plugin-host
        var aiflowCalled = false;
        var errorBridge = new CliChannelBridge(
            home: Path.GetTempPath(),
            sendToService: (_, _, _) => new JsonObject { ["ok"] = false, ["error"] = "plugin failed" },
            aiflowCommand: () =>
            {
                aiflowCalled = true;
                return ["aiflow"];
            });
        Assert.Null(await errorBridge.CallAsync("cli-pi", "cli.detect"));
        Assert.False(aiflowCalled);
    }

    [Fact]
    public async Task CliChannelBridge_spawns_short_lived_plugin_host_when_service_is_stopped()
    {
        var aiflowDll = typeof(CliChannelBridge).Assembly.Location;
        var aiflowBin = Path.GetDirectoryName(aiflowDll)!;
        var config = new DirectoryInfo(aiflowBin).Parent!.Name; // Debug or Release
        var cliPiDir = Path.GetFullPath(Path.Combine(aiflowBin, "..", "..", "..", "..", "..", "app-plugins", "CliPi", "bin", config, "net10.0"));
        var cliPiDll = Path.Combine(cliPiDir, "CliPi.dll");
        Assert.True(File.Exists(cliPiDll), $"Expected CliPi.dll at {cliPiDll}");

        var tempHome = Path.Combine(Path.GetTempPath(), "aiflow-short-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempHome);
        try
        {
            CliRegistry.Current = new CliRegistry([
                new CliDescriptor(
                    PluginId: "cli-pi",
                    PluginVersion: "1.0.0",
                    PluginFolder: cliPiDir,
                    PluginEntry: "CliPi.dll",
                    Enabled: true,
                    CliId: "pi",
                    NameText: new CliText("Pi", "Pi"),
                    Abbr: "PI",
                    DefaultOn: true,
                    InstallHintText: null,
                    SessionHintText: null,
                    Capabilities: new CliCapabilities(true, true, "holder", true, true, true, true, 200_000, ["read", "write"], [], [], null),
                    CoAuthor: null,
                    Preamble: null,
                    PreamblePath: null,
                    Hooks: null,
                    Harnesses: [],
                    Limits: null),
            ]);

            var aiflowCalled = false;
            var bridge = new CliChannelBridge(
                home: tempHome,
                sendToService: (_, _, _) => null,
                aiflowCommand: () =>
                {
                    aiflowCalled = true;
                    return ["dotnet", aiflowDll];
                });

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var res = await bridge.CallAsync("cli-pi", "cli.detect", new JsonObject { ["home"] = tempHome }, cts.Token);
            Assert.True(aiflowCalled);
            Assert.NotNull(res);
            Assert.True(res!.ContainsKey("installed"));
        }
        finally
        {
            for (var attempt = 0; attempt < 5 && Directory.Exists(tempHome); attempt++)
            {
                try
                {
                    Directory.Delete(tempHome, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(50);
                }
            }
        }
    }

    [Fact]
    public void HookCommand_forwards_plugin_flag_and_event_and_passes_through_on_rpc_error()
    {
        CliRegistry.Current = new CliRegistry([
            new CliDescriptor(
                PluginId: "cli-pi",
                PluginVersion: "1.0.0",
                PluginFolder: "/tmp/pi",
                PluginEntry: "CliPi.dll",
                Enabled: true,
                CliId: "pi",
                NameText: new CliText("Pi", "Pi"),
                Abbr: "PI",
                DefaultOn: true,
                InstallHintText: null,
                SessionHintText: null,
                Capabilities: new CliCapabilities(true, true, "holder", true, true, true, true, 200_000, ["read", "write"], [], [], null),
                CoAuthor: null,
                Preamble: null,
                PreamblePath: null,
                Hooks: new CliHooks(["PreToolUse"], true),
                Harnesses: [],
                Limits: null),
        ]);

        var bridge = new FakeBridge((_, method, _) => method switch
        {
            "cli.hook_in" => new JsonObject { ["direct_output_json"] = "{\"ok\":true}", ["exit_code"] = 0 },
            _ => null,
        });
        CliBridge.Current = bridge;

        var stderr = new StringWriter();
        var prevSession = Environment.GetEnvironmentVariable(HookCommand.SessionVariable);
        var prevLegacy = Environment.GetEnvironmentVariable(HookCommand.LegacySessionVariable);
        try
        {
            Environment.SetEnvironmentVariable(HookCommand.LegacySessionVariable, null);
            // Fast-exit when --plugin and TAKT_SESSION is set: never calls bridge
            Environment.SetEnvironmentVariable(HookCommand.SessionVariable, "antigravity-test");
            using (var skipStdin = new MemoryStream(Encoding.UTF8.GetBytes("{}")))
            {
                var skipOut = new StringWriter();
                Assert.Equal(0, HookCommand.Run(["prompt", "--cli", "pi", "--plugin", "--event", "PreToolUse"], skipStdin, skipOut, stderr, new CliSeams()));
                Assert.Equal(string.Empty, skipOut.ToString());
                Assert.Empty(bridge.Calls);
            }

            // Without AIFLOW_SESSION: forwards --plugin and --event to cli.hook_in
            Environment.SetEnvironmentVariable(HookCommand.SessionVariable, null);
            using var stdin = new MemoryStream(Encoding.UTF8.GetBytes("{\"tool\":\"bash\"}"));
            var stdout = new StringWriter();
            var code = HookCommand.Run(["prompt", "--cli", "pi", "--plugin", "--event", "PreToolUse"], stdin, stdout, stderr, new CliSeams());

            Assert.Equal(0, code);
            Assert.Equal("{\"ok\":true}", stdout.ToString());
            Assert.Single(bridge.Calls);
            Assert.Equal("cli.hook_in", bridge.Calls[0].Method);
            Assert.Equal("PreToolUse", JsonRead.AsString(bridge.Calls[0].Payload?["event"]));
            Assert.True(JsonRead.Truthy(bridge.Calls[0].Payload?["plugin"]));

            // RPC error passes through cleanly with exit 0
            CliBridge.Current = new FakeBridge((_, _, _) => throw new InvalidOperationException("boom"));
            using var stdin2 = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
            var stdout2 = new StringWriter();
            Assert.Equal(0, HookCommand.Run(["prompt", "--cli", "pi", "--event", "PreToolUse"], stdin2, stdout2, stderr, new CliSeams()));
            Assert.Equal(string.Empty, stdout2.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(HookCommand.SessionVariable, prevSession);
            Environment.SetEnvironmentVariable(HookCommand.LegacySessionVariable, prevLegacy);
        }
    }

    [Fact]
    public void DoctorCommand_recognizes_plugin_reviewer_tool()
    {
        CliRegistry.Current = new CliRegistry([
            new CliDescriptor(
                PluginId: "cli-pi",
                PluginVersion: "1.0.0",
                PluginFolder: "/tmp/pi",
                PluginEntry: "CliPi.dll",
                Enabled: true,
                CliId: "pi",
                NameText: new CliText("Pi", "Pi"),
                Abbr: "PI",
                DefaultOn: true,
                InstallHintText: null,
                SessionHintText: null,
                Capabilities: new CliCapabilities(true, true, "holder", true, true, true, true, 200_000, ["read", "write"], [], [], null),
                CoAuthor: null,
                Preamble: null,
                PreamblePath: null,
                Hooks: null,
                Harnesses: [],
                Limits: null),
        ]);

        var (ok, line) = DoctorCommand.ReviewerToolCheck(new JsonObject { ["reviewer_tool"] = "pi" }, _ => null);
        Assert.True(ok);
        Assert.Contains("reviewer_tool: pi", line);
    }
}
