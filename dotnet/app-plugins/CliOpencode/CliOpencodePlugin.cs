using System.Diagnostics;
using System.Text.Json.Nodes;
using Aiflow.Plugin;
using Aiflow.Plugin.Cli;

namespace CliOpencode;

public sealed class CliOpencodePlugin : IAppPlugin, ICliIntegration
{
    public Task StartAsync(IPluginContext context, CancellationToken stopping)
    {
        context.Api<ICliHost>().Register(this);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<CliDetectResult> DetectAsync(CliDetectRequest request, CancellationToken cancellationToken)
    {
        var exe = FindExe(request.ExecutableOverride ?? "opencode");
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

    public Task<CliModelsResult> ModelsAsync(CliModelsRequest request, CancellationToken cancellationToken)
    {
        var exe = FindExe(request.ExecutableOverride ?? "opencode");
        if (exe is null)
        {
            return Task.FromResult(new CliModelsResult { Error = "opencode is not installed" });
        }

        var (ok, output) = RunQuick(exe, ["models"]);
        if (!ok)
        {
            return Task.FromResult(new CliModelsResult { Error = output });
        }

        var models = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Contains('/'))
            .Distinct(StringComparer.Ordinal)
            .Select(id => new CliModelInfo { Id = id, Name = id })
            .ToList();

        return Task.FromResult(new CliModelsResult { Models = models });
    }

    public Task<CliLaunchResult> PrepareSessionAsync(CliSessionRequest request, CancellationToken cancellationToken)
    {
        var exe = FindExe(request.ExecutableOverride ?? "opencode");
        if (exe is null)
        {
            return Task.FromResult(new CliLaunchResult { Error = "opencode is not installed" });
        }

        var pluginDir = Path.GetDirectoryName(typeof(CliOpencodePlugin).Assembly.Location) ?? AppContext.BaseDirectory;
        var aiflowExe = request.AiflowExe ?? "aiflow";
        return Task.FromResult(new CliLaunchResult
        {
            Harness = "adapter",
            AdapterArgv = [aiflowExe, "cli-adapter", "--folder", pluginDir, "--entry", "CliOpencode.dll"],
            AdapterConfig = new JsonObject
            {
                ["serve_argv"] = new JsonArray(exe, "serve", "--port", "0"),
                ["model"] = request.Model,
                ["effort"] = request.Effort,
                ["agent"] = request.Agent,
                ["access"] = request.Access,
            },
            Model = request.Model,
            Effort = request.Effort,
            Agent = request.Agent,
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
            Agent = request.Agent,
            Access = "read",
            SystemPrompt = request.SystemPrompt,
            Preface = request.Preface,
            AiflowExe = request.AiflowExe,
            ExecutableOverride = request.ExecutableOverride,
            ExtraEnv = request.ExtraEnv,
        }, cancellationToken);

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
