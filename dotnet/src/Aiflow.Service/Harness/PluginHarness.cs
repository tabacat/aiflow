using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;

namespace Aiflow.Service.Harness;

/// <summary>
/// Dynamic <see cref="IHarness"/> backed by an installed CLI plugin's <c>cli.harness_*</c> / <c>cli.mcp_install</c>
/// RPC methods.
/// </summary>
public sealed class PluginHarness(CliDescriptor cli, CliHarnessDescriptor harness, ICliPluginBridge? bridge = null) : IHarness
{
    public string Name => harness.Id;

    public string Title => harness.DisplayName();

    public bool SupportsPluginInstall => true;

    public bool SupportsPluginUpdate => true;

    public bool SupportsMcpInstall => true;

    public bool IsInstalled()
    {
        try
        {
            var res = Call("cli.harness_status", new JsonObject { ["harness_id"] = harness.Id });
            return JsonRead.Truthy(res?["installed"]);
        }
        catch (AiflowError)
        {
            return false;
        }
    }

    public HarnessStep UpdatePlugin() => RunAction("cli.harness_update", new JsonObject
    {
        ["harness_id"] = harness.Id,
        ["aiflow_exe"] = Environment.ProcessPath,
    });

    public HarnessStep InstallPlugin() => RunAction("cli.harness_install", new JsonObject
    {
        ["harness_id"] = harness.Id,
        ["aiflow_exe"] = Environment.ProcessPath,
    });

    public PluginEntry? InstalledPlugin()
    {
        try
        {
            var res = Call("cli.harness_status", new JsonObject { ["harness_id"] = harness.Id });
            if (res is null)
            {
                return null;
            }

            var installed = JsonRead.Truthy(res["installed"]);
            var ver = JsonRead.AsString(res["installed_version"]);
            var avail = JsonRead.AsString(res["available_version"]) ?? cli.PluginVersion;
            return new PluginEntry(installed, ver, avail);
        }
        catch (AiflowError)
        {
            return null;
        }
    }

    public HarnessStep InstallMcp() => RunAction("cli.mcp_install", new JsonObject
    {
        ["target"] = harness.Id,
        ["aiflow_exe"] = Environment.ProcessPath,
    });

    private HarnessStep RunAction(string method, JsonObject args)
    {
        try
        {
            var res = Call(method, args);
            var ok = JsonRead.Truthy(res?["ok"]);
            var msg = JsonRead.AsString(res?["message"]) ?? JsonRead.AsString(res?["error"]) ?? string.Empty;
            var lines = string.IsNullOrEmpty(msg) ? Array.Empty<string>() : [msg];
            return new HarnessStep(ok, ok, lines, []);
        }
        catch (AiflowError e)
        {
            return new HarnessStep(false, false, [e.Message], []);
        }
    }

    private JsonObject? Call(string method, JsonObject args)
    {
        var active = bridge ?? CliBridge.Current ?? throw new AiflowError(CliRegistry.MissingPluginError(cli.Id));
        return active.CallAsync(cli.Id, method, args).GetAwaiter().GetResult();
    }
}
