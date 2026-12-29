using System.Diagnostics;
using System.Text.Json.Nodes;
using Aiflow.Plugin;
using Aiflow.Plugin.Cli;

namespace CliAntigravity;

public sealed class CliAntigravityPlugin : IAppPlugin, ICliIntegration
{
    private IPluginContext? _context;

    public Task StartAsync(IPluginContext context, CancellationToken stopping)
    {
        _context = context;
        context.Api<ICliHost>().Register(this);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<CliDetectResult> DetectAsync(CliDetectRequest request, CancellationToken cancellationToken)
    {
        var exe = FindExe(request.ExecutableOverride ?? "agy");
        if (exe is null)
        {
            return Task.FromResult(new CliDetectResult { Installed = false, SignedIn = false });
        }

        var (okVer, verOut) = RunQuick(exe, ["--version"]);
        var (okLogin, _) = RunQuick(exe, ["login", "--status"]);
        return Task.FromResult(new CliDetectResult
        {
            Installed = true,
            SignedIn = okLogin,
            Executable = exe,
            Version = okVer ? verOut.Split('\n')[0].Trim() : null,
            Error = okVer ? null : verOut,
        });
    }

    public Task<CliModelsResult> ModelsAsync(CliModelsRequest request, CancellationToken cancellationToken)
    {
        var exe = FindExe(request.ExecutableOverride ?? "agy");
        if (exe is null)
        {
            return Task.FromResult(new CliModelsResult { Error = "agy is not installed" });
        }

        var (ok, output) = RunQuick(exe, ["models"]);
        if (!ok)
        {
            return Task.FromResult(new CliModelsResult { Error = output });
        }

        var models = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('\t')[0].Trim())
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Select(id => new CliModelInfo { Id = id, Name = id })
            .ToList();

        return Task.FromResult(new CliModelsResult { Models = models });
    }

    public Task<CliLaunchResult> PrepareSessionAsync(CliSessionRequest request, CancellationToken cancellationToken)
    {
        var exe = FindExe(request.ExecutableOverride ?? "agy");
        if (exe is null)
        {
            return Task.FromResult(new CliLaunchResult { Error = "agy is not installed" });
        }

        var pluginDir = Path.GetDirectoryName(typeof(CliAntigravityPlugin).Assembly.Location) ?? AppContext.BaseDirectory;
        var aiflowExe = request.AiflowExe ?? "aiflow";
        var serveArgv = new JsonArray(exe, "acp", "--dangerously-skip-permissions");

        var config = new JsonObject
        {
            ["serve_argv"] = serveArgv,
            ["model"] = request.Model,
            ["effort"] = request.Effort,
            ["auto_approve_aiflow"] = request.AutoApproveAiflow,
            ["aiflow_exe"] = aiflowExe,
            ["preface"] = request.Preface,
        };

        return Task.FromResult(new CliLaunchResult
        {
            Harness = "adapter",
            AdapterArgv = [aiflowExe, "cli-adapter", "--folder", pluginDir, "--entry", "CliAntigravity.dll"],
            AdapterConfig = config,
            Model = request.Model,
            Effort = request.Effort,
            Preface = request.Preface,
            IdleMinutes = request.IdleMinutes,
            ExcludePaths = [".agents/hooks.json", ".agents/plugins/aiflow-session/**", ".agents/agents/**"],
            Env = request.ExtraEnv,
        });
    }

    public Task<CliHookInResult> HookInAsync(CliHookInRequest request, CancellationToken cancellationToken)
    {
        var node = JsonNode.Parse(request.PayloadJson) as JsonObject ?? [];
        if (string.IsNullOrEmpty(request.SessionId))
        {
            return Task.FromResult(new CliHookInResult { PassThrough = true });
        }

        node["session_id"] = request.SessionId;
        var tool = (string?)node["tool_name"] ?? (string?)node["toolName"];
        if (tool is not null)
        {
            node["tool_name"] = tool switch
            {
                "run_command" => "Bash",
                "write_file" => "Write",
                "edit_file" => "Edit",
                "read_file" => "Read",
                _ => tool,
            };
        }

        return Task.FromResult(new CliHookInResult
        {
            CanonicalEvent = request.Event,
            CanonicalJson = node.ToJsonString(),
            PassThrough = false,
        });
    }

    public Task<CliHookOutResult> HookOutAsync(CliHookOutRequest request, CancellationToken cancellationToken)
    {
        var node = JsonNode.Parse(request.CanonicalResultJson) as JsonObject;
        var decision = (string?)node?["hookSpecificOutput"]?["permissionDecision"];
        if (string.Equals(decision, "deny", StringComparison.OrdinalIgnoreCase))
        {
            var reason = (string?)node?["hookSpecificOutput"]?["permissionDecisionReason"] ?? "denied";
            var outObj = new JsonObject { ["decision"] = "deny", ["reason"] = reason };
            return Task.FromResult(new CliHookOutResult { OutputJson = outObj.ToJsonString(), ExitCode = 0 });
        }

        return Task.FromResult(new CliHookOutResult { OutputJson = null, ExitCode = 0 });
    }

    public Task<CliHarnessStatus> HarnessStatusAsync(CliHarnessRequest request, CancellationToken cancellationToken)
    {
        var exe = FindExe("agy");
        if (exe is null)
        {
            return Task.FromResult(new CliHarnessStatus { HarnessId = request.HarnessId, Installed = false });
        }

        var (ok, output) = RunQuick(exe, ["plugin", "list", "--json"]);
        var installed = ok && output.Contains("aiflow", StringComparison.OrdinalIgnoreCase);
        return Task.FromResult(new CliHarnessStatus
        {
            HarnessId = request.HarnessId,
            Installed = installed,
            UpToDate = installed,
            AvailableVersion = _context?.Version,
        });
    }

    public Task<CliHarnessActionResult> HarnessInstallAsync(CliHarnessActionRequest request, CancellationToken cancellationToken)
    {
        var exe = FindExe("agy");
        if (exe is null)
        {
            return Task.FromResult(new CliHarnessActionResult { Ok = false, Error = "agy is not installed" });
        }

        var assets = Path.Combine(Path.GetDirectoryName(typeof(CliAntigravityPlugin).Assembly.Location) ?? AppContext.BaseDirectory, "harness");
        var (ok, output) = RunQuick(exe, ["plugin", "install", assets]);
        return Task.FromResult(new CliHarnessActionResult { Ok = ok, Message = ok ? output : null, Error = ok ? null : output });
    }

    public Task<CliHarnessActionResult> HarnessUpdateAsync(CliHarnessActionRequest request, CancellationToken cancellationToken) =>
        HarnessInstallAsync(request, cancellationToken);

    internal static string? FindExe(string name)
    {
        if (Path.IsPathRooted(name))
        {
            return File.Exists(name) ? name : null;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string[] exts = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir.Trim(), name + ext);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static (bool Ok, string Output) RunQuick(string exe, IReadOnlyList<string> args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return (false, "failed to start process");
            }

            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(10_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (false, "timed out");
            }

            var combined = string.IsNullOrWhiteSpace(stdout) ? stderr : stdout;
            return (proc.ExitCode == 0, combined.Trim());
        }
        catch (Exception e)
        {
            return (false, e.Message);
        }
    }
}
