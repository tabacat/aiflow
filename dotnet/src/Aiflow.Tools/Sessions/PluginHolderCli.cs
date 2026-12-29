using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;

namespace Aiflow.Tools.Sessions;

/// <summary>
/// Generic <see cref="HolderCli"/> backed by an installed CLI plugin via <see cref="ICliPluginBridge"/>.
/// Supports both declarative ACP (<c>harness: "acp"</c>) and stdio adapters (<c>harness: "adapter"</c>).
/// </summary>
public sealed class PluginHolderCli(CliDescriptor descriptor, string root, HostedSeams? seams = null, ICliPluginBridge? bridge = null)
    : HolderCli(root, seams)
{
    private readonly ICliPluginBridge? _bridge = bridge;

    public CliDescriptor Descriptor { get; } = descriptor;

    public override string Tool => Descriptor.Id;

    public override bool SteersMidTurn => Descriptor.SteersMidTurn;

    protected override IReadOnlyList<string>? Program() => [Descriptor.Id];

    protected override string Instructions(LaunchSpec spec, string sid)
    {
        var preamble = ReadPreamble();
        var agentRules = AgentInstructions(spec);
        return string.IsNullOrEmpty(preamble) ? agentRules : $"{preamble.TrimEnd()}\n\n{agentRules}";
    }

    protected override JsonObject LaunchOf(JsonObject record)
    {
        var activeBridge = _bridge ?? CliBridge.Current ?? throw new AiflowError(CliRegistry.MissingPluginError(Tool));
        var req = new JsonObject
        {
            ["session_id"] = JsonRead.AsString(record["sid"]) ?? string.Empty,
            ["work_folder"] = JsonRead.AsString(record["cwd"]) ?? Root,
            ["role"] = JsonRead.AsString(record["role"]) ?? string.Empty,
            ["model"] = JsonRead.AsString(record["model"]),
            ["effort"] = JsonRead.AsString(record["effort"]),
            ["agent"] = JsonRead.AsString(record["agent"]),
            ["access"] = JsonRead.AsString(record["access"]),
            ["system_prompt"] = JsonRead.AsString(record["system"]),
            ["preface"] = ReadPreamble(),
            ["prompt_dir"] = Path.Combine(AiflowPaths.Home(), "sessions", "hosted", "prompts"),
            ["job_dir"] = JsonRead.AsString(record["job_dir"]),
            ["aiflow_exe"] = Environment.ProcessPath,
            ["idle_minutes"] = JsonRead.Int(record["idle_minutes"]),
            ["auto_approve_aiflow"] = true,
            ["thread_id"] = JsonRead.AsString(record["thread_id"]),
        };

        var res = activeBridge.CallAsync(Tool, "cli.prepare_session", req).GetAwaiter().GetResult()
            ?? throw new AiflowError(Lang.L($"плагин {Tool} не вернул параметры запуска", $"plugin {Tool} returned no launch parameters"));

        if (JsonRead.AsString(res["error"]) is { Length: > 0 } err)
        {
            throw new AiflowError(err);
        }

        return BuildHolderLaunch(res, JsonRead.AsString(record["cwd"]) ?? Root);
    }

    public override JsonObject? ReviewerLaunch(ReviewerSpec spec)
    {
        if (!Descriptor.Reviews)
        {
            return null;
        }

        var activeBridge = _bridge ?? CliBridge.Current ?? throw new AiflowError(CliRegistry.MissingPluginError(Tool));
        var req = new JsonObject
        {
            ["work_folder"] = spec.Cwd,
            ["model"] = spec.Model,
            ["effort"] = spec.Effort,
            ["system_prompt"] = spec.Instructions,
            ["preface"] = ReadPreamble(),
            ["prompt_dir"] = Path.Combine(AiflowPaths.Home(), "sessions", "hosted", "prompts"),
            ["aiflow_exe"] = Environment.ProcessPath,
        };

        var res = activeBridge.CallAsync(Tool, "cli.prepare_review", req).GetAwaiter().GetResult();
        if (res is null)
        {
            return null;
        }

        if (JsonRead.AsString(res["error"]) is { Length: > 0 } err)
        {
            throw new AiflowError(err);
        }

        return BuildHolderLaunch(res, spec.Cwd);
    }

    public override bool Rm(string sid)
    {
        try
        {
            if ((_bridge ?? CliBridge.Current) is { } activeBridge)
            {
                activeBridge.CallAsync(Tool, "cli.cleanup_session", new JsonObject { ["session_id"] = sid }).GetAwaiter().GetResult();
            }
        }
        catch (AiflowError)
        {
            // cleanup is best-effort
        }

        return base.Rm(sid);
    }

    private string? ReadPreamble()
    {
        if (string.IsNullOrEmpty(Descriptor.PreamblePath) || !File.Exists(Descriptor.PreamblePath))
        {
            return null;
        }

        try
        {
            return File.ReadAllText(Descriptor.PreamblePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private JsonObject BuildHolderLaunch(JsonObject res, string cwd)
    {
        var harness = JsonRead.AsString(res["harness"]) ?? "adapter";
        var launch = new JsonObject
        {
            ["harness"] = harness,
            ["cwd"] = cwd,
            ["plugin_folder"] = Descriptor.PluginFolder,
            ["plugin_id"] = Descriptor.PluginId,
            ["plugin_version"] = Descriptor.PluginVersion,
        };

        if (res["serve_argv"] is JsonArray serveArgv)
        {
            launch["serve_argv"] = serveArgv.DeepClone();
        }
        else
        {
            launch["serve_argv"] = new JsonArray();
        }

        if (res["adapter_argv"] is JsonArray adapterArgv)
        {
            launch["adapter_argv"] = adapterArgv.DeepClone();
        }

        if (res["acp"] is JsonObject acp)
        {
            launch["acp"] = acp.DeepClone();
        }

        if (res["adapter_config"] is JsonObject cfg)
        {
            launch["adapter_config"] = cfg.DeepClone();
        }

        if (res["env"] is JsonObject env)
        {
            launch["env"] = env.DeepClone();
        }

        CopyIfPresent(res, launch, "preface");
        CopyIfPresent(res, launch, "mode");
        CopyIfPresent(res, launch, "model");
        CopyIfPresent(res, launch, "effort");
        CopyIfPresent(res, launch, "agent");
        CopyIfPresent(res, launch, "version");
        CopyIfPresent(res, launch, "idle_minutes");
        CopyIfPresent(res, launch, "prompt_dir");
        if (res["mcp_servers"] is JsonArray mcp)
        {
            launch["mcp_servers"] = mcp.DeepClone();
        }

        return launch;
    }

    private static void CopyIfPresent(JsonObject src, JsonObject dst, string key)
    {
        if (src[key] is { } val)
        {
            dst[key] = val.DeepClone();
        }
    }
}
