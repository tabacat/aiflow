using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Plugin;
using Aiflow.Plugin.Cli;

namespace CliClaude;

public sealed partial class CliClaudePlugin : IAppPlugin, ICliIntegration
{
    public const string MinVersion = "2.1.354";

    private static readonly string[] FixedModels = ["opus", "sonnet", "haiku", "fable"];

    private static readonly string[] SessionVariables =
    [
        "TAKT_SESSION",
        "AIFLOW_SESSION",
        "TAKT_CO_AUTHOR",
        "AIFLOW_CO_AUTHOR",
        "CLAUDECODE",
        "CLAUDE_CODE_CHILD_SESSION",
        "CLAUDE_CODE_ENTRYPOINT",
        "CLAUDE_CODE_MESSAGING_SOCKET",
        "CLAUDE_CODE_MESSAGING_TOKEN",
        "CLAUDE_CODE_SESSION_ID",
        "CLAUDE_EFFORT",
        "CLAUDE_PID",
    ];

    private static readonly string[] DeniedGit =
    [
        "add", "apply", "branch", "checkout", "cherry-pick", "clean", "commit", "fetch", "merge", "pull", "push", "rebase", "reset",
        "restore", "revert", "rm", "stash", "switch", "tag", "worktree",
    ];

    private static readonly string[] DeniedPr = ["checkout", "close", "comment", "create", "edit", "merge", "ready", "reopen", "review"];

    private static readonly string[] ReadDenied =
    [
        "Bash", "BashOutput", "KillShell", "PowerShell", "REPL", "Monitor", "Edit", "MultiEdit", "Write", "NotebookEdit", "WebFetch", "WebSearch",
        "Task", "Agent", "Skill", "Workflow", "SendMessage", "ToolSearch", "LSP", "ListMcpResourcesTool", "ReadMcpResourceTool", "EnterWorktree",
        "ExitWorktree", "CronCreate", "CronDelete", "ScheduleWakeup", "RemoteTrigger", "PushNotification", "Artifact", "AskUserQuestion",
        "mcp__plugin_takt_takt",
    ];

    private static readonly string[] ReviewerTools =
    [
        "Read",
        "Grep",
        "Glob",
        "Bash(git diff:*)",
        "Bash(git log:*)",
        "Bash(git show:*)",
        "Bash(gh pr view:*)",
        "Bash(gh pr diff:*)",
    ];

    private static readonly string[] ReviewerDenied =
    [
        "Edit", "Write", "NotebookEdit", "PowerShell", "Bash(takt:*)", "Bash(gh api:*)", "Bash(gh workflow:*)", "Bash(git *--output*)",
        .. DeniedGit.Select(c => $"Bash(git {c}:*)"), .. DeniedPr.Select(c => $"Bash(gh pr {c}:*)"),
    ];

    private readonly Func<string, IReadOnlyList<string>, string?, int, CancellationToken, Task<(int Code, string Stdout, string Stderr)>> _run;
    private readonly Func<string, string?> _which;
    private readonly Func<string, bool> _isTrusted;
    private readonly ClaudeHarnessHelper _harness;
    private readonly ClaudeLimitsHelper _limits;
    private string _pluginFolder = Path.GetDirectoryName(typeof(CliClaudePlugin).Assembly.Location) ?? AppContext.BaseDirectory;

    public CliClaudePlugin()
        : this(RunProcessAsync, Which, f => ClaudeTrustHelper.Accepted(f), null, null)
    {
    }

    internal CliClaudePlugin(
        Func<string, IReadOnlyList<string>, string?, int, CancellationToken, Task<(int Code, string Stdout, string Stderr)>> run,
        Func<string, string?> which,
        Func<string, bool> isTrusted,
        ClaudeHarnessHelper? harness = null,
        ClaudeLimitsHelper? limits = null,
        string? pluginFolder = null)
    {
        _run = run;
        _which = which;
        _isTrusted = isTrusted;
        _harness = harness ?? new ClaudeHarnessHelper(run, which);
        _limits = limits ?? new ClaudeLimitsHelper();
        if (pluginFolder is not null)
        {
            _pluginFolder = pluginFolder;
        }
    }

    public Task StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        context.Api<ICliHost>().Register(this);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task<CliDetectResult> DetectAsync(CliDetectRequest request, CancellationToken cancellationToken)
    {
        var program = ResolveProgram(request.ExecutableOverride);
        if (program is null)
        {
            return new CliDetectResult
            {
                Installed = false,
                SignedIn = false,
                Models = FixedModels,
                Error = "claude is not installed",
            };
        }

        var exe = program[0];
        var (verCode, verOut, verErr) = await RunProgramAsync(program, ["--version"], request.WorkFolder, 15_000, cancellationToken).ConfigureAwait(false);
        var verLine = FirstLine(verOut) ?? FirstLine(verErr);
        var version = ExtractSemver(verLine);
        string? versionError = null;
        if (verCode != 0 || version is null)
        {
            versionError = $"could not determine claude version (minimum {MinVersion})";
        }
        else if (CompareVersion(version, MinVersion) < 0)
        {
            versionError = $"Claude Code {version} is too old (minimum {MinVersion}): run `claude update`";
        }

        var (authCode, authOut, _) = await RunProgramAsync(program, ["auth", "status"], request.WorkFolder, 15_000, cancellationToken).ConfigureAwait(false);
        var signedIn = authCode == 0;
        string? account = null;
        string? plan = null;
        if (signedIn && !string.IsNullOrWhiteSpace(authOut))
        {
            try
            {
                if (JsonNode.Parse(authOut) is JsonObject authObj)
                {
                    account = authObj["email"]?.GetValue<string>() ?? authObj["account"]?.GetValue<string>();
                    plan = authObj["subscriptionType"]?.GetValue<string>() ?? authObj["plan"]?.GetValue<string>();
                }
            }
            catch (JsonException)
            {
            }
        }

        return new CliDetectResult
        {
            Installed = true,
            SignedIn = signedIn,
            Version = version ?? verLine,
            Executable = exe,
            Account = account,
            Plan = plan,
            Error = versionError,
            Models = FixedModels,
        };
    }

    public async Task<CliLaunchCheckResult> CheckLaunchAsync(CliLaunchCheckRequest request, CancellationToken cancellationToken)
    {
        var program = ResolveProgram(request.ExecutableOverride);
        if (program is null)
        {
            return new CliLaunchCheckResult { Ok = false, Error = "claude is not installed" };
        }

        var (verCode, verOut, verErr) = await RunProgramAsync(program, ["--version"], request.WorkFolder, 15_000, cancellationToken).ConfigureAwait(false);
        var version = ExtractSemver(FirstLine(verOut) ?? FirstLine(verErr));
        if (verCode != 0 || version is null || CompareVersion(version, MinVersion) < 0)
        {
            return new CliLaunchCheckResult
            {
                Ok = false,
                Error = $"Claude Code {version ?? "unknown"} is too old (minimum {MinVersion}): run `claude update`",
            };
        }

        if (!request.FixedLaunch && !string.IsNullOrWhiteSpace(request.WorkFolder) && !_isTrusted(request.WorkFolder))
        {
            return new CliLaunchCheckResult
            {
                Ok = false,
                Trusted = false,
                Code = "untrusted",
                Error = ClaudeTrustHelper.Refused(request.WorkFolder),
            };
        }

        return new CliLaunchCheckResult { Ok = true, Trusted = true };
    }

    public Task<CliModelsResult> ModelsAsync(CliModelsRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new CliModelsResult
        {
            Models = [.. FixedModels.Select(id => new CliModelInfo { Id = id })],
        });

    public Task<CliLoginResult> LoginAsync(CliLoginRequest request, CancellationToken cancellationToken)
    {
        var program = ResolveProgram(request.ExecutableOverride);
        if (program is null)
        {
            return Task.FromResult(new CliLoginResult { Ok = false, Error = "claude is not installed" });
        }

        return Task.FromResult(new CliLoginResult
        {
            Ok = true,
            Command = [.. program, "auth", "login"],
        });
    }

    public async Task<CliLaunchResult> PrepareSessionAsync(CliSessionRequest request, CancellationToken cancellationToken)
    {
        var program = ResolveProgram(request.ExecutableOverride);
        if (program is null)
        {
            return new CliLaunchResult { Error = "claude is not installed" };
        }

        var adapterScript = Path.Combine(_pluginFolder, "adapter", "claude-adapter.mjs");
        if (string.IsNullOrWhiteSpace(request.HolderExe))
        {
            return new CliLaunchResult { Error = "takt-holder executable is required for CliClaude adapter" };
        }

        var (verCode, verOut, verErr) = await RunProgramAsync(program, ["--version"], request.WorkFolder, 15_000, cancellationToken).ConfigureAwait(false);
        var version = ExtractSemver(FirstLine(verOut) ?? FirstLine(verErr));
        if (verCode != 0 || version is null || CompareVersion(version, MinVersion) < 0)
        {
            return new CliLaunchResult
            {
                Error = $"Claude Code {version ?? "unknown"} is too old (minimum {MinVersion}): run `claude update`",
            };
        }

        var jobDir = request.JobDir ?? Path.Combine(Path.GetTempPath(), "takt-claude-" + request.SessionId);
        Directory.CreateDirectory(Path.Combine(jobDir, "tmp"));

        var env = BuildSessionEnv(request.ExtraEnv, jobDir);
        env["BUN_BE_BUN"] = "1";

        var settingsEnv = new JsonObject { ["CLAUDE_CODE_FORK_SUBAGENT"] = "0" };
        if (ResolveCacheTtl(request.Extra, request.CacheTtl) is { Length: > 0 } ttl)
        {
            settingsEnv["CLAUDE_CODE_PROMPT_CACHE_TTL"] = ttl;
            settingsEnv["TAKT_CACHE_TTL"] = ttl;
        }

        var settings = new JsonObject { ["env"] = settingsEnv };
        var claude = new JsonObject
        {
            ["settings"] = settings,
            ["permissionMode"] = request.PermissionMode ?? "default",
        };

        var dirs = new List<string> { jobDir };
        if (request.AdditionalDirs is { Count: > 0 })
        {
            dirs.AddRange(request.AdditionalDirs);
        }

        claude["additionalDirectories"] = new JsonArray([.. dirs.Distinct(StringComparer.Ordinal).Select(d => (JsonNode?)d)]);

        if (request.Agent is { Length: > 0 })
        {
            claude["agent"] = request.Agent;
        }

        if (request.SystemPrompt is { Length: > 0 } sys)
        {
            claude["systemPrompt"] = new JsonObject
            {
                ["type"] = "preset",
                ["preset"] = "claude_code",
                ["append"] = sys,
            };
        }

        var window = request.Window ?? request.WindowDefault;
        if (window is > 0)
        {
            claude["autocompact"] = window.Value;
        }

        if (request.McpServers is { Count: > 0 })
        {
            var mcpServers = new JsonObject();
            var allowedTools = new JsonArray();
            foreach (var srv in request.McpServers)
            {
                var srvEnv = new JsonObject();
                if (srv.Env is not null)
                {
                    foreach (var (k, v) in srv.Env)
                    {
                        srvEnv[k] = v;
                    }
                }

                var entry = new JsonObject
                {
                    ["type"] = "stdio",
                    ["command"] = srv.Command,
                    ["args"] = new JsonArray([.. srv.Args.Select(a => (JsonNode?)a)]),
                    ["env"] = srvEnv,
                    ["alwaysLoad"] = true,
                };
                if (srv.TimeoutSeconds is > 0)
                {
                    entry["timeout"] = srv.TimeoutSeconds.Value * 1000L;
                }

                mcpServers[srv.Name] = entry;
                allowedTools.Add($"mcp__{srv.Name}");
            }

            claude["mcpServers"] = mcpServers;
            claude["allowedTools"] = allowedTools;
            env["MAX_MCP_OUTPUT_TOKENS"] = "200000";

            if (request.Access == "read")
            {
                claude["permissionMode"] = "dontAsk";
                claude["tools"] = new JsonArray("Read", "Grep", "Glob");
                claude["disallowedTools"] = new JsonArray([.. ReadDenied.Select(d => (JsonNode?)d)]);
                claude["settingSources"] = new JsonArray();
                claude["strictMcpConfig"] = true;
                claude.Remove("additionalDirectories");
                env["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1";
                env["ENABLE_TOOL_SEARCH"] = "false";
            }
            else if (request.Access == "write")
            {
                claude["disallowedTools"] = new JsonArray("mcp__plugin_takt_takt");
            }
        }

        var adapterConfig = new JsonObject
        {
            ["name"] = "Claude Code",
            ["claude_argv"] = new JsonArray([.. program.Select(p => (JsonNode?)p)]),
            ["claude"] = claude,
        };

        return new CliLaunchResult
        {
            Harness = "adapter",
            AdapterArgv = [request.HolderExe, adapterScript],
            AdapterConfig = adapterConfig,
            Env = env,
            Model = request.Model,
            Effort = request.Effort,
            Agent = request.Agent,
            Mode = request.PermissionMode,
            Version = version,
            IdleMinutes = request.IdleMinutes,
            PromptDir = request.PromptDir ?? jobDir,
        };
    }

    public async Task<CliLaunchResult> PrepareReviewAsync(CliReviewRequest request, CancellationToken cancellationToken)
    {
        var program = ResolveProgram(request.ExecutableOverride);
        if (program is null)
        {
            return new CliLaunchResult { Error = "claude is not installed" };
        }

        if (string.IsNullOrWhiteSpace(request.HolderExe))
        {
            return new CliLaunchResult { Error = "takt-holder executable is required for CliClaude adapter" };
        }

        var (verCode, verOut, verErr) = await RunProgramAsync(program, ["--version"], request.WorkFolder, 15_000, cancellationToken).ConfigureAwait(false);
        var version = ExtractSemver(FirstLine(verOut) ?? FirstLine(verErr));
        if (verCode != 0 || version is null || CompareVersion(version, MinVersion) < 0)
        {
            return new CliLaunchResult
            {
                Error = $"Claude Code {version ?? "unknown"} is too old (minimum {MinVersion}): run `claude update`",
            };
        }

        var jobDir = request.JobDir ?? Path.Combine(Path.GetTempPath(), "takt-claude-review-" + (request.SessionId ?? Guid.NewGuid().ToString("N")[..8]));
        Directory.CreateDirectory(jobDir);

        var env = BuildSessionEnv(request.ExtraEnv, jobDir);
        env["BUN_BE_BUN"] = "1";
        env["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "1";
        if (ResolveCacheTtl(request.Extra, request.CacheTtl) is { Length: > 0 } ttl)
        {
            env["CLAUDE_CODE_PROMPT_CACHE_TTL"] = ttl;
        }

        var claude = new JsonObject
        {
            ["permissionMode"] = "dontAsk",
            ["allowedTools"] = new JsonArray([.. ReviewerTools.Select(t => (JsonNode?)t)]),
            ["settings"] = new JsonObject
            {
                ["permissions"] = new JsonObject
                {
                    ["deny"] = new JsonArray([.. ReviewerDenied.Select(d => (JsonNode?)d)]),
                },
            },
            ["settingSources"] = new JsonArray(),
            ["strictMcpConfig"] = true,
        };

        if (request.SystemPrompt is { Length: > 0 } sys)
        {
            claude["systemPrompt"] = new JsonObject
            {
                ["type"] = "preset",
                ["preset"] = "claude_code",
                ["append"] = sys,
            };
        }

        if (request.AdditionalDirs is { Count: > 0 })
        {
            claude["additionalDirectories"] = new JsonArray([.. request.AdditionalDirs.Select(d => (JsonNode?)d)]);
        }

        var adapterScript = Path.Combine(_pluginFolder, "adapter", "claude-adapter.mjs");
        return new CliLaunchResult
        {
            Harness = "adapter",
            AdapterArgv = [request.HolderExe, adapterScript],
            AdapterConfig = new JsonObject
            {
                ["name"] = "Claude Code",
                ["claude_argv"] = new JsonArray([.. program.Select(p => (JsonNode?)p)]),
                ["claude"] = claude,
            },
            Env = env,
            Model = request.Model,
            Effort = request.Effort,
            Agent = request.Agent,
            Version = version,
            PromptDir = request.PromptDir ?? jobDir,
        };
    }

    public Task<CliHarnessStatus> HarnessStatusAsync(CliHarnessRequest request, CancellationToken cancellationToken) =>
        _harness.StatusAsync(request, cancellationToken);

    public Task<CliHarnessActionResult> HarnessUpdateAsync(CliHarnessActionRequest request, CancellationToken cancellationToken) =>
        _harness.UpdateAsync(request, cancellationToken);

    public Task<CliHarnessActionResult> McpInstallAsync(CliMcpInstallRequest request, CancellationToken cancellationToken) =>
        _harness.InstallMcpAsync(request, cancellationToken);

    public async Task<CliLimitsResult?> LimitsAsync(CliLimitsRequest request, CancellationToken cancellationToken) =>
        await _limits.ReadAsync(request, cancellationToken).ConfigureAwait(false);

    private static string? ResolveCacheTtl(JsonObject? extra, string? fallback)
    {
        if (extra?["cache_ttl"] is JsonValue v && v.GetValueKind() == JsonValueKind.String
            && v.GetValue<string>() is { Length: > 0 } fromExtra)
        {
            return fromExtra;
        }

        return fallback is { Length: > 0 } ? fallback : null;
    }

    private static Dictionary<string, string> BuildSessionEnv(IReadOnlyDictionary<string, string>? extraEnv, string jobDir)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var v in SessionVariables)
        {
            env[v] = string.Empty;
        }

        if (extraEnv is not null)
        {
            foreach (var (k, v) in extraEnv)
            {
                env[k] = v;
            }
        }

        env["CLAUDE_JOB_DIR"] = jobDir;
        env["PLAYWRIGHT_MCP_HEADLESS"] = "true";

        var currentPath = env.TryGetValue("PATH", out var p) && !string.IsNullOrEmpty(p)
            ? p
            : Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        env["PATH"] = CleanPath(currentPath);
        return env;
    }

    internal static string CleanPath(string rawPath)
    {
        if (string.IsNullOrEmpty(rawPath))
        {
            return rawPath;
        }

        var parts = rawPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var kept = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (PluginBinRegex().IsMatch(part))
            {
                continue;
            }

            if (seen.Add(part))
            {
                kept.Add(part);
            }
        }

        return string.Join(Path.PathSeparator, kept);
    }

    private IReadOnlyList<string>? ResolveProgram(string? overrideExe)
    {
        var exe = !string.IsNullOrWhiteSpace(overrideExe) ? overrideExe.Trim() : _which("claude");
        if (string.IsNullOrWhiteSpace(exe))
        {
            return null;
        }

        if (OperatingSystem.IsWindows() && Path.GetExtension(exe).ToLowerInvariant() is ".cmd" or ".bat" or ".ps1")
        {
            var dir = Path.GetDirectoryName(exe);
            if (dir is not null)
            {
                var pkgDir = Path.Combine(dir, "node_modules", "@anthropic-ai", "claude-code");
                var script = Path.Combine(pkgDir, "cli.js");
                var pkgJson = Path.Combine(pkgDir, "package.json");
                if (File.Exists(pkgJson))
                {
                    try
                    {
                        if (JsonNode.Parse(File.ReadAllText(pkgJson)) is JsonObject pkg && pkg["bin"] is JsonObject bin
                            && bin["claude"]?.GetValue<string>() is { Length: > 0 } rel)
                        {
                            script = Path.GetFullPath(Path.Combine(pkgDir, rel));
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                    {
                    }
                }

                if (File.Exists(script))
                {
                    if (Path.GetExtension(script).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        return [script];
                    }

                    var beside = Path.Combine(dir, "node.exe");
                    var node = File.Exists(beside) ? beside : _which("node");
                    if (node is not null)
                    {
                        return [node, script];
                    }
                }
            }
        }

        return [exe];
    }

    private Task<(int Code, string Stdout, string Stderr)> RunProgramAsync(
        IReadOnlyList<string> program, IReadOnlyList<string> extraArgs, string? cwd, int timeoutMs, CancellationToken ct) =>
        _run(program[0], [.. program.Skip(1), .. extraArgs], cwd, timeoutMs, ct);

    internal static string? ExtractSemver(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var m = SemverRegex().Match(text);
        return m.Success ? m.Value : null;
    }

    internal static int CompareVersion(string a, string b)
    {
        var pa = a.Split('.');
        var pb = b.Split('.');
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var va = i < pa.Length && int.TryParse(pa[i], out var na) ? na : 0;
            var vb = i < pb.Length && int.TryParse(pb[i], out var nb) ? nb : 0;
            if (va != vb)
            {
                return va.CompareTo(vb);
            }
        }

        return 0;
    }

    private static string? FirstLine(string? text) =>
        text?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();

    private static string? Which(string name)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
        {
            return null;
        }

        var exts = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT;.COM").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = dir.Trim().Trim('"');
            if (trimmed.Length == 0)
            {
                continue;
            }

            foreach (var ext in exts)
            {
                var candidate = Path.Combine(trimmed, name.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? name : name + ext);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunProcessAsync(
        string exe, IReadOnlyList<string> args, string? cwd, int timeoutMs, CancellationToken ct)
    {
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = !string.IsNullOrWhiteSpace(cwd) && Directory.Exists(cwd) ? cwd : Environment.CurrentDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            proc.StartInfo.ArgumentList.Add(arg);
        }

        proc.StartInfo.Environment["CLAUDECODE"] = string.Empty;
        proc.StartInfo.Environment.Remove("BUN_BE_BUN");

        try
        {
            if (!proc.Start())
            {
                return (-1, string.Empty, "failed to start process");
            }
        }
        catch (Exception e)
        {
            return (-1, string.Empty, e.Message);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);
        var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return (proc.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
            }

            return (-1, string.Empty, "process timed out");
        }
    }

    [GeneratedRegex(@"[\\/]plugins[\\/]cache[\\/][^\\/]+[\\/](?:takt|aiflow)[\\/][^\\/]+[\\/]bin[\\/]?$", RegexOptions.IgnoreCase)]
    private static partial Regex PluginBinRegex();

    [GeneratedRegex(@"\d+\.\d+\.\d+")]
    private static partial Regex SemverRegex();
}
