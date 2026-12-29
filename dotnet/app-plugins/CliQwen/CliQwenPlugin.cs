using System.Diagnostics;
using System.Text.Json.Nodes;
using Aiflow.Plugin;
using Aiflow.Plugin.Cli;

namespace CliQwen;

public sealed class CliQwenPlugin : IAppPlugin, ICliIntegration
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
        var exe = FindExe(request.ExecutableOverride ?? "qwen");
        if (exe is null)
        {
            return Task.FromResult(new CliDetectResult { Installed = false, SignedIn = false });
        }

        var (ok, output) = RunQuick(exe, ["--version"]);
        return Task.FromResult(new CliDetectResult
        {
            Installed = true,
            SignedIn = ok,
            Executable = exe,
            Version = ok ? output.Split('\n')[0].Trim() : null,
            Error = ok ? null : output,
        });
    }

    public Task<CliLaunchResult> PrepareSessionAsync(CliSessionRequest request, CancellationToken cancellationToken)
    {
        var exe = FindExe(request.ExecutableOverride ?? "qwen");
        if (exe is null)
        {
            return Task.FromResult(new CliLaunchResult { Error = "qwen is not installed" });
        }

        var argv = new List<string> { exe, "--acp", "--approval-mode", "yolo" };
        if (!string.IsNullOrWhiteSpace(request.Model))
        {
            argv.Add("--model");
            argv.Add(request.Model);
        }

        return Task.FromResult(new CliLaunchResult
        {
            Harness = "acp",
            ServeArgv = argv,
            Acp = new CliAcpLaunch { AuthMethod = "openai", Steers = false, Resumes = false },
            Model = request.Model,
            Preface = request.Preface,
            IdleMinutes = request.IdleMinutes,
            McpServers = request.McpServers,
            Env = request.ExtraEnv,
        });
    }

    public Task<CliLaunchResult> PrepareReviewAsync(CliReviewRequest request, CancellationToken cancellationToken)
    {
        var exe = FindExe(request.ExecutableOverride ?? "qwen");
        if (exe is null)
        {
            return Task.FromResult(new CliLaunchResult { Error = "qwen is not installed" });
        }

        var argv = new List<string> { exe, "--acp", "--approval-mode", "plan" };
        if (!string.IsNullOrWhiteSpace(request.Model))
        {
            argv.Add("--model");
            argv.Add(request.Model);
        }

        return Task.FromResult(new CliLaunchResult
        {
            Harness = "acp",
            ServeArgv = argv,
            Acp = new CliAcpLaunch { AuthMethod = "openai", Steers = false, Resumes = false },
            Model = request.Model,
            Preface = request.Preface,
            McpServers = request.McpServers,
            Env = request.ExtraEnv,
        });
    }

    public Task<CliHookInResult> HookInAsync(CliHookInRequest request, CancellationToken cancellationToken)
    {
        var node = JsonNode.Parse(request.PayloadJson) as JsonObject ?? [];
        if (!string.IsNullOrEmpty(request.SessionId))
        {
            node["session_id"] = request.SessionId;
        }

        var tool = (string?)node["tool_name"];
        node["tool_name"] = tool switch
        {
            "run_shell_command" or "shell" => "Bash",
            "write_file" => "Write",
            "edit" or "replace" => "Edit",
            _ => tool,
        };

        return Task.FromResult(new CliHookInResult
        {
            CanonicalEvent = request.Event,
            CanonicalJson = node.ToJsonString(),
            PassThrough = false,
        });
    }

    public Task<CliHookOutResult> HookOutAsync(CliHookOutRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new CliHookOutResult { OutputJson = request.CanonicalResultJson, ExitCode = 0 });

    public Task<CliHarnessStatus> HarnessStatusAsync(CliHarnessRequest request, CancellationToken cancellationToken)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".qwen", "extensions", "aiflow");
        var installed = Directory.Exists(dir);
        return Task.FromResult(new CliHarnessStatus
        {
            HarnessId = request.HarnessId,
            Installed = installed,
            UpToDate = installed,
            AvailableVersion = _context?.Version,
            Path = installed ? dir : null,
        });
    }

    public Task<CliHarnessActionResult> HarnessInstallAsync(CliHarnessActionRequest request, CancellationToken cancellationToken)
    {
        var exe = FindExe("qwen");
        if (exe is null)
        {
            return Task.FromResult(new CliHarnessActionResult { Ok = false, Error = "qwen is not installed" });
        }

        var assets = Path.Combine(AppContext.BaseDirectory, "harness");
        var (ok, output) = RunQuick(exe, ["extensions", "install", assets]);
        return Task.FromResult(new CliHarnessActionResult { Ok = ok, Message = ok ? output : null, Error = ok ? null : output });
    }

    public Task<CliHarnessActionResult> HarnessUpdateAsync(CliHarnessActionRequest request, CancellationToken cancellationToken)
    {
        var exe = FindExe("qwen");
        if (exe is null)
        {
            return Task.FromResult(new CliHarnessActionResult { Ok = false, Error = "qwen is not installed" });
        }

        var (ok, output) = RunQuick(exe, ["extensions", "update", "aiflow"]);
        return Task.FromResult(new CliHarnessActionResult { Ok = ok, Message = ok ? output : null, Error = ok ? null : output });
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
