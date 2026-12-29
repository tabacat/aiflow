using System.Diagnostics;
using System.Text.Json.Nodes;
using Aiflow.Plugin;
using Aiflow.Plugin.Cli;

namespace CliCodex;

public sealed class CliCodexPlugin : IAppPlugin, ICliIntegration
{
    public Task StartAsync(IPluginContext context, CancellationToken stopping)
    {
        context.Api<ICliHost>().Register(this);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<CliDetectResult> DetectAsync(CliDetectRequest request, CancellationToken cancellationToken)
    {
        var exe = FindExe(request.ExecutableOverride ?? "codex");
        if (exe is null)
        {
            return Task.FromResult(new CliDetectResult { Installed = false, SignedIn = false });
        }

        var (okVer, verOut) = RunQuick(exe, ["--version"]);
        var (okLogin, _) = RunQuick(exe, ["login", "status"]);
        return Task.FromResult(new CliDetectResult
        {
            Installed = true,
            SignedIn = okLogin,
            Executable = exe,
            Version = okVer ? verOut.Split('\n')[0].Trim() : null,
            Error = okVer ? null : verOut,
        });
    }

    public Task<CliLaunchResult> PrepareSessionAsync(CliSessionRequest request, CancellationToken cancellationToken)
    {
        var exe = FindExe(request.ExecutableOverride ?? "codex");
        if (exe is null)
        {
            return Task.FromResult(new CliLaunchResult { Error = "codex is not installed" });
        }

        var pluginDir = Path.GetDirectoryName(typeof(CliCodexPlugin).Assembly.Location) ?? AppContext.BaseDirectory;
        var aiflowExe = request.AiflowExe ?? "aiflow";
        return Task.FromResult(new CliLaunchResult
        {
            Harness = "adapter",
            AdapterArgv = [aiflowExe, "cli-adapter", "--folder", pluginDir, "--entry", "CliCodex.dll"],
            AdapterConfig = new JsonObject
            {
                ["serve_argv"] = new JsonArray(exe, "app-server"),
                ["model"] = request.Model,
                ["effort"] = request.Effort,
            },
            Model = request.Model,
            Effort = request.Effort,
            Preface = request.Preface,
            IdleMinutes = request.IdleMinutes,
            Env = request.ExtraEnv,
        });
    }

    public Task<CliLaunchResult> PrepareReviewAsync(CliReviewRequest request, CancellationToken cancellationToken) =>
        PrepareSessionAsync(new CliSessionRequest
        {
            WorkFolder = request.WorkFolder,
            Role = "reviewer",
            Model = request.Model,
            Effort = request.Effort,
            Access = "read",
            SystemPrompt = request.SystemPrompt,
            Preface = request.Preface,
            AiflowExe = request.AiflowExe,
            ExecutableOverride = request.ExecutableOverride,
            ExtraEnv = request.ExtraEnv,
        }, cancellationToken);

    public Task<CliHookInResult> HookInAsync(CliHookInRequest request, CancellationToken cancellationToken)
    {
        var node = JsonNode.Parse(request.PayloadJson) as JsonObject ?? [];
        if (!string.IsNullOrEmpty(request.SessionId))
        {
            node["session_id"] = request.SessionId;
        }

        var tool = (string?)node["tool_name"];
        if (tool is "shell" or "local_shell" or "exec_command" or "container.exec" or "unified_exec")
        {
            node["tool_name"] = "Bash";
        }
        else if (tool == "apply_patch")
        {
            node["tool_name"] = "Edit";
        }

        return Task.FromResult(new CliHookInResult
        {
            CanonicalEvent = request.Event,
            CanonicalJson = node.ToJsonString(),
            PassThrough = false,
        });
    }

    public Task<CliHookOutResult> HookOutAsync(CliHookOutRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new CliHookOutResult { OutputJson = request.CanonicalResultJson, ExitCode = 0 });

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
