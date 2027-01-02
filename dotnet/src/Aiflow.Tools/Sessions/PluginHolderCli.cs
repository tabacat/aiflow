using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Tools.Holder;

namespace Aiflow.Tools.Sessions;

/// <summary>
/// A hosted agent CLI backed by an installed app plugin with the <c>cli</c> right (API 1.6). Delegates session and
/// review preparation to <see cref="CliBridge.Current"/> (<c>cli.prepare_session</c>, <c>cli.prepare_review</c>,
/// <c>cli.cleanup_session</c>) and enforces all capabilities declared in <see cref="CliDescriptor"/>.
/// </summary>
public sealed class PluginHolderCli(string root, CliDescriptor descriptor, HostedSeams? seams = null, ICliPluginBridge? bridge = null)
    : HolderCli(root, seams)
{
    /// <summary>The plugin CLI descriptor from <see cref="CliRegistry"/>.</summary>
    public CliDescriptor Descriptor { get; } = descriptor;

    private ICliPluginBridge? Bridge => bridge ?? CliBridge.Current;

    public override string Tool => Descriptor.CliId;

    protected override long? OwnWindow =>
        Descriptor.Capabilities.FixedWindow && Descriptor.Capabilities.DefaultWindow > 0
            ? Descriptor.Capabilities.DefaultWindow
            : null;

    protected override bool ResumesCrashed => Descriptor.Capabilities.ResumesCrashed;

    protected override string? NewThread() => Descriptor.Capabilities.UuidThreadId ? Guid.NewGuid().ToString() : null;

    public override string? SessionId(string sid) =>
        Descriptor.Capabilities.UuidThreadId
            ? (HostedSessions.ToolOf(sid) is null ? null : JsonRead.AsString(HostedSessions.Read(sid, Home)?["thread_id"]))
            : base.SessionId(sid);

    public override bool SteersMidTurn => Descriptor.Capabilities.SteersMidTurn;

    protected override IReadOnlyList<string>? Program() => [];

    protected override bool Runs(string model) =>
        Descriptor.Capabilities.ModelFormat == "alias" || !Models.IsClaudeModel(model);

    /// <summary>Result of a <c>cli.check_launch</c> plugin RPC call.</summary>
    public sealed record LaunchCheckOutcome(bool Ok, bool Untrusted, string? Error);

    /// <summary>
    /// Calls <c>cli.check_launch</c> on the enabled CLI plugin for <paramref name="tool"/>.
    /// Returns <c>Ok: true, Untrusted: false</c> when the plugin or bridge is absent or does not implement the RPC,
    /// <c>Untrusted: true</c> only when the plugin reports <c>trusted == false</c> or <c>code == "untrusted"</c>,
    /// and <c>Ok: false, Untrusted: false</c> for other launch errors (missing or outdated CLI).
    /// </summary>
    public static LaunchCheckOutcome CheckLaunch(
        string? tool,
        string workFolder,
        bool fixedLaunch = false,
        ICliPluginBridge? bridge = null,
        CliRegistry? registry = null)
    {
        var reg = registry ?? CliRegistry.Current;
        var activeBridge = bridge ?? CliBridge.Current;
        if (string.IsNullOrEmpty(tool) || reg.Find(tool) is not { } descriptor || activeBridge is null)
        {
            return new LaunchCheckOutcome(Ok: true, Untrusted: false, Error: null);
        }

        return CheckLaunch(descriptor, activeBridge, workFolder, fixedLaunch);
    }

    private static LaunchCheckOutcome CheckLaunch(
        CliDescriptor descriptor,
        ICliPluginBridge activeBridge,
        string workFolder,
        bool fixedLaunch)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var res = activeBridge.CallAsync(descriptor.PluginId, "cli.check_launch", new JsonObject
            {
                ["work_folder"] = workFolder,
                ["fixed_launch"] = fixedLaunch,
            }, cts.Token).GetAwaiter().GetResult();
            if (res is null)
            {
                return new LaunchCheckOutcome(Ok: true, Untrusted: false, Error: null);
            }

            var untrusted = (res["trusted"] is JsonValue tv && tv.GetValueKind() == JsonValueKind.False)
                || string.Equals(JsonRead.AsString(res["code"]), "untrusted", StringComparison.OrdinalIgnoreCase);
            var failed = untrusted || (res["ok"] is JsonValue v && v.GetValueKind() == JsonValueKind.False);
            if (!failed)
            {
                return new LaunchCheckOutcome(Ok: true, Untrusted: false, Error: null);
            }

            var error = JsonRead.AsString(res["error"])
                ?? Lang.L($"CLI «{descriptor.Name}» не готов к запуску", $"CLI \"{descriptor.Name}\" cannot launch");
            return new LaunchCheckOutcome(Ok: false, Untrusted: untrusted, Error: error);
        }
        catch (Exception)
        {
            // older plugins or test doubles may not implement cli.check_launch
            return new LaunchCheckOutcome(Ok: true, Untrusted: false, Error: null);
        }
    }

    protected override string? LaunchError() => CheckLaunch(fixedLaunch: false);

    protected override string? TurnError(JsonObject record) => CheckLaunch(fixedLaunch: FixedLaunch(record));

    private string? CheckLaunch(bool fixedLaunch)
    {
        if (!Descriptor.Capabilities.Session)
        {
            return Lang.L($"сессии на «{Descriptor.Name}» не поддерживаются", $"sessions on “{Descriptor.Name}” are not supported");
        }

        if (!Descriptor.Enabled || Bridge is not { } activeBridge)
        {
            return CliRegistry.MissingPluginError(Tool);
        }

        var outcome = CheckLaunch(Descriptor, activeBridge, Root, fixedLaunch);
        return outcome.Ok ? null : outcome.Error;
    }

    public override (string? Sid, string Output) Resume(string sessionId, string? prompt, LaunchSpec spec)
    {
        if (!Descriptor.Capabilities.UuidThreadId || HostedSessions.ToolOf(sessionId) is not null)
        {
            return base.Resume(sessionId, prompt, spec);
        }

        if (OfThread(sessionId) is { } known)
        {
            return base.Resume(known, prompt, spec);
        }

        if (spec.Run is not null)
        {
            return (null, SessionRun.NoRun());
        }

        return LaunchError() is { } error ? (null, error) : base.Resume(Import(sessionId, spec), prompt, spec);
    }

    private string? OfThread(string thread) =>
        HostedSessions.All(Home)
            .Where(r => JsonRead.AsString(r["tool"]) == Tool
                && JsonRead.AsString(r["root"]) == NormRoot
                && JsonRead.AsString(r["thread_id"]) == thread
                && !JsonRead.Truthy(r["launch_fixed"]))
            .MaxBy(r => JsonRead.AsString(r["started_at"]) ?? string.Empty, StringComparer.Ordinal) is { } found
            ? JsonRead.Str(found["sid"])
            : null;

    private string Import(string thread, LaunchSpec spec)
    {
        var sid = HostedSessions.NewSid(Tool);
        var record = new JsonObject
        {
            ["sid"] = sid,
            ["tool"] = Tool,
            ["thread_id"] = thread,
            ["name"] = spec.Name,
            ["agent"] = spec.Agent,
            ["root"] = NormRoot,
            ["cwd"] = spec.Cwd is { Length: > 0 } cwd && Directory.Exists(cwd) ? cwd : Root,
            ["pid"] = null,
            ["status"] = HostedSessions.Idle,
            ["error"] = null,
            ["started_at"] = Time.Iso(),
            ["turn_at"] = null,
            ["instructions"] = Instructions(spec, sid),
            ["adapter_state"] = new JsonObject { ["started"] = true },
        };
        Stamp(record);
        HostedSessions.Write(record, Home);
        return sid;
    }

    protected override void Stamp(JsonObject record)
    {
        base.Stamp(record);
        record["compact"] = Descriptor.Capabilities.Compact;
        record["rewind"] = Descriptor.Capabilities.Rewind;
    }

    protected override string Instructions(LaunchSpec spec, string sid)
    {
        var parts = new List<string>();
        var preamble = ReadPreamble();
        if (preamble is { Length: > 0 })
        {
            parts.Add(preamble);
        }

        var agent = spec.Agent is { Length: > 0 } a ? a[(a.IndexOf(':', StringComparison.Ordinal) + 1)..] : null;
        if (!Descriptor.Capabilities.SkipAgentRules && agent is not null && AppFiles.AgentRules(agent) is { } rules)
        {
            parts.Add(rules);
        }

        if (spec.System is { Length: > 0 } system)
        {
            parts.Add(system.Trim());
        }

        return parts.Count > 0 ? string.Join("\n\n", parts) + "\n" : string.Empty;
    }

    protected override JsonObject LaunchOf(JsonObject record)
    {
        var activeBridge = Bridge ?? throw new AiflowError(CliRegistry.MissingPluginError(Tool));
        var sid = JsonRead.Str(record["sid"]);
        var cwd = JsonRead.AsString(record["cwd"]) ?? Root;
        var jobDir = HostedSessions.JobDir(sid, Home);
        Directory.CreateDirectory(jobDir);

        var agent = JsonRead.AsString(record["agent"]);
        var role = agent is { Length: > 0 } ? agent[(agent.IndexOf(':', StringComparison.Ordinal) + 1)..] : "coordinator";
        var run = SessionRun.Of(record);

        var aiflowArgv = Seams.Aiflow();
        var holderExe = ResolveHolderExe();
        var cacheTtl = CacheTtl(JsonRead.AsString(record["cache_setting"]));
        var extra = ResolvePluginSettings(ResolveSettingsRole(record, role));
        var payload = new JsonObject
        {
            ["session_id"] = sid,
            ["work_folder"] = cwd,
            ["role"] = role,
            ["model"] = JsonRead.AsString(record["model"]),
            ["effort"] = JsonRead.AsString(record["effort"]),
            ["agent"] = agent,
            ["access"] = run?.Access,
            ["permission_mode"] = JsonRead.AsString(record["mode"]),
            ["system_prompt"] = JsonRead.AsString(record["instructions"]),
            ["preface"] = ReadPreamble(),
            ["prompt_dir"] = jobDir,
            ["job_dir"] = jobDir,
            ["aiflow_exe"] = aiflowArgv?.FirstOrDefault(),
            ["aiflow_argv"] = aiflowArgv is { Count: > 0 } ? new JsonArray([.. aiflowArgv.Select(a => (JsonNode?)a)]) : null,
            ["idle_minutes"] = DefaultIdleMinutes,
            ["auto_approve_aiflow"] = run is null,
            ["thread_id"] = JsonRead.AsString(record["thread_id"]),
            ["home"] = Home,
            ["holder_exe"] = holderExe,
            ["window"] = JsonRead.Int(record["window"]),
            ["window_default"] = JsonRead.Int(record["window_default"]),
            ["cache_ttl"] = cacheTtl is { Length: > 0 } ? cacheTtl : null,
        };
        if (extra is not null)
        {
            payload["extra"] = extra;
        }

        if (ServerOf(record) is { } server)
        {
            var serverEnv = new JsonObject();
            foreach (var kv in server.Env)
            {
                serverEnv[kv.Key] = kv.Value;
            }

            var mcpObj = new JsonObject
            {
                ["name"] = AgentRun.Server,
                ["command"] = server.Argv[0],
                ["args"] = server.Args(),
                ["env"] = serverEnv,
            };
            if (server.Milliseconds > 0)
            {
                mcpObj["timeout_seconds"] = (int)Math.Max(1, server.Milliseconds / 1000);
            }

            payload["mcp_servers"] = new JsonArray(mcpObj);
        }

        var dirs = Dirs(record).ToList();
        if (dirs.Count > 0)
        {
            payload["additional_dirs"] = new JsonArray([.. dirs.Select(d => (JsonNode?)d)]);
        }

        var turnEnv = TurnEnv(record);
        payload["extra_env"] = turnEnv.DeepClone();

        var result = CallBridge(activeBridge, "cli.prepare_session", payload);
        return BuildLaunch(result, cwd, jobDir, turnEnv, JsonRead.AsString(record["model"]), JsonRead.AsString(record["effort"]));
    }

    public override JsonObject? ReviewerLaunch(ReviewerSpec spec)
    {
        if (!Descriptor.Capabilities.Reviews || Descriptor.Capabilities.ReviewMode != "holder")
        {
            return null;
        }

        var activeBridge = Bridge ?? throw new AiflowError(CliRegistry.MissingPluginError(Tool, forReviewer: true));
        var jobDir = HostedSessions.JobDir(spec.Sid, Home);
        Directory.CreateDirectory(jobDir);

        var payload = BuildReviewPayload(spec, jobDir);
        var result = CallBridge(activeBridge, "cli.prepare_review", payload);
        var baseEnv = BuildReviewEnv(spec, jobDir);
        return BuildLaunch(result, spec.Cwd, jobDir, baseEnv, spec.Model, spec.Effort);
    }

    /// <summary>
    /// Prepares a one-shot review for a plugin declaring <c>review_mode: "oneshot"</c>. Returns either a holder
    /// <c>launch</c> object (for <c>takt-holder once --launch</c>) or a direct <c>serve_argv</c> command.
    /// </summary>
    public (JsonObject? Launch, IReadOnlyList<string>? ServeArgv, JsonObject? Env, string? Error) PrepareOneShotReview(ReviewerSpec spec)
    {
        if (!Descriptor.Capabilities.Reviews)
        {
            return (null, null, null, Lang.L($"{Descriptor.Name} не поддерживает ревью", $"{Descriptor.Name} does not support reviews"));
        }

        var activeBridge = Bridge;
        if (activeBridge is null)
        {
            return (null, null, null, CliRegistry.MissingPluginError(Tool, forReviewer: true));
        }

        var jobDir = HostedSessions.JobDir(spec.Sid, Home);
        Directory.CreateDirectory(jobDir);

        JsonObject result;
        try
        {
            result = CallBridge(activeBridge, "cli.prepare_review", BuildReviewPayload(spec, jobDir));
        }
        catch (AiflowError e)
        {
            return (null, null, null, e.Message);
        }

        var baseEnv = BuildReviewEnv(spec, jobDir);
        var harness = JsonRead.AsString(result["harness"]) ?? "oneshot";
        if (harness == "oneshot" && result["adapter_argv"] is null && result["serve_argv"] is JsonArray argvArr && argvArr.Count > 0)
        {
            ApplyExcludePaths(spec.Cwd, result);
            var argv = argvArr.Select(JsonRead.AsString).OfType<string>().ToList();
            var mergedEnv = MergeEnv(baseEnv, result["env"] as JsonObject);
            return (null, argv, mergedEnv, null);
        }

        try
        {
            var launch = BuildLaunch(result, spec.Cwd, jobDir, baseEnv, spec.Model, spec.Effort);
            return (launch, null, null, null);
        }
        catch (AiflowError e)
        {
            return (null, null, null, e.Message);
        }
    }

    protected override void Removing(JsonObject record)
    {
        if (Bridge is not { } activeBridge)
        {
            return;
        }

        var sid = JsonRead.Str(record["sid"]);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            activeBridge.CallAsync(Descriptor.PluginId, "cli.cleanup_session", new JsonObject
            {
                ["session_id"] = sid,
                ["work_folder"] = JsonRead.AsString(record["cwd"]) ?? Root,
                ["job_dir"] = HostedSessions.JobDir(sid, Home),
            }, cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // cleanup is best-effort
        }
    }

    private static JsonObject BuildReviewEnv(ReviewerSpec spec, string jobDir)
    {
        var env = new JsonObject();
        foreach (var (key, value) in spec.Env)
        {
            env[key] = value;
        }

        env["TAKT_SESSION"] = spec.Sid;
        env["CLAUDE_JOB_DIR"] = jobDir;
        env[HeadlessBrowser] = "true";
        return env;
    }

    private JsonObject BuildReviewPayload(ReviewerSpec spec, string jobDir)
    {
        var aiflowArgv = Seams.Aiflow();
        var holderExe = ResolveHolderExe();
        var cacheTtl = CacheTtl("reviewer_cache_ttl");
        var extra = ResolvePluginSettings("reviewer");
        var payload = new JsonObject
        {
            ["session_id"] = spec.Sid,
            ["work_folder"] = spec.Cwd,
            ["model"] = spec.Model is { Length: > 0 } ? spec.Model : null,
            ["effort"] = spec.Effort is { Length: > 0 } ? spec.Effort : null,
            ["agent"] = spec.Agent,
            ["system_prompt"] = spec.Instructions,
            ["preface"] = ReadPreamble(),
            ["prompt_dir"] = jobDir,
            ["job_dir"] = jobDir,
            ["aiflow_exe"] = aiflowArgv?.FirstOrDefault(),
            ["aiflow_argv"] = aiflowArgv is { Count: > 0 } ? new JsonArray([.. aiflowArgv.Select(a => (JsonNode?)a)]) : null,
            ["extra_env"] = BuildReviewEnv(spec, jobDir),
            ["holder_exe"] = holderExe,
            ["cache_ttl"] = cacheTtl is { Length: > 0 } ? cacheTtl : null,
        };
        if (extra is not null)
        {
            payload["extra"] = extra;
        }
        if (spec.UserEnv is { Count: > 0 })
        {
            var userEnv = new JsonObject();
            foreach (var (key, value) in spec.UserEnv)
            {
                userEnv[key] = value;
            }

            payload["user_env"] = userEnv;
        }

        if (spec.Folders is { Count: > 0 })
        {
            payload["additional_dirs"] = new JsonArray([.. spec.Folders.Select(d => (JsonNode?)d)]);
        }

        return payload;
    }

    private string? ResolveHolderExe()
    {
        try
        {
            var (exe, _) = Seams.Holder is { } holder ? holder(Home) : HolderInstall.Ensure(Home);
            return exe;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private string CacheTtl(string? option)
    {
        try
        {
            return option is { Length: > 0 } ? Settings.CacheTtl(new Store(Root, home: Seams.Home).Config(), option) : string.Empty;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or AiflowError)
        {
            return string.Empty;
        }
    }

    private static string ResolveSettingsRole(JsonObject record, string fallbackRole)
    {
        if (record.ContainsKey("settings_role"))
        {
            return JsonRead.AsString(record["settings_role"]) ?? string.Empty;
        }

        if (record.ContainsKey("cache_setting"))
        {
            return JsonRead.AsString(record["cache_setting"]) switch
            {
                "planner_cache_ttl" => "planner",
                "worker_cache_ttl" => "worker",
                _ => string.Empty,
            };
        }

        return fallbackRole;
    }

    private JsonObject? ResolvePluginSettings(string? settingsRole)
    {
        if (string.IsNullOrEmpty(settingsRole) || Descriptor.Settings is not { Count: > 0 } settings)
        {
            return null;
        }

        JsonObject cfg;
        try
        {
            cfg = new Store(Root, home: Seams.Home).Config();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or AiflowError)
        {
            return null;
        }

        var extra = new JsonObject();
        foreach (var s in settings)
        {
            if (!s.Roles.Contains(settingsRole, StringComparer.Ordinal))
            {
                continue;
            }

            var configKey = s.ConfigKey(Descriptor.CliId, settingsRole);
            var raw = ProjectOptions.Get(cfg, configKey);
            extra[s.Key] = raw?.DeepClone() ?? s.DefaultNode();
        }

        return extra.Count > 0 ? extra : null;
    }

    private JsonObject CallBridge(ICliPluginBridge activeBridge, string method, JsonObject payload)
    {
        JsonObject? result;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            result = activeBridge.CallAsync(Descriptor.PluginId, method, payload, cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is not AiflowError)
        {
            throw new AiflowError(Lang.L(
                $"плагин CLI «{Descriptor.Name}» не ответил на {method}: {e.Message}",
                $"CLI plugin \"{Descriptor.Name}\" did not answer {method}: {e.Message}"));
        }

        if (result is null)
        {
            throw new AiflowError(CliRegistry.MissingPluginError(Tool));
        }

        if (JsonRead.AsString(result["error"]) is { Length: > 0 } error)
        {
            throw new AiflowError(error);
        }

        return result;
    }

    private JsonObject BuildLaunch(JsonObject result, string cwd, string jobDir, JsonObject baseEnv, string? fallbackModel, string? fallbackEffort)
    {
        ApplyExcludePaths(cwd, result);

        var harness = JsonRead.AsString(result["harness"]) ?? "adapter";
        var effort = result.ContainsKey("effort")
            ? (JsonRead.AsString(result["effort"]) is { Length: > 0 } e ? e : null)
            : (fallbackEffort is { Length: > 0 } ? fallbackEffort : null);
        var launch = new JsonObject
        {
            ["harness"] = harness,
            ["cwd"] = cwd,
            ["env"] = MergeEnv(baseEnv, result["env"] as JsonObject),
            ["model"] = JsonRead.AsString(result["model"]) ?? (fallbackModel is { Length: > 0 } ? fallbackModel : null),
            ["effort"] = effort,
            ["prompt_dir"] = JsonRead.AsString(result["prompt_dir"]) ?? jobDir,
            ["plugin_folder"] = Descriptor.PluginFolder,
            ["plugin_id"] = Descriptor.PluginId,
            ["plugin_version"] = Descriptor.PluginVersion,
        };

        CopyIfPresent(result, launch, "serve_argv");
        CopyIfPresent(result, launch, "adapter_argv");
        HolderInstall.StageAdapterArgv(launch, Seams.Aiflow(), SessionAiflow());
        CopyIfPresent(result, launch, "adapter_config");
        CopyIfPresent(result, launch, "acp");
        CopyIfPresent(result, launch, "preface");
        CopyIfPresent(result, launch, "mode");
        CopyIfPresent(result, launch, "agent");
        CopyIfPresent(result, launch, "version");
        CopyIfPresent(result, launch, "mcp_servers");
        return launch;
    }

    private void ApplyExcludePaths(string cwd, JsonObject result)
    {
        if (result["exclude_paths"] is not JsonArray excludePaths)
        {
            return;
        }

        foreach (var path in excludePaths.Select(JsonRead.AsString).Where(p => p is { Length: > 0 }).OfType<string>())
        {
            Exclude(cwd, path);
        }
    }

    private static JsonObject MergeEnv(JsonObject baseEnv, JsonObject? pluginEnv)
    {
        var merged = baseEnv.DeepClone().AsObject();
        if (pluginEnv is null)
        {
            return merged;
        }

        foreach (var (key, value) in pluginEnv)
        {
            merged[key] = value?.DeepClone();
        }

        return merged;
    }

    private static void CopyIfPresent(JsonObject source, JsonObject target, string key)
    {
        if (source[key] is { } node)
        {
            target[key] = node.DeepClone();
        }
    }

    private string? ReadPreamble()
    {
        if (Descriptor.PreamblePath is not { Length: > 0 } path || !File.Exists(path))
        {
            return null;
        }

        try
        {
            var text = File.ReadAllText(path).Trim();
            return text.Length > 0 ? text : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
