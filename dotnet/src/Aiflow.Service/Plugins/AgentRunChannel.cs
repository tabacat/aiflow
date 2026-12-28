using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Plugin.Agents.Tools;

namespace Aiflow.Service.Plugins;

/// <summary>
/// The pipe of the runs (<see cref="ServiceInstance.RunPipeName"/>), the current user only. A connection is one request line
/// and one reply line, <c>{text, error}</c>. A tool can take minutes: a connection gets a task of its own, and the listener
/// takes the next one at once.
/// </summary>
/// <param name="answer">The answer to a request (<see cref="AgentRunCalls.AnswerAsync"/>).</param>
public sealed class AgentRunChannel(string pipeName, Func<JsonObject, CancellationToken, Task<ToolResult>> answer, Action<string>? log = null) : IDisposable
{
    private const int Listeners = 2;

    // for the line of a request and for that of a reply, not for the tool
    private static readonly TimeSpan LineTime = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _listeners = [];
    private int _disposed;

    /// <summary>Starts listening. The owner of the guard calls it: a socket file left by a dead service is removed first (Unix).</summary>
    public void Start()
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.Delete(Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + pipeName));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // the server reports it when it cannot listen
            }
        }

        for (var i = 0; i < Listeners; i++)
        {
            _listeners.Add(Task.Run(ListenAsync));
        }
    }

    /// <summary>Stops listening; a call that still runs loses its connection.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        try
        {
            Task.WaitAll([.. _listeners], TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
            // a listener that ended with an error: nothing to wait for
        }

        // the source is not disposed: a call that runs still has its token
    }

    private async Task ListenAsync()
    {
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                _ = ServeAsync(pipe, token); // it closes the pipe
            }
            catch (OperationCanceledException)
            {
                await pipe!.DisposeAsync().ConfigureAwait(false);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // the client is gone already, or the name is taken for a moment (a listener of a service that is ending)
                if (pipe is not null)
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(200), CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                ToolResult result;
                try
                {
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    read.CancelAfter(LineTime);
                    var line = await ServiceInstance.ReadLineAsync(pipe, read.Token, ServiceInstance.MaxRunLine).ConfigureAwait(false);
                    result = line is not null && AiflowJson.TryParse(line, out var node) && node is JsonObject request
                        ? await answer(request, stop).ConfigureAwait(false)
                        : ToolResult.Fail("bad request: one JSON object per line");
                }
                catch (InvalidDataException e)
                {
                    result = ToolResult.Fail(e.Message);
                }

                using var write = CancellationTokenSource.CreateLinkedTokenSource(stop);
                write.CancelAfter(LineTime);
                await ServiceInstance.WriteLineAsync(pipe, AiflowJson.Line(new JsonObject { ["text"] = result.Text, ["error"] = result.IsError }),
                    write.Token, ServiceInstance.MaxRunLine).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or InvalidDataException)
            {
                // the client is gone or silent, or the service ends
            }
#pragma warning disable CA1031 // a defect in one call must not be lost without a word, and the client sees a closed connection
            catch (Exception e)
#pragma warning restore CA1031
            {
                log?.Invoke($"вызов инструмента агента: {e.GetType().Name}: {e.Message}");
            }
        }
    }
}
