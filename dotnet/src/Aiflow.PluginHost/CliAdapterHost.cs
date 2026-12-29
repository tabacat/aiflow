using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin.Cli;

namespace Aiflow.PluginHost;

/// <summary>
/// Runs a plugin's <see cref="ISessionAdapter"/> as a detached stdio process speaking <c>aiflow-adapter/1</c>:
/// <c>aiflow cli-adapter --folder &lt;verDir&gt; --entry &lt;dll&gt;</c>.
/// </summary>
public static class CliAdapterHost
{
    public const string Command = "cli-adapter";

    /// <summary>Entry point invoked by <c>aiflow cli-adapter</c>.</summary>
    public static int Run(IReadOnlyList<string> args, Stream stdin, TextWriter stdout, TextWriter stderr)
    {
        string? folder = null;
        string? entry = null;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--folder" && i + 1 < args.Count)
            {
                folder = args[++i];
            }
            else if (args[i] == "--entry" && i + 1 < args.Count)
            {
                entry = args[++i];
            }
        }

        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(entry))
        {
            stderr.Write("aiflow cli-adapter: usage: aiflow cli-adapter --folder <dir> --entry <dll>\n");
            return 2;
        }

        ISessionAdapter adapter;
        try
        {
            adapter = LoadAdapter(folder, entry);
        }
        catch (Exception e) when (e is PluginLoadException or IOException or UnauthorizedAccessException)
        {
            stderr.Write($"aiflow cli-adapter: {e.Message}\n");
            return 1;
        }

        return RunLoopAsync(adapter, stdin, stdout, stderr).GetAwaiter().GetResult();
    }

    /// <summary>Loads the single public non-abstract <see cref="ISessionAdapter"/> from <paramref name="entry"/>.</summary>
    public static ISessionAdapter LoadAdapter(string folder, string entry)
    {
        try
        {
            var fullEntry = Path.Combine(Path.GetFullPath(folder), entry);
            var context = new PluginLoadContext(fullEntry, [PluginRights.Cli], PluginRights.App);
            var assembly = context.LoadFromAssemblyPath(fullEntry);
            var types = assembly.GetExportedTypes()
                .Where(t => t is { IsClass: true, IsAbstract: false } && t.IsAssignableTo(typeof(ISessionAdapter)))
                .ToList();
            if (types.Count != 1)
            {
                throw new PluginLoadException($"{entry} must have one public class implementing {nameof(ISessionAdapter)}, found {types.Count}");
            }

            return (ISessionAdapter)Activator.CreateInstance(types[0])!;
        }
#pragma warning disable CA1031
        catch (Exception e) when (e is not PluginLoadException)
#pragma warning restore CA1031
        {
            throw new PluginLoadException(PluginLoadException.TextOf(e), e);
        }
    }

    /// <summary>Runs the <c>aiflow-adapter/1</c> JSON-lines protocol over <paramref name="stdin"/> and <paramref name="stdout"/>.</summary>
    public static async Task<int> RunLoopAsync(ISessionAdapter adapter, Stream stdin, TextWriter stdout, TextWriter stderr)
    {
        using var cts = new CancellationTokenSource();
        var writer = new LineWriter(stdout);
        var pendingQueries = new ConcurrentDictionary<string, TaskCompletionSource<bool>>(StringComparer.Ordinal);
        var sink = new StdioSink(writer, pendingQueries);
        var tasks = new List<Task>();
        Task? openTask = null;
        Task? closeTask = null;
        var closed = false;

        try
        {
            using var reader = new StreamReader(stdin, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            while (await reader.ReadLineAsync(cts.Token).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (!AiflowJson.TryParse(line, out var node) || node is not JsonObject msg)
                {
                    stderr.Write("aiflow cli-adapter: invalid JSON line\n");
                    continue;
                }

                var type = JsonRead.AsString(msg["type"]);
                if (type == "res")
                {
                    var reqId = JsonRead.AsString(msg["req"]);
                    if (reqId is not null && pendingQueries.TryRemove(reqId, out var tcs))
                    {
                        tcs.TrySetResult(msg["ok"]?.GetValueKind() == JsonValueKind.True);
                    }

                    continue;
                }

                var id = JsonRead.AsString(msg["id"]);
                if (type == "open")
                {
                    // Dispatch without blocking the stdin reader so OpenAsync can issue free/logged queries.
                    openTask = Task.Run(() => HandleRequestAsync(adapter, sink, writer, id, type, msg, cts.Token), CancellationToken.None);
                    tasks.Add(openTask);
                    continue;
                }

                if (type == "close")
                {
                    closed = true;
                    var prior = tasks.ToArray();
                    // Wait for prior requests on a worker thread so the stdin loop keeps reading `res` replies.
                    closeTask = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.WhenAll(prior).ConfigureAwait(false);
                        }
#pragma warning disable CA1031
                        catch (Exception)
#pragma warning restore CA1031
                        {
                        }

                        await HandleRequestAsync(adapter, sink, writer, id, type, msg, cts.Token).ConfigureAwait(false);
                        await cts.CancelAsync().ConfigureAwait(false);
                    }, CancellationToken.None);
                    continue;
                }

                // Wait for openTask (if any) on the worker thread so stdin reading is never blocked.
                var waitOpen = openTask;
                var task = Task.Run(async () =>
                {
                    if (waitOpen is not null)
                    {
                        await waitOpen.ConfigureAwait(false);
                    }

                    await HandleRequestAsync(adapter, sink, writer, id, type, msg, cts.Token).ConfigureAwait(false);
                }, CancellationToken.None);
                tasks.Add(task);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (closeTask is not null)
            {
                try
                {
                    await closeTask.ConfigureAwait(false);
                }
#pragma warning disable CA1031
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }

            await cts.CancelAsync().ConfigureAwait(false);
            foreach (var kv in pendingQueries)
            {
                kv.Value.TrySetResult(false);
            }

            if (!closed)
            {
                try
                {
                    await adapter.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                }
#pragma warning disable CA1031
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }

            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
#pragma warning disable CA1031
            catch (Exception)
#pragma warning restore CA1031
            {
            }

            await adapter.DisposeAsync().ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task HandleRequestAsync(ISessionAdapter adapter, StdioSink sink, LineWriter writer, string? id, string? type,
        JsonObject msg, CancellationToken cancellation)
    {
        try
        {
            switch (type)
            {
                case "open":
                    {
                        var req = PluginJson.To<AdapterOpenRequest>(msg);
                        var opened = await adapter.OpenAsync(req, sink, cancellation).ConfigureAwait(false);
                        var reply = PluginJson.Of(opened);
                        reply["type"] = "opened";
                        if (id is not null)
                        {
                            reply["id"] = id;
                        }

                        writer.Write(reply);
                        break;
                    }
                case "send":
                    {
                        var req = PluginJson.To<AdapterSendRequest>(msg);
                        var result = await adapter.SendAsync(req, cancellation).ConfigureAwait(false);
                        var reply = new JsonObject { ["type"] = "sent", ["result"] = result };
                        if (id is not null)
                        {
                            reply["id"] = id;
                        }

                        writer.Write(reply);
                        break;
                    }
                case "interrupt":
                    {
                        await adapter.InterruptAsync(cancellation).ConfigureAwait(false);
                        WriteOk(writer, id);
                        break;
                    }
                case "reply":
                    {
                        var req = PluginJson.To<AdapterReplyRequest>(msg);
                        await adapter.ReplyAsync(req, cancellation).ConfigureAwait(false);
                        WriteOk(writer, id);
                        break;
                    }
                case "compact":
                    {
                        var res = await adapter.CompactAsync(cancellation).ConfigureAwait(false);
                        var reply = new JsonObject { ["type"] = "compacted" };
                        if (res?.After is int after)
                        {
                            reply["after"] = after;
                        }

                        if (res?.Unsupported == true)
                        {
                            reply["unsupported"] = true;
                        }

                        if (id is not null)
                        {
                            reply["id"] = id;
                        }

                        writer.Write(reply);
                        break;
                    }
                case "rewind":
                    {
                        var req = PluginJson.To<AdapterRewindRequest>(msg);
                        var res = await adapter.RewindAsync(req, cancellation).ConfigureAwait(false);
                        var reply = new JsonObject
                        {
                            ["type"] = "rewound",
                            ["thread_id"] = res?.ThreadId ?? req.ThreadId,
                            ["rewound"] = res?.Rewound ?? false,
                        };
                        if (res?.Error is { Length: > 0 } err)
                        {
                            reply["error"] = err;
                        }

                        if (res?.State is { } st)
                        {
                            reply["state"] = st.DeepClone();
                        }

                        if (id is not null)
                        {
                            reply["id"] = id;
                        }

                        writer.Write(reply);
                        break;
                    }
                case "context_usage":
                    {
                        var ctx = await adapter.ContextUsageAsync(cancellation).ConfigureAwait(false);
                        var reply = new JsonObject { ["type"] = "context", ["context"] = ctx?.DeepClone() };
                        if (id is not null)
                        {
                            reply["id"] = id;
                        }

                        writer.Write(reply);
                        break;
                    }
                case "close":
                    {
                        await adapter.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                        var reply = new JsonObject { ["type"] = "exited" };
                        if (id is not null)
                        {
                            reply["id"] = id;
                        }

                        writer.Write(reply);
                        break;
                    }
                default:
                    WriteError(writer, id, $"unknown adapter command: {type}");
                    break;
            }
        }
#pragma warning disable CA1031
        catch (Exception e)
#pragma warning restore CA1031
        {
            WriteError(writer, id, PluginLoadException.TextOf(e));
        }
    }

    private static void WriteOk(LineWriter writer, string? id)
    {
        var obj = new JsonObject { ["type"] = "ok" };
        if (id is not null)
        {
            obj["id"] = id;
        }

        writer.Write(obj);
    }

    private static void WriteError(LineWriter writer, string? id, string error)
    {
        var obj = new JsonObject { ["type"] = "error", ["error"] = error };
        if (id is not null)
        {
            obj["id"] = id;
        }

        writer.Write(obj);
    }

    private sealed class LineWriter(TextWriter stdout)
    {
        private readonly Lock _gate = new();

        public void Write(JsonObject obj)
        {
            var text = obj.ToJsonString();
            lock (_gate)
            {
                stdout.Write(text);
                stdout.Write('\n');
                stdout.Flush();
            }
        }
    }

    private sealed class StdioSink(LineWriter writer, ConcurrentDictionary<string, TaskCompletionSource<bool>> pendingQueries) : IAdapterSink
    {
        private long _reqSeq;

        public void TurnStarted(string? turnRef = null)
        {
            var obj = new JsonObject { ["type"] = "turn_started" };
            if (turnRef is not null)
            {
                obj["turn_ref"] = turnRef;
            }

            writer.Write(obj);
        }

        public void Part(JsonObject partEvent) =>
            writer.Write(new JsonObject { ["type"] = "part", ["event"] = partEvent.DeepClone() });

        public void Asked(JsonObject ask) =>
            writer.Write(new JsonObject { ["type"] = "asked", ["ask"] = ask.DeepClone() });

        public void Answered(string askId, string reply) =>
            writer.Write(new JsonObject { ["type"] = "answered", ["ask_id"] = askId, ["reply"] = reply });

        public void TurnEnded(string reason, string? error = null, long? at = null, JsonObject? limit = null, string? turnRef = null) =>
            TurnEnded(reason, error, at, limit, limitKnown: limit is not null, turnRef);

        public void TurnEnded(string reason, string? error, long? at, JsonObject? limit, bool limitKnown, string? turnRef = null)
        {
            var obj = new JsonObject { ["type"] = "turn_ended", ["reason"] = reason };
            if (error is not null)
            {
                obj["error"] = error;
            }

            if (at is long ts)
            {
                obj["at"] = ts;
            }

            if (limit is not null)
            {
                obj["limit"] = limit.DeepClone();
            }
            else if (limitKnown)
            {
                obj["limit"] = null;
            }

            if (turnRef is not null)
            {
                obj["turn_ref"] = turnRef;
            }

            writer.Write(obj);
        }

        public void SetWaiting(bool value) =>
            writer.Write(new JsonObject { ["type"] = "waiting", ["value"] = value });

        public void State(JsonObject patch) =>
            writer.Write(new JsonObject { ["type"] = "state", ["patch"] = patch.DeepClone() });

        public void Delivered(string text, string source) =>
            writer.Write(new JsonObject { ["type"] = "delivered", ["text"] = text, ["source"] = source });

        public Task<bool> FreeAsync(CancellationToken cancellationToken = default) =>
            QueryAsync(new JsonObject { ["type"] = "free" }, cancellationToken);

        public void Reconnecting(string error) =>
            writer.Write(new JsonObject { ["type"] = "reconnecting", ["error"] = error });

        public Task<bool> LoggedAsync(string eventId, CancellationToken cancellationToken = default) =>
            QueryAsync(new JsonObject { ["type"] = "logged", ["event_id"] = eventId }, cancellationToken);

        private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(30);

        private async Task<bool> QueryAsync(JsonObject obj, CancellationToken cancellationToken)
        {
            var req = $"r{Interlocked.Increment(ref _reqSeq)}";
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingQueries[req] = tcs;
            obj["req"] = req;
            writer.Write(obj);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(QueryTimeout);
            using var reg = timeoutCts.Token.Register(() =>
            {
                if (pendingQueries.TryRemove(req, out var pending))
                {
                    pending.TrySetResult(false);
                }
            });
            return await tcs.Task.ConfigureAwait(false);
        }
    }
}
