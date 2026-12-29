using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Plugin;
using Aiflow.Plugin.Cli;

namespace CliPi;

internal delegate Task<PiCommandOutput> PiCommandRunner(
    string executable,
    IReadOnlyList<string> args,
    string? workFolder,
    CancellationToken cancellationToken);

internal sealed record PiCommandOutput(int ExitCode, string Stdout, string Stderr);

internal static class PiProcess
{
    public static ProcessStartInfo BuildStartInfo(
        string executable,
        IReadOnlyList<string> args,
        string? workFolder,
        IReadOnlyDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (!string.IsNullOrWhiteSpace(workFolder) && Directory.Exists(workFolder))
        {
            psi.WorkingDirectory = workFolder;
        }

        if (OperatingSystem.IsWindows() && IsCmdWrapper(executable))
        {
            psi.FileName = "cmd.exe";
            var sb = new StringBuilder();
            sb.Append("/d /c \"");
            sb.Append(QuoteCmdArg(executable));
            foreach (var arg in args)
            {
                sb.Append(' ');
                sb.Append(QuoteCmdArg(arg));
            }
            sb.Append('"');
            psi.Arguments = sb.ToString();
        }
        else
        {
            psi.FileName = executable;
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }
        }

        if (env is not null)
        {
            foreach (var (key, value) in env)
            {
                psi.Environment[key] = value;
            }
        }

        return psi;
    }

    public static bool IsCmdWrapper(string path) =>
        path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

    public static string QuoteCmdArg(string value)
    {
        if (value.Length == 0)
        {
            return "\"\"";
        }

        var needsQuotes = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || ch is '"' or '&' or '|' or '<' or '>' or '^' or '%' or '(' or ')' or ';' or ',' or '=')
            {
                needsQuotes = true;
                break;
            }
        }

        if (!needsQuotes)
        {
            return value;
        }

        return "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    public static async Task<PiCommandOutput> RunAsync(
        string executable,
        IReadOnlyList<string> args,
        string? workFolder,
        CancellationToken cancellationToken)
    {
        var psi = BuildStartInfo(executable, args, workFolder);
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process '{executable}'.");

        process.StandardInput.Close();

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort process cleanup.
            }
            throw;
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return new PiCommandOutput(process.ExitCode, stdout, stderr);
    }
}

public sealed partial class CliPiPlugin : IAppPlugin, ICliIntegration
{
    private static readonly string[] ProviderApiKeyEnvVars =
    [
        "ANTHROPIC_API_KEY",
        "OPENAI_API_KEY",
        "GEMINI_API_KEY",
        "GOOGLE_API_KEY",
        "OPENROUTER_API_KEY",
        "XAI_API_KEY",
        "GROQ_API_KEY",
        "MISTRAL_API_KEY",
        "DEEPSEEK_API_KEY",
        "CEREBRAS_API_KEY",
        "AZURE_OPENAI_API_KEY",
        "AWS_ACCESS_KEY_ID",
        "AWS_PROFILE",
        "VERTEX_PROJECT",
        "GOOGLE_CLOUD_PROJECT",
        "PI_API_KEY",
    ];

    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
    };

    private readonly PiCommandRunner _runCommand;
    private readonly Func<string, string?> _getEnv;
    private readonly Func<string?, string?> _resolveExecutable;
    private readonly string _pluginDir;
    private readonly string _pluginVersion;

    public CliPiPlugin()
        : this(null, null, null, null)
    {
    }

    internal CliPiPlugin(
        PiCommandRunner? runCommand,
        Func<string, string?>? getEnv,
        Func<string?, string?>? resolveExecutable,
        string? pluginDirOverride)
    {
        _runCommand = runCommand ?? PiProcess.RunAsync;
        _getEnv = getEnv ?? Environment.GetEnvironmentVariable;
        _resolveExecutable = resolveExecutable ?? DefaultResolveExecutable;
        _pluginDir = pluginDirOverride
            ?? Path.GetDirectoryName(typeof(CliPiPlugin).Assembly.Location)
            ?? AppContext.BaseDirectory;
        _pluginVersion = ReadPluginVersion(_pluginDir);
    }

    public Task StartAsync(IPluginContext context, CancellationToken stopping)
    {
        context.Api<ICliHost>().Register(this);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task<CliDetectResult> DetectAsync(CliDetectRequest request, CancellationToken cancellationToken)
    {
        var exe = _resolveExecutable(request.ExecutableOverride);
        if (string.IsNullOrWhiteSpace(exe))
        {
            return new CliDetectResult
            {
                Installed = false,
                SignedIn = false,
                Error = "Pi CLI ('pi') was not found in PATH.",
            };
        }

        PiCommandOutput versionOutput;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            versionOutput = await _runCommand(exe, ["--version"], request.WorkFolder, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new CliDetectResult
            {
                Installed = false,
                SignedIn = false,
                Executable = exe,
                Error = $"Failed to run '{exe} --version': {ex.Message}",
            };
        }

        if (versionOutput.ExitCode != 0)
        {
            var errText = string.IsNullOrWhiteSpace(versionOutput.Stderr)
                ? versionOutput.Stdout.Trim()
                : versionOutput.Stderr.Trim();
            return new CliDetectResult
            {
                Installed = false,
                SignedIn = false,
                Executable = exe,
                Error = string.IsNullOrWhiteSpace(errText)
                    ? $"'pi --version' exited with code {versionOutput.ExitCode}."
                    : errText,
            };
        }

        var version = ParseVersion(versionOutput.Stdout);
        var agentDir = GetAgentDir(request.Home);
        var signedIn = HasLocalAuth(agentDir);
        IReadOnlyList<string>? detectedModels = null;

        if (!signedIn)
        {
            try
            {
                using var modelsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                modelsCts.CancelAfter(TimeSpan.FromSeconds(20));
                var modelsOut = await _runCommand(exe, ["--list-models"], request.WorkFolder, modelsCts.Token)
                    .ConfigureAwait(false);
                if (modelsOut.ExitCode == 0)
                {
                    var parsed = ParseModelsTable(modelsOut.Stdout);
                    if (parsed.Count > 0)
                    {
                        signedIn = true;
                        detectedModels = parsed.Select(m => m.Id).ToArray();
                    }
                }
            }
            catch
            {
                // Fallback model listing is best-effort during detection.
            }
        }

        return new CliDetectResult
        {
            Installed = true,
            SignedIn = signedIn,
            Version = version,
            Executable = exe,
            Models = detectedModels,
        };
    }

    public async Task<CliModelsResult> ModelsAsync(CliModelsRequest request, CancellationToken cancellationToken)
    {
        var exe = _resolveExecutable(request.ExecutableOverride);
        if (string.IsNullOrWhiteSpace(exe))
        {
            return new CliModelsResult
            {
                Error = "Pi CLI ('pi') was not found in PATH.",
            };
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
            var output = await _runCommand(exe, ["--list-models"], null, timeoutCts.Token)
                .ConfigureAwait(false);
            if (output.ExitCode != 0)
            {
                var err = string.IsNullOrWhiteSpace(output.Stderr) ? output.Stdout.Trim() : output.Stderr.Trim();
                return new CliModelsResult
                {
                    Error = string.IsNullOrWhiteSpace(err)
                        ? $"'pi --list-models' exited with code {output.ExitCode}."
                        : err,
                };
            }

            var models = ParseModelsTable(output.Stdout);
            return new CliModelsResult
            {
                Models = models,
                DefaultModel = models.Count > 0 ? models[0].Id : null,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new CliModelsResult
            {
                Error = $"Failed to list Pi models: {ex.Message}",
            };
        }
    }

    public Task<CliLoginResult> LoginAsync(CliLoginRequest request, CancellationToken cancellationToken)
    {
        return Task.FromResult(new CliLoginResult
        {
            Ok = false,
            Message = "Pi requires a provider name to log in. Run `pi auth login <provider>` in a terminal, start `pi` and use `/login`, or set a provider API key environment variable (e.g. ANTHROPIC_API_KEY, OPENAI_API_KEY, GEMINI_API_KEY).",
        });
    }

    public Task<CliLaunchResult> PrepareSessionAsync(CliSessionRequest request, CancellationToken cancellationToken)
    {
        var exe = _resolveExecutable(request.ExecutableOverride);
        if (string.IsNullOrWhiteSpace(exe))
        {
            return Task.FromResult(new CliLaunchResult
            {
                Error = "Pi CLI ('pi') was not found in PATH.",
            });
        }

        var aiflowExe = string.IsNullOrWhiteSpace(request.AiflowExe) ? "aiflow" : request.AiflowExe;
        var access = string.Equals(request.Access, "read", StringComparison.OrdinalIgnoreCase)
            ? "read"
            : "write";
        var sessionDir = !string.IsNullOrWhiteSpace(request.JobDir)
            ? Path.Combine(request.JobDir, "pi-sessions")
            : Path.Combine(Path.GetTempPath(), "aiflow-pi-sessions", string.IsNullOrWhiteSpace(request.SessionId) ? "default" : request.SessionId);

        var promptFile = WritePromptFileIfNeeded(
            request.SystemPrompt,
            request.PromptDir ?? request.JobDir ?? sessionDir,
            "pi-system-prompt.md");

        string? hookExtPath = null;
        if (access != "read")
        {
            var candidate = Path.Combine(_pluginDir, "adapter", "aiflow-hooks.js");
            if (File.Exists(candidate))
            {
                hookExtPath = candidate;
            }
        }

        var config = new JsonObject
        {
            ["exe"] = exe,
            ["session_dir"] = sessionDir,
            ["access"] = access,
            ["is_review"] = false,
            ["aiflow_exe"] = aiflowExe,
            ["session_id"] = request.SessionId,
        };
        if (!string.IsNullOrWhiteSpace(request.Model))
        {
            config["model"] = request.Model;
        }
        if (!string.IsNullOrWhiteSpace(request.Effort))
        {
            config["effort"] = request.Effort;
        }
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            config["system_prompt"] = request.SystemPrompt;
        }
        if (!string.IsNullOrWhiteSpace(promptFile))
        {
            config["system_prompt_file"] = promptFile;
        }
        if (!string.IsNullOrWhiteSpace(request.Preface))
        {
            config["preface"] = request.Preface;
        }
        if (!string.IsNullOrWhiteSpace(request.PromptDir))
        {
            config["prompt_dir"] = request.PromptDir;
        }
        if (!string.IsNullOrWhiteSpace(hookExtPath))
        {
            config["hook_extension_path"] = hookExtPath;
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (request.ExtraEnv is not null)
        {
            foreach (var (k, v) in request.ExtraEnv)
            {
                env[k] = v;
            }
        }
        env["AIFLOW_EXE"] = aiflowExe;
        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            env["AIFLOW_SESSION"] = request.SessionId;
        }
        if (!string.IsNullOrWhiteSpace(request.JobDir))
        {
            env["CLAUDE_JOB_DIR"] = request.JobDir;
        }

        return Task.FromResult(new CliLaunchResult
        {
            Harness = "adapter",
            AdapterArgv =
            [
                aiflowExe,
                "cli-adapter",
                "--folder",
                _pluginDir,
                "--entry",
                "CliPi.dll",
            ],
            AdapterConfig = config,
            Env = env,
            Preface = request.Preface,
            Mode = access,
            Model = request.Model,
            Effort = request.Effort,
            Agent = request.Agent,
            IdleMinutes = request.IdleMinutes,
            PromptDir = request.PromptDir,
            McpServers = request.McpServers,
        });
    }

    public Task<CliLaunchResult> PrepareReviewAsync(CliReviewRequest request, CancellationToken cancellationToken)
    {
        var exe = _resolveExecutable(request.ExecutableOverride);
        if (string.IsNullOrWhiteSpace(exe))
        {
            return Task.FromResult(new CliLaunchResult
            {
                Error = "Pi CLI ('pi') was not found in PATH.",
            });
        }

        var aiflowExe = string.IsNullOrWhiteSpace(request.AiflowExe) ? "aiflow" : request.AiflowExe;
        var sessionDir = !string.IsNullOrWhiteSpace(request.JobDir)
            ? Path.Combine(request.JobDir, "pi-review-sessions")
            : Path.Combine(Path.GetTempPath(), "aiflow-pi-review-sessions", Guid.NewGuid().ToString("N"));

        var promptFile = WritePromptFileIfNeeded(
            request.SystemPrompt,
            request.PromptDir ?? request.JobDir ?? sessionDir,
            "pi-review-system-prompt.md");

        var config = new JsonObject
        {
            ["exe"] = exe,
            ["session_dir"] = sessionDir,
            ["access"] = "read",
            ["is_review"] = true,
            ["aiflow_exe"] = aiflowExe,
        };
        if (!string.IsNullOrWhiteSpace(request.Model))
        {
            config["model"] = request.Model;
        }
        if (!string.IsNullOrWhiteSpace(request.Effort))
        {
            config["effort"] = request.Effort;
        }
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            config["system_prompt"] = request.SystemPrompt;
        }
        if (!string.IsNullOrWhiteSpace(promptFile))
        {
            config["system_prompt_file"] = promptFile;
        }
        if (!string.IsNullOrWhiteSpace(request.Preface))
        {
            config["preface"] = request.Preface;
        }
        if (!string.IsNullOrWhiteSpace(request.PromptDir))
        {
            config["prompt_dir"] = request.PromptDir;
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (request.ExtraEnv is not null)
        {
            foreach (var (k, v) in request.ExtraEnv)
            {
                env[k] = v;
            }
        }
        env["AIFLOW_EXE"] = aiflowExe;
        if (!string.IsNullOrWhiteSpace(request.JobDir))
        {
            env["CLAUDE_JOB_DIR"] = request.JobDir;
        }

        return Task.FromResult(new CliLaunchResult
        {
            Harness = "adapter",
            AdapterArgv =
            [
                aiflowExe,
                "cli-adapter",
                "--folder",
                _pluginDir,
                "--entry",
                "CliPi.dll",
            ],
            AdapterConfig = config,
            Env = env,
            Preface = request.Preface,
            Mode = "read",
            Model = request.Model,
            Effort = request.Effort,
            Agent = request.Agent,
            PromptDir = request.PromptDir,
            McpServers = request.McpServers,
        });
    }

    public Task<CliHookInResult> HookInAsync(CliHookInRequest request, CancellationToken cancellationToken)
    {
        JsonObject? payload;
        try
        {
            payload = JsonNode.Parse(request.PayloadJson) as JsonObject;
        }
        catch
        {
            return Task.FromResult(new CliHookInResult { PassThrough = true });
        }

        if (payload is null)
        {
            return Task.FromResult(new CliHookInResult { PassThrough = true });
        }

        var sessionId = request.SessionId;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            sessionId = payload["session_id"]?.GetValue<string>();
        }
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            sessionId = _getEnv("AIFLOW_SESSION");
        }

        if (!request.Plugin && string.IsNullOrWhiteSpace(sessionId))
        {
            return Task.FromResult(new CliHookInResult { PassThrough = true });
        }

        var rawToolName = payload["tool_name"]?.GetValue<string>()
            ?? payload["toolName"]?.GetValue<string>()
            ?? payload["name"]?.GetValue<string>()
            ?? "";
        var canonicalTool = MapToolName(rawToolName);

        var rawInput = payload["tool_input"] as JsonObject
            ?? payload["input"] as JsonObject
            ?? payload["args"] as JsonObject;
        var canonicalInput = rawInput is not null
            ? (JsonObject)rawInput.DeepClone()
            : new JsonObject();

        if (canonicalInput["path"] is not null && canonicalInput["file_path"] is null)
        {
            canonicalInput["file_path"] = canonicalInput["path"]!.DeepClone();
        }

        var canonical = new JsonObject
        {
            ["hook_event_name"] = "PreToolUse",
            ["tool_name"] = canonicalTool,
            ["tool_input"] = canonicalInput,
        };
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            canonical["session_id"] = sessionId;
        }
        var cwd = payload["cwd"]?.GetValue<string>() ?? request.WorkFolder;
        if (!string.IsNullOrWhiteSpace(cwd))
        {
            canonical["cwd"] = cwd;
        }

        return Task.FromResult(new CliHookInResult
        {
            CanonicalEvent = request.Event,
            CanonicalJson = canonical.ToJsonString(),
            PassThrough = false,
        });
    }

    public Task<CliHookOutResult> HookOutAsync(CliHookOutRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.CanonicalResultJson))
        {
            return Task.FromResult(new CliHookOutResult { ExitCode = 0 });
        }

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(request.CanonicalResultJson) as JsonObject;
        }
        catch
        {
            return Task.FromResult(new CliHookOutResult { ExitCode = 0 });
        }

        var hso = root?["hookSpecificOutput"] as JsonObject;
        var decision = hso?["permissionDecision"]?.GetValue<string>();
        if (string.Equals(decision, "deny", StringComparison.OrdinalIgnoreCase))
        {
            var reason = hso?["permissionDecisionReason"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(reason))
            {
                reason = "Blocked by aiflow hook.";
            }

            var output = new JsonObject
            {
                ["block"] = true,
                ["reason"] = reason,
            };
            return Task.FromResult(new CliHookOutResult
            {
                OutputJson = output.ToJsonString(),
                ExitCode = 0,
            });
        }

        return Task.FromResult(new CliHookOutResult { ExitCode = 0 });
    }

    public Task<CliHarnessStatus> HarnessStatusAsync(CliHarnessRequest request, CancellationToken cancellationToken)
    {
        var harnessId = string.IsNullOrWhiteSpace(request.HarnessId) ? "pi" : request.HarnessId;
        var agentDir = GetAgentDir(null);
        var skillPath = Path.Combine(agentDir, "skills", "aiflow", "SKILL.md");
        var extPath = Path.Combine(agentDir, "extensions", "aiflow.js");
        var stampPath = Path.Combine(agentDir, "skills", "aiflow", ".aiflow-version");

        var installed = File.Exists(skillPath) && File.Exists(extPath);
        string? installedVersion = null;
        if (File.Exists(stampPath))
        {
            installedVersion = File.ReadAllText(stampPath, Encoding.UTF8).Trim();
        }

        var upToDate = installed && string.Equals(installedVersion, _pluginVersion, StringComparison.Ordinal);

        return Task.FromResult(new CliHarnessStatus
        {
            HarnessId = harnessId,
            Installed = installed,
            UpToDate = upToDate,
            InstalledVersion = installedVersion,
            AvailableVersion = _pluginVersion,
            Path = agentDir,
        });
    }

    public Task<CliHarnessActionResult> HarnessInstallAsync(CliHarnessActionRequest request, CancellationToken cancellationToken)
        => InstallOrUpdateHarnessAsync(request, isUpdate: false);

    public Task<CliHarnessActionResult> HarnessUpdateAsync(CliHarnessActionRequest request, CancellationToken cancellationToken)
        => InstallOrUpdateHarnessAsync(request, isUpdate: true);

    public Task<CliHarnessActionResult> McpInstallAsync(CliMcpInstallRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var aiflowExe = string.IsNullOrWhiteSpace(request.AiflowExe) ? "aiflow" : request.AiflowExe;
            var mcpPath = string.Equals(request.Target, "project", StringComparison.OrdinalIgnoreCase) &&
                          !string.IsNullOrWhiteSpace(request.ProjectFolder)
                ? Path.Combine(request.ProjectFolder, ".pi", "mcp.json")
                : Path.Combine(GetAgentDir(null), "mcp.json");

            MergeMcpConfig(mcpPath, aiflowExe);
            return Task.FromResult(new CliHarnessActionResult
            {
                Ok = true,
                Path = mcpPath,
                Message = $"Updated Pi MCP configuration at {mcpPath}.",
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult(new CliHarnessActionResult
            {
                Ok = false,
                Error = ex.Message,
            });
        }
    }

    private Task<CliHarnessActionResult> InstallOrUpdateHarnessAsync(CliHarnessActionRequest request, bool isUpdate)
    {
        try
        {
            var agentDir = GetAgentDir(null);
            var aiflowExe = string.IsNullOrWhiteSpace(request.AiflowExe) ? "aiflow" : request.AiflowExe;
            var sourceSkillDir = Path.Combine(_pluginDir, "harness", "skills", "aiflow");
            var sourceExtPath = Path.Combine(_pluginDir, "harness", "extensions", "aiflow.js");

            if (!Directory.Exists(sourceSkillDir) || !File.Exists(sourceExtPath))
            {
                return Task.FromResult(new CliHarnessActionResult
                {
                    Ok = false,
                    Error = $"Bundled Pi harness assets are missing under '{Path.Combine(_pluginDir, "harness")}'.",
                });
            }

            var targetSkillDir = Path.Combine(agentDir, "skills", "aiflow");
            CopyDirectory(sourceSkillDir, targetSkillDir);
            File.WriteAllText(Path.Combine(targetSkillDir, ".aiflow-version"), _pluginVersion, new UTF8Encoding(false));

            var targetExtDir = Path.Combine(agentDir, "extensions");
            Directory.CreateDirectory(targetExtDir);
            File.Copy(sourceExtPath, Path.Combine(targetExtDir, "aiflow.js"), overwrite: true);

            MergeMcpConfig(Path.Combine(agentDir, "mcp.json"), aiflowExe);

            var verb = isUpdate ? "Updated" : "Installed";
            return Task.FromResult(new CliHarnessActionResult
            {
                Ok = true,
                Path = agentDir,
                Message = $"{verb} Pi aiflow harness ({_pluginVersion}) in {agentDir}.",
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult(new CliHarnessActionResult
            {
                Ok = false,
                Error = ex.Message,
            });
        }
    }

    private static void CopyDirectory(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var subDir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectory(subDir, Path.Combine(targetDir, Path.GetFileName(subDir)));
        }
    }

    private static void MergeMcpConfig(string mcpPath, string aiflowExe)
    {
        var dir = Path.GetDirectoryName(mcpPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        JsonObject root;
        if (File.Exists(mcpPath))
        {
            var existing = File.ReadAllText(mcpPath, Encoding.UTF8);
            root = string.IsNullOrWhiteSpace(existing)
                ? new JsonObject()
                : JsonNode.Parse(existing) as JsonObject
                    ?? throw new InvalidOperationException($"Existing MCP config '{mcpPath}' is not a JSON object.");
        }
        else
        {
            root = new JsonObject();
        }

        if (root["mcpServers"] is not JsonObject servers)
        {
            servers = new JsonObject();
            root["mcpServers"] = servers;
        }

        servers["aiflow"] = new JsonObject
        {
            ["command"] = aiflowExe,
            ["args"] = new JsonArray("mcp"),
        };
        servers["aiflow-lsp"] = new JsonObject
        {
            ["command"] = aiflowExe,
            ["args"] = new JsonArray("lsp-mcp", "--plugin"),
        };

        File.WriteAllText(mcpPath, root.ToJsonString(IndentedJson) + "\n", new UTF8Encoding(false));
    }

    private string GetAgentDir(string? homeOverride)
    {
        var configured = _getEnv("PI_CODING_AGENT_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var trimmed = configured.Trim();
            if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
            {
                var home = homeOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return Path.GetFullPath(Path.Combine(home, trimmed[2..]));
            }
            return Path.GetFullPath(trimmed);
        }

        var userHome = !string.IsNullOrWhiteSpace(homeOverride)
            ? homeOverride
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(userHome, ".pi", "agent");
    }

    private bool HasLocalAuth(string agentDir)
    {
        if (HasNonEmptyAuthJson(Path.Combine(agentDir, "auth.json")))
        {
            return true;
        }

        if (HasModelsJsonApiKey(Path.Combine(agentDir, "models.json")))
        {
            return true;
        }

        foreach (var envVar in ProviderApiKeyEnvVars)
        {
            if (!string.IsNullOrWhiteSpace(_getEnv(envVar)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasNonEmptyAuthJson(string authPath)
    {
        if (!File.Exists(authPath))
        {
            return false;
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(authPath, Encoding.UTF8)) is not JsonObject obj)
            {
                return false;
            }

            foreach (var (_, value) in obj)
            {
                if (value is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                {
                    return true;
                }
                if (value is JsonObject entry && HasAnyNonEmptyString(entry))
                {
                    return true;
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private static bool HasModelsJsonApiKey(string modelsPath)
    {
        if (!File.Exists(modelsPath))
        {
            return false;
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(modelsPath, Encoding.UTF8)) is not JsonObject obj)
            {
                return false;
            }

            if (obj["apiKey"] is JsonValue topKey && topKey.TryGetValue<string>(out var tk) && !string.IsNullOrWhiteSpace(tk))
            {
                return true;
            }

            if (obj["providers"] is JsonObject providers)
            {
                foreach (var (_, value) in providers)
                {
                    if (value is JsonObject p &&
                        p["apiKey"] is JsonValue pk &&
                        pk.TryGetValue<string>(out var key) &&
                        !string.IsNullOrWhiteSpace(key))
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    private static bool HasAnyNonEmptyString(JsonObject obj)
    {
        foreach (var (_, value) in obj)
        {
            if (value is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
            {
                return true;
            }
        }
        return false;
    }

    private static string? WritePromptFileIfNeeded(string? promptText, string targetDir, string fileName)
    {
        if (string.IsNullOrWhiteSpace(promptText))
        {
            return null;
        }

        Directory.CreateDirectory(targetDir);
        var path = Path.Combine(targetDir, fileName);
        File.WriteAllText(path, promptText, new UTF8Encoding(false));
        return path;
    }

    internal static string MapToolName(string rawToolName) =>
        rawToolName.Trim().ToLowerInvariant() switch
        {
            "bash" => "Bash",
            "write" => "Write",
            "edit" => "Edit",
            "read" => "Read",
            "grep" => "Grep",
            "find" => "Glob",
            "ls" => "Glob",
            "send_message" or "sendmessage" => "SendMessage",
            _ => rawToolName,
        };

    internal static string? ParseVersion(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        var match = SemverRegex().Match(stdout);
        return match.Success ? match.Value : stdout.Trim().Split('\n')[0].Trim();
    }

    internal static IReadOnlyList<CliModelInfo> ParseModelsTable(string stdout)
    {
        var results = new List<CliModelInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return results;
        }

        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("---") || line.StartsWith("==="))
            {
                continue;
            }

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                continue;
            }

            // Skip table header line such as "provider  model  context  max-out  thinking  images".
            if (parts.Length >= 2 &&
                parts[0].Equals("provider", StringComparison.OrdinalIgnoreCase) &&
                parts[1].Equals("model", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string id;
            int startMetaIndex;
            if (parts[0].Contains('/', StringComparison.Ordinal))
            {
                id = parts[0];
                startMetaIndex = 1;
            }
            else if (parts.Length >= 2)
            {
                id = $"{parts[0]}/{parts[1]}";
                startMetaIndex = 2;
            }
            else
            {
                continue;
            }

            if (!seen.Add(id))
            {
                continue;
            }

            int? contextWindow = null;
            for (var i = startMetaIndex; i < parts.Length; i++)
            {
                var parsedCtx = TryParseTokenCount(parts[i]);
                if (parsedCtx is not null)
                {
                    contextWindow = parsedCtx;
                    break;
                }
            }

            results.Add(new CliModelInfo
            {
                Id = id,
                Name = id,
                ContextWindow = contextWindow,
            });
        }

        return results;
    }

    private static int? TryParseTokenCount(string token)
    {
        var t = token.Trim().Replace(",", "", StringComparison.Ordinal);
        if (t.Length < 2)
        {
            return null;
        }

        if (t.EndsWith('K') || t.EndsWith('k'))
        {
            if (double.TryParse(t[..^1], System.Globalization.CultureInfo.InvariantCulture, out var k) && k > 0)
            {
                return (int)Math.Round(k * 1000);
            }
            return null;
        }

        if (t.EndsWith('M') || t.EndsWith('m'))
        {
            if (double.TryParse(t[..^1], System.Globalization.CultureInfo.InvariantCulture, out var m) && m > 0)
            {
                return (int)Math.Round(m * 1_000_000);
            }
            return null;
        }

        if (int.TryParse(t, System.Globalization.CultureInfo.InvariantCulture, out var exact) && exact >= 1024)
        {
            return exact;
        }

        return null;
    }

    private string? DefaultResolveExecutable(string? executableOverride)
    {
        if (!string.IsNullOrWhiteSpace(executableOverride))
        {
            if (File.Exists(executableOverride))
            {
                return Path.GetFullPath(executableOverride);
            }
            if (Path.IsPathRooted(executableOverride))
            {
                return null;
            }
            return FindInPath(executableOverride);
        }

        var found = FindInPath("pi");
        if (found is not null)
        {
            return found;
        }

        if (OperatingSystem.IsWindows())
        {
            var appData = _getEnv("APPDATA");
            if (!string.IsNullOrWhiteSpace(appData))
            {
                var npmCmd = Path.Combine(appData, "npm", "pi.cmd");
                if (File.Exists(npmCmd))
                {
                    return npmCmd;
                }
            }
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var candidates = OperatingSystem.IsWindows()
                ? new[]
                {
                    Path.Combine(userProfile, ".local", "bin", "pi.exe"),
                    Path.Combine(userProfile, ".pi", "bin", "pi.exe"),
                }
                : new[]
                {
                    Path.Combine(userProfile, ".local", "bin", "pi"),
                    Path.Combine(userProfile, ".npm-global", "bin", "pi"),
                };
            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private string? FindInPath(string command)
    {
        var pathEnv = _getEnv("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        var extensions = OperatingSystem.IsWindows()
            ? (Path.HasExtension(command) ? new[] { "" } : new[] { ".cmd", ".exe", ".bat", "" })
            : new[] { "" };

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = dir.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            foreach (var ext in extensions)
            {
                var candidate = Path.Combine(trimmed, command + ext);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static string ReadPluginVersion(string pluginDir)
    {
        var manifestPath = Path.Combine(pluginDir, "plugin.json");
        if (!File.Exists(manifestPath))
        {
            return "1.0.0";
        }

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(manifestPath, Encoding.UTF8)) as JsonObject;
            var version = root?["version"]?.GetValue<string>();
            return string.IsNullOrWhiteSpace(version) ? "1.0.0" : version.Trim();
        }
        catch
        {
            return "1.0.0";
        }
    }

    [GeneratedRegex(@"\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?", RegexOptions.CultureInvariant)]
    private static partial Regex SemverRegex();
}
