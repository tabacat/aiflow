using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Tools.Holder;
using Aiflow.Tools.Sessions;

namespace Aiflow.Queue.Review;

/// <summary>
/// The CLI the reviewer and the plan check run on (<c>reviewer_tool</c>): its id, the name a user reads, the program and
/// the effort level it takes (empty: the CLI's own default). <paramref name="Custom"/>: a CLI the user added.
/// </summary>
public sealed record ReviewerTool(string Id, string Name, string Exe, string Effort, CustomCli? Custom = null)
{
    /// <summary>OpenCode keeps today's run: its agent, its JSON events and the session of the last round.</summary>
    public bool IsOpencode => Id == CliCatalog.Opencode;
}

/// <summary>Which CLI the reviewer runs on, and whether it can run now.</summary>
public static class ReviewerTools
{
    /// <summary>The <c>reviewer_tool</c> of a config; else resolved via <see cref="CliRegistry.ResolveDefaultTool(JsonObject?, JsonObject?, bool, CliRegistry?)"/>.</summary>
    public static string Id(JsonObject cfg, JsonObject? globalConfig = null)
    {
        if (JsonRead.AsString(cfg["reviewer_tool"])?.Trim() is { Length: > 0 } id)
        {
            return id;
        }

        var global = globalConfig ?? GlobalSettings.ReadConfig();
        return CliRegistry.ResolveDefaultTool(global, global[GlobalSettings.ToolsKey] as JsonObject, forReviewer: true) ?? string.Empty;
    }

    /// <summary>
    /// The reviewer tool of <paramref name="cfg"/>: an enabled CLI plugin, a known built-in CLI, or one the user added,
    /// found on this machine and enabled in the aiflow settings; else null and the cause, which names the CLI and where
    /// to fix it. The login is checked by <see cref="LoginError"/>; the only process here is the one-time
    /// <c>opencode run --help</c> of an OpenCode reviewer with an effort (<see cref="Opencode.TakesVariant"/>;
    /// <paramref name="takesVariant"/> replaces it).
    /// </summary>
    public static (ReviewerTool? Tool, string? Error) Resolve(JsonObject cfg, Func<string, string?> which, Func<string?> opencodeExe,
        Func<string, bool>? takesVariant = null, JsonObject? globalConfig = null)
    {
        var global = globalConfig ?? GlobalSettings.ReadConfig();
        var tools = global[GlobalSettings.ToolsKey] as JsonObject ?? [];
        var id = Id(cfg, global);
        if (string.IsNullOrEmpty(id))
        {
            return (null, CliRegistry.MissingPluginError(null, forReviewer: true));
        }

        if (CliRegistry.Current.Find(id) is { } plugin)
        {
            if (!plugin.Capabilities.Reviews)
            {
                return (null, Lang.L($"ревьюер: {plugin.Name} не может быть ревьюером — выберите другой инструмент ревьюера в настройках проекта",
                    $"reviewer: {plugin.Name} cannot be the reviewer — choose another reviewer tool in the project settings"));
            }

            if (CliToolConfig.Enabled(tools, id) == false)
            {
                return (null, Fix(plugin.Name, Lang.L("отключён", "disabled")));
            }

            var pluginEffort = JsonRead.AsString(cfg["reviewer_effort"])?.Trim() ?? string.Empty;
            if (plugin.Capabilities.Efforts.Count == 0 || !plugin.Capabilities.Efforts.Contains(pluginEffort, StringComparer.Ordinal))
            {
                pluginEffort = string.Empty;
            }

            return (new ReviewerTool(id, plugin.Name, string.Empty, pluginEffort), null);
        }

        var spec = CliCatalog.Find(id);
        var custom = spec is null ? CliToolConfig.Customs(tools).FirstOrDefault(c => c.Id == id) : null;
        if (spec is null && custom is null)
        {
            return (null, id.StartsWith(CliCatalog.CustomPrefix, StringComparison.Ordinal)
                ? Lang.L($"ревьюер: нет такого CLI «{id}» — выберите инструмент ревьюера в настройках проекта",
                    $"reviewer: there is no such CLI “{id}” — choose the reviewer tool in the project settings")
                : CliRegistry.MissingPluginError(id, forReviewer: true));
        }

        var name = spec?.Name ?? custom!.Name;
        if (spec is { Reviews: false })
        {
            return (null, Lang.L($"ревьюер: {name} не может быть ревьюером — выберите другой инструмент ревьюера в настройках проекта",
                $"reviewer: {name} cannot be the reviewer — choose another reviewer tool in the project settings"));
        }

        string? exe;
        if (spec?.Id == CliCatalog.Opencode)
        {
            exe = opencodeExe();
            if (string.IsNullOrEmpty(exe))
            {
                return (null, Lang.L("нужны gh и opencode", "gh and opencode are needed"));
            }
        }
        else if (spec is not null)
        {
            exe = spec.Exes.Select(which).FirstOrDefault(p => !string.IsNullOrEmpty(p));
        }
        else
        {
            var first = CliToolConfig.Words(custom!.Run).FirstOrDefault() ?? string.Empty;
            exe = first.Length == 0 ? null : which(first) ?? (File.Exists(first) ? first : null);
        }

        if (string.IsNullOrEmpty(exe))
        {
            return (null, Fix(name, Lang.L("не установлен", "not installed")));
        }

        var enabled = spec is not null ? CliToolConfig.IsEnabled(tools, spec, found: true) : custom!.Enabled;
        if (!enabled)
        {
            return (null, Fix(name, Lang.L("отключён", "disabled")));
        }

        var effort = JsonRead.AsString(cfg["reviewer_effort"])?.Trim() ?? string.Empty;
        if (spec?.Efforts is not { } levels || !levels.Contains(effort)
            || (spec.Id == CliCatalog.Opencode && !(takesVariant ?? (e => Opencode.TakesVariant(e)))(exe)))
        {
            effort = string.Empty; // a level the CLI does not take is never passed to it (an opencode without --variant)
        }

        return (new ReviewerTool(id, name, exe, effort, custom), null);
    }

    /// <summary>The login check of the CLI (<see cref="CliToolSpec.LoginArgs"/>): the cause when it is not signed in, else null.</summary>
    public static string? LoginError(IReviewRunner r, ReviewerTool tool)
    {
        if (CliRegistry.Current.Find(tool.Id) is not null)
        {
            return null;
        }

        if (CliCatalog.Find(tool.Id)?.LoginArgs is not { } args)
        {
            return null;
        }

        int code;
        try
        {
            code = r.Run([tool.Exe, .. args], r.PlainEnv, check: false, timeout: 15).ExitCode;
        }
        catch (Exception e) when (e is RunTimeoutException or IOException or System.ComponentModel.Win32Exception)
        {
            code = -1;
        }

        return code == 0 ? null : Fix(tool.Name, Lang.L("нужен вход", "sign-in needed"));
    }

    private static string Fix(string name, string why) =>
        Lang.L($"ревьюер: {name} {why} — подключите его: Настройки → Инструменты",
            $"reviewer: {name} {why} — connect it: Settings → Tools");
}

/// <summary>
/// The command line of one non-interactive run of a CLI that only reads and answers with text: the reviewer and the plan
/// check on a CLI without a reviewer in a holder (<see cref="HolderCli.ReviewerLaunch"/>): Codex and the CLIs the user
/// added. The whole prompt goes through stdin, or through a file when the CLI cannot read stdin (<c>{prompt}</c>).
/// </summary>
public static class OneShotCommand
{
    /// <summary>
    /// The run: its argv, its stdin, and whether the prompt goes in <paramref name="promptFile"/> (the caller writes it
    /// there; stdin is empty then). A run in the holder has its launch: the caller writes <paramref name="Launch"/> to
    /// <paramref name="LaunchFile"/> before the run.
    /// </summary>
    public sealed record Run(
        IReadOnlyList<string> Argv,
        string Stdin,
        bool UsesFile,
        JsonObject? Launch = null,
        string? LaunchFile = null,
        IReadOnlyDictionary<string, string>? Env = null);

    /// <summary>
    /// The run of <paramref name="tool"/> for <paramref name="prompt"/>; empty <paramref name="model"/>: the CLI's own.
    /// Codex runs one turn in <c>aiflow-holder once</c> (the copy of <paramref name="holder"/> for <paramref name="home"/>,
    /// by default <see cref="HolderInstall.Ensure"/>) in <paramref name="cwd"/>; its launch and event log go beside
    /// <paramref name="promptFile"/>. A missing holder is a <see cref="ReviewError"/>.
    /// </summary>
    public static Run Build(ReviewerTool tool, string prompt, string model, string promptFile, string? home = null, string? cwd = null,
        Func<string, (string? Path, string? Error)>? holder = null, IReadOnlyDictionary<string, string>? overlayEnv = null)
    {
        var effort = tool.Effort;
        if (tool.Custom is null && CliRegistry.Current.Find(tool.Id) is { } plugin)
        {
            var effectiveCwd = cwd ?? Directory.GetCurrentDirectory();
            var cli = new PluginHolderCli(effectiveCwd, plugin, new HostedSeams { Home = home, Holder = holder });
            var spec = new ReviewerSpec(HostedSessions.NewSid(plugin.CliId), "reviewer", string.Empty, [], model, effort,
                overlayEnv ?? new Dictionary<string, string>(), effectiveCwd, overlayEnv ?? new Dictionary<string, string>());
            var (pluginLaunch, serveArgv, pluginEnv, pluginError) = cli.PrepareOneShotReview(spec);
            if (pluginError is not null)
            {
                throw new ReviewError(pluginError);
            }

            if (serveArgv is { Count: > 0 })
            {
                Dictionary<string, string>? envMap = null;
                if (pluginEnv is { Count: > 0 })
                {
                    envMap = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var (k, v) in pluginEnv)
                    {
                        if (JsonRead.AsString(v) is { } s)
                        {
                            envMap[k] = s;
                        }
                    }
                }

                return new Run(serveArgv, prompt, false, Env: envMap);
            }

            if (pluginLaunch is not null)
            {
                var (holderExe, holderError) = (holder ?? (h => HolderInstall.Ensure(h)))(home ?? AiflowPaths.Home());
                if (holderExe is null)
                {
                    throw new ReviewError(holderError ?? "aiflow-holder");
                }

                var launchDir = Path.GetDirectoryName(Path.GetFullPath(promptFile)) ?? ".";
                var launchStem = Path.GetFileNameWithoutExtension(promptFile);
                var pluginLaunchFile = Path.Combine(launchDir, launchStem + "-launch.json");
                var pluginLog = Path.Combine(launchDir, launchStem + "-events.jsonl");
                return new Run([holderExe, "once", "--launch", pluginLaunchFile, "--log", pluginLog], prompt, false, pluginLaunch, pluginLaunchFile);
            }
        }

        switch (tool.Custom is null ? tool.Id : null)
        {
            case CliCatalog.Codex:
                var (exe, error) = (holder ?? (h => HolderInstall.Ensure(h)))(home ?? AiflowPaths.Home());
                if (exe is null)
                {
                    throw new ReviewError(error ?? "aiflow-holder");
                }

                var dir = Path.GetDirectoryName(Path.GetFullPath(promptFile)) ?? ".";
                var stem = Path.GetFileNameWithoutExtension(promptFile);
                var launchFile = Path.Combine(dir, stem + "-launch.json");
                var log = Path.Combine(dir, stem + "-events.jsonl");
                var program = CodexCli.ProgramOf(tool.Exe, name => ProcessRunner.Which(name));
                var launch = CodexCli.ReviewLaunch(program, model, effort, cwd ?? Directory.GetCurrentDirectory());
                return new Run([exe, "once", "--launch", launchFile, "--log", log], prompt, false, launch, launchFile);
            default:
                return new Run([tool.Exe, .. Template(tool.Custom?.Run ?? string.Empty, promptFile, model).Skip(1)], string.Empty, true);
        }
    }

    /// <summary>
    /// The words of the run command of a CLI the user added: <c>{prompt}</c> becomes the file of the task, <c>{model}</c>
    /// the model; with no model the word goes, and the flag before it (<c>--model {model}</c>) too.
    /// </summary>
    public static List<string> Template(string run, string promptFile, string model) => CliToolConfig.Template(run, promptFile, model);
}
