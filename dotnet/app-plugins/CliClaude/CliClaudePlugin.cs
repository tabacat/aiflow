using System.Diagnostics;
using System.Text.Json.Nodes;
using Aiflow.Plugin;
using Aiflow.Plugin.Cli;

namespace CliClaude;

public sealed class CliClaudePlugin : IAppPlugin, ICliIntegration
{
    public Task StartAsync(IPluginContext context, CancellationToken stopping)
    {
        context.Api<ICliHost>().Register(this);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<CliDetectResult> DetectAsync(CliDetectRequest request, CancellationToken cancellationToken)
    {
        var exe = FindExe(request.ExecutableOverride ?? "claude");
        if (exe is null)
        {
            return Task.FromResult(new CliDetectResult { Installed = false, SignedIn = false });
        }

        var (okVer, verOut) = RunQuick(exe, ["--version"]);
        var (okAuth, _) = RunQuick(exe, ["auth", "status"]);
        return Task.FromResult(new CliDetectResult
        {
            Installed = true,
            SignedIn = okAuth,
            Executable = exe,
            Version = okVer ? verOut.Split('\n')[0].Trim() : null,
            Error = okVer ? null : verOut,
            Models = ["opus", "sonnet", "haiku"],
            DefaultModel = "sonnet",
        });
    }

    public Task<CliModelsResult> ModelsAsync(CliModelsRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new CliModelsResult
        {
            DefaultModel = "sonnet",
            Models =
            [
                new CliModelInfo { Id = "opus", Name = "Opus", Efforts = ["low", "medium", "high", "max"] },
                new CliModelInfo { Id = "sonnet", Name = "Sonnet", Efforts = ["low", "medium", "high", "max"] },
                new CliModelInfo { Id = "haiku", Name = "Haiku", Efforts = ["low", "medium", "high"] },
            ],
        });

    public Task<CliLaunchResult> PrepareSessionAsync(CliSessionRequest request, CancellationToken cancellationToken)
    {
        var exe = FindExe(request.ExecutableOverride ?? "claude");
        if (exe is null)
        {
            return Task.FromResult(new CliLaunchResult { Error = "claude is not installed" });
        }

        var pluginDir = Path.GetDirectoryName(typeof(CliClaudePlugin).Assembly.Location) ?? AppContext.BaseDirectory;
        var adapterScript = Path.Combine(pluginDir, "adapter", "claude-adapter.mjs");
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["BUN_BE_BUN"] = "1" };
        if (request.ExtraEnv is not null)
        {
            foreach (var (k, v) in request.ExtraEnv)
            {
                env[k] = v;
            }
        }

        var holderExe = Environment.GetEnvironmentVariable("AIFLOW_HOLDER_EXE") ?? "aiflow-holder";
        return Task.FromResult(new CliLaunchResult
        {
            Harness = "adapter",
            AdapterArgv = [holderExe, adapterScript],
            AdapterConfig = new JsonObject
            {
                ["claude_exe"] = exe,
                ["model"] = request.Model,
                ["effort"] = request.Effort,
                ["agent"] = request.Agent,
                ["system_prompt"] = request.SystemPrompt,
                ["access"] = request.Access,
            },
            Model = request.Model,
            Effort = request.Effort,
            Agent = request.Agent,
            IdleMinutes = request.IdleMinutes,
            Env = env,
        });
    }

    public Task<CliLaunchResult> PrepareReviewAsync(CliReviewRequest request, CancellationToken cancellationToken) =>
        PrepareSessionAsync(new CliSessionRequest
        {
            WorkFolder = request.WorkFolder,
            Role = "reviewer",
            Model = request.Model,
            Effort = request.Effort,
            Agent = request.Agent,
            Access = "read",
            SystemPrompt = request.SystemPrompt,
            Preface = request.Preface,
            PromptDir = request.PromptDir,
            JobDir = request.JobDir,
            AiflowExe = request.AiflowExe,
            ExecutableOverride = request.ExecutableOverride,
            McpServers = request.McpServers,
            ExtraEnv = request.ExtraEnv,
        }, cancellationToken);

    public Task<CliHarnessStatus> HarnessStatusAsync(CliHarnessRequest request, CancellationToken cancellationToken)
    {
        if (request.HarnessId == "claude-desktop")
        {
            var cfgPath = ClaudeDesktopConfigPath();
            var exists = cfgPath is not null && File.Exists(cfgPath);
            var hasAiflow = exists && File.ReadAllText(cfgPath!).Contains("\"aiflow\"", StringComparison.Ordinal);
            return Task.FromResult(new CliHarnessStatus
            {
                HarnessId = request.HarnessId,
                Installed = hasAiflow,
                UpToDate = hasAiflow,
                Path = cfgPath,
            });
        }

        var exe = FindExe("claude");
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
        });
    }

    public Task<CliHarnessActionResult> McpInstallAsync(CliMcpInstallRequest request, CancellationToken cancellationToken)
    {
        var aiflowExe = request.AiflowExe ?? "aiflow";
        if (request.Target == "claude-desktop")
        {
            var cfgPath = ClaudeDesktopConfigPath();
            if (cfgPath is null)
            {
                return Task.FromResult(new CliHarnessActionResult { Ok = false, Error = "Claude Desktop config directory not found" });
            }

            Directory.CreateDirectory(Path.GetDirectoryName(cfgPath)!);
            var root = File.Exists(cfgPath) ? JsonNode.Parse(File.ReadAllText(cfgPath)) as JsonObject ?? [] : [];
            var servers = root["mcpServers"] as JsonObject ?? [];
            servers["aiflow"] = new JsonObject
            {
                ["command"] = aiflowExe,
                ["args"] = new JsonArray("mcp"),
            };
            root["mcpServers"] = servers;
            File.WriteAllText(cfgPath, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            return Task.FromResult(new CliHarnessActionResult { Ok = true, Path = cfgPath, Message = $"Updated {cfgPath}" });
        }

        var exe = FindExe("claude");
        if (exe is null)
        {
            return Task.FromResult(new CliHarnessActionResult { Ok = false, Error = "claude is not installed" });
        }

        var (ok, output) = RunQuick(exe, ["mcp", "add", "--transport", "stdio", "--scope", "user", "aiflow", "--", aiflowExe, "mcp"]);
        return Task.FromResult(new CliHarnessActionResult { Ok = ok, Message = ok ? output : null, Error = ok ? null : output });
    }

    private static string? ClaudeDesktopConfigPath()
    {
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return string.IsNullOrEmpty(appData) ? null : Path.Combine(appData, "Claude", "claude_desktop_config.json");
        }

        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return string.IsNullOrEmpty(home) ? null : Path.Combine(home, "Library", "Application Support", "Claude", "claude_desktop_config.json");
        }

        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(xdg, "Claude", "claude_desktop_config.json");
    }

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
