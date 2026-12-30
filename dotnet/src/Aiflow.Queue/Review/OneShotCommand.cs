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
public sealed record ReviewerTool(string Id, string Name, string Exe, string Effort, CustomCli? Custom = null);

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
    /// The reviewer tool of <paramref name="cfg"/>: an enabled CLI plugin or a custom CLI added by the user,
    /// found on this machine and enabled in the aiflow settings; else null and the cause, which names the CLI and where
    /// to fix it.
    /// </summary>
    public static (ReviewerTool? Tool, string? Error) Resolve(JsonObject cfg, Func<string, string?> which, JsonObject? globalConfig = null)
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

        var custom = CliToolConfig.Customs(tools).FirstOrDefault(c => c.Id == id);
        if (custom is null)
        {
            return (null, id.StartsWith(CliCatalog.CustomPrefix, StringComparison.Ordinal)
                ? Lang.L($"ревьюер: нет такого CLI «{id}» — выберите инструмент ревьюера в настройках проекта",
                    $"reviewer: there is no such CLI “{id}” — choose the reviewer tool in the project settings")
                : CliRegistry.MissingPluginError(id, forReviewer: true));
        }

        var first = CliToolConfig.Words(custom.Run).FirstOrDefault() ?? string.Empty;
        var exe = first.Length == 0 ? null : which(first) ?? (File.Exists(first) ? first : null);
        if (string.IsNullOrEmpty(exe))
        {
            return (null, Fix(custom.Name, Lang.L("не установлен", "not installed")));
        }

        if (!custom.Enabled)
        {
            return (null, Fix(custom.Name, Lang.L("отключён", "disabled")));
        }

        return (new ReviewerTool(id, custom.Name, exe, string.Empty, custom), null);
    }

    private static string Fix(string name, string why) =>
        Lang.L($"ревьюер: {name} {why} — подключите его: Настройки → Инструменты",
            $"reviewer: {name} {why} — connect it: Settings → Tools");
}

/// <summary>
/// The command line of one non-interactive run of a CLI that only reads and answers with text: the reviewer and the plan
/// check on a CLI without a reviewer in a holder (<see cref="HolderCli.ReviewerLaunch"/>): one-shot CLI plugins and the
/// CLIs the user added. The whole prompt goes through stdin, or through a file when the CLI cannot read stdin (<c>{prompt}</c>).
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
    /// A missing holder is a <see cref="ReviewError"/>.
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

        return new Run([tool.Exe, .. Template(tool.Custom?.Run ?? string.Empty, promptFile, model).Skip(1)], string.Empty, true);
    }

    /// <summary>
    /// The words of the run command of a CLI the user added: <c>{prompt}</c> becomes the file of the task, <c>{model}</c>
    /// the model; with no model the word goes, and the flag before it (<c>--model {model}</c>) too.
    /// </summary>
    public static List<string> Template(string run, string promptFile, string model) => CliToolConfig.Template(run, promptFile, model);
}
