using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Plugin;
using Aiflow.Plugin.Cli;

namespace CliCursor;

internal sealed record CursorCommandResult(int ExitCode, string Stdout, string Stderr, string? Error = null);

internal delegate Task<CursorCommandResult> CursorCommandRunner(
    IReadOnlyList<string> argv,
    string? cwd,
    TimeSpan timeout,
    CancellationToken cancellationToken);

public sealed partial class CliCursorPlugin : IAppPlugin, ICliIntegration
{
    public const string ConfigFile = ".cursor/cli.json";
    private const string RunRule = "Mcp(takt_run:*)";
    private const int MaxModels = 500;

    private static readonly JsonSerializerOptions WriteIndented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly CursorCommandRunner _runner;
    private readonly Func<string, string?> _which;
    private readonly Func<string, string, bool> _isTracked;
    private readonly string _pluginDir;
    private readonly string? _dataDirOverride;
    private readonly Lock _sessionsGate = new();
    private IPluginContext? _context;

    public CliCursorPlugin()
        : this(DefaultRunAsync, DefaultWhich, DefaultIsTracked, null, null)
    {
    }

    internal CliCursorPlugin(
        CursorCommandRunner runner,
        Func<string, string?> which,
        Func<string, string, bool>? isTracked = null,
        string? pluginDirOverride = null,
        string? dataDirOverride = null)
    {
        _runner = runner;
        _which = which;
        _isTracked = isTracked ?? ((_, _) => false);
        _pluginDir = pluginDirOverride ?? DefaultPluginDir();
        _dataDirOverride = dataDirOverride;
    }

    private static string DefaultPluginDir() =>
        Path.GetDirectoryName(typeof(CliCursorPlugin).Assembly.Location) is { Length: > 0 } dir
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
            var err = $"cursor-agent --version: exit {ver.ExitCode}" + (detail.Length > 0 ? $": {detail}" : string.Empty);
            return new CliDetectResult { Installed = true, SignedIn = false, Executable = exe, Error = err };
        }

        var status = await _runner([exe, "status"], request.WorkFolder, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        var signedIn = status.Error is null && status.ExitCode == 0;

        return new CliDetectResult
        {
            Installed = true,
            SignedIn = signedIn,
            Version = VersionOf(ver.Stdout + "\n" + ver.Stderr),
            Executable = exe,
        };
    }

    public async Task<CliModelsResult> ModelsAsync(CliModelsRequest request, CancellationToken cancellationToken)
    {
        var exe = ResolveExe(request.ExecutableOverride);
        if (exe is null)
        {
            return new CliModelsResult { Error = "cursor-agent is not found" };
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
                Error = $"cursor-agent models: exit {res.ExitCode}" + (detail.Length > 0 ? $": {detail}" : string.Empty),
            };
        }

        var models = res.Stdout.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length is > 0 and <= 200 && !l.Any(char.IsWhiteSpace))
            .Distinct(StringComparer.Ordinal)
            .Take(MaxModels)
            .Select(id => new CliModelInfo { Id = id })
            .ToList();
        return new CliModelsResult { Models = models };
    }

    public Task<CliLoginResult> LoginAsync(CliLoginRequest request, CancellationToken cancellationToken)
    {
        var exe = ResolveExe(request.ExecutableOverride) ?? "cursor-agent";
        return Task.FromResult(new CliLoginResult
        {
            Ok = true,
            Command = [exe, "login"],
            Message = "Run `cursor-agent login` in a terminal.",
        });
    }

    public Task<CliLaunchResult> PrepareSessionAsync(CliSessionRequest request, CancellationToken cancellationToken)
    {
        var exe = ResolveExe(request.ExecutableOverride);
        if (exe is null)
        {
            return Task.FromResult(new CliLaunchResult { Error = "cursor-agent is not found" });
        }

        var jobDir = !string.IsNullOrEmpty(request.JobDir)
            ? request.JobDir
            : Path.Combine(Path.GetTempPath(), "takt-cursor", request.SessionId);
        Directory.CreateDirectory(jobDir);

        var rulesPath = Path.Combine(jobDir, "instructions.md");
        File.WriteAllText(rulesPath, request.SystemPrompt ?? string.Empty, new UTF8Encoding(false));

        var force = request.PermissionMode == "bypassPermissions";
        var isRun = !string.IsNullOrEmpty(request.Access) || (request.McpServers is { Count: > 0 });
        var excludePaths = new List<string>();

        if (!force && !string.IsNullOrEmpty(request.WorkFolder) && Directory.Exists(request.WorkFolder))
        {
            if (_isTracked(request.WorkFolder, ConfigFile))
            {
                return Task.FromResult(new CliLaunchResult
                {
                    Error = $"the project tracks {ConfigFile} in git: Takt does not write the rules of the Cursor session there — untrack the file or choose the mode bypassPermissions",
                });
            }

            var folderRules = request.PermissionMode == "plan"
                ? []
                : FolderRules(jobDir, request.AdditionalDirs);
            var rules = BuildRules(request.PermissionMode, isRun, folderRules);
            WriteCursorConfig(request.WorkFolder, rules);
            TrackSession(request.SessionId, request.WorkFolder, folderRules);
            excludePaths.Add(ConfigFile);
        }

        var serveArgv = new List<string> { exe };
        if (!string.IsNullOrWhiteSpace(request.Model))
        {
            serveArgv.Add("--model");
            serveArgv.Add(request.Model);
        }

        if (force)
        {
            serveArgv.Add("--force");
        }

        serveArgv.Add("--trust");
        serveArgv.Add("acp");

        var aiflowArgv = request.AiflowArgv is { Count: > 0 }
            ? request.AiflowArgv
            : !string.IsNullOrEmpty(request.AiflowExe) ? [request.AiflowExe] : ["takt"];
        var adapterArgv = new List<string>(aiflowArgv)
        {
            "cli-adapter",
            "--folder",
            _pluginDir,
            "--entry",
            "CliCursor.dll",
        };

        var adapterConfig = new JsonObject
        {
            ["name"] = "Cursor CLI",
            ["serve_argv"] = new JsonArray([.. serveArgv.Select(a => (JsonNode?)a)]),
        };

        return Task.FromResult(new CliLaunchResult
        {
            Harness = "adapter",
            AdapterArgv = adapterArgv,
            AdapterConfig = adapterConfig,
            Model = request.Model,
            Preface = $"Your binding instructions are in the file {rulesPath}. Read the whole file first and follow it for the whole conversation.\n\n",
            PromptDir = jobDir,
            McpServers = request.McpServers,
            ExcludePaths = excludePaths.Count > 0 ? excludePaths : null,
        });
    }

    public Task CleanupSessionAsync(CliCleanupRequest request, CancellationToken cancellationToken)
    {
        string? cwd;
        List<string> folderRules;
        bool otherSessionsInCwd;

        lock (_sessionsGate)
        {
            var doc = ReadSessionsDoc();
            if (doc[request.SessionId] is not JsonObject entry)
            {
                return Task.CompletedTask;
            }

            cwd = AsString(entry["cwd"]) ?? request.WorkFolder;
            folderRules = (entry["folder_rules"] as JsonArray ?? []).Select(AsString).OfType<string>().ToList();
            doc.Remove(request.SessionId);
            WriteSessionsDoc(doc);

            otherSessionsInCwd = !string.IsNullOrEmpty(cwd)
                && doc.Any(kv => kv.Value is JsonObject o
                    && string.Equals(AsString(o["cwd"]), cwd, StringComparison.OrdinalIgnoreCase));
        }

        if (string.IsNullOrEmpty(cwd))
        {
            return Task.CompletedTask;
        }

        var path = Path.Combine(cwd, ".cursor", "cli.json");
        if (!File.Exists(path) || _isTracked(cwd, ConfigFile))
        {
            return Task.CompletedTask;
        }

        JsonObject? file;
        try
        {
            file = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return Task.CompletedTask;
        }

        if (file is null)
        {
            return Task.CompletedTask;
        }

        var permissions = file["permissions"] as JsonObject;
        if (permissions?["allow"] is JsonArray allow)
        {
            var removeSet = new HashSet<string>(folderRules, StringComparer.Ordinal);
            for (var i = allow.Count - 1; i >= 0; i--)
            {
                if (AsString(allow[i]) is { } s && removeSet.Contains(s))
                {
                    allow.RemoveAt(i);
                }
            }
        }

        var remainingAllow = (permissions?["allow"] as JsonArray ?? []).Select(AsString).OfType<string>().ToList();
        var denyCount = (permissions?["deny"] as JsonArray ?? []).Count;
        var empty = file.Count == 1
            && permissions is { Count: <= 2 }
            && denyCount == 0
            && remainingAllow.All(r => r is "Shell(*)" or "Write(**)" or RunRule);

        try
        {
            if (empty && !otherSessionsInCwd)
            {
                File.Delete(path);
            }
            else
            {
                File.WriteAllText(path, file.ToJsonString(WriteIndented).ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        return Task.CompletedTask;
    }

    internal static List<string> FolderRules(string jobDir, IReadOnlyList<string>? additionalDirs) =>
        [.. (additionalDirs ?? []).Prepend(jobDir)
            .Select(folder => $"Write({Path.TrimEndingDirectorySeparator(folder).Replace('\\', '/')}/**)")];

    internal static List<string> BuildRules(string? permissionMode, bool isRun, IReadOnlyList<string> folderRules)
    {
        var rules = new List<string> { "Shell(*)" };
        if (isRun)
        {
            rules.Add(RunRule);
        }

        if (permissionMode == "plan")
        {
            return rules;
        }

        rules.Add("Write(**)");
        rules.AddRange(folderRules);
        return rules;
    }

    private static void WriteCursorConfig(string cwd, IReadOnlyList<string> rules)
    {
        var path = Path.Combine(cwd, ".cursor", "cli.json");
        JsonObject file = new();
        if (File.Exists(path))
        {
            try
            {
                file = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject ?? new JsonObject();
            }
            catch (JsonException)
            {
                file = new JsonObject();
            }
        }

        var permissions = file["permissions"] as JsonObject ?? new JsonObject();
        file["permissions"] = permissions;
        var allow = permissions["allow"] as JsonArray ?? new JsonArray();
        permissions["allow"] = allow;
        if (permissions["deny"] is not JsonArray)
        {
            permissions["deny"] = new JsonArray();
        }

        foreach (var rule in rules)
        {
            if (!allow.Any(a => AsString(a) == rule))
            {
                allow.Add(rule);
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, file.ToJsonString(WriteIndented).ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false));
    }

    private void TrackSession(string sessionId, string cwd, IReadOnlyList<string> folderRules)
    {
        lock (_sessionsGate)
        {
            var doc = ReadSessionsDoc();
            doc[sessionId] = new JsonObject
            {
                ["cwd"] = cwd,
                ["folder_rules"] = new JsonArray([.. folderRules.Select(r => (JsonNode?)r)]),
            };
            WriteSessionsDoc(doc);
        }
    }

    private string SessionsFilePath()
    {
        var dir = _dataDirOverride ?? _context?.DataFolder ?? Path.Combine(Path.GetTempPath(), "takt-cli-cursor");
        return Path.Combine(dir, "sessions.json");
    }

    private JsonObject ReadSessionsDoc()
    {
        var path = SessionsFilePath();
        if (!File.Exists(path))
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject ?? new JsonObject();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new JsonObject();
        }
    }

    private void WriteSessionsDoc(JsonObject doc)
    {
        var path = SessionsFilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, doc.ToJsonString(WriteIndented).ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false));
    }

    private string? ResolveExe(string? executableOverride) =>
        !string.IsNullOrWhiteSpace(executableOverride) ? executableOverride : _which("cursor-agent");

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

    private static async Task<CursorCommandResult> DefaultRunAsync(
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

                return new CursorCommandResult(-1, string.Empty, string.Empty,
                    $"{Path.GetFileNameWithoutExtension(argv[0])} did not answer in {(int)timeout.TotalSeconds} s.");
            }

            return new CursorCommandResult(process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new CursorCommandResult(-1, string.Empty, string.Empty, e.Message);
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

    [GeneratedRegex(@"\d+(?:\.\d+)+(?:-[0-9A-Za-z.]+)?")]
    private static partial Regex VersionRegex();
}
