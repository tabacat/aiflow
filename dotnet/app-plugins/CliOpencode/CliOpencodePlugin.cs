using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Plugin;
using Aiflow.Plugin.Cli;

namespace CliOpencode;

public sealed partial class CliOpencodePlugin : IAppPlugin, ICliIntegration
{
    private const string GoUsageUrl = "https://opencode.ai/inference/go/v1/usage";
    private const int ModelsCacheSeconds = 600;
    private static readonly TimeSpan NotStartedSlack = TimeSpan.FromMinutes(2);
    private static readonly string[] ValidEfforts = ["low", "medium", "high"];
    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly ConcurrentDictionary<string, string> VersionCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, bool> VariantCache = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, (DateTimeOffset At, CliModelsResult Result)> _modelsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, IReadOnlyList<string>, string?, int, CancellationToken, Task<(int Code, string Stdout, string Stderr)>> _run;
    private readonly Func<string, string?> _which;
    private readonly Func<HttpMessageHandler>? _httpFactory;
    private readonly TimeProvider _clock;
    private readonly string _pluginFolder;

    public CliOpencodePlugin()
        : this(RunProcessAsync, Which, null, null, null)
    {
    }

    internal CliOpencodePlugin(
        Func<string, IReadOnlyList<string>, string?, int, CancellationToken, Task<(int Code, string Stdout, string Stderr)>> run,
        Func<string, string?> which,
        Func<HttpMessageHandler>? httpFactory = null,
        TimeProvider? clock = null,
        string? pluginFolder = null)
    {
        _run = run;
        _which = which;
        _httpFactory = httpFactory;
        _clock = clock ?? TimeProvider.System;
        _pluginFolder = pluginFolder ?? Path.GetDirectoryName(typeof(CliOpencodePlugin).Assembly.Location) ?? AppContext.BaseDirectory;
    }

    public Task StartAsync(IPluginContext context, CancellationToken stopping)
    {
        context.Api<ICliHost>().Register(this);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken stopping) => Task.CompletedTask;

    public async Task<CliDetectResult> DetectAsync(CliDetectRequest request, CancellationToken cancellationToken)
    {
        var exe = ResolveExe(request.ExecutableOverride, request.Home);
        if (exe is null)
        {
            return new CliDetectResult
            {
                Installed = false,
                SignedIn = false,
                Error = "opencode is not installed",
            };
        }

        var version = await GetVersionAsync(exe, cancellationToken).ConfigureAwait(false);
        var takesVariant = await TakesVariantAsync(exe, cancellationToken).ConfigureAwait(false);
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["takes_variant"] = takesVariant ? "true" : "false",
        };
        return new CliDetectResult
        {
            Installed = true,
            SignedIn = true,
            Version = version,
            Executable = exe,
            Details = details,
        };
    }

    public async Task<CliModelsResult> ModelsAsync(CliModelsRequest request, CancellationToken cancellationToken)
    {
        var exe = ResolveExe(request.ExecutableOverride, null);
        if (exe is null)
        {
            return new CliModelsResult { Error = "opencode is not installed" };
        }

        var cacheKey = $"{exe}|{request.WorkFolder ?? string.Empty}";
        var now = _clock.GetUtcNow();
        if (!request.Refresh && _modelsCache.TryGetValue(cacheKey, out var cached)
            && (now - cached.At).TotalSeconds <= ModelsCacheSeconds)
        {
            return cached.Result;
        }

        var (code, stdout, stderr) = await _run(exe, ["models"], request.WorkFolder, 90_000, cancellationToken).ConfigureAwait(false);
        var models = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawLine in stdout.Split('\n'))
        {
            var line = StripAnsi(rawLine).Trim();
            if (ProviderModelRegex().IsMatch(line))
            {
                models.Add(line);
            }
        }

        if (code != 0 && models.Count == 0)
        {
            var errText = StripAnsi(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim();
            if (errText.Length > 300)
            {
                errText = errText[^300..];
            }

            return new CliModelsResult { Error = errText.Length > 0 ? errText : "opencode models failed" };
        }

        var result = new CliModelsResult
        {
            Models = [.. models.Order(StringComparer.Ordinal).Select(id => new CliModelInfo { Id = id })],
        };
        _modelsCache[cacheKey] = (now, result);
        return result;
    }

    public async Task<CliLaunchResult> PrepareSessionAsync(CliSessionRequest request, CancellationToken cancellationToken)
    {
        var exe = ResolveExe(request.ExecutableOverride, request.Home);
        if (exe is null)
        {
            return new CliLaunchResult { Error = "opencode is not installed" };
        }

        var version = await GetVersionAsync(exe, cancellationToken).ConfigureAwait(false);
        var major = MajorOf(version);
        var jobDir = request.JobDir ?? Path.Combine(Path.GetTempPath(), "takt-opencode-" + request.SessionId);
        Directory.CreateDirectory(jobDir);

        var rulesPath = Path.Combine(jobDir, "instructions.md");
        File.WriteAllText(rulesPath, (request.SystemPrompt ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false));

        var configPath = Path.Combine(jobDir, "opencode.json");
        var cfg = BuildSessionConfig(request, rulesPath, jobDir, major);
        File.WriteAllText(configPath, cfg.ToJsonString(IndentedJson).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n", new UTF8Encoding(false));

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (request.ExtraEnv is not null)
        {
            foreach (var (k, v) in request.ExtraEnv)
            {
                env[k] = v;
            }
        }

        env["OPENCODE_CONFIG"] = configPath;
        var onlyReads = request.Access == "read";
        if (onlyReads)
        {
            env["OPENCODE_DISABLE_PROJECT_CONFIG"] = "1";
            env["OPENCODE_CONFIG_PROJECT_DISABLE"] = "1";
        }

        var serveArgv = major >= 2
            ? new[] { exe, "serve", "--hostname", "127.0.0.1", "--port", "0" }
            : [exe, "serve", "--port", "0"];
        var effort = ValidEfforts.Contains(request.Effort ?? string.Empty, StringComparer.Ordinal) ? request.Effort : null;
        var agent = onlyReads ? "takt-run-read" : request.PermissionMode == "plan" ? "plan" : null;

        var adapterConfig = new JsonObject
        {
            ["name"] = "opencode",
            ["major"] = major,
            ["serve_argv"] = new JsonArray([.. serveArgv.Select(s => (JsonNode?)s)]),
            ["model"] = request.Model,
            ["agent"] = agent,
            ["variant"] = effort,
        };
        if (major >= 2 && request.McpServers is { Count: > 0 })
        {
            adapterConfig["wait_mcp"] = request.McpServers[0].Name;
        }

        var aiflowArgv = request.AiflowArgv is { Count: > 0 } ? request.AiflowArgv : [request.AiflowExe ?? "takt"];
        return new CliLaunchResult
        {
            Harness = "adapter",
            AdapterArgv = [.. aiflowArgv, "cli-adapter", "--folder", _pluginFolder, "--entry", "CliOpencode.dll"],
            AdapterConfig = adapterConfig,
            Env = env,
            Model = request.Model,
            Effort = effort,
            Agent = agent,
            Version = version,
            IdleMinutes = request.IdleMinutes,
            PromptDir = request.PromptDir ?? jobDir,
        };
    }

    public async Task<CliLaunchResult> PrepareReviewAsync(CliReviewRequest request, CancellationToken cancellationToken)
    {
        var exe = ResolveExe(request.ExecutableOverride, null);
        if (exe is null)
        {
            return new CliLaunchResult { Error = "opencode is not installed" };
        }

        var version = await GetVersionAsync(exe, cancellationToken).ConfigureAwait(false);
        var major = MajorOf(version);
        var jobDir = request.JobDir ?? Path.Combine(Path.GetTempPath(), "takt-opencode-review-" + (request.SessionId ?? Guid.NewGuid().ToString("N")[..8]));
        Directory.CreateDirectory(jobDir);

        var agentName = request.Agent is { Length: > 0 } ? request.Agent : "takt-reviewer";
        var promptFile = Path.Combine(jobDir, $"{agentName}.md");
        File.WriteAllText(promptFile, (request.SystemPrompt ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal), new UTF8Encoding(false));

        var configPath = Path.Combine(jobDir, "opencode.json");
        var cfg = BuildReviewerConfig(request, agentName, promptFile, jobDir, major);
        File.WriteAllText(configPath, cfg.ToJsonString(IndentedJson).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n", new UTF8Encoding(false));

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (request.ExtraEnv is not null)
        {
            foreach (var (k, v) in request.ExtraEnv)
            {
                env[k] = v;
            }
        }

        env["OPENCODE_DISABLE_PROJECT_CONFIG"] = "1";
        env["OPENCODE_CONFIG_PROJECT_DISABLE"] = "1";
        env["OPENCODE_CONFIG"] = configPath;

        var serveArgv = major >= 2
            ? new[] { exe, "serve", "--hostname", "127.0.0.1", "--port", "0" }
            : [exe, "serve", "--port", "0"];
        var effort = ValidEfforts.Contains(request.Effort ?? string.Empty, StringComparer.Ordinal) ? request.Effort : null;

        var aiflowArgv = request.AiflowArgv is { Count: > 0 } ? request.AiflowArgv : [request.AiflowExe ?? "takt"];
        return new CliLaunchResult
        {
            Harness = "adapter",
            AdapterArgv = [.. aiflowArgv, "cli-adapter", "--folder", _pluginFolder, "--entry", "CliOpencode.dll"],
            AdapterConfig = new JsonObject
            {
                ["name"] = "opencode",
                ["major"] = major,
                ["serve_argv"] = new JsonArray([.. serveArgv.Select(s => (JsonNode?)s)]),
                ["model"] = request.Model,
                ["agent"] = agentName,
                ["variant"] = effort,
            },
            Env = env,
            Model = request.Model,
            Effort = effort,
            Agent = agentName,
            Version = version,
            PromptDir = request.PromptDir ?? jobDir,
        };
    }

    public Task<CliHarnessStatus> HarnessStatusAsync(CliHarnessRequest request, CancellationToken cancellationToken)
    {
        var availableVersion = ReadPluginVersion();
        var exe = ResolveExe(null, null);
        if (exe is null)
        {
            return Task.FromResult(new CliHarnessStatus
            {
                HarnessId = request.HarnessId,
                Installed = false,
                AvailableVersion = availableVersion,
            });
        }

        var configFile = ResolveOpencodeConfigFile();
        var stagedDir = StagedOpencodeDir();
        var stampPath = Path.Combine(stagedDir, "takt-version");
        var installedVersion = File.Exists(stampPath) ? File.ReadAllText(stampPath).Trim() : null;
        var skillsPath = NormalizePath(Path.Combine(stagedDir, "skills"));
        var hasSkills = ConfigHasSkillsPath(configFile, skillsPath);
        var installed = hasSkills && !string.IsNullOrEmpty(installedVersion);

        return Task.FromResult(new CliHarnessStatus
        {
            HarnessId = request.HarnessId,
            Installed = installed,
            UpToDate = installed && string.Equals(installedVersion, availableVersion, StringComparison.Ordinal),
            InstalledVersion = string.IsNullOrEmpty(installedVersion) ? null : installedVersion,
            AvailableVersion = availableVersion,
            Path = configFile,
        });
    }

    public Task<CliHarnessActionResult> HarnessInstallAsync(CliHarnessActionRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(InstallOrUpdateHarness(request));

    public Task<CliHarnessActionResult> HarnessUpdateAsync(CliHarnessActionRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(InstallOrUpdateHarness(request));

    public Task<CliHarnessActionResult> McpInstallAsync(CliMcpInstallRequest request, CancellationToken cancellationToken)
    {
        var configFile = ResolveOpencodeConfigFile();
        var argv = request.AiflowArgv is { Count: > 0 }
            ? [.. request.AiflowArgv, "mcp"]
            : new List<string> { request.AiflowExe ?? "takt", "mcp" };
        return Task.FromResult(UpdateOpencodeConfig(configFile, root =>
        {
            if (root["mcp"] is not JsonObject mcp)
            {
                mcp = [];
                root["mcp"] = mcp;
            }

            var entry = new JsonObject
            {
                ["type"] = "local",
                ["command"] = new JsonArray([.. argv.Select(a => (JsonNode?)a)]),
            };
            if (JsonNode.DeepEquals(mcp["takt"], entry))
            {
                return false;
            }

            mcp["takt"] = entry;
            return true;
        }));
    }

    public async Task<CliLimitsResult?> LimitsAsync(CliLimitsRequest request, CancellationToken cancellationToken)
    {
        var key = ReadGoKey(request.Home);
        if (string.IsNullOrWhiteSpace(key))
        {
            return new CliLimitsResult
            {
                Provider = "opencode",
                State = "no_key",
                Plan = "Go",
                Source = "opencode_api",
                Windows = [],
            };
        }

        var now = _clock.GetUtcNow();
        try
        {
            using var handler = _httpFactory?.Invoke() ?? new HttpClientHandler();
            using var client = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(10) };
            using var req = new HttpRequestMessage(HttpMethod.Get, GoUsageUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var res = await client.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.Unauthorized)
            {
                return ErrorLimits("unauthorized", key);
            }

            if (res.StatusCode == HttpStatusCode.Forbidden)
            {
                return ErrorLimits("not_covered", key);
            }

            if (res.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return ErrorLimits("rate_limited", key);
            }

            if (!res.IsSuccessStatusCode)
            {
                return ErrorLimits("bad_response", key);
            }

            var text = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (JsonNode.Parse(text) is not JsonObject root || root["usage"] is not JsonObject usage)
            {
                return ErrorLimits("bad_response", key);
            }

            var windows = new List<CliLimitWindow>();
            foreach (var (rawKey, winKey) in new[]
            {
                ("rolling", "five_hour"),
                ("weekly", "week"),
                ("monthly", "month"),
            })
            {
                if (usage[rawKey] is not JsonObject wObj)
                {
                    continue;
                }

                if (!TryReadPercent(wObj["percent"], out var pct))
                {
                    return ErrorLimits("bad_response", key);
                }

                pct = Math.Clamp(pct, 0, 100);
                var resetsStr = wObj["resetsAt"]?.GetValueKind() == JsonValueKind.String ? wObj["resetsAt"]!.GetValue<string>() : null;
                DateTimeOffset? resets = !string.IsNullOrWhiteSpace(resetsStr)
                    && DateTimeOffset.TryParse(resetsStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
                    ? dt
                    : null;
                var limited = wObj["status"]?.GetValueKind() == JsonValueKind.String && wObj["status"]!.GetValue<string>() == "rate-limited";
                var span = WindowLength(winKey, resets);
                var notStarted = pct <= 0 && !limited && resets is { } r && (r - (now + span)).Duration() <= NotStartedSlack;
                windows.Add(new CliLimitWindow
                {
                    Key = winKey,
                    UsedPercent = pct,
                    ResetsAt = resets?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                    NotStarted = notStarted,
                });
            }

            if (windows.Count == 0)
            {
                return ErrorLimits("bad_response", key);
            }

            return new CliLimitsResult
            {
                Provider = "opencode",
                State = "ok",
                Plan = "Go",
                AccountId = key,
                Source = "opencode_api",
                FetchedAt = now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                Windows = windows,
                Complete = true,
            };
        }
        catch (FormatException)
        {
            return ErrorLimits("unauthorized", key);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or OperationCanceledException)
        {
            return ErrorLimits("network", key);
        }
        catch (JsonException)
        {
            return ErrorLimits("bad_response", key);
        }
    }

    private static bool TryReadPercent(JsonNode? node, out double pct)
    {
        pct = 0;
        if (node is not JsonValue pv)
        {
            return false;
        }

        if (pv.GetValueKind() == JsonValueKind.Number && pv.TryGetValue(out double d) && double.IsFinite(d))
        {
            pct = d;
            return true;
        }

        if (pv.GetValueKind() == JsonValueKind.String
            && double.TryParse(pv.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed))
        {
            pct = parsed;
            return true;
        }

        return false;
    }

    private static TimeSpan WindowLength(string winKey, DateTimeOffset? resetsAt) => winKey switch
    {
        "five_hour" => TimeSpan.FromHours(5),
        "week" => TimeSpan.FromDays(7),
        _ => resetsAt is { } r ? r - r.AddMonths(-1) : TimeSpan.FromDays(30),
    };

    private static CliLimitsResult ErrorLimits(string state, string key) => new()
    {
        Provider = "opencode",
        State = state,
        Plan = "Go",
        AccountId = key,
        Source = "opencode_api",
        Windows = [],
    };

    private CliHarnessActionResult InstallOrUpdateHarness(CliHarnessActionRequest request)
    {
        var version = ReadPluginVersion();
        var stagedDir = StagedOpencodeDir();
        if (Directory.Exists(stagedDir))
        {
            Directory.Delete(stagedDir, recursive: true);
        }

        Directory.CreateDirectory(stagedDir);
        if (request.SharedAssetsDir is { Length: > 0 } shared && Directory.Exists(shared))
        {
            var srcSkills = Path.Combine(shared, "skills");
            if (Directory.Exists(srcSkills))
            {
                CopyDirectory(srcSkills, Path.Combine(stagedDir, "skills"));
            }

            var srcTaktMd = Path.Combine(shared, "TAKT.md");
            if (File.Exists(srcTaktMd))
            {
                File.Copy(srcTaktMd, Path.Combine(stagedDir, "TAKT.md"), overwrite: true);
            }
        }

        var agentSrc = Path.Combine(_pluginFolder, "harness", "agent.json");
        JsonObject agentObj = File.Exists(agentSrc) && JsonNode.Parse(File.ReadAllText(agentSrc)) is JsonObject parsed
            ? parsed
            : new JsonObject { ["description"] = "takt", ["mode"] = "primary" };
        agentObj["prompt"] = $"{{file:{Slash(Path.Combine(stagedDir, "TAKT.md"))}}}";

        var stampFile = Path.Combine(stagedDir, "takt-version");
        File.WriteAllText(stampFile, version + "\n", new UTF8Encoding(false));

        var configFile = ResolveOpencodeConfigFile();
        var skillsPath = NormalizePath(Path.Combine(stagedDir, "skills"));
        var argv = request.AiflowArgv is { Count: > 0 }
            ? [.. request.AiflowArgv, "mcp"]
            : new List<string> { request.AiflowExe ?? "takt", "mcp" };

        return UpdateOpencodeConfig(configFile, root =>
        {
            var changed = false;
            if (root["mcp"] is not JsonObject mcp)
            {
                mcp = [];
                root["mcp"] = mcp;
            }

            var mcpEntry = new JsonObject
            {
                ["type"] = "local",
                ["command"] = new JsonArray([.. argv.Select(a => (JsonNode?)a)]),
            };
            if (!JsonNode.DeepEquals(mcp["takt"], mcpEntry))
            {
                mcp["takt"] = mcpEntry;
                changed = true;
            }

            if (mcp.Remove("aiflow"))
            {
                changed = true;
            }

            if (root["agent"] is not JsonObject agents)
            {
                agents = [];
                root["agent"] = agents;
            }

            if (!JsonNode.DeepEquals(agents["takt"], agentObj))
            {
                agents["takt"] = agentObj.DeepClone();
                changed = true;
            }

            if (agents.Remove("aiflow"))
            {
                changed = true;
            }

            if (RemoveLegacyAiflowSkillsPath(root))
            {
                changed = true;
            }

            if (AddSkillsPath(root, skillsPath))
            {
                changed = true;
            }

            return changed;
        });
    }

    private static bool RemoveLegacyAiflowSkillsPath(JsonObject root)
    {
        var arr = root["skills"] as JsonArray ?? (root["skills"]?["paths"] as JsonArray);
        if (arr is null)
        {
            return false;
        }

        var removed = false;
        for (var i = arr.Count - 1; i >= 0; i--)
        {
            if (arr[i]?.GetValueKind() == JsonValueKind.String
                && NormalizePath(arr[i]!.GetValue<string>()).EndsWith("/.aiflow/plugins/opencode/skills", StringComparison.OrdinalIgnoreCase))
            {
                arr.RemoveAt(i);
                removed = true;
            }
        }

        return removed;
    }

    private static CliHarnessActionResult UpdateOpencodeConfig(string configFile, Func<JsonObject, bool> mutate)
    {
        try
        {
            JsonObject root;
            if (File.Exists(configFile))
            {
                var raw = File.ReadAllText(configFile, Encoding.UTF8);
                root = string.IsNullOrWhiteSpace(raw) ? new JsonObject() : JsonNode.Parse(raw) as JsonObject
                    ?? throw new JsonException("root is not an object");
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
                root = new JsonObject { ["$schema"] = "https://opencode.ai/config.json" };
            }

            var changed = mutate(root);
            if (changed)
            {
                var text = root.ToJsonString(IndentedJson).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
                File.WriteAllText(configFile, text, new UTF8Encoding(false));
            }

            return new CliHarnessActionResult
            {
                Ok = true,
                Changed = changed,
                Path = configFile,
                Message = changed ? $"Updated {configFile}" : $"{configFile} is already up to date",
            };
        }
        catch (JsonException)
        {
            return new CliHarnessActionResult
            {
                Ok = false,
                Changed = false,
                Path = configFile,
                Error = $"Could not strictly parse {configFile} (it may contain comments or invalid JSON)",
                Manual = [$"Add mcp.takt, agent.takt, and skills path manually to {configFile}"],
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new CliHarnessActionResult { Ok = false, Changed = false, Path = configFile, Error = e.Message };
        }
    }

    private static bool AddSkillsPath(JsonObject root, string skillsPath)
    {
        var normalized = NormalizePath(skillsPath);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (root["skills"] is JsonArray arr)
        {
            if (arr.Any(n => n?.GetValueKind() == JsonValueKind.String && string.Equals(NormalizePath(n.GetValue<string>()), normalized, cmp)))
            {
                return false;
            }

            arr.Add(normalized);
            return true;
        }

        if (root["skills"] is JsonObject obj)
        {
            if (obj["paths"] is not JsonArray paths)
            {
                paths = [];
                obj["paths"] = paths;
            }

            if (paths.Any(n => n?.GetValueKind() == JsonValueKind.String && string.Equals(NormalizePath(n.GetValue<string>()), normalized, cmp)))
            {
                return false;
            }

            paths.Add(normalized);
            return true;
        }

        root["skills"] = new JsonObject { ["paths"] = new JsonArray(normalized) };
        return true;
    }

    private static bool ConfigHasSkillsPath(string configFile, string skillsPath)
    {
        if (!File.Exists(configFile))
        {
            return false;
        }

        try
        {
            var opts = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            if (JsonNode.Parse(File.ReadAllText(configFile), documentOptions: opts) is not JsonObject root)
            {
                return false;
            }

            var normalized = NormalizePath(skillsPath);
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var arr = root["skills"] as JsonArray ?? (root["skills"]?["paths"] as JsonArray);
            return arr is not null && arr.Any(n => n?.GetValueKind() == JsonValueKind.String && string.Equals(NormalizePath(n.GetValue<string>()), normalized, cmp));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static JsonObject BuildSessionConfig(CliSessionRequest request, string rulesPath, string jobDir, int major)
    {
        var v2 = major >= 2;
        var cfg = new JsonObject
        {
            ["$schema"] = "https://opencode.ai/config.json",
            ["instructions"] = new JsonArray(Slash(rulesPath)),
        };

        var hasRunMcp = request.McpServers is { Count: > 0 };
        if (hasRunMcp)
        {
            cfg["tool_output"] = new JsonObject { ["max_lines"] = 100_000, ["max_bytes"] = 400_000 };
            var mcpContainer = new JsonObject();
            foreach (var srv in request.McpServers!)
            {
                var cmd = new JsonArray(srv.Command);
                foreach (var a in srv.Args)
                {
                    cmd.Add(a);
                }

                var envObj = new JsonObject();
                if (srv.Env is not null)
                {
                    foreach (var (k, v) in srv.Env)
                    {
                        envObj[k] = v;
                    }
                }

                var entry = new JsonObject
                {
                    ["type"] = "local",
                    ["command"] = cmd,
                    ["environment"] = envObj,
                };
                var ms = (srv.TimeoutSeconds ?? 60) * 1000L;
                if (v2)
                {
                    entry["disabled"] = false;
                    entry["codemode"] = false;
                    entry["timeout"] = new JsonObject { ["catalog"] = 30_000, ["execution"] = ms };
                }
                else
                {
                    entry["enabled"] = true;
                    entry["timeout"] = ms;
                }

                mcpContainer[srv.Name] = entry;
            }

            cfg["mcp"] = v2 ? new JsonObject { ["servers"] = mcpContainer } : mcpContainer;
        }
        else if (request.AiflowArgv is { Count: > 0 } || request.AiflowExe is { Length: > 0 })
        {
            var aiflowCmd = request.AiflowArgv is { Count: > 0 }
                ? new JsonArray([.. request.AiflowArgv.Select(a => (JsonNode?)a), "mcp"])
                : new JsonArray(request.AiflowExe!, "mcp");
            var entry = new JsonObject { ["type"] = "local", ["command"] = aiflowCmd };
            if (v2)
            {
                entry["disabled"] = false;
                cfg["mcp"] = new JsonObject { ["servers"] = new JsonObject { ["takt"] = entry } };
            }
            else
            {
                entry["enabled"] = true;
                cfg["mcp"] = new JsonObject { ["takt"] = entry };
            }
        }

        var onlyReads = request.Access == "read";
        if (onlyReads)
        {
            var allowed = new[] { "read", "grep", "glob", "list", "takt_run_*" };
            if (v2)
            {
                var perms = new JsonArray(Rule("*", "*", "deny"));
                foreach (var tool in allowed)
                {
                    perms.Add(Rule(tool, "*", "allow"));
                }

                perms.Add(Rule("external_directory", "*", "deny"));
                cfg["agents"] = new JsonObject
                {
                    ["takt-run-read"] = new JsonObject
                    {
                        ["description"] = "takt",
                        ["mode"] = "primary",
                        ["permissions"] = perms,
                    },
                };
            }
            else
            {
                var perm = new JsonObject { ["*"] = "deny" };
                foreach (var tool in allowed)
                {
                    perm[tool] = "allow";
                }

                perm["read"] = new JsonObject { ["*"] = "allow", ["mcp:*"] = "deny" };
                perm["external_directory"] = "deny";
                cfg["agent"] = new JsonObject
                {
                    ["takt-run-read"] = new JsonObject
                    {
                        ["description"] = "takt",
                        ["mode"] = "primary",
                        ["permission"] = perm,
                    },
                };
            }
        }
        else
        {
            var dirs = new List<string> { jobDir };
            if (request.AdditionalDirs is { Count: > 0 })
            {
                dirs.AddRange(request.AdditionalDirs);
            }

            if (v2)
            {
                var perms = new JsonArray(
                    Rule("edit", "*", "allow"),
                    Rule("shell", "*", "allow"),
                    Rule("webfetch", "*", "allow"));
                if (hasRunMcp)
                {
                    perms.Add(Rule("takt_run_*", "*", "allow"));
                    perms.Add(Rule("takt_takt_*", "*", "deny"));
                }

                if (request.PermissionMode == "bypassPermissions")
                {
                    perms.Add(Rule("external_directory", "*", "allow"));
                }
                else
                {
                    perms.Add(Rule("external_directory", "*", "deny"));
                    foreach (var d in dirs.Distinct(StringComparer.Ordinal))
                    {
                        var p = Slash(d).TrimEnd('/');
                        perms.Add(Rule("external_directory", p, "allow"));
                        perms.Add(Rule("external_directory", p + "/*", "allow"));
                        perms.Add(Rule("external_directory", p + "/**", "allow"));
                    }
                }

                cfg["permissions"] = perms;
            }
            else
            {
                var perm = new JsonObject
                {
                    ["edit"] = "allow",
                    ["bash"] = "allow",
                    ["webfetch"] = "allow",
                };
                if (hasRunMcp)
                {
                    perm["takt_run_*"] = "allow";
                    perm["takt_takt_*"] = "deny";
                }

                if (request.PermissionMode == "bypassPermissions")
                {
                    perm["external_directory"] = "allow";
                }
                else
                {
                    var ext = new JsonObject { ["*"] = "deny" };
                    foreach (var d in dirs.Distinct(StringComparer.Ordinal))
                    {
                        var p = Slash(d).TrimEnd('/');
                        ext[p] = "allow";
                        ext[p + "/*"] = "allow";
                        ext[p + "/**"] = "allow";
                    }

                    perm["external_directory"] = ext;
                }

                cfg["permission"] = perm;
            }
        }

        return cfg;
    }

    private static JsonObject BuildReviewerConfig(CliReviewRequest request, string agentName, string promptFile, string jobDir, int major)
    {
        var v2 = major >= 2;
        JsonObject root = [];
        if (request.UserEnv is not null && request.UserEnv.TryGetValue("OPENCODE_CONFIG", out var userCfgPath)
            && !string.IsNullOrWhiteSpace(userCfgPath) && File.Exists(userCfgPath))
        {
            try
            {
                var opts = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
                if (JsonNode.Parse(File.ReadAllText(userCfgPath), documentOptions: opts) is JsonObject parsed)
                {
                    root = parsed;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        var commands = ReviewerCommands();
        var folders = request.AdditionalDirs ?? [];
        if (v2)
        {
            var perms = new JsonArray(
                Rule("edit", "*", "deny"),
                Rule("webfetch", "*", "deny"),
                Rule("subagent", "*", "deny"));
            foreach (var (pattern, action) in commands)
            {
                perms.Add(Rule("shell", pattern, action));
            }

            perms.Add(Rule("external_directory", "*", "deny"));
            foreach (var d in folders.Append(jobDir).Distinct(StringComparer.Ordinal))
            {
                var p = Slash(d).TrimEnd('/');
                perms.Add(Rule("external_directory", p, "allow"));
                perms.Add(Rule("external_directory", p + "/*", "allow"));
                perms.Add(Rule("external_directory", p + "/**", "allow"));
            }

            if (root["agents"] is not JsonObject agents)
            {
                agents = [];
                root["agents"] = agents;
            }

            agents[agentName] = new JsonObject
            {
                ["description"] = "Read-only ревьюер pull request'ов Takt. Возвращает только JSON.",
                ["mode"] = "primary",
                ["system"] = request.SystemPrompt ?? string.Empty,
                ["permissions"] = perms,
            };
        }
        else
        {
            var bash = new JsonObject();
            foreach (var (pattern, action) in commands)
            {
                bash[pattern] = action;
            }

            var perm = new JsonObject
            {
                ["edit"] = "deny",
                ["webfetch"] = "deny",
                ["task"] = "deny",
                ["bash"] = bash,
            };
            if (folders.Count > 0)
            {
                var ext = new JsonObject { ["*"] = "deny" };
                foreach (var d in folders)
                {
                    var p = Slash(d).TrimEnd('/');
                    ext[p] = "allow";
                    ext[p + "/**"] = "allow";
                }

                perm["external_directory"] = ext;
            }

            if (root["agent"] is not JsonObject agents)
            {
                agents = [];
                root["agent"] = agents;
            }

            agents[agentName] = new JsonObject
            {
                ["description"] = "Read-only ревьюер pull request'ов Takt. Возвращает только JSON.",
                ["mode"] = "primary",
                ["prompt"] = $"{{file:{Slash(promptFile)}}}",
                ["permission"] = perm,
            };
        }

        return root;
    }

    private static List<(string Pattern, string Action)> ReviewerCommands()
    {
        var rules = new List<(string, string)>
        {
            ("*", "deny"),
        };
        foreach (var cmd in new[] { "git diff", "git log", "git show", "gh pr view", "gh pr diff" })
        {
            rules.Add((cmd, "allow"));
            rules.Add(($"{cmd} *", "allow"));
        }

        rules.AddRange(
        [
            ("*--output*", "deny"),
            ("*>*", "deny"),
            ("*$*", "deny"),
            ("*`*", "deny"),
            ("*{*", "deny"),
        ]);
        foreach (var start in new[] { "-", "--", "--o", "--ou", "--out", "--outp", "--outpu" })
        {
            foreach (var quote in new[] { "\"", "'", "\\" })
            {
                rules.Add(($"*{start}{quote}*", "deny"));
            }
        }

        return rules;
    }

    private static JsonObject Rule(string action, string resource, string effect) => new()
    {
        ["action"] = action,
        ["resource"] = resource,
        ["effect"] = effect,
    };

    internal string? ResolveExe(string? overrideExe, string? home)
    {
        if (!string.IsNullOrWhiteSpace(overrideExe))
        {
            var trimmed = overrideExe.Trim();
            return File.Exists(trimmed) ? trimmed : _which(trimmed);
        }

        var cfgPath = Path.Combine(home ?? DefaultAiflowHome(), "config.json");
        if (File.Exists(cfgPath))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(cfgPath)) is JsonObject cfg
                    && cfg["opencode"]?.GetValueKind() == JsonValueKind.String
                    && cfg["opencode"]!.GetValue<string>().Trim() is { Length: > 0 } chosen)
                {
                    return File.Exists(chosen) ? chosen : _which(chosen);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        return DesktopExe() ?? _which("opencode");
    }

    private static string? DesktopExe()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(local))
        {
            return null;
        }

        var candidate = Path.Combine(local, "Programs", "@opencode-aidesktop", "resources", "opencode-cli.exe");
        return File.Exists(candidate) ? candidate : null;
    }

    private async Task<string?> GetVersionAsync(string exe, CancellationToken ct)
    {
        var key = CacheKey(exe);
        if (VersionCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var (code, stdout, stderr) = await _run(exe, ["--version"], null, 30_000, ct).ConfigureAwait(false);
        var m = VersionRegex().Match(stdout + "\n" + stderr);
        if (code == 0 && m.Success)
        {
            VersionCache[key] = m.Value;
            return m.Value;
        }

        return null;
    }

    private async Task<bool> TakesVariantAsync(string exe, CancellationToken ct)
    {
        var key = CacheKey(exe);
        if (VariantCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var (_, stdout, stderr) = await _run(exe, ["run", "--help"], null, 30_000, ct).ConfigureAwait(false);
        var ok = VariantFlagRegex().IsMatch(stdout + "\n" + stderr);
        VariantCache[key] = ok;
        return ok;
    }

    private static string CacheKey(string exe)
    {
        try
        {
            return File.Exists(exe) ? $"{exe}|{File.GetLastWriteTimeUtc(exe).Ticks}" : exe;
        }
        catch (Exception)
        {
            return exe;
        }
    }

    private static int MajorOf(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return 1;
        }

        var dot = version.IndexOf('.');
        return dot > 0 && int.TryParse(version[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out var major) ? major : 1;
    }

    private static string? ReadGoKey(string? home)
    {
        var baseDir = !string.IsNullOrWhiteSpace(home) ? home.Trim() : DefaultAiflowHome();
        var path = Path.Combine(baseDir, "opencode-go.key");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8).Trim();
            return text.Length > 0 ? text : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string ResolveOpencodeConfigFile()
    {
        var env = Environment.GetEnvironmentVariable("OPENCODE_CONFIG");
        if (!string.IsNullOrWhiteSpace(env))
        {
            return env.Trim();
        }

        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "opencode");
        var json = Path.Combine(dir, "opencode.json");
        var jsonc = Path.Combine(dir, "opencode.jsonc");
        return !File.Exists(json) && File.Exists(jsonc) ? jsonc : json;
    }

    internal static string DefaultAiflowHome()
    {
        var env = Environment.GetEnvironmentVariable("TAKT_HOME");
        if (string.IsNullOrWhiteSpace(env))
        {
            env = Environment.GetEnvironmentVariable("AIFLOW_HOME");
        }

        return !string.IsNullOrWhiteSpace(env)
            ? env.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".takt");
    }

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

    private static string StagedOpencodeDir() =>
        Path.Combine(DefaultAiflowHome(), "plugins", "opencode");

    private static string Slash(string path) => path.Replace('\\', '/');

    private static string NormalizePath(string path) => Slash(path).TrimEnd('/');

    private static string StripAnsi(string text) => AnsiRegex().Replace(text, string.Empty);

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

    [GeneratedRegex(@"[0-9]+\.[0-9][0-9A-Za-z.+-]*")]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"(?<![\w-])--variant\b")]
    private static partial Regex VariantFlagRegex();

    [GeneratedRegex(@"\x1b\[[0-9;]*m")]
    private static partial Regex AnsiRegex();

    [GeneratedRegex(@"^[A-Za-z0-9][\w.\-]*/[\w.:@+\-/]+$")]
    private static partial Regex ProviderModelRegex();
}
