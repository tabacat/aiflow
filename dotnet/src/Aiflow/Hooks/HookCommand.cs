using System.Text.Json.Nodes;
using Aiflow.Core;

namespace Aiflow.Hooks;

/// <summary>
/// <c>aiflow hook &lt;name&gt;</c>: the hooks of Claude Code that the plugin's <c>hooks.json</c> runs. Each reads one JSON
/// object on stdin and writes one JSON object (or nothing) on stdout, as UTF-8 without a final newline. A hook never
/// breaks the session: the exit code is always 0, and input it cannot read gives no output.
/// </summary>
public static class HookCommand
{
    /// <summary>The names of the hooks.</summary>
    public static readonly string[] Names = ["search-guard", "message-guard", "prompt", "inbox", "statusline", "session-end"];

    /// <summary>Environment variable set in Takt-hosted sessions so plugin hooks step aside.</summary>
    public const string SessionVariable = "TAKT_SESSION";

    /// <summary>Legacy environment variable kept for sessions started before the Takt rename.</summary>
    public const string LegacySessionVariable = "AIFLOW_SESSION";

    /// <summary>Reads <see cref="SessionVariable"/>, falling back to <see cref="LegacySessionVariable"/>.</summary>
    public static string? ReadSessionVariable() =>
        Environment.GetEnvironmentVariable(SessionVariable) is { Length: > 0 } v
            ? v
            : Environment.GetEnvironmentVariable(LegacySessionVariable);

    /// <summary>Runs the hook named by the first argument.</summary>
    public static int Run(IReadOnlyList<string> args, Stream stdin, TextWriter stdout, TextWriter stderr, CliSeams seams)
    {
        var name = args.Count > 0 ? args[0] : string.Empty;
        if (!Names.Contains(name))
        {
            stderr.Write($"takt hook: unknown hook `{name}`; known: {string.Join(", ", Names)}\n");
            return 0;
        }

        // `--cli <tool>`: a hook of a CLI plugin; `--plugin`: a hook of the aiflow plugin of that CLI, for manual work.
        // An aiflow session of that CLI has its own hooks per launch (AIFLOW_SESSION is set): the plugin hook steps
        // aside, so a prompt is not recorded and an amendment not delivered twice.
        var at = args.ToList().IndexOf("--cli");
        var cli = at > 0 && at + 1 < args.Count ? args[at + 1] : null;
        var evAt = args.ToList().IndexOf("--event");
        var hookEvent = evAt > 0 && evAt + 1 < args.Count ? args[evAt + 1] : name;
        var plugin = args.Contains("--plugin");
        var sessionVar = ReadSessionVariable();
        var pluginSkip = plugin && !string.IsNullOrEmpty(sessionVar);

        // Fast exit (<1ms): runs BEFORE touching CliRegistry or plugins.json. Claude Code still waits for stdin to be
        // read, so input is drained and nothing else is touched.
        if (pluginSkip || NothingToDo(name, AiflowPaths.Home()))
        {
            Drain(stdin);
            return 0;
        }

        if (cli is not null)
        {
            var registry = Core.CliTools.CliRegistry.Current.All.Count > 0
                ? Core.CliTools.CliRegistry.Current
                : Core.CliTools.CliRegistry.Load();
            if (registry.Find(cli) is { } pluginDesc)
            {
                return RunPluginHook(pluginDesc, name, hookEvent, plugin, sessionVar, stdin, stdout, seams);
            }

            Drain(stdin);
            return 0;
        }

        JsonObject data;
        try
        {
            using var buffer = new MemoryStream();
            stdin.CopyTo(buffer);
            if (HookIO.ParseText(HookIO.Utf8Text(buffer.ToArray())) is not JsonObject read)
            {
                return 0;
            }

            data = read;
        }
        catch (Exception e) when (SearchGuard.IsReadError(e))
        {
            return 0;
        }

        JsonObject? answer = null;
        try
        {
            answer = name switch
            {
                "search-guard" => SearchGuard.Answer(data, AiflowPaths.Home()),
                "message-guard" => MessageGuard.Answer(data, AiflowPaths.Home()),
                "prompt" => PromptHook.Record(data, seams.Time),
                "session-end" => SessionEndHook.Poke(data, seams),
                _ => InboxHook.Deliver(data, AiflowPaths.Home(), seams.Time),
            };
        }
        catch (Exception)
        {
            answer = null; // a hook must not break the work: no answer, exit 0
        }

        if (answer is not null)
        {
            stdout.Write(AiflowJson.Line(answer));
            stdout.Flush();
        }

        return 0;
    }

    /// <summary>
    /// The hook has nothing to do whatever its input is: <c>search-guard</c> without a guarded session
    /// (<c>&lt;home&gt;/guard/</c> empty or missing), <c>inbox</c> without an amendment (<c>&lt;home&gt;/inbox/</c> empty or
    /// missing). <c>prompt</c> needs the folder of its input: <see cref="PromptHook.Record"/> checks it first, before
    /// it reads anything else.
    /// </summary>
    public static bool NothingToDo(string name, string home) => name switch
    {
        "search-guard" => Empty(Path.Combine(home, "guard")),
        "inbox" => Empty(Path.Combine(home, "inbox")),
        // only the sessions of an older version still call it; the limits come from the holder
        "statusline" => true,
        _ => false,
    };

    private static bool Empty(string folder)
    {
        try
        {
            return !Directory.Exists(folder) || !Directory.EnumerateFileSystemEntries(folder).Any();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false; // cannot tell: the full hook decides
        }
    }

    private static int RunPluginHook(
        Core.CliTools.CliDescriptor desc,
        string name,
        string hookEvent,
        bool plugin,
        string? sessionVar,
        Stream stdin,
        TextWriter stdout,
        CliSeams seams)
    {
        if (desc.Hooks is null
            || (plugin && !desc.Hooks.PluginFlag)
            || (desc.Hooks.Events.Count > 0 && !desc.Hooks.Events.Contains(hookEvent, StringComparer.Ordinal)))
        {
            Drain(stdin);
            return 0;
        }

        string rawJson;
        try
        {
            using var buffer = new MemoryStream();
            stdin.CopyTo(buffer);
            rawJson = HookIO.Utf8Text(buffer.ToArray());
        }
        catch (Exception e) when (SearchGuard.IsReadError(e))
        {
            return 0;
        }

        var bridge = Core.CliTools.CliBridge.Current ??= new CliChannelBridge();
        JsonObject? hookIn;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            hookIn = bridge.CallAsync(desc.PluginId, "cli.hook_in", new JsonObject
            {
                ["event"] = hookEvent,
                ["payload_json"] = rawJson,
                ["work_folder"] = Directory.GetCurrentDirectory(),
                ["session_id"] = sessionVar,
                ["plugin"] = plugin,
            }, cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            return 0; // RPC errors pass through (exit 0)
        }

        if (hookIn is null || JsonRead.Truthy(hookIn["pass_through"]))
        {
            return 0;
        }

        if (JsonRead.AsString(hookIn["direct_output_json"]) is { Length: > 0 } directOut)
        {
            stdout.Write(directOut);
            stdout.Flush();
            return (int)(JsonRead.Int(hookIn["exit_code"]) ?? 0);
        }

        var canonicalEvent = JsonRead.AsString(hookIn["canonical_event"]) ?? name;
        var canonicalPayloads = new List<JsonObject>();
        if (JsonRead.AsString(hookIn["canonical_json"]) is { Length: > 0 } canonicalText)
        {
            var parsed = HookIO.ParseText(canonicalText);
            if (parsed is JsonObject single)
            {
                canonicalPayloads.Add(single);
            }
            else if (parsed is JsonArray arr)
            {
                canonicalPayloads.AddRange(arr.OfType<JsonObject>());
            }
        }

        JsonObject? answer = null;
        try
        {
            foreach (var one in canonicalPayloads)
            {
                answer = canonicalEvent switch
                {
                    "search-guard" => SearchGuard.Answer(one, AiflowPaths.Home()),
                    "message-guard" => MessageGuard.Answer(one, AiflowPaths.Home()),
                    "prompt" => PromptHook.Record(one, seams.Time),
                    "session-end" => SessionEndHook.Poke(one, seams),
                    _ => InboxHook.Deliver(one, AiflowPaths.Home(), seams.Time),
                };
                if (answer is not null || canonicalEvent != "search-guard")
                {
                    break;
                }
            }
        }
        catch (Exception)
        {
            answer = null;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var hookOut = bridge.CallAsync(desc.PluginId, "cli.hook_out", new JsonObject
            {
                ["event"] = hookEvent,
                ["canonical_result_json"] = answer is not null ? AiflowJson.Line(answer) : "null",
                ["work_folder"] = Directory.GetCurrentDirectory(),
                ["session_id"] = sessionVar,
                ["plugin"] = plugin,
            }, cts.Token).GetAwaiter().GetResult();
            if (hookOut is not null)
            {
                if (JsonRead.AsString(hookOut["output_json"]) is { Length: > 0 } outJson)
                {
                    stdout.Write(outJson);
                    stdout.Flush();
                }

                return (int)(JsonRead.Int(hookOut["exit_code"]) ?? 0);
            }
        }
        catch (Exception)
        {
            // RPC errors pass through (exit 0)
        }

        return 0;
    }

    private static void Drain(Stream stdin)
    {
        try
        {
            stdin.CopyTo(Stream.Null);
        }
        catch (Exception e) when (SearchGuard.IsReadError(e))
        {
        }
    }
}
