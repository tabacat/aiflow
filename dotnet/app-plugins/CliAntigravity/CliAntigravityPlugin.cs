using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Plugin;
using Aiflow.Plugin.Cli;

namespace CliAntigravity;

internal sealed record AgyCommandResult(int ExitCode, string Stdout, string Stderr, string? Error = null);

internal delegate Task<AgyCommandResult> AgyCommandRunner(
    IReadOnlyList<string> argv,
    string? cwd,
    TimeSpan timeout,
    CancellationToken cancellationToken);

public sealed partial class CliAntigravityPlugin : IAppPlugin, ICliIntegration
{
    public const string Group = "takt";
    public const string GuardedTools = "run_command|write_file|edit_file|read_file";
    public const string PostGuardedTools = "run_command|write_file|edit_file";
    public const int InlineRules = 28_000;
    public static readonly Version MinVersion = new(1, 5, 31);

    private const string WorkspacePlugin = "takt-session";
    private const string ManagedLspServer = "takt-lsp";
    private const string PluginName = "takt";
    private const string StampFile = "takt-version";
    private const string SignedInPrefix = "Signed in as ";
    private const int MaxModels = 500;

    private static readonly string[] ValidEfforts = ["low", "medium", "high", "xhigh", "max"];
    private static readonly string[] LspTools = ["lsp_definition", "lsp_references", "lsp_symbols", "lsp_hover", "lsp_diagnostics"];
    private static readonly string[] StagedAgents = ["explorer", "researcher"];
    private static readonly string[] WindowOrder = ["five_hour", "week"];

    private static readonly JsonSerializerOptions WriteIndented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly ConcurrentDictionary<string, string?> Probes = new(StringComparer.Ordinal);

    private readonly AgyCommandRunner _runner;
    private readonly Func<string, string?> _which;
    private readonly Func<string, string, bool> _isTracked;
    private readonly string _pluginDir;
    private readonly string _userProfile;
    private IPluginContext? _context;

    public CliAntigravityPlugin()
        : this(DefaultRunAsync, DefaultWhich, DefaultIsTracked, null, null)
    {
    }

    internal CliAntigravityPlugin(
        AgyCommandRunner runner,
        Func<string, string?> which,
        Func<string, string, bool>? isTracked = null,
        string? pluginDirOverride = null,
        string? userProfile = null)
    {
        _runner = runner;
        _which = which;
        _isTracked = isTracked ?? ((_, _) => false);
        _pluginDir = pluginDirOverride ?? DefaultPluginDir();
        _userProfile = !string.IsNullOrWhiteSpace(userProfile)
            ? userProfile
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private bool IsRussian => string.Equals(_context?.Language, "ru", StringComparison.OrdinalIgnoreCase);

    private static string DefaultPluginDir() =>
        Path.GetDirectoryName(typeof(CliAntigravityPlugin).Assembly.Location) is { Length: > 0 } dir
            ? dir
            : AppContext.BaseDirectory;

    public Task StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        _context = context;
        context.Api<ICliHost>().Register(this);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task<CliDetectResult> DetectAsync(CliDetectRequest request, CancellationToken cancellationToken)
    {
        var exe = ResolveExe(request.ExecutableOverride);
        if (exe is null)
        {
            return new CliDetectResult { Installed = false, SignedIn = false };
        }

        var ver = await _runner([exe, "--version"], request.WorkFolder, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (ver.Error is not null)
        {
            return new CliDetectResult { Installed = true, SignedIn = false, Executable = exe, Error = ver.Error };
        }

        if (ver.ExitCode != 0)
        {
            var detail = FirstLine(ver.Stderr.Trim().Length > 0 ? ver.Stderr : ver.Stdout);
            var err = $"agy --version: exit {ver.ExitCode}" + (detail.Length > 0 ? $": {detail}" : string.Empty);
            return new CliDetectResult { Installed = true, SignedIn = false, Executable = exe, Error = err };
        }

        var login = await _runner([exe, "login", "--status"], request.WorkFolder, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        var signedIn = login.Error is null && login.ExitCode == 0;
        var account = signedIn ? ParseIdentity(login.Stdout) : null;

        return new CliDetectResult
        {
            Installed = true,
            SignedIn = signedIn,
            Version = VersionOf(ver.Stdout + "\n" + ver.Stderr),
            Executable = exe,
            Account = account,
        };
    }

    public async Task<CliModelsResult> ModelsAsync(CliModelsRequest request, CancellationToken cancellationToken)
    {
        var exe = ResolveExe(request.ExecutableOverride);
        if (exe is null)
        {
            return new CliModelsResult { Error = "agy is not found" };
        }

        var res = await _runner([exe, "models"], null, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (res.Error is not null)
        {
            return new CliModelsResult { Error = res.Error };
        }

        if (res.ExitCode != 0)
        {
            var detail = FirstLine(res.Stderr.Trim().Length > 0 ? res.Stderr : res.Stdout);
            return new CliModelsResult
            {
                Error = $"agy models: exit {res.ExitCode}" + (detail.Length > 0 ? $": {detail}" : string.Empty),
            };
        }

        var models = ParseModels(res.Stdout).Select(id => new CliModelInfo { Id = id }).ToList();
        return new CliModelsResult { Models = models };
    }

    public Task<CliLoginResult> LoginAsync(CliLoginRequest request, CancellationToken cancellationToken)
    {
        var exe = ResolveExe(request.ExecutableOverride) ?? "agy";
        return Task.FromResult(new CliLoginResult
        {
            Ok = true,
            Command = [exe, "login"],
            Message = "Run `agy login` in a terminal.",
        });
    }

    public async Task<CliLaunchResult> PrepareSessionAsync(CliSessionRequest request, CancellationToken cancellationToken)
    {
        var exe = ResolveExe(request.ExecutableOverride);
        if (exe is null)
        {
            return new CliLaunchResult { Error = "agy is not found" };
        }

        var probeError = await ProbeAsync(exe, cancellationToken).ConfigureAwait(false);
        if (probeError is not null)
        {
            return new CliLaunchResult { Error = probeError };
        }

        var jobDir = !string.IsNullOrEmpty(request.JobDir)
            ? request.JobDir
            : Path.Combine(Path.GetTempPath(), "takt-antigravity", request.SessionId);
        Directory.CreateDirectory(jobDir);

        var rulesPath = Path.Combine(jobDir, "takt-rules.md");
        var instructions = request.SystemPrompt ?? string.Empty;
        File.WriteAllText(rulesPath, instructions, new UTF8Encoding(false));

        var preface = BuildPreface(instructions, rulesPath);
        var mode = ModeOf(request.PermissionMode);
        var isRun = !string.IsNullOrEmpty(request.Access);
        var aiflowArgv = ResolveAiflowArgv(request.AiflowArgv, request.AiflowExe);
        var excludePaths = new List<string>();

        if (aiflowArgv is { Count: > 0 } && !string.IsNullOrEmpty(request.WorkFolder) && Directory.Exists(request.WorkFolder))
        {
            StageWorkspace(request.WorkFolder, aiflowArgv, isRun, excludePaths);
        }

        var serveArgv = new List<string> { exe, "acp" };
        foreach (var dir in (request.AdditionalDirs ?? []).Prepend(jobDir))
        {
            serveArgv.Add("--add-dir");
            serveArgv.Add(dir);
        }

        if (mode is null)
        {
            serveArgv.Add("--dangerously-skip-permissions");
        }

        var adapterArgv = new List<string>(aiflowArgv ?? ["takt"])
        {
            "cli-adapter",
            "--folder",
            _pluginDir,
            "--entry",
            "CliAntigravity.dll",
        };

        var adapterConfig = new JsonObject
        {
            ["name"] = "Antigravity CLI",
            ["serve_argv"] = new JsonArray([.. serveArgv.Select(a => (JsonNode?)a)]),
            ["auto_approve_aiflow"] = request.AutoApproveAiflow && !isRun && mode is "auto" or "accept-edits",
        };
        if (aiflowArgv is { Count: > 0 })
        {
            adapterConfig["takt_exe"] = aiflowArgv[0];
        }

        var effort = string.IsNullOrWhiteSpace(request.Effort)
            ? null
            : ValidEfforts.Contains(request.Effort, StringComparer.Ordinal)
                ? request.Effort
                : string.Empty;

        return new CliLaunchResult
        {
            Harness = "adapter",
            AdapterArgv = adapterArgv,
            AdapterConfig = adapterConfig,
            Mode = mode,
            Model = request.Model,
            Effort = effort,
            Preface = preface,
            PromptDir = jobDir,
            McpServers = request.McpServers,
            ExcludePaths = excludePaths.Count > 0 ? excludePaths : null,
        };
    }

    public async Task<CliLaunchResult> PrepareReviewAsync(CliReviewRequest request, CancellationToken cancellationToken)
    {
        var exe = ResolveExe(request.ExecutableOverride);
        if (exe is null)
        {
            return new CliLaunchResult { Error = "agy is not found" };
        }

        var probeError = await ProbeAsync(exe, cancellationToken).ConfigureAwait(false);
        if (probeError is not null)
        {
            return new CliLaunchResult { Error = probeError };
        }

        var jobDir = !string.IsNullOrEmpty(request.JobDir)
            ? request.JobDir
            : Path.Combine(
                Path.GetTempPath(),
                "takt-antigravity-review",
                !string.IsNullOrEmpty(request.SessionId) ? request.SessionId : Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(jobDir);

        var rulesPath = Path.Combine(jobDir, "takt-rules.md");
        var instructions = request.SystemPrompt ?? string.Empty;
        File.WriteAllText(rulesPath, instructions, new UTF8Encoding(false));

        var preface = BuildPreface(instructions, rulesPath);
        var aiflowArgv = ResolveAiflowArgv(request.AiflowArgv, request.AiflowExe);

        var serveArgv = new List<string> { exe, "acp" };
        foreach (var dir in (request.AdditionalDirs ?? []).Prepend(jobDir))
        {
            serveArgv.Add("--add-dir");
            serveArgv.Add(dir);
        }

        var adapterArgv = new List<string>(aiflowArgv ?? ["takt"])
        {
            "cli-adapter",
            "--folder",
            _pluginDir,
            "--entry",
            "CliAntigravity.dll",
        };

        var adapterConfig = new JsonObject
        {
            ["name"] = "Antigravity CLI",
            ["serve_argv"] = new JsonArray([.. serveArgv.Select(a => (JsonNode?)a)]),
            ["auto_approve_aiflow"] = false,
            ["reviewer"] = true,
        };

        var effort = string.IsNullOrWhiteSpace(request.Effort)
            ? null
            : ValidEfforts.Contains(request.Effort, StringComparer.Ordinal)
                ? request.Effort
                : string.Empty;

        return new CliLaunchResult
        {
            Harness = "adapter",
            AdapterArgv = adapterArgv,
            AdapterConfig = adapterConfig,
            Mode = "plan",
            Model = request.Model,
            Effort = effort,
            Preface = preface,
            PromptDir = jobDir,
        };
    }

    public Task<CliHookInResult> HookInAsync(CliHookInRequest request, CancellationToken cancellationToken)
    {
        JsonObject? data;
        try
        {
            data = JsonNode.Parse(request.PayloadJson) as JsonObject;
        }
        catch (JsonException)
        {
            return Task.FromResult(new CliHookInResult { PassThrough = true });
        }

        if (data is null)
        {
            return Task.FromResult(new CliHookInResult { PassThrough = true });
        }

        var sid = !string.IsNullOrEmpty(request.SessionId)
            ? request.SessionId
            : request.Plugin ? First(data, "conversationId", "session_id") : null;
        if (string.IsNullOrEmpty(sid))
        {
            return Task.FromResult(new CliHookInResult { PassThrough = true });
        }

        var evt = AsString(data["hookEventName"]) ?? AsString(data["hook_event_name"]) ?? string.Empty;
        if (evt == "PreInvocation" && NonZeroInvocation(data["invocationNum"]))
        {
            return Task.FromResult(new CliHookInResult { PassThrough = true });
        }

        var payload = new JsonObject
        {
            ["session_id"] = sid,
            ["cwd"] = data["cwd"]?.DeepClone() ?? data["workspace"]?.DeepClone(),
            ["hook_event_name"] = evt switch
            {
                "PreInvocation" => "UserPromptSubmit",
                "PostInvocation" => "Stop",
                _ => evt,
            },
        };
        if (First(data, "conversationId", "conversation_id") is { } conversationId)
        {
            payload["conversation_id"] = conversationId;
        }

        if (First(data, "lastUserInput", "prompt", "userPrompt", "input") is { } prompt)
        {
            payload["prompt"] = prompt;
        }

        if (data["toolCall"] is JsonObject call)
        {
            var name = AsString(call["name"]) ?? string.Empty;
            var args = call["args"] as JsonObject ?? call["parameters"] as JsonObject ?? new JsonObject();
            (payload["tool_name"], payload["tool_input"]) = name switch
            {
                "run_command" => ((JsonNode?)"Bash", (JsonNode?)new JsonObject { ["command"] = First(args, "CommandLine", "commandLine", "command") ?? string.Empty }),
                "write_file" => ("Write", new JsonObject { ["file_path"] = First(args, "Path", "path", "TargetFile") ?? string.Empty }),
                "edit_file" => ("Edit", new JsonObject { ["file_path"] = First(args, "Path", "path", "TargetFile") ?? string.Empty }),
                "read_file" => ("Read", new JsonObject { ["file_path"] = First(args, "Path", "path", "AbsolutePath") ?? string.Empty }),
                _ => (name, args.DeepClone()),
            };
        }

        return Task.FromResult(new CliHookInResult
        {
            CanonicalEvent = request.Event,
            CanonicalJson = payload.ToJsonString(),
        });
    }

    public Task<CliHookOutResult> HookOutAsync(CliHookOutRequest request, CancellationToken cancellationToken)
    {
        var raw = request.CanonicalResultJson?.Trim();
        if (string.IsNullOrEmpty(raw) || raw == "null")
        {
            return Task.FromResult(new CliHookOutResult { ExitCode = 0 });
        }

        JsonObject? answer;
        try
        {
            answer = JsonNode.Parse(raw) as JsonObject;
        }
        catch (JsonException)
        {
            return Task.FromResult(new CliHookOutResult { OutputJson = raw, ExitCode = 0 });
        }

        if (answer?["hookSpecificOutput"] is JsonObject specific)
        {
            if (AsString(specific["permissionDecision"]) == "deny")
            {
                var denied = new JsonObject
                {
                    ["decision"] = "deny",
                    ["reason"] = specific["permissionDecisionReason"]?.DeepClone() ?? "takt",
                };
                return Task.FromResult(new CliHookOutResult { OutputJson = denied.ToJsonString(), ExitCode = 0 });
            }

            if (AsString(specific["hookEventName"]) == "PostToolUse" && specific.ContainsKey("additionalContext"))
            {
                return Task.FromResult(new CliHookOutResult { ExitCode = 0 });
            }
        }

        return Task.FromResult(new CliHookOutResult { OutputJson = raw, ExitCode = 0 });
    }

    public async Task<CliHarnessStatus> HarnessStatusAsync(CliHarnessRequest request, CancellationToken cancellationToken)
    {
        var availableVersion = ReadPluginVersion();
        var exe = ResolveExe(null);
        if (exe is null)
        {
            return new CliHarnessStatus
            {
                HarnessId = request.HarnessId,
                Installed = false,
                AvailableVersion = availableVersion,
            };
        }

        var missing = new CliHarnessStatus
        {
            HarnessId = request.HarnessId,
            Installed = false,
            UpToDate = false,
            AvailableVersion = availableVersion,
        };

        var res = await _runner([exe, "plugin", "list", "--json"], null, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (res.Error is not null || res.ExitCode != 0)
        {
            return missing;
        }

        JsonArray? list;
        try
        {
            list = JsonNode.Parse(res.Stdout) as JsonArray;
        }
        catch (JsonException)
        {
            return missing;
        }

        var entry = list?.OfType<JsonObject>().FirstOrDefault(o => AsString(o["name"]) == PluginName);
        if (entry is null)
        {
            return missing;
        }

        var version = AsString(entry["version"]);
        var path = AsString(entry["path"]);
        if (string.IsNullOrEmpty(version) && !string.IsNullOrEmpty(path))
        {
            version = ReadStamp(path);
        }

        return new CliHarnessStatus
        {
            HarnessId = request.HarnessId,
            Installed = true,
            UpToDate = version == availableVersion,
            InstalledVersion = string.IsNullOrEmpty(version) ? null : version,
            AvailableVersion = availableVersion,
            Path = path,
        };
    }

    public Task<CliHarnessActionResult> HarnessInstallAsync(CliHarnessActionRequest request, CancellationToken cancellationToken) =>
        InstallOrUpdatePluginAsync(request, cancellationToken);

    public Task<CliHarnessActionResult> HarnessUpdateAsync(CliHarnessActionRequest request, CancellationToken cancellationToken) =>
        InstallOrUpdatePluginAsync(request, cancellationToken);

    public async Task<CliLimitsResult?> LimitsAsync(CliLimitsRequest request, CancellationToken cancellationToken)
    {
        var exe = ResolveExe(request.ExecutableOverride);
        if (exe is null)
        {
            return null;
        }

        var res = await _runner([exe, "usage", "--json"], request.WorkFolder, TimeSpan.FromSeconds(20), cancellationToken).ConfigureAwait(false);
        if (res.Error is not null)
        {
            return new CliLimitsResult
            {
                Provider = "antigravity",
                State = "network",
                Error = res.Error,
                Note = LimitNote("network", hasWindows: false, IsRussian),
            };
        }

        if (res.ExitCode != 0)
        {
            var combined = res.Stderr + "\n" + res.Stdout;
            var reason = ClassifyExit(combined);
            if (reason is not null)
            {
                return new CliLimitsResult
                {
                    Provider = "antigravity",
                    State = reason,
                    Note = LimitNote(reason, hasWindows: false, IsRussian),
                };
            }

            var cause = LastLine(res.Stderr) ?? LastLine(res.Stdout) ?? $"exit code {res.ExitCode}";
            if (cause.Length > 300)
            {
                cause = cause[..300];
            }

            return new CliLimitsResult
            {
                Provider = "antigravity",
                State = "network",
                Error = cause,
                Note = LimitNote("network", hasWindows: false, IsRussian),
            };
        }

        var parsed = ParseUsage(res.Stdout, IsRussian);
        if (parsed is null)
        {
            return new CliLimitsResult
            {
                Provider = "antigravity",
                State = "bad_response",
                Error = "agy usage --json: an answer that cannot be read",
                Note = LimitNote("bad_response", hasWindows: false, IsRussian),
            };
        }

        if (parsed.State != "ok")
        {
            return parsed;
        }

        string? identity = null;
        try
        {
            var loginRes = await _runner([exe, "login", "--status"], request.WorkFolder, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            if (loginRes.Error is null && loginRes.ExitCode == 0)
            {
                identity = ParseIdentity(loginRes.Stdout);
            }
        }
        catch (Exception)
        {
        }

        if (identity is null)
        {
            return parsed;
        }

        return parsed with
        {
            AccountId = identity,
            AdditionalProviders = parsed.AdditionalProviders?.Select(p => p with { AccountId = identity }).ToList(),
        };
    }

    internal static string? ModeOf(string? mode) => mode switch
    {
        "bypassPermissions" or "auto" => null,
        "acceptEdits" => "accept-edits",
        "plan" => "plan",
        _ => "default",
    };

    internal static string? BuildPreface(string instructions, string rulesPath)
    {
        var rules = instructions.Trim();
        if (rules.Length == 0)
        {
            return null;
        }

        return rules.Length <= InlineRules
            ? "<takt-instructions>\n" + rules + "\n</takt-instructions>\n\n"
            : $"Your instructions are in the file {rulesPath}. Read the whole file first and follow it for the whole conversation.\n\n";
    }

    internal static IReadOnlyList<string> ParseModels(string output) =>
        [.. output.Split('\n')
            .Select(l => ParseAntigravityModel(l.Trim()))
            .Where(m => m.Length is > 0 and <= 200 && !m.Any(char.IsWhiteSpace))
            .Distinct(StringComparer.Ordinal)
            .Take(MaxModels)];

    internal static string ParseAntigravityModel(string line)
    {
        if (line.Length == 0)
        {
            return string.Empty;
        }

        var sep = line.IndexOf('\t');
        if (sep < 0)
        {
            sep = line.IndexOf("  ", StringComparison.Ordinal);
        }

        var slug = (sep >= 0 ? line[..sep] : line).Trim();
        if (slug.Length == 0 || slug.Any(char.IsWhiteSpace))
        {
            return string.Empty;
        }

        return EffortSuffixRegex().Replace(slug, string.Empty);
    }

    internal static string? ParseIdentity(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var idx = line.IndexOf(SignedInPrefix, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                continue;
            }

            var value = line[(idx + SignedInPrefix.Length)..].Trim();
            var paren = value.IndexOf('(');
            if (paren >= 0)
            {
                value = value[..paren].Trim();
            }

            value = value.TrimEnd('.').Trim();
            if (value.Length > 0)
            {
                return value;
            }
        }

        return null;
    }

    internal static string? ClassifyExit(string text)
    {
        if (ContainsAny(text, "usage is not available", "no quota", "api key", "application default credentials"))
        {
            return "no_limits";
        }

        if (ContainsAny(text, "not signed in", "sign in", "login", "credentials", "unauthenticated"))
        {
            return "no_login";
        }

        if (ContainsAny(text, "unknown command", "unknown flag"))
        {
            return "unavailable";
        }

        return null;
    }

    internal static CliLimitsResult? ParseUsage(string text, bool russian = false)
    {
        JsonObject? json;
        try
        {
            json = JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }

        if (json is null || AsString(json["status"]) != "SUCCESS")
        {
            return null;
        }

        if (json["command"] is not JsonObject cmd
            || cmd["data"] is not JsonObject data
            || data["groups"] is not JsonArray groups)
        {
            return null;
        }

        Dictionary<string, CliLimitWindow>? gemini = null;
        Dictionary<string, CliLimitWindow>? thirdParty = null;

        foreach (var groupNode in groups)
        {
            if (groupNode is not JsonObject group || group["buckets"] is not JsonArray buckets)
            {
                return null;
            }

            var groupName = AsString(group["name"]) ?? string.Empty;
            var isGeminiGroup = groupName.Contains("Gemini", StringComparison.OrdinalIgnoreCase);
            var isThirdPartyGroup = groupName.Contains("Claude", StringComparison.OrdinalIgnoreCase)
                || groupName.Contains("GPT", StringComparison.OrdinalIgnoreCase);

            foreach (var bucketNode in buckets)
            {
                if (bucketNode is not JsonObject bucket)
                {
                    return null;
                }

                var id = AsString(bucket["id"]) ?? string.Empty;
                bool targetThirdParty;
                if (id.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase))
                {
                    targetThirdParty = false;
                }
                else if (id.StartsWith("3p-", StringComparison.OrdinalIgnoreCase))
                {
                    targetThirdParty = true;
                }
                else if (isGeminiGroup)
                {
                    targetThirdParty = false;
                }
                else if (isThirdPartyGroup)
                {
                    targetThirdParty = true;
                }
                else
                {
                    continue;
                }

                var windowKey = AsString(bucket["window"]) switch
                {
                    "5h" => "five_hour",
                    "weekly" => "week",
                    _ => null,
                };
                if (windowKey is null)
                {
                    continue;
                }

                var parsedWindow = ParseBucket(windowKey, bucket);
                if (parsedWindow is null)
                {
                    return null;
                }

                if (targetThirdParty)
                {
                    thirdParty ??= new Dictionary<string, CliLimitWindow>(StringComparer.Ordinal);
                    thirdParty[windowKey] = parsedWindow;
                }
                else
                {
                    gemini ??= new Dictionary<string, CliLimitWindow>(StringComparer.Ordinal);
                    gemini[windowKey] = parsedWindow;
                }
            }
        }

        if (gemini is null && thirdParty is null)
        {
            return new CliLimitsResult
            {
                Provider = "antigravity",
                State = "no_limits",
                Note = LimitNote("no_limits", hasWindows: false, russian),
            };
        }

        var orderedGemini = OrderWindows(gemini);
        var additional = thirdParty is null
            ? null
            : new List<CliLimitsResult>
            {
                new()
                {
                    Provider = "antigravity_3p",
                    State = "ok",
                    Windows = OrderWindows(thirdParty),
                    Complete = true,
                    Note = thirdParty.Count == 0 ? LimitNote(null, hasWindows: false, russian) : null,
                },
            };

        return new CliLimitsResult
        {
            Provider = "antigravity",
            State = "ok",
            Windows = orderedGemini,
            Complete = true,
            Note = orderedGemini.Count == 0 ? LimitNote(null, hasWindows: false, russian) : null,
            AdditionalProviders = additional,
        };
    }

    private static List<CliLimitWindow> OrderWindows(Dictionary<string, CliLimitWindow>? map)
    {
        if (map is null)
        {
            return [];
        }

        return [.. WindowOrder.Where(map.ContainsKey).Select(k => map[k])];
    }

    private static CliLimitWindow? ParseBucket(string windowKey, JsonObject bucket)
    {
        var remaining = ReadNumber(bucket["remaining_fraction"]);
        if (remaining is not double rem || !double.IsFinite(rem))
        {
            return null;
        }

        DateTimeOffset? resetsAt = null;
        var rawReset = AsString(bucket["reset_time"]);
        if (!string.IsNullOrEmpty(rawReset))
        {
            if (!DateTimeOffset.TryParse(rawReset, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            {
                return null;
            }

            if (parsed > DateTimeOffset.UnixEpoch)
            {
                resetsAt = parsed.ToUniversalTime();
            }
        }

        if (resetsAt is null)
        {
            return rem >= 1.0
                ? new CliLimitWindow { Key = windowKey, UsedPercent = 0, NotStarted = true }
                : null;
        }

        var used = Math.Clamp((1.0 - rem) * 100.0, 0.0, 100.0);
        return new CliLimitWindow
        {
            Key = windowKey,
            UsedPercent = used,
            ResetsAt = resetsAt.Value.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        };
    }

    private static string? LimitNote(string? reason, bool hasWindows, bool russian = false) => reason switch
    {
        "no_login" => russian
            ? "В Antigravity CLI на этом компьютере нет входа в Google: выполните agy login"
            : "Antigravity CLI has no Google login on this computer: run agy login",
        "no_limits" => russian
            ? "У этого аккаунта Antigravity нет квот подписки"
            : "this Antigravity account has no subscription quotas",
        "unavailable" => russian
            ? "Эта версия Antigravity CLI не поддерживает agy usage: обновите agy"
            : "this Antigravity CLI version does not support agy usage: update agy",
        "network" or "bad_response" when !hasWindows => russian
            ? "Antigravity CLI не сообщил лимиты"
            : "Antigravity CLI did not tell the usage",
        "network" or "bad_response" => russian
            ? "Antigravity CLI не сообщил новые лимиты; показаны последние данные"
            : "Antigravity CLI did not tell the new usage; the last data are shown",
        null when !hasWindows => russian
            ? "На этом тарифе нет лимитов на 5 часов и на неделю"
            : "this plan has no limits of 5 hours and of a week",
        _ => null,
    };

    private async Task<string?> ProbeAsync(string exe, CancellationToken cancellationToken)
    {
        var key = ProbeKey(exe);
        if (key is not null && Probes.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var ver = await _runner([exe, "--version"], null, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        if (ver.Error is not null)
        {
            return $"could not run {exe}: {ver.Error}";
        }

        var verMatch = SemVerRegex().Match(ver.Stdout + "\n" + ver.Stderr);
        if (!verMatch.Success || !Version.TryParse(verMatch.Value, out var found))
        {
            var err = $"could not tell the version of agy ({exe} --version)";
            if (key is not null)
            {
                Probes[key] = err;
            }

            return err;
        }

        if (found < MinVersion)
        {
            var err = $"agy {found} is too old: {MinVersion} or newer is needed; update it";
            if (key is not null)
            {
                Probes[key] = err;
            }

            return err;
        }

        var help = await _runner([exe, "--help"], null, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        if (help.Error is not null)
        {
            return $"could not run {exe}: {help.Error}";
        }

        string? result = AcpWordRegex().IsMatch(help.Stdout + "\n" + help.Stderr)
            ? null
            : "this agy has no acp command; update it";
        if (key is not null)
        {
            Probes[key] = result;
        }

        return result;
    }

    private static string? ProbeKey(string exe)
    {
        try
        {
            return File.Exists(exe) ? $"{exe}|{File.GetLastWriteTimeUtc(exe).Ticks}" : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private void StageWorkspace(string cwd, IReadOnlyList<string> aiflowArgv, bool isRun, List<string> excludePaths)
    {
        var agentsRoot = Path.Combine(cwd, ".agents");
        Directory.CreateDirectory(agentsRoot);

        const string hooksRel = ".agents/hooks.json";
        if (!_isTracked(cwd, hooksRel))
        {
            MergeJson(Path.Combine(agentsRoot, "hooks.json"), file => file[Group] = BuildHooks(aiflowArgv));
            excludePaths.Add(hooksRel);
        }

        CleanLegacyMcpConfig(Path.Combine(agentsRoot, "mcp_config.json"));

        if (isRun)
        {
            RemoveWorkspacePlugin(cwd, agentsRoot);
            return;
        }

        StageWorkspacePlugin(cwd, agentsRoot, aiflowArgv, excludePaths);
        StageSubagents(cwd, agentsRoot, excludePaths);
    }

    private void StageWorkspacePlugin(string cwd, string agentsRoot, IReadOnlyList<string> aiflowArgv, List<string> excludePaths)
    {
        var pluginDir = Path.Combine(agentsRoot, "plugins", WorkspacePlugin);
        const string manifestRel = $".agents/plugins/{WorkspacePlugin}/plugin.json";
        if (!_isTracked(cwd, manifestRel))
        {
            Directory.CreateDirectory(pluginDir);
            MergeJson(Path.Combine(pluginDir, "plugin.json"), file =>
            {
                file["name"] = WorkspacePlugin;
                file["version"] = "0.0.0";
                file["description"] = "Managed Takt session MCP servers";
            });
            excludePaths.Add(manifestRel);
        }

        const string mcpRel = $".agents/plugins/{WorkspacePlugin}/mcp_config.json";
        if (!_isTracked(cwd, mcpRel))
        {
            Directory.CreateDirectory(pluginDir);
            MergeJson(Path.Combine(pluginDir, "mcp_config.json"), file =>
            {
                var servers = file["mcpServers"] as JsonObject ?? new JsonObject();
                file["mcpServers"] = servers;
                servers["takt"] = new JsonObject
                {
                    ["command"] = aiflowArgv[0],
                    ["args"] = new JsonArray([.. aiflowArgv.Skip(1).Append("mcp").Select(a => (JsonNode?)a)]),
                };
                var eagerTools = new JsonObject();
                foreach (var t in LspTools)
                {
                    eagerTools[t] = new JsonObject { ["eager"] = true };
                }

                servers[ManagedLspServer] = new JsonObject
                {
                    ["command"] = aiflowArgv[0],
                    ["args"] = new JsonArray([.. aiflowArgv.Skip(1).Concat(["lsp-mcp", "--cwd", cwd]).Select(a => (JsonNode?)a)]),
                    ["cwd"] = cwd,
                    ["tools"] = eagerTools,
                };
            });
            excludePaths.Add(mcpRel);
        }
    }

    private void RemoveWorkspacePlugin(string cwd, string agentsRoot)
    {
        var pluginDir = Path.Combine(agentsRoot, "plugins", WorkspacePlugin);
        if (!Directory.Exists(pluginDir))
        {
            return;
        }

        foreach (var name in new[] { "plugin.json", "mcp_config.json" })
        {
            var path = Path.Combine(pluginDir, name);
            var rel = $".agents/plugins/{WorkspacePlugin}/{name}";
            if (File.Exists(path) && !_isTracked(cwd, rel))
            {
                File.Delete(path);
            }
        }

        try
        {
            if (!Directory.EnumerateFileSystemEntries(pluginDir).Any())
            {
                Directory.Delete(pluginDir);
            }
        }
        catch (Exception)
        {
        }
    }

    private void StageSubagents(string cwd, string agentsRoot, List<string> excludePaths)
    {
        var srcDir = Path.Combine(_pluginDir, "harness", "agents");
        var destDir = Path.Combine(agentsRoot, "agents");
        foreach (var name in StagedAgents)
        {
            var rel = $".agents/agents/{name}.md";
            if (_isTracked(cwd, rel))
            {
                continue;
            }

            var src = Path.Combine(srcDir, $"{name}.md");
            if (!File.Exists(src))
            {
                continue;
            }

            var content = File.ReadAllText(src, Encoding.UTF8);
            var dest = Path.Combine(destDir, $"{name}.md");
            Directory.CreateDirectory(destDir);
            if (!File.Exists(dest) || File.ReadAllText(dest, Encoding.UTF8) != content)
            {
                File.WriteAllText(dest, content, new UTF8Encoding(false));
            }

            excludePaths.Add(rel);
        }
    }

    private static void CleanLegacyMcpConfig(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        MergeJson(path, file =>
        {
            if (file["mcpServers"] is JsonObject servers)
            {
                servers.Remove("takt");
                servers.Remove("aiflow");
                servers.Remove(ManagedLspServer);
                servers.Remove("aiflow-lsp");
            }
        });
    }

    private static JsonObject BuildHooks(IReadOnlyList<string> aiflowArgv)
    {
        JsonObject Handler(string name) => new()
        {
            ["type"] = "command",
            ["command"] = FormatHookCommand(aiflowArgv, name),
            ["timeout"] = 30,
        };

        JsonObject GroupOf(string matcher, string name) => new()
        {
            ["matcher"] = matcher,
            ["hooks"] = new JsonArray(Handler(name)),
        };

        return new JsonObject
        {
            ["PreToolUse"] = new JsonArray(GroupOf(GuardedTools, "search-guard")),
            ["PostToolUse"] = new JsonArray(
                GroupOf(string.Empty, "inbox"),
                GroupOf(PostGuardedTools, "search-guard")),
            ["PreInvocation"] = new JsonArray(Handler("prompt")),
            ["Stop"] = new JsonArray(Handler("inbox")),
        };
    }

    private async Task<CliHarnessActionResult> InstallOrUpdatePluginAsync(CliHarnessActionRequest request, CancellationToken cancellationToken)
    {
        var version = ReadPluginVersion();
        var stageDir = Path.Combine(_context?.DataFolder ?? Path.Combine(Path.GetTempPath(), "takt-cli-antigravity"), "staged", "antigravity");
        try
        {
            StageHarnessPlugin(stageDir, version, request.SharedAssetsDir, ResolveAiflowArgv(request.AiflowArgv, request.AiflowExe));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new CliHarnessActionResult { Ok = false, Error = $"failed to stage Antigravity plugin: {e.Message}" };
        }

        var exe = ResolveExe(null);
        if (exe is null)
        {
            return new CliHarnessActionResult { Ok = false, Error = "Antigravity CLI is not found on this machine" };
        }

        var res = await _runner([exe, "plugin", "install", stageDir], null, TimeSpan.FromSeconds(300), cancellationToken).ConfigureAwait(false);
        if (res.Error is not null || res.ExitCode != 0)
        {
            var detail = res.Error ?? (res.Stdout + "\n" + res.Stderr).Trim();
            if (IsPluginLockError(detail))
            {
                var fallback = await TryInPlaceUpdateAsync(exe, stageDir, version, cancellationToken).ConfigureAwait(false);
                if (fallback is not null)
                {
                    return fallback;
                }
            }

            return new CliHarnessActionResult
            {
                Ok = false,
                Error = $"agy plugin install: exit {res.ExitCode}" + (detail.Length > 0 ? $": {detail}" : string.Empty),
            };
        }

        return new CliHarnessActionResult
        {
            Ok = true,
            Changed = true,
            Path = stageDir,
            Message = "Open a new Antigravity CLI session: plugins load at start.",
        };
    }

    private static bool IsPluginLockError(string text) =>
        ContainsAny(text, "in use by another process", "being used by another process");

    private async Task<CliHarnessActionResult?> TryInPlaceUpdateAsync(
        string exe,
        string stageDir,
        string expectedVersion,
        CancellationToken cancellationToken)
    {
        var targetDir = await ResolveInstalledPluginPathAsync(exe, cancellationToken).ConfigureAwait(false);
        if (targetDir is null)
        {
            return null;
        }

        try
        {
            SyncDirectoryInPlace(stageDir, targetDir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new CliHarnessActionResult
            {
                Ok = false,
                Path = targetDir,
                Error = $"failed to update Antigravity plugin in place at {targetDir}: {e.Message}",
            };
        }

        var (listed, listedVersion) = await QueryInstalledPluginVersionAsync(exe, targetDir, cancellationToken).ConfigureAwait(false);
        if (listed && !string.Equals(listedVersion, expectedVersion, StringComparison.Ordinal))
        {
            return new CliHarnessActionResult
            {
                Ok = false,
                Path = targetDir,
                Error = $"in-place update wrote files to {targetDir}, but agy plugin list still reports version '{listedVersion ?? "unknown"}' instead of '{expectedVersion}'",
            };
        }

        return new CliHarnessActionResult
        {
            Ok = true,
            Changed = true,
            Path = targetDir,
            Message = "Updated Takt plugin files in place. Open a new Antigravity CLI session: plugins load at start.",
        };
    }

    private async Task<string?> ResolveInstalledPluginPathAsync(string exe, CancellationToken cancellationToken)
    {
        var res = await _runner([exe, "plugin", "list", "--json"], null, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (res.Error is null && res.ExitCode == 0)
        {
            try
            {
                if (JsonNode.Parse(res.Stdout) is JsonArray list)
                {
                    var entry = list.OfType<JsonObject>().FirstOrDefault(o => AsString(o["name"]) == PluginName);
                    var listedPath = entry is not null ? AsString(entry["path"]) : null;
                    if (!string.IsNullOrEmpty(listedPath)
                        && Directory.Exists(listedPath)
                        && File.Exists(Path.Combine(listedPath, "plugin.json")))
                    {
                        return listedPath;
                    }
                }
            }
            catch (JsonException)
            {
            }
        }

        if (!string.IsNullOrEmpty(_userProfile))
        {
            var defaultPath = Path.Combine(_userProfile, ".gemini", "config", "plugins", PluginName);
            if (Directory.Exists(defaultPath) && File.Exists(Path.Combine(defaultPath, "plugin.json")))
            {
                return defaultPath;
            }
        }

        return null;
    }

    private async Task<(bool Listed, string? Version)> QueryInstalledPluginVersionAsync(
        string exe,
        string fallbackDir,
        CancellationToken cancellationToken)
    {
        var res = await _runner([exe, "plugin", "list", "--json"], null, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (res.Error is not null || res.ExitCode != 0)
        {
            return (false, null);
        }

        try
        {
            if (JsonNode.Parse(res.Stdout) is not JsonArray list)
            {
                return (false, null);
            }

            var entry = list.OfType<JsonObject>().FirstOrDefault(o => AsString(o["name"]) == PluginName);
            if (entry is null)
            {
                return (false, null);
            }

            var version = AsString(entry["version"]);
            if (string.IsNullOrEmpty(version))
            {
                version = ReadStamp(AsString(entry["path"]) ?? fallbackDir);
            }

            return (true, version);
        }
        catch (JsonException)
        {
            return (false, null);
        }
    }

    private static void SyncDirectoryInPlace(string sourceDir, string targetDir)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var stagedFiles = new HashSet<string>(cmp);

        foreach (var srcFile in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, srcFile);
            stagedFiles.Add(rel);
            var destFile = Path.Combine(targetDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
            File.Copy(srcFile, destFile, overwrite: true);
        }

        foreach (var existingFile in Directory.EnumerateFiles(targetDir, "*", SearchOption.AllDirectories).ToList())
        {
            var rel = Path.GetRelativePath(targetDir, existingFile);
            if (stagedFiles.Contains(rel))
            {
                continue;
            }

            try
            {
                File.Delete(existingFile);
            }
            catch (Exception)
            {
            }
        }

        var existingDirs = Directory.EnumerateDirectories(targetDir, "*", SearchOption.AllDirectories)
            .OrderByDescending(d => d.Length)
            .ToList();
        foreach (var dir in existingDirs)
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir, recursive: false);
                }
            }
            catch (Exception)
            {
            }
        }
    }

    private void StageHarnessPlugin(string stageDir, string version, string? sharedAssetsDir, IReadOnlyList<string>? aiflowArgv)
    {
        if (Directory.Exists(stageDir))
        {
            Directory.Delete(stageDir, recursive: true);
        }

        Directory.CreateDirectory(stageDir);
        if (!string.IsNullOrEmpty(sharedAssetsDir) && Directory.Exists(sharedAssetsDir))
        {
            var skillsSrc = Path.Combine(sharedAssetsDir, "skills");
            if (Directory.Exists(skillsSrc))
            {
                CopyDirectory(skillsSrc, Path.Combine(stageDir, "skills"));
            }

            var contextSrc = Path.Combine(sharedAssetsDir, "TAKT.md");
            if (File.Exists(contextSrc))
            {
                var rulesDir = Path.Combine(stageDir, "rules");
                Directory.CreateDirectory(rulesDir);
                File.Copy(contextSrc, Path.Combine(rulesDir, "AGENTS.md"), overwrite: true);
            }
        }

        var harnessSrc = Path.Combine(_pluginDir, "harness");
        if (Directory.Exists(harnessSrc))
        {
            CopyDirectory(harnessSrc, stageDir);
        }

        var manifestPath = Path.Combine(stageDir, "plugin.json");
        if (File.Exists(manifestPath) && JsonNode.Parse(File.ReadAllText(manifestPath, Encoding.UTF8)) is JsonObject manifest)
        {
            manifest["version"] = version;
            File.WriteAllText(manifestPath, manifest.ToJsonString(WriteIndented).ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false));
        }

        var mcpPath = Path.Combine(stageDir, "mcp_config.json");
        if (aiflowArgv is { Count: > 0 } && File.Exists(mcpPath)
            && JsonNode.Parse(File.ReadAllText(mcpPath, Encoding.UTF8)) is JsonObject mcpJson
            && mcpJson["mcpServers"] is JsonObject servers)
        {
            servers["takt"] = new JsonObject
            {
                ["command"] = aiflowArgv[0],
                ["args"] = new JsonArray([.. aiflowArgv.Skip(1).Append("mcp").Select(a => (JsonNode?)a)]),
            };
            if (servers["lsp"] is JsonObject lsp)
            {
                lsp["command"] = aiflowArgv[0];
                if (aiflowArgv.Count > 1)
                {
                    lsp["args"] = new JsonArray([.. aiflowArgv.Skip(1).Concat(["lsp-mcp", "--plugin"]).Select(a => (JsonNode?)a)]);
                }
            }

            File.WriteAllText(mcpPath, mcpJson.ToJsonString(WriteIndented).ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false));
        }

        File.WriteAllText(Path.Combine(stageDir, StampFile), version + "\n", new UTF8Encoding(false));
    }

    private string? ResolveExe(string? executableOverride) =>
        !string.IsNullOrWhiteSpace(executableOverride) ? executableOverride : _which("agy");

    private string ReadPluginVersion()
    {
        var path = Path.Combine(_pluginDir, "plugin.json");
        try
        {
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is JsonObject obj
                && AsString(obj["version"]) is { Length: > 0 } v)
            {
                return v;
            }
        }
        catch (Exception)
        {
        }

        return "1.0.0";
    }

    private static string FormatHookCommand(IReadOnlyList<string> aiflow, string name)
    {
        var prefix = string.Join(' ', aiflow.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        return $"{prefix} hook {name} --cli antigravity";
    }

    private static IReadOnlyList<string>? ResolveAiflowArgv(IReadOnlyList<string>? argv, string? exe) =>
        argv is { Count: > 0 } ? argv : !string.IsNullOrEmpty(exe) ? [exe] : null;

    private static void MergeJson(string path, Action<JsonObject> change)
    {
        JsonObject doc = new();
        string? beforeCanonical = null;
        if (File.Exists(path))
        {
            try
            {
                var raw = File.ReadAllText(path, Encoding.UTF8);
                if (JsonNode.Parse(raw) is JsonObject parsed)
                {
                    doc = parsed;
                    beforeCanonical = doc.ToJsonString();
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                doc = new JsonObject();
            }
        }

        change(doc);
        if (beforeCanonical is not null && beforeCanonical == doc.ToJsonString())
        {
            return;
        }

        var after = doc.ToJsonString(WriteIndented).ReplaceLineEndings("\n") + "\n";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, after, new UTF8Encoding(false));
    }

    internal static bool DefaultIsTracked(string cwd, string relPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(cwd);
            psi.ArgumentList.Add("ls-files");
            psi.ArgumentList.Add("--error-unmatch");
            psi.ArgumentList.Add(relPath);
            using var p = Process.Start(psi);
            if (p is null)
            {
                return false;
            }

            p.StandardInput.Close();
            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(5000))
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(500);
                }
                catch (Exception)
                {
                }

                return false;
            }

            Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromMilliseconds(500));
            return p.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? DefaultWhich(string name)
    {
        if (Path.IsPathRooted(name))
        {
            return File.Exists(name) ? name : null;
        }

        var searchDirs = new List<string>();
        void AddPath(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            foreach (var dir in value.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = dir.Trim().Trim('"');
                if (trimmed.Length > 0 && !searchDirs.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                {
                    searchDirs.Add(trimmed);
                }
            }
        }

        AddPath(Environment.GetEnvironmentVariable("PATH"));
        if (OperatingSystem.IsWindows())
        {
            AddPath(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User));
            AddPath(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localAppData))
            {
                searchDirs.Add(Path.Combine(localAppData, "agy", "bin"));
            }
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                searchDirs.Add(Path.Combine(home, ".local", "bin"));
            }
        }

        var exts = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];

        foreach (var dir in searchDirs)
        {
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir, name.EndsWith(ext, StringComparison.OrdinalIgnoreCase) ? name : name + ext);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static async Task<AgyCommandResult> DefaultRunAsync(
        IReadOnlyList<string> argv,
        string? cwd,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = argv[0],
                WorkingDirectory = !string.IsNullOrEmpty(cwd) && Directory.Exists(cwd) ? cwd : Environment.CurrentDirectory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
                CreateNoWindow = true,
            };
            for (var i = 1; i < argv.Count; i++)
            {
                psi.ArgumentList.Add(argv[i]);
            }

            using var process = new Process { StartInfo = psi };
            process.Start();
            process.StandardInput.Close();
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                }

                return new AgyCommandResult(-1, string.Empty, string.Empty,
                    $"{Path.GetFileNameWithoutExtension(argv[0])} did not answer in {(int)timeout.TotalSeconds} s.");
            }

            return new AgyCommandResult(process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new AgyCommandResult(-1, string.Empty, string.Empty, e.Message);
        }
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, file);
            var target = Path.Combine(destDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static string? ReadStamp(string folder)
    {
        try
        {
            var path = Path.Combine(folder, StampFile);
            return File.Exists(path) && File.ReadAllText(path, Encoding.UTF8).Trim() is { Length: > 0 } v ? v : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool NonZeroInvocation(JsonNode? node) =>
        node is JsonValue v
        && ((v.TryGetValue<int>(out var i) && i != 0) || (v.TryGetValue<long>(out var l) && l != 0));

    private static bool ContainsAny(string text, params string[] needles) =>
        needles.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase));

    private static double? ReadNumber(JsonNode? node)
    {
        if (node is not JsonValue v)
        {
            return null;
        }

        if (v.GetValueKind() == JsonValueKind.Number && v.TryGetValue(out double d))
        {
            return d;
        }

        if (v.GetValueKind() == JsonValueKind.String
            && double.TryParse(v.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string? First(JsonObject o, params string[] keys) =>
        keys.Select(k => AsString(o[k])).FirstOrDefault(v => !string.IsNullOrEmpty(v));

    private static string? VersionOf(string output)
    {
        var match = VersionRegex().Match(output);
        if (match.Success)
        {
            return match.Value;
        }

        var line = FirstLine(output);
        return line.Length == 0 ? null : line.Length > 40 ? line[..40] : line;
    }

    private static string FirstLine(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var nl = trimmed.IndexOf('\n');
        var line = (nl >= 0 ? trimmed[..nl] : trimmed).Trim();
        return line.Length > 300 ? line[..300] : line;
    }

    private static string? LastLine(string text) =>
        text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);

    private static string? AsString(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    [GeneratedRegex(@"\d+(?:\.\d+)+(?:-[0-9A-Za-z.]+)?")]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"\d+\.\d+\.\d+")]
    private static partial Regex SemVerRegex();

    [GeneratedRegex(@"\bacp\b")]
    private static partial Regex AcpWordRegex();

    [GeneratedRegex(@"-(?:low|medium|high|xhigh|max)$", RegexOptions.IgnoreCase)]
    private static partial Regex EffortSuffixRegex();
}
