using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Aiflow.Server.Modes;
using Aiflow.Server.Nodes;

namespace Aiflow.Server.Chats;

/// <summary>
/// One side of a WebSocket with JSON messages, for the three ends of the chat channel: the page and the node on the
/// hub, and the client of the node. One send at a time; a failure of either direction ends the socket.
/// </summary>
/// <param name="socket">An open socket; the caller disposes it.</param>
/// <param name="maxMessage">A longer message from the other side ends the socket.</param>
/// <param name="maxQueued">How many bytes of <see cref="Post"/> can wait before the socket ends.</param>
/// <param name="seal">
/// The seal of a socket between a node and the hub: each message goes as one sealed binary message, and one that does not
/// open ends the socket. Without it the messages are plain text.
/// </param>
public sealed class JsonSocket(WebSocket socket, int maxMessage, long maxQueued = long.MaxValue, SocketSeal? seal = null) : IDisposable
{
    /// <summary>Both sides ping this often: a proxy closes a connection that is silent for a minute.</summary>
    public static readonly TimeSpan Ping = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(1);

    private readonly WebSocketMessageType _kind = seal is null ? WebSocketMessageType.Text : WebSocketMessageType.Binary;
    private readonly int _maxFrame = seal is null ? maxMessage : maxMessage + SessionKeys.Overhead;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _sending = new(1);
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<byte[]> _outbox = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private long _queued;

    /// <summary>The message as it goes over the socket, before it is sealed.</summary>
    public static byte[] Bytes(JsonObject message) => LiveJson.Bytes(message);

    /// <summary>Completes when the socket ends, for whatever reason.</summary>
    public Task Ended => _ended.Task;

    /// <summary>
    /// Gives each message with its size in bytes to <paramref name="handle"/>, one after another, until one side ends the
    /// socket; then closes it. Text that is not a JSON object is skipped.
    /// </summary>
    public async Task RunAsync(Func<JsonObject, int, Task> handle, CancellationToken stopping)
    {
        using var onStopping = stopping.Register(End);
        var receive = GuardedAsync(() => ReceiveAsync(handle));
        var pump = GuardedAsync(PumpAsync);
        await Task.WhenAny(receive, _ended.Task);
        End();
        await CloseAsync();
        await Task.WhenAny(receive, Task.Delay(CloseWait, CancellationToken.None)); // the other side answers the close frame
        await _stop.CancelAsync();
        await receive;
        await pump;
    }

    /// <summary>Ends the socket; <see cref="RunAsync"/> closes it.</summary>
    public void End() => _ended.TrySetResult();

    /// <summary>
    /// Puts the message in the queue and returns at once. A reader that is too slow loses the socket: it connects again
    /// and goes on from the last event that it has.
    /// </summary>
    public void Post(JsonObject message)
    {
        var bytes = LiveJson.Bytes(message);
        if (Interlocked.Add(ref _queued, bytes.Length) > maxQueued)
        {
            End();
            return;
        }

        _outbox.Writer.TryWrite(bytes);
    }

    /// <summary>Sends the message and waits for it. <paramref name="ended"/> stops the wait for the turn, never a send that has begun.</summary>
    public async Task SendAsync(byte[] message, CancellationToken ended)
    {
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, ended))
        {
            await _sending.WaitAsync(wait.Token);
        }

        try
        {
            ended.ThrowIfCancellationRequested();
            // sealed here: the number of the message is its place on the wire
            await socket.SendAsync(seal?.Seal(message) ?? message, _kind, endOfMessage: true, _stop.Token);
        }
        finally
        {
            _sending.Release();
        }
    }

    /// <summary>As <see cref="SendAsync(byte[], CancellationToken)"/>.</summary>
    public Task SendAsync(JsonObject message, CancellationToken ended) => SendAsync(LiveJson.Bytes(message), ended);

    public void Dispose()
    {
        _sending.Dispose();
        _stop.Dispose();
    }

    private async Task GuardedAsync(Func<Task> loop)
    {
        try
        {
            await loop();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // a lost connection, a cancelled wait or a message that nobody can handle: the other side connects again
        }

        End();
    }

    private async Task PumpAsync()
    {
        await foreach (var bytes in _outbox.Reader.ReadAllAsync(_stop.Token))
        {
            await SendAsync(bytes, CancellationToken.None);
            Interlocked.Add(ref _queued, -bytes.Length);
        }
    }

    private async Task ReceiveAsync(Func<JsonObject, int, Task> handle)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer, _stop.Token);
            if (part.MessageType == WebSocketMessageType.Close || message.Length + part.Count > _maxFrame)
            {
                return;
            }

            message.Write(buffer, 0, part.Count);
            if (!part.EndOfMessage)
            {
                continue;
            }

            var bytes = message.ToArray();
            message.SetLength(0);
            if (seal is not null)
            {
                if (part.MessageType != _kind || seal.Open(bytes) is not { } opened)
                {
                    return;
                }

                bytes = opened;
            }

            if (part.MessageType == _kind && Parse(bytes) is { } parsed && !_ended.Task.IsCompleted)
            {
                await handle(parsed, bytes.Length);
            }
        }
    }

    private static JsonObject? Parse(byte[] bytes)
    {
        try
        {
            return JsonNode.Parse(bytes) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task CloseAsync()
    {
        using var limit = new CancellationTokenSource(CloseWait);
        try
        {
            await _sending.WaitAsync(limit.Token);
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, null, limit.Token);
                }
            }
            finally
            {
                _sending.Release();
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or ObjectDisposedException or IOException)
        {
            // the other side went away, or it does not read
        }
    }
}
