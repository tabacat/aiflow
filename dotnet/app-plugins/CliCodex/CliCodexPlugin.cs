using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Plugin;
using Aiflow.Plugin.Cli;

namespace CliCodex;

public sealed partial class CliCodexPlugin : IAppPlugin, ICliIntegration
{
    private static readonly string[] ValidEfforts = ["minimal", "low", "medium", "high", "xhigh"];
    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Func<string, IReadOnlyList<string>, string?, int, CancellationToken, Task<(int Code, string Stdout, string Stderr)>> _run;
    private readonly Func<string, string?> _which;
    private readonly Func<IReadOnlyList<string>, string, CancellationToken, Task<CliLimitsResult>> _readLimits;
    private readonly string _pluginFolder;

    public CliCodexPlugin()
        : this(RunProcessAsync, Which, (argv, cwd, ct) => CodexSessionAdapter.ReadLimitsAsync(argv, cwd, null, ct), null)
    {
    }

    internal CliCodexPlugin(
        Func<string, IReadOnlyList<string>, string?, int, CancellationToken, Task<(int Code, string Stdout, string Stderr)>> run,
        Func<string, string?> which,
        Func<IReadOnlyList<string>, string, CancellationToken, Task<CliLimitsResult>>? readLimits = null,
        string? pluginFolder = null)
    {
        _run = run;
        _which = which;
        _readLimits = readLimits ?? ((argv, cwd, ct) => CodexSessionAdapter.ReadLimitsAsync(argv, cwd, null, ct));
        _pluginFolder = pluginFolder ?? Path.GetDirectoryName(typeof(CliCodexPlugin).Assembly.Location) ?? AppContext.BaseDirectory;
    }

    public Task StartAsync(IPluginContext context, CancellationToken stopping)
    {
        context.Api<ICliHost>().Register(this);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken stopping) => Task.CompletedTask;

    public async Task<CliDetectResult> DetectAsync(CliDetectRequest request, CancellationToken cancellationToken)
    {
        var program = ResolveProgram(request.ExecutableOverride);
        if (program is null)
        {
            return new CliDetectResult
            {
                Installed = false,
                SignedIn = false,
                Error = "codex is not installed",
            };
        }

        var (_, verOut, verErr) = await RunProgramAsync(program, ["--version"], request.WorkFolder, 15_000, cancellationToken).ConfigureAwait(false);
        var version = FirstLine(verOut) ?? FirstLine(verErr);
        var (loginCode, _, _) = await RunProgramAsync(program, ["login", "status"], request.WorkFolder, 15_000, cancellationToken).ConfigureAwait(false);

        return new CliDetectResult
        {
            Installed = true,
            SignedIn = loginCode == 0,
            Version = version,
            Executable = program[0],
        };
    }

    public Task<CliLoginResult> LoginAsync(CliLoginRequest request, CancellationToken cancellationToken)
    {
        var program = ResolveProgram(request.ExecutableOverride);
        if (program is null)
        {
            return Task.FromResult(new CliLoginResult { Ok = false, Error = "codex is not installed" });
        }

        return Task.FromResult(new CliLoginResult
        {
            Ok = true,
            Command = [.. program, "login"],
        });
    }

    public async Task<CliLaunchResult> PrepareSessionAsync(CliSessionRequest request, CancellationToken cancellationToken)
    {
        var program = ResolveProgram(request.ExecutableOverride);
        if (program is null)
        {
            return new CliLaunchResult { Error = "codex is not installed" };
        }

        var (_, verOut, verErr) = await RunProgramAsync(program, ["--version"], request.WorkFolder, 15_000, cancellationToken).ConfigureAwait(false);
        var version = FirstLine(verOut) ?? FirstLine(verErr);
        var effort = ValidEfforts.Contains(request.Effort ?? string.Empty, StringComparer.Ordinal) ? request.Effort : null;
        var jobDir = request.JobDir ?? Path.Combine(Path.GetTempPath(), "takt-codex-" + request.SessionId);
        Directory.CreateDirectory(jobDir);

        var thread = BuildThreadParams(request, jobDir);
        var turn = new JsonObject();
        if (effort is not null)
        {
            turn["effort"] = effort;
        }

        var serveArgv = new JsonArray([.. program.Select(p => (JsonNode?)p), "app-server"]);
        var aiflowArgv = request.AiflowArgv is { Count: > 0 } ? request.AiflowArgv : [request.AiflowExe ?? "takt"];

        return new CliLaunchResult
        {
            Harness = "adapter",
            AdapterArgv = [.. aiflowArgv, "cli-adapter", "--folder", _pluginFolder, "--entry", "CliCodex.dll"],
            AdapterConfig = new JsonObject
            {
                ["name"] = "Codex",
                ["serve_argv"] = serveArgv,
                ["codex"] = new JsonObject
                {
                    ["thread"] = thread,
                    ["turn"] = turn,
                },
            },
            Env = request.ExtraEnv is not null ? new Dictionary<string, string>(request.ExtraEnv, StringComparer.Ordinal) : null,
            Model = request.Model,
            Effort = effort,
            Version = version,
            IdleMinutes = request.IdleMinutes,
            PromptDir = request.PromptDir ?? jobDir,
        };
    }

    public Task<CliLaunchResult> PrepareReviewAsync(CliReviewRequest request, CancellationToken cancellationToken)
    {
        var program = ResolveProgram(request.ExecutableOverride);
        if (program is null)
        {
            return Task.FromResult(new CliLaunchResult { Error = "codex is not installed" });
        }

        var effort = ValidEfforts.Contains(request.Effort ?? string.Empty, StringComparer.Ordinal) ? request.Effort : null;
        var thread = new JsonObject
        {
            ["cwd"] = request.WorkFolder,
            ["sandbox"] = "read-only",
            ["approvalPolicy"] = "never",
            ["ephemeral"] = true,
        };
        if (request.Model is { Length: > 0 })
        {
            thread["model"] = request.Model;
        }

        if (request.SystemPrompt is { Length: > 0 })
        {
            thread["developerInstructions"] = request.SystemPrompt;
        }

        var turn = new JsonObject();
        if (effort is not null)
        {
            turn["effort"] = effort;
        }

        var serveArgv = new JsonArray([.. program.Select(p => (JsonNode?)p), "app-server"]);
        var aiflowArgv = request.AiflowArgv is { Count: > 0 } ? request.AiflowArgv : [request.AiflowExe ?? "takt"];

        return Task.FromResult(new CliLaunchResult
        {
            Harness = "adapter",
            AdapterArgv = [.. aiflowArgv, "cli-adapter", "--folder", _pluginFolder, "--entry", "CliCodex.dll"],
            AdapterConfig = new JsonObject
            {
                ["name"] = "Codex",
                ["serve_argv"] = serveArgv,
                ["codex"] = new JsonObject
                {
                    ["thread"] = thread,
                    ["turn"] = turn,
                },
            },
            Env = request.ExtraEnv is not null ? new Dictionary<string, string>(request.ExtraEnv, StringComparer.Ordinal) : null,
            Model = request.Model,
            Effort = effort,
            PromptDir = request.PromptDir ?? request.JobDir,
        });
    }

    public Task<CliHookInResult> HookInAsync(CliHookInRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(CodexHookHelper.TranslateIn(request));

    public Task<CliHookOutResult> HookOutAsync(CliHookOutRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(CodexHookHelper.TranslateOut(request));

    public async Task<CliHarnessStatus> HarnessStatusAsync(CliHarnessRequest request, CancellationToken cancellationToken)
    {
        var availableVersion = ReadPluginVersion();
        var program = ResolveProgram(null);
        if (program is null)
        {
            return new CliHarnessStatus { HarnessId = request.HarnessId, Installed = false, AvailableVersion = availableVersion };
        }

        var (code, stdout, _) = await RunProgramAsync(program, ["plugin", "list", "--marketplace", "takt-local", "--json"], null, 10_000, cancellationToken).ConfigureAwait(false);
        if (code != 0)
        {
            return new CliHarnessStatus { HarnessId = request.HarnessId, Installed = false, AvailableVersion = availableVersion };
        }

        try
        {
            if (JsonNode.Parse(stdout) is JsonObject doc && doc["installed"] is JsonArray installed)
            {
                foreach (var item in installed.OfType<JsonObject>())
                {
                    if (item["name"]?.GetValue<string>() == "takt" && item["marketplaceName"]?.GetValue<string>() == "takt-local")
                    {
                        var stagedRoot = StagedCodexRoot();
                        var ver = item["version"]?.GetValue<string>();
                        if (string.IsNullOrEmpty(ver))
                        {
                            var stampPath = Path.Combine(stagedRoot, "takt", "takt-version");
                            if (File.Exists(stampPath))
                            {
                                ver = File.ReadAllText(stampPath, Encoding.UTF8).Trim();
                            }
                        }

                        return new CliHarnessStatus
                        {
                            HarnessId = request.HarnessId,
                            Installed = true,
                            UpToDate = string.Equals(ver, availableVersion, StringComparison.Ordinal),
                            InstalledVersion = string.IsNullOrEmpty(ver) ? null : ver,
                            AvailableVersion = availableVersion,
                            Path = stagedRoot,
                        };
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return new CliHarnessStatus { HarnessId = request.HarnessId, Installed = false, UpToDate = false, AvailableVersion = availableVersion };
    }

    public Task<CliHarnessActionResult> HarnessInstallAsync(CliHarnessActionRequest request, CancellationToken cancellationToken) =>
        InstallOrUpdateHarnessAsync(request, cancellationToken);

    public Task<CliHarnessActionResult> HarnessUpdateAsync(CliHarnessActionRequest request, CancellationToken cancellationToken) =>
        InstallOrUpdateHarnessAsync(request, cancellationToken);

    public async Task<CliLimitsResult?> LimitsAsync(CliLimitsRequest request, CancellationToken cancellationToken)
    {
        var program = ResolveProgram(request.ExecutableOverride);
        if (program is null)
        {
            return new CliLimitsResult { Provider = "codex", State = "unavailable", Source = "codex_app_server", Error = "codex is not installed" };
        }

        var cwd = !string.IsNullOrWhiteSpace(request.Home) && Directory.Exists(request.Home)
            ? request.Home
            : Environment.CurrentDirectory;
        CliLimitsResult result;
        try
        {
            result = await _readLimits([.. program, "app-server"], cwd, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return new CliLimitsResult
            {
                Provider = "codex",
                State = "unavailable",
                Source = "codex_app_server",
                Error = e.Message,
            };
        }

        if (result.State == "ok" && !string.IsNullOrWhiteSpace(request.Home))
        {
            result = MergeSessionWindows(result, request.Home);
        }

        return result;
    }

    private static CliLimitsResult MergeSessionWindows(CliLimitsResult read, string home)
    {
        var hostedDir = Path.Combine(home, "sessions", "hosted");
        if (!Directory.Exists(hostedDir))
        {
            return read;
        }

        var readAt = !string.IsNullOrWhiteSpace(read.FetchedAt)
            && DateTimeOffset.TryParse(read.FetchedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
            ? dt
            : DateTimeOffset.MinValue;

        var seen = new Dictionary<string, (CliLimitWindow Window, DateTimeOffset At)>(StringComparer.Ordinal);
        try
        {
            foreach (var file in Directory.GetFiles(hostedDir, "*.json"))
            {
                try
                {
                    if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject rec || rec["tool"]?.GetValue<string>() != "codex")
                    {
                        continue;
                    }

                    if (rec["adapter_state"]?["rate_limits"] is not JsonObject rl)
                    {
                        continue;
                    }

                    foreach (var (id, node) in rl)
                    {
                        if (node is not JsonObject wObj)
                        {
                            continue;
                        }

                        var atStr = wObj["at"]?.GetValueKind() == JsonValueKind.String ? wObj["at"]!.GetValue<string>() : null;
                        if (atStr is null || !DateTimeOffset.TryParse(atStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
                        {
                            continue;
                        }

                        if (wObj["percent"] is not JsonValue pv || pv.GetValueKind() != JsonValueKind.Number || !pv.TryGetValue(out double pct))
                        {
                            continue;
                        }

                        var resetsSec = wObj["resets_at"] is JsonValue rv && rv.GetValueKind() == JsonValueKind.Number && rv.TryGetValue(out long r) ? r : 0;
                        if (!seen.TryGetValue(id, out var existing) || at > existing.At)
                        {
                            seen[id] = (new CliLimitWindow
                            {
                                Key = id,
                                UsedPercent = Math.Clamp(pct, 0, 100),
                                ResetsAt = resetsSec > 0 ? DateTimeOffset.FromUnixTimeSeconds(resetsSec).UtcDateTime.ToString("O", CultureInfo.InvariantCulture) : null,
                                NotStarted = pct <= 0 && resetsSec <= 0,
                            }, at);
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                {
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        if (seen.Count == 0)
        {
            return read;
        }

        var merged = new List<CliLimitWindow>(read.Windows.Count);
        foreach (var w in read.Windows)
        {
            if (seen.TryGetValue(w.Key, out var newer) && newer.At > readAt)
            {
                merged.Add(newer.Window);
            }
            else
            {
                merged.Add(w);
            }
        }

        return read with { Windows = merged };
    }

    private async Task<CliHarnessActionResult> InstallOrUpdateHarnessAsync(CliHarnessActionRequest request, CancellationToken ct)
    {
        var program = ResolveProgram(null);
        if (program is null)
        {
            return new CliHarnessActionResult { Ok = false, Changed = false, Error = "codex is not installed" };
        }

        var version = ReadPluginVersion();
        var stagedRoot = StagedCodexRoot();
        var stagedPlugin = Path.Combine(stagedRoot, "takt");
        if (Directory.Exists(stagedRoot))
        {
            Directory.Delete(stagedRoot, recursive: true);
        }

        Directory.CreateDirectory(stagedPlugin);

        var assetsDir = Path.Combine(_pluginFolder, "harness");
        if (Directory.Exists(assetsDir))
        {
            CopyDirectory(assetsDir, stagedRoot);
        }

        if (request.SharedAssetsDir is { Length: > 0 } shared && Directory.Exists(shared))
        {
            var srcSkills = Path.Combine(shared, "skills");
            if (Directory.Exists(srcSkills))
            {
                CopyDirectory(srcSkills, Path.Combine(stagedPlugin, "skills"));
            }

            var srcTaktMd = Path.Combine(shared, "TAKT.md");
            if (File.Exists(srcTaktMd))
            {
                File.Copy(srcTaktMd, Path.Combine(stagedPlugin, "TAKT.md"), overwrite: true);
            }
        }

        var manifestPath = Path.Combine(stagedPlugin, ".codex-plugin", "plugin.json");
        if (File.Exists(manifestPath) && JsonNode.Parse(File.ReadAllText(manifestPath, Encoding.UTF8)) is JsonObject manifest)
        {
            manifest["version"] = version;
            File.WriteAllText(manifestPath, manifest.ToJsonString(IndentedJson).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n", new UTF8Encoding(false));
        }

        var aiflowArgv = request.AiflowArgv is { Count: > 0 } ? request.AiflowArgv : [request.AiflowExe ?? "takt"];
        var mcpPath = Path.Combine(stagedPlugin, "mcp.json");
        if (File.Exists(mcpPath))
        {
            var mcpObj = new JsonObject
            {
                ["mcpServers"] = new JsonObject
                {
                    ["takt"] = new JsonObject
                    {
                        ["command"] = aiflowArgv[0],
                        ["args"] = new JsonArray([.. aiflowArgv.Skip(1).Select(a => (JsonNode?)a), "mcp"]),
                    },
                },
            };
            File.WriteAllText(mcpPath, mcpObj.ToJsonString(IndentedJson).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n", new UTF8Encoding(false));
        }

        File.WriteAllText(Path.Combine(stagedPlugin, "takt-version"), version + "\n", new UTF8Encoding(false));

        var (mpCode, _, mpErr) = await RunProgramAsync(program, ["plugin", "marketplace", "add", stagedRoot], null, 30_000, ct).ConfigureAwait(false);
        if (mpCode != 0)
        {
            return new CliHarnessActionResult
            {
                Ok = false,
                Changed = false,
                Error = string.IsNullOrWhiteSpace(mpErr) ? "codex plugin marketplace add failed" : mpErr.Trim(),
            };
        }

        var (addCode, _, addErr) = await RunProgramAsync(program, ["plugin", "add", "takt@takt-local", "--json"], null, 30_000, ct).ConfigureAwait(false);
        return new CliHarnessActionResult
        {
            Ok = addCode == 0,
            Changed = addCode == 0,
            Path = stagedRoot,
            Message = addCode == 0 ? $"Installed Takt plugin into Codex from {stagedRoot}" : null,
            Error = addCode == 0 ? null : string.IsNullOrWhiteSpace(addErr) ? "codex plugin add failed" : addErr.Trim(),
        };
    }

    private static JsonObject BuildThreadParams(CliSessionRequest request, string jobDir)
    {
        var full = request.PermissionMode == "bypassPermissions";
        var config = new JsonObject();
        if (!full)
        {
            config["sandbox_workspace_write.network_access"] = true;
            var writable = new List<string> { jobDir };
            if (request.AdditionalDirs is { Count: > 0 })
            {
                writable.AddRange(request.AdditionalDirs);
            }

            config["sandbox_workspace_write.writable_roots"] = new JsonArray([.. writable.Distinct(StringComparer.Ordinal).Select(d => (JsonNode?)d)]);
        }

        if (request.Window is > 0)
        {
            config["model_auto_compact_token_limit"] = request.Window.Value;
        }

        var aiflowArgv = request.AiflowArgv is { Count: > 0 } ? request.AiflowArgv
            : request.AiflowExe is { Length: > 0 } ? [request.AiflowExe]
            : null;
        if (aiflowArgv is not null)
        {
            config["mcp_servers.takt.command"] = aiflowArgv[0];
            config["mcp_servers.takt.args"] = new JsonArray([.. aiflowArgv.Skip(1).Select(a => (JsonNode?)a), "mcp"]);

            if (request.McpServers is { Count: > 0 })
            {
                config["mcp_servers.takt.enabled"] = false;
                foreach (var srv in request.McpServers)
                {
                    config[$"mcp_servers.{srv.Name}.command"] = srv.Command;
                    config[$"mcp_servers.{srv.Name}.args"] = new JsonArray([.. srv.Args.Select(a => (JsonNode?)a)]);
                    if (srv.Env is { Count: > 0 })
                    {
                        var envObj = new JsonObject();
                        foreach (var (k, v) in srv.Env)
                        {
                            envObj[k] = v;
                        }

                        config[$"mcp_servers.{srv.Name}.env"] = envObj;
                    }

                    config[$"mcp_servers.{srv.Name}.startup_timeout_sec"] = 30;
                    if (srv.TimeoutSeconds is > 0)
                    {
                        config[$"mcp_servers.{srv.Name}.tool_timeout_sec"] = srv.TimeoutSeconds.Value;
                    }

                    config[$"mcp_servers.{srv.Name}.default_tools_approval_mode"] = "approve";
                }
            }

            config["hooks"] = BuildHooks(aiflowArgv);
        }

        var thread = new JsonObject
        {
            ["cwd"] = request.WorkFolder,
            ["sandbox"] = full ? "danger-full-access" : "workspace-write",
            ["approvalPolicy"] = full ? "never" : "on-request",
            ["config"] = config,
        };
        if (request.Model is { Length: > 0 })
        {
            thread["model"] = request.Model;
        }

        if (request.SystemPrompt is { Length: > 0 })
        {
            thread["developerInstructions"] = request.SystemPrompt;
        }

        return thread;
    }

    private static JsonObject BuildHooks(IReadOnlyList<string> aiflowArgv)
    {
        var cmdPrefix = string.Join(' ', aiflowArgv.Select(Quote));
        JsonObject HookEntry(string hookName, string? matcher = null)
        {
            var entry = new JsonObject
            {
                ["hooks"] = new JsonArray(new JsonObject
                {
                    ["type"] = "command",
                    ["command"] = $"{cmdPrefix} hook {hookName} --cli codex",
                    ["timeout"] = 10,
                }),
            };
            if (matcher is not null)
            {
                entry["matcher"] = matcher;
            }

            return entry;
        }

        const string toolsMatcher = "Bash|shell|apply_patch|Edit|Write";
        return new JsonObject
        {
            ["PreToolUse"] = new JsonArray(HookEntry("search-guard", toolsMatcher)),
            ["PostToolUse"] = new JsonArray(HookEntry("inbox"), HookEntry("search-guard", toolsMatcher)),
            ["UserPromptSubmit"] = new JsonArray(HookEntry("prompt")),
            ["Stop"] = new JsonArray(HookEntry("inbox")),
        };
    }

    private static string Quote(string arg) =>
        arg.Contains(' ') || arg.Contains('"') ? $"\"{arg.Replace("\"", "\\\"", StringComparison.Ordinal)}\"" : arg;

    private IReadOnlyList<string>? ResolveProgram(string? overrideExe)
    {
        var exe = !string.IsNullOrWhiteSpace(overrideExe) ? overrideExe.Trim() : _which("codex");
        if (string.IsNullOrWhiteSpace(exe))
        {
            return null;
        }

        if (OperatingSystem.IsWindows() && Path.GetExtension(exe).ToLowerInvariant() is ".cmd" or ".bat" or ".ps1")
        {
            var dir = Path.GetDirectoryName(exe);
            if (dir is not null)
            {
                var pkgDir = Path.Combine(dir, "node_modules", "@openai", "codex");
                var script = Path.Combine(pkgDir, "bin", "codex.js");
                var pkgJson = Path.Combine(pkgDir, "package.json");
                if (File.Exists(pkgJson))
                {
                    try
                    {
                        if (JsonNode.Parse(File.ReadAllText(pkgJson)) is JsonObject pkg && pkg["bin"] is JsonObject bin
                            && bin["codex"]?.GetValue<string>() is { Length: > 0 } rel)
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

    private string ReadPluginVersion()
    {
        var path = Path.Combine(_pluginFolder, "plugin.json");
        try
        {
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is JsonObject obj
                && obj["version"]?.GetValueKind() == JsonValueKind.String
                && obj["version"]!.GetValue<string>() is { Length: > 0 } v)
            {
                return v;
            }
        }
        catch (Exception)
        {
        }

        return "1.0.0";
    }

    internal static string StagedCodexRoot()
    {
        var env = Environment.GetEnvironmentVariable("TAKT_HOME");
        if (string.IsNullOrWhiteSpace(env))
        {
            env = Environment.GetEnvironmentVariable("AIFLOW_HOME");
        }

        var home = !string.IsNullOrWhiteSpace(env)
            ? env.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".takt");
        return Path.Combine(home, "plugins", "codex");
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.GetDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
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
}
