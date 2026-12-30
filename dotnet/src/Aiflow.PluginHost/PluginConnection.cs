using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;

namespace Aiflow.PluginHost;

/// <summary>A call through the channel failed: <see cref="Code"/> tells how, the text is for a person.</summary>
public sealed class PluginCallException(string code, string message) : Exception(message)
{
    /// <summary>The plugin has no right for the call.</summary>
    public const string Right = "right";

    /// <summary>The plugin cannot be loaded: another start gives the same.</summary>
    public const string Load = "load";

    /// <summary>The plugin reached a limit.</summary>
    public const string Limit = "limit";

    /// <summary>The call itself failed.</summary>
    public const string Failed = "failed";

    /// <summary>The other side is gone.</summary>
    public const string Closed = "closed";

    public string Code { get; } = code;
}

/// <summary>One JSON object per line over a stream, in both directions.</summary>
public sealed class JsonLines(Stream stream) : IDisposable
{
    /// <summary>A longer line ends the connection.</summary>
    public const int MaxLine = 8 * 1024 * 1024; // JSON writes one byte of a text as at most six: the largest result of a run fits

    private readonly PipeReader _reader = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
    private readonly SemaphoreSlim _write = new(1);

    /// <summary>The next object, or null at the end of the stream.</summary>
    /// <exception cref="InvalidDataException">The line is too long or is not a JSON object.</exception>
    public async Task<JsonObject?> ReadAsync(CancellationToken cancellation = default)
    {
        while (true)
        {
            var result = await _reader.ReadAsync(cancellation).ConfigureAwait(false);
            var buffer = result.Buffer;
            if (buffer.PositionOf((byte)'\n') is { } end)
            {
                var line = Encoding.UTF8.GetString(buffer.Slice(0, end));
                _reader.AdvanceTo(buffer.GetPosition(1, end));
                return Parse(line);
            }

            if (buffer.Length > MaxLine)
            {
                throw new InvalidDataException("a message is too long");
            }

            if (result.IsCompleted)
            {
                return null;
            }

            _reader.AdvanceTo(buffer.Start, buffer.End);
        }
    }

    public async Task WriteAsync(JsonObject message, CancellationToken cancellation = default)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
        if (bytes.Length > MaxLine)
        {
            throw new InvalidDataException("a message is too long");
        }

        await _write.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(bytes, cancellation).ConfigureAwait(false);
            await stream.FlushAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    public void Dispose() => stream.Dispose();

    private static JsonObject Parse(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject ?? throw new InvalidDataException("a message is not a JSON object");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("a message is not JSON", e);
        }
    }
}

/// <summary>
/// The channel between the service and the process of a plugin after the handshake: calls with ids go both ways,
/// <c>{id, method, args}</c>, and the answer is <c>{id, result}</c> or <c>{id, error: {code, message}}</c>.
/// </summary>
public sealed class PluginConnection : IDisposable
{
    /// <summary>Answers a call of the other side; <see cref="PluginCallException"/> gives its code to the caller.</summary>
    public delegate Task<JsonNode?> Handler(string method, JsonObject args, CancellationToken cancellation);

    /// <summary>So many calls of the other side are answered at the same time; the next ones wait in the pipe.</summary>
    private const int Parallel = 32;

    private readonly JsonLines _lines;
    private readonly Handler _handler;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _waiting = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly SemaphoreSlim _slots = new(Parallel);
    private long _last;

    public PluginConnection(JsonLines lines, Handler handler)
    {
        (_lines, _handler) = (lines, handler);
        Completion = Task.Run(ReadAsync);
    }

    /// <summary>Ends when the channel is closed from any side. It never fails.</summary>
    public Task Completion { get; }

    /// <summary>Calls the other side.</summary>
    /// <exception cref="PluginCallException">The call failed there, or the channel is closed.</exception>
    public async Task<JsonNode?> CallAsync(string method, JsonObject args, CancellationToken cancellation = default)
    {
        var id = Interlocked.Increment(ref _last);
        var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = answer;
        try
        {
            if (_closed.IsCancellationRequested)
            {
                throw Closed();
            }

            var callArgs = args.Parent is not null ? args.DeepClone().AsObject() : args;
            await SendAsync(new JsonObject { ["id"] = id, ["method"] = method, ["args"] = callArgs }, cancellation).ConfigureAwait(false);
            return await answer.Task.WaitAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            _waiting.TryRemove(id, out _);
        }
    }

    public void Dispose()
    {
        _lines.Dispose();
        Close();
    }

    private static PluginCallException Closed() => new(PluginCallException.Closed, "the channel is closed");

    private static bool IsEnd(Exception e) =>
        e is IOException or ObjectDisposedException or OperationCanceledException or InvalidDataException or InvalidOperationException;

    private async Task SendAsync(JsonObject message, CancellationToken cancellation)
    {
        try
        {
            await _lines.WriteAsync(message, cancellation).ConfigureAwait(false);
        }
        catch (InvalidDataException e)
        {
            throw new PluginCallException(PluginCallException.Failed, e.Message);
        }
        catch (Exception e) when (IsEnd(e) && !cancellation.IsCancellationRequested)
        {
            throw Closed();
        }
    }

    private void Close()
    {
        _closed.Cancel();
        foreach (var answer in _waiting.Values)
        {
            answer.TrySetException(Closed());
        }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _lines.ReadAsync(_closed.Token).ConfigureAwait(false) is { } message)
            {
                var id = JsonRead.Int(message["id"]) ?? 0;
                if (JsonRead.AsString(message["method"]) is { } method)
                {
                    await _slots.WaitAsync(_closed.Token).ConfigureAwait(false);
                    _ = Task.Run(() => AnswerAsync(id, method, message["args"] as JsonObject ?? []));
                }
                else if (_waiting.TryGetValue(id, out var answer))
                {
                    if (message["error"] is JsonObject error)
                    {
                        answer.TrySetException(new PluginCallException(JsonRead.AsString(error["code"]) ?? PluginCallException.Failed,
                            JsonRead.AsString(error["message"]) ?? string.Empty));
                    }
                    else
                    {
                        answer.TrySetResult(message["result"]);
                    }
                }
            }
        }
        catch (Exception e) when (IsEnd(e))
        {
            // the end of the channel, whatever the way
        }
        finally
        {
            Close();
        }
    }

    private async Task AnswerAsync(long id, string method, JsonObject args)
    {
        try
        {
            var reply = new JsonObject { ["id"] = id };
            try
            {
                reply["result"] = await _handler(method, args, _closed.Token).ConfigureAwait(false);
            }
            catch (PluginCallException e)
            {
                reply["error"] = new JsonObject { ["code"] = e.Code, ["message"] = e.Message };
            }
#pragma warning disable CA1031 // a failed call is the answer of this call; the channel goes on
            catch (Exception e)
#pragma warning restore CA1031
            {
                reply["error"] = new JsonObject { ["code"] = PluginCallException.Failed, ["message"] = $"{e.GetType().Name}: {e.Message}" };
            }

            try
            {
                await SendAsync(reply, CancellationToken.None).ConfigureAwait(false);
            }
            catch (PluginCallException e) when (e.Code == PluginCallException.Failed)
            {
                // the answer is too long: the other side must not wait for it for ever
                await SendAsync(new JsonObject { ["id"] = id, ["error"] = new JsonObject { ["code"] = e.Code, ["message"] = e.Message } },
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (PluginCallException)
        {
            // nobody waits for the answer any more
        }
        finally
        {
            _slots.Release();
        }
    }
}
