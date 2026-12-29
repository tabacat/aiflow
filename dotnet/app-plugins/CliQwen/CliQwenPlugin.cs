using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Plugin;
using Aiflow.Plugin.Cli;

namespace CliQwen;

internal sealed record QwenCommandResult(int ExitCode, string Stdout, string Stderr, string? Error = null);

internal delegate Task<QwenCommandResult> QwenCommandRunner(
    IReadOnlyList<string> argv,
    string? cwd,
    TimeSpan timeout,
    CancellationToken cancellationToken);

public sealed partial class CliQwenPlugin : IAppPlugin, ICliIntegration
{
    public const string SettingsVariable = "QWEN_CODE_SYSTEM_SETTINGS_PATH";
    public const string GuardedTools = "run_shell_command|write_file|edit|replace";
    private const string ExtensionName = "aiflow";
    private const string ManifestFile = "qwen-extension.json";
    private const string StampFile = "aiflow-version";
    private const string RunMcpAllow = "mcp__aiflow_run";

    private static readonly JsonSerializerOptions WriteIndented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly QwenCommandRunner _runner;
    private readonly Func<string, string?> _which;
    private readonly Func<string, string?> _getEnv;
    private readonly Func<string> _userHome;
    private readonly string _pluginDir;
    private IPluginContext? _context;

    public CliQwenPlugin()
        : this(DefaultRunAsync, DefaultWhich, Environment.GetEnvironmentVariable,
            () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), null)
    {
    }

    internal CliQwenPlugin(
        QwenCommandRunner runner,
        Func<string, string?> which,
        Func<string, string?> getEnv,
        Func<string> userHome,
        string? pluginDirOverride = null)
    {
        _runner = runner;
        _which = which;
        _getEnv = getEnv;
        _userHome = userHome;
        _pluginDir = pluginDirOverride ?? DefaultPluginDir();
    }

    private static string DefaultPluginDir() =>
        Path.GetDirectoryName(typeof(CliQwenPlugin).Assembly.Location) is { Length: > 0 } dir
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

        var res = await _runner([exe, "--version"], request.WorkFolder, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (res.Error is not null)
        {
            return new CliDetectResult { Installed = true, SignedIn = false, Executable = exe, Error = res.Error };
        }

        if (res.ExitCode != 0)
        {
            var detail = FirstLine(res.Stderr.Trim().Length > 0 ? res.Stderr : res.Stdout);
            var err = $"qwen --version: exit {res.ExitCode}" + (detail.Length > 0 ? $": {detail}" : string.Empty);
            return new CliDetectResult { Installed = true, SignedIn = false, Executable = exe, Error = err };
        }

        return new CliDetectResult
        {
            Installed = true,
            SignedIn = true,
            Version = VersionOf(res.Stdout + "\n" + res.Stderr),
            Executable = exe,
        };
    }

    public Task<CliModelsResult> ModelsAsync(CliModelsRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new CliModelsResult());

    public Task<CliLoginResult> LoginAsync(CliLoginRequest request, CancellationToken cancellationToken)
    {
        var exe = ResolveExe(request.ExecutableOverride) ?? "qwen";
        return Task.FromResult(new CliLoginResult
        {
            Ok = true,
            Command = [exe],
            Message = "Start `qwen` in a terminal and choose a login with /auth, or set the API key in its settings.",
        });
    }

    public Task<CliLaunchResult> PrepareSessionAsync(CliSessionRequest request, CancellationToken cancellationToken)
    {
        var program = ResolveProgram(request.ExecutableOverride);
        if (program is null)
        {
            return Task.FromResult(new CliLaunchResult { Error = "qwen is not found" });
        }

        var jobDir = !string.IsNullOrEmpty(request.JobDir)
            ? request.JobDir
            : Path.Combine(Path.GetTempPath(), "aiflow-qwen", request.SessionId);
        var approval = ApprovalMode(request.PermissionMode);
        var dirs = (request.AdditionalDirs ?? []).Prepend(jobDir);
        var argv = BuildArgv(program, approval, request.Model, dirs);

        var aiflowArgv = ResolveAiflowArgv(request.AiflowArgv, request.AiflowExe);
        var isRun = !string.IsNullOrEmpty(request.Access) || (request.McpServers is { Count: > 0 });
        var system = ReadSystemSettings(jobDir, _getEnv(SettingsVariable));
        var settings = BuildSettings(system, aiflowArgv, isRun);
        WriteSessionFiles(jobDir, request.SystemPrompt ?? string.Empty, settings);

        return Task.FromResult(new CliLaunchResult
        {
            Harness = "acp",
            ServeArgv = argv,
            Env = new Dictionary<string, string> { [SettingsVariable] = Path.Combine(jobDir, "settings.json") },
            Model = request.Model,
            PromptDir = jobDir,
            McpServers = request.McpServers,
            Acp = BuildAcpLaunch(),
        });
    }

    public Task<CliLaunchResult> PrepareReviewAsync(CliReviewRequest request, CancellationToken cancellationToken)
    {
        var program = ResolveProgram(request.ExecutableOverride);
        if (program is null)
        {
            return Task.FromResult(new CliLaunchResult { Error = "qwen is not found" });
        }

        var jobDir = !string.IsNullOrEmpty(request.JobDir)
            ? request.JobDir
            : Path.Combine(Path.GetTempPath(), "aiflow-qwen-review", Guid.NewGuid().ToString("N")[..8]);
        var dirs = (request.AdditionalDirs ?? []).Prepend(jobDir);
        var argv = BuildArgv(program, "plan", request.Model, dirs);

        var ownSettings = request.ExtraEnv is not null && request.ExtraEnv.TryGetValue(SettingsVariable, out var own)
            ? own
            : _getEnv(SettingsVariable);
        var system = ReadSystemSettings(jobDir, ownSettings);
        var settings = BuildSettings(system, aiflow: null, run: false);
        WriteSessionFiles(jobDir, request.SystemPrompt ?? string.Empty, settings);

        return Task.FromResult(new CliLaunchResult
        {
            Harness = "acp",
            ServeArgv = argv,
            Env = new Dictionary<string, string> { [SettingsVariable] = Path.Combine(jobDir, "settings.json") },
            Model = request.Model,
            PromptDir = jobDir,
            Acp = BuildAcpLaunch(),
        });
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

        var copy = (JsonObject)data.DeepClone();
        if (!string.IsNullOrEmpty(request.SessionId))
        {
            copy["session_id"] = request.SessionId;
        }

        var input = copy["tool_input"] as JsonObject ?? new JsonObject();
        switch (AsString(copy["tool_name"]))
        {
            case "run_shell_command" or "shell":
                copy["tool_name"] = "Bash";
                copy["tool_input"] = new JsonObject
                {
                    ["command"] = AsString(input["command"]) ?? AsString(input["cmd"]) ?? string.Empty,
                };
                break;
            case "write_file":
                copy["tool_name"] = "Write";
                copy["tool_input"] = new JsonObject { ["file_path"] = FilePath(input) };
                break;
            case "edit" or "replace":
                copy["tool_name"] = "Edit";
                copy["tool_input"] = new JsonObject { ["file_path"] = FilePath(input) };
                break;
        }

        return Task.FromResult(new CliHookInResult
        {
            CanonicalEvent = request.Event,
            CanonicalJson = copy.ToJsonString(),
        });
    }

    public Task<CliHookOutResult> HookOutAsync(CliHookOutRequest request, CancellationToken cancellationToken)
    {
        var raw = request.CanonicalResultJson?.Trim();
        var output = string.IsNullOrEmpty(raw) || raw == "null" ? null : raw;
        return Task.FromResult(new CliHookOutResult { OutputJson = output, ExitCode = 0 });
    }

    public Task<CliHarnessStatus> HarnessStatusAsync(CliHarnessRequest request, CancellationToken cancellationToken)
    {
        var availableVersion = ReadPluginVersion();
        if (ResolveExe(null) is null)
        {
            return Task.FromResult(new CliHarnessStatus
            {
                HarnessId = request.HarnessId,
                Installed = false,
                AvailableVersion = availableVersion,
            });
        }

        var installedFolder = InstalledExtensionFolder();
        var manifest = Path.Combine(installedFolder, ManifestFile);
        if (!File.Exists(manifest))
        {
            return Task.FromResult(new CliHarnessStatus
            {
                HarnessId = request.HarnessId,
                Installed = false,
                UpToDate = false,
                AvailableVersion = availableVersion,
                Path = installedFolder,
            });
        }

        var installedVersion = ReadStamp(installedFolder) ?? ReadManifestVersion(manifest);
        return Task.FromResult(new CliHarnessStatus
        {
            HarnessId = request.HarnessId,
            Installed = true,
            UpToDate = installedVersion == availableVersion,
            InstalledVersion = installedVersion,
            AvailableVersion = availableVersion,
            Path = installedFolder,
        });
    }

    public Task<CliHarnessActionResult> HarnessInstallAsync(CliHarnessActionRequest request, CancellationToken cancellationToken) =>
        InstallOrUpdateExtensionAsync(request, cancellationToken);

    public Task<CliHarnessActionResult> HarnessUpdateAsync(CliHarnessActionRequest request, CancellationToken cancellationToken) =>
        InstallOrUpdateExtensionAsync(request, cancellationToken);

    private async Task<CliHarnessActionResult> InstallOrUpdateExtensionAsync(CliHarnessActionRequest request, CancellationToken cancellationToken)
    {
        var version = ReadPluginVersion();
        var stageDir = Path.Combine(_context?.DataFolder ?? Path.Combine(Path.GetTempPath(), "aiflow-cli-qwen"), "staged", "qwen");
        try
        {
            StageExtension(stageDir, version, request.SharedAssetsDir, ResolveAiflowArgv(request.AiflowArgv, request.AiflowExe));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new CliHarnessActionResult { Ok = false, Error = $"failed to stage Qwen extension: {e.Message}" };
        }

        var installedFolder = InstalledExtensionFolder();
        var isInstalled = File.Exists(Path.Combine(installedFolder, ManifestFile));
        string[] args = isInstalled
            ? ["extensions", "update", ExtensionName]
            : ["extensions", "install", stageDir];

        var exe = ResolveExe(null);
        if (exe is null)
        {
            return new CliHarnessActionResult { Ok = false, Error = "Qwen Code is not found on this machine" };
        }

        var res = await _runner([exe, .. args], null, TimeSpan.FromSeconds(300), cancellationToken).ConfigureAwait(false);
        if (res.Error is not null || res.ExitCode != 0)
        {
            var detail = res.Error ?? (res.Stdout + "\n" + res.Stderr).Trim();
            return new CliHarnessActionResult
            {
                Ok = false,
                Error = $"qwen {string.Join(' ', args)}: exit {res.ExitCode}" + (detail.Length > 0 ? $": {detail}" : string.Empty),
            };
        }

        return new CliHarnessActionResult
        {
            Ok = true,
            Path = installedFolder,
            Message = "Open a new Qwen Code session: extensions load at start.",
        };
    }

    private void StageExtension(string stageDir, string version, string? sharedAssetsDir, IReadOnlyList<string>? aiflowArgv)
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

            var contextSrc = Path.Combine(sharedAssetsDir, "AIFLOW.md");
            if (File.Exists(contextSrc))
            {
                File.Copy(contextSrc, Path.Combine(stageDir, "AIFLOW.md"), overwrite: true);
            }
        }

        var harnessSrc = Path.Combine(_pluginDir, "harness");
        if (Directory.Exists(harnessSrc))
        {
            CopyDirectory(harnessSrc, stageDir);
        }

        var manifestPath = Path.Combine(stageDir, ManifestFile);
        if (File.Exists(manifestPath) && JsonNode.Parse(File.ReadAllText(manifestPath, Encoding.UTF8)) is JsonObject manifest)
        {
            manifest["version"] = version;
            if (aiflowArgv is { Count: > 0 } && manifest["mcpServers"] is JsonObject servers)
            {
                servers["aiflow"] = new JsonObject
                {
                    ["command"] = aiflowArgv[0],
                    ["args"] = new JsonArray([.. aiflowArgv.Skip(1).Append("mcp").Select(a => (JsonNode?)a)]),
                };
            }

            File.WriteAllText(manifestPath, manifest.ToJsonString(WriteIndented).ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false));
        }

        File.WriteAllText(Path.Combine(stageDir, StampFile), version + "\n", new UTF8Encoding(false));
    }

    internal static string ApprovalMode(string? mode) => mode switch
    {
        "bypassPermissions" => "yolo",
        "acceptEdits" => "auto-edit",
        "plan" => "plan",
        _ => "default",
    };

    internal static JsonObject BuildSettings(JsonObject? system, IReadOnlyList<string>? aiflow, bool run)
    {
        var settings = system is null ? new JsonObject() : (JsonObject)system.DeepClone();
        var context = Child(settings, "context");
        context["loadFromIncludeDirectories"] = true;
        context["loadMemoryFromIncludeDirectories"] = true;
        Child(Child(settings, "security"), "folderTrust")["enabled"] = false;

        if (aiflow is not { Count: > 0 })
        {
            return settings;
        }

        if (run)
        {
            var perms = Child(settings, "permissions");
            var allow = perms["allow"] as JsonArray ?? [];
            perms["allow"] = allow;
            if (!allow.Any(a => AsString(a) == RunMcpAllow))
            {
                allow.Add(RunMcpAllow);
            }
        }
        else
        {
            Child(settings, "mcpServers")["aiflow"] = new JsonObject
            {
                ["command"] = aiflow[0],
                ["args"] = new JsonArray([.. aiflow.Skip(1).Append("mcp").Select(a => (JsonNode?)a)]),
            };
        }

        var hooks = Child(settings, "hooks");
        AddHook(hooks, "PreToolUse", GuardedTools, FormatHookCommand(aiflow, "search-guard"));
        AddHook(hooks, "PostToolUse", null, FormatHookCommand(aiflow, "inbox"));
        AddHook(hooks, "PostToolUse", GuardedTools, FormatHookCommand(aiflow, "search-guard"));
        AddHook(hooks, "UserPromptSubmit", null, FormatHookCommand(aiflow, "prompt"));
        AddHook(hooks, "Stop", null, FormatHookCommand(aiflow, "inbox"));
        return settings;
    }

    internal IReadOnlyList<string>? ResolveProgram(string? executableOverride)
    {
        if (!string.IsNullOrWhiteSpace(executableOverride))
        {
            return [executableOverride];
        }

        var exe = _which("qwen");
        if (exe is null)
        {
            return null;
        }

        if (OperatingSystem.IsWindows() && IsWindowsShim(exe))
        {
            var dir = Path.GetDirectoryName(exe);
            var entry = dir is not null ? Path.Combine(dir, "node_modules", "@qwen-code", "qwen-code", "cli.js") : null;
            if (entry is not null && File.Exists(entry) && _which("node") is { } node)
            {
                return [node, entry];
            }
        }

        return [exe];
    }

    private string? ResolveExe(string? executableOverride) =>
        !string.IsNullOrWhiteSpace(executableOverride) ? executableOverride : _which("qwen");

    private string InstalledExtensionFolder() => Path.Combine(_userHome(), ".qwen", "extensions", ExtensionName);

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

    private static CliAcpLaunch BuildAcpLaunch() => new()
    {
        Name = "Qwen Code",
        LoginHint = "start `qwen` in a terminal and choose a login with /auth, or set the API key in its settings",
        AuthMethod = "openai",
        ApplySettings = false,
    };

    private static List<string> BuildArgv(IReadOnlyList<string> program, string approval, string? model, IEnumerable<string> dirs)
    {
        var argv = new List<string>(program) { "--acp", "--approval-mode", approval };
        if (!string.IsNullOrWhiteSpace(model))
        {
            argv.Add("-m");
            argv.Add(model);
        }

        argv.Add("--include-directories");
        argv.Add(string.Join(",", dirs));
        return argv;
    }

    private static void WriteSessionFiles(string jobDir, string instructions, JsonObject settings)
    {
        Directory.CreateDirectory(jobDir);
        File.WriteAllText(
            Path.Combine(jobDir, "settings.json"),
            settings.ToJsonString(WriteIndented).ReplaceLineEndings("\n") + "\n",
            new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(jobDir, "QWEN.md"), instructions, new UTF8Encoding(false));
    }

    private static JsonObject? ReadSystemSettings(string jobDir, string? own)
    {
        string path;
        if (!string.IsNullOrEmpty(own)
            && !own.Contains(Path.Combine("sessions", "hosted"), StringComparison.OrdinalIgnoreCase)
            && !own.StartsWith(jobDir, StringComparison.OrdinalIgnoreCase))
        {
            path = own;
        }
        else if (OperatingSystem.IsWindows())
        {
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "qwen-code", "settings.json");
        }
        else if (OperatingSystem.IsMacOS())
        {
            path = "/Library/Application Support/QwenCode/settings.json";
        }
        else
        {
            path = "/etc/qwen-code/settings.json";
        }

        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void AddHook(JsonObject hooks, string eventName, string? matcher, string command)
    {
        var list = hooks[eventName] as JsonArray ?? [];
        hooks[eventName] = list;
        var group = new JsonObject();
        if (matcher is not null)
        {
            group["matcher"] = matcher;
        }

        group["hooks"] = new JsonArray(new JsonObject
        {
            ["type"] = "command",
            ["command"] = command,
        });
        list.Add(group);
    }

    private static string FormatHookCommand(IReadOnlyList<string> aiflow, string name)
    {
        var prefix = string.Join(' ', aiflow.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        return $"{prefix} hook {name} --cli qwen";
    }

    private static IReadOnlyList<string>? ResolveAiflowArgv(IReadOnlyList<string>? argv, string? exe) =>
        argv is { Count: > 0 } ? argv : !string.IsNullOrEmpty(exe) ? [exe] : null;

    private static JsonObject Child(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject existing)
        {
            return existing;
        }

        var created = new JsonObject();
        parent[key] = created;
        return created;
    }

    private static string FilePath(JsonObject input) =>
        AsString(input["file_path"]) ?? AsString(input["absolute_path"]) ?? AsString(input["path"]) ?? string.Empty;

    private static bool IsWindowsShim(string path) =>
        path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase);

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

    private static string? ReadManifestVersion(string manifestPath)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(manifestPath, Encoding.UTF8)) is JsonObject obj
                ? AsString(obj["version"])
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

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

    private static string? AsString(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static string? DefaultWhich(string name)
    {
        if (Path.IsPathRooted(name))
        {
            return File.Exists(name) ? name : null;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var exts = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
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

    private static async Task<QwenCommandResult> DefaultRunAsync(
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

                return new QwenCommandResult(-1, string.Empty, string.Empty,
                    $"{Path.GetFileNameWithoutExtension(argv[0])} did not answer in {(int)timeout.TotalSeconds} s.");
            }

            return new QwenCommandResult(process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new QwenCommandResult(-1, string.Empty, string.Empty, e.Message);
        }
    }

    [GeneratedRegex(@"\d+(?:\.\d+)+(?:-[0-9A-Za-z.]+)?")]
    private static partial Regex VersionRegex();
}
