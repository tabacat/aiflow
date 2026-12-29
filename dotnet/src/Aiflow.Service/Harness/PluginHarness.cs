using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Tools.Sessions;

namespace Aiflow.Service.Harness;

/// <summary>
/// An <see cref="IHarness"/> backed by an installed CLI app plugin. Operation support flags
/// (<see cref="SupportsPluginInstall"/>, <see cref="SupportsPluginUpdate"/>, <see cref="SupportsMcpInstall"/>) are
/// strictly opt-in from <c>cli.harnesses[]</c> in <c>plugin.json</c>.
/// </summary>
public sealed class PluginHarness(CliDescriptor descriptor, CliHarnessDescriptor harness, HarnessEnv env, ICliPluginBridge? bridge = null)
    : IHarness
{
    private ICliPluginBridge? Bridge => bridge ?? CliBridge.Current;

    public string Name => harness.Id;

    public string Title => harness.Name;

    public bool SupportsPluginInstall => harness.PluginInstall;

    public bool SupportsPluginUpdate => harness.PluginUpdate;

    public bool SupportsMcpInstall => harness.McpInstall;

    /// <summary>Optional manual install command declared in <c>cli.harnesses[].install_command</c>.</summary>
    public string? InstallCommand => harness.InstallCommand;

    public bool IsInstalled()
    {
        var res = Call("cli.harness_status", new JsonObject { ["harness_id"] = harness.Id, ["scope"] = "user" });
        return res is not null && JsonRead.Truthy(res["installed"]);
    }

    public PluginEntry? InstalledPlugin()
    {
        var res = Call("cli.harness_status", new JsonObject { ["harness_id"] = harness.Id, ["scope"] = "user" });
        if (res is null || JsonRead.AsString(res["error"]) is { Length: > 0 })
        {
            return null;
        }

        return new PluginEntry(
            JsonRead.Truthy(res["installed"]),
            JsonRead.AsString(res["installed_version"]),
            JsonRead.AsString(res["available_version"]));
    }

    public HarnessStep InstallPlugin() => RunAction("cli.harness_install", ActionPayload());

    public HarnessStep UpdatePlugin() => RunAction("cli.harness_update", ActionPayload());

    public HarnessStep InstallMcp()
    {
        var argv = AiflowExe.Command();
        var payload = new JsonObject
        {
            ["target"] = harness.Id,
            ["aiflow_exe"] = argv?.FirstOrDefault(),
        };
        if (argv is { Count: > 0 })
        {
            payload["aiflow_argv"] = new JsonArray([.. argv.Select(a => (JsonNode?)a)]);
        }

        return RunAction("cli.mcp_install", payload);
    }

    private JsonObject ActionPayload()
    {
        var sharedDir = PluginStage.StageShared(env.AiflowHome(), env.AppVersion);
        var argv = AiflowExe.Command();
        var payload = new JsonObject
        {
            ["harness_id"] = harness.Id,
            ["scope"] = "user",
            ["aiflow_exe"] = argv?.FirstOrDefault(),
            ["shared_assets_dir"] = sharedDir,
        };
        if (argv is { Count: > 0 })
        {
            payload["aiflow_argv"] = new JsonArray([.. argv.Select(a => (JsonNode?)a)]);
        }

        return payload;
    }

    private HarnessStep RunAction(string method, JsonObject payload)
    {
        var res = Call(method, payload);
        if (res is null)
        {
            return new HarnessStep(false, false,
                [Lang.L($"плагин «{descriptor.Name}» не запущен", $"plugin \"{descriptor.Name}\" is not running")], []);
        }

        var ok = JsonRead.Truthy(res["ok"]);
        var changed = res["changed"] is JsonValue cv && cv.GetValueKind() is JsonValueKind.True or JsonValueKind.False
            ? cv.GetValueKind() == JsonValueKind.True
            : ok;
        var msg = JsonRead.AsString(res["message"]) ?? JsonRead.AsString(res["error"]);
        var lines = msg is { Length: > 0 } ? new[] { msg } : Array.Empty<string>();
        var manual = (res["manual"] as JsonArray ?? []).Select(JsonRead.AsString).Where(s => s is { Length: > 0 }).OfType<string>().ToList();
        return new HarnessStep(ok, changed, lines, manual);
    }

    private JsonObject? Call(string method, JsonObject payload)
    {
        if (Bridge is not { } activeBridge)
        {
            return null;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return activeBridge.CallAsync(descriptor.PluginId, method, payload, cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
