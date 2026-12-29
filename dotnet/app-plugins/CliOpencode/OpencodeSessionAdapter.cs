using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aiflow.Plugin.Cli;

namespace CliOpencode;

/// <summary>
/// Pure-C# detached <see cref="ISessionAdapter"/> for opencode HTTP+SSE servers (1.x and 2.x).
/// </summary>
public sealed partial class OpencodeSessionAdapter : ISessionAdapter
{
    private Process? _proc;
    private readonly HttpClient _http = new();
    private string _baseUrl = string.Empty;
    private string _sessionId = string.Empty;
    private bool _v2;
    private IAdapterSink? _sink;

    public async Task<AdapterOpened> OpenAsync(AdapterOpenRequest request, IAdapterSink sink, CancellationToken cancellationToken)
    {
        _sink = sink;
        var cfg = request.Config ?? [];
        var argv = (cfg["serve_argv"] as JsonArray)?.Select(n => (string?)n ?? string.Empty).Where(s => s.Length > 0).ToList()
            ?? ["opencode", "serve", "--port", "0"];

        var psi = new ProcessStartInfo(argv[0])
        {
            WorkingDirectory = request.Cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in argv.Skip(1))
        {
            psi.ArgumentList.Add(a);
        }

        if (request.Env is not null)
        {
            foreach (var (k, v) in request.Env)
            {
                psi.Environment[k] = v;
            }
        }

        _proc = Process.Start(psi) ?? throw new InvalidOperationException("failed to start opencode serve");
        _baseUrl = await WaitForUrlAsync(_proc.StandardOutput, cancellationToken).ConfigureAwait(false);
        _v2 = await DetectV2Async(cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(request.ThreadId))
        {
            _sessionId = request.ThreadId;
        }
        else
        {
            var endpoint = _v2 ? $"{_baseUrl}/api/session" : $"{_baseUrl}/session";
            using var resp = await _http.PostAsJsonAsync(endpoint, new { }, cancellationToken).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var body = JsonNode.Parse(await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)) as JsonObject;
            _sessionId = (string?)body?["id"] ?? throw new InvalidOperationException("opencode returned no session id");
        }

        return new AdapterOpened
        {
            ThreadId = _sessionId,
            SupportsCompact = true,
            SupportsRewind = !_v2,
            SupportsContextUsage = true,
        };
    }

    public async Task<string> SendAsync(AdapterSendRequest request, CancellationToken cancellationToken)
    {
        var endpoint = _v2
            ? $"{_baseUrl}/api/session/{_sessionId}/prompt"
            : $"{_baseUrl}/session/{_sessionId}/prompt_async";
        var payload = new JsonObject
        {
            ["parts"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = request.Text }),
        };
        if (_v2 && request.Busy)
        {
            payload["delivery"] = "steer";
        }

        using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(endpoint, content, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        if (!request.Busy)
        {
            _sink?.TurnStarted();
        }

        return "sent";
    }

    public async Task InterruptAsync(CancellationToken cancellationToken)
    {
        var endpoint = _v2
            ? $"{_baseUrl}/api/session/{_sessionId}/interrupt"
            : $"{_baseUrl}/session/{_sessionId}/abort";
        using var resp = await _http.PostAsync(endpoint, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task ReplyAsync(AdapterReplyRequest request, CancellationToken cancellationToken)
    {
        var prefix = _v2 ? $"{_baseUrl}/api" : _baseUrl;
        var endpoint = request.AskKind == "permission"
            ? $"{prefix}/permission/{request.AskId}/reply"
            : _v2 ? $"{prefix}/form/{request.AskId}/reply" : $"{prefix}/question/{request.AskId}/reply";
        var payload = new JsonObject { ["reply"] = request.Reply?.DeepClone() };
        using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync(endpoint, content, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AdapterCompacted?> CompactAsync(CancellationToken cancellationToken)
    {
        var endpoint = _v2
            ? $"{_baseUrl}/api/session/{_sessionId}/compact"
            : $"{_baseUrl}/session/{_sessionId}/summarize";
        using var resp = await _http.PostAsync(endpoint, null, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return new AdapterCompacted();
    }

    public Task CloseAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_proc is { HasExited: false })
            {
                _proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }

        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        _proc?.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<bool> DetectV2Async(CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync($"{_baseUrl}/api/mcp", ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string> WaitForUrlAsync(StreamReader stdout, CancellationToken ct)
    {
        while (await stdout.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            var match = UrlRegex().Match(line);
            if (match.Success)
            {
                return match.Value.TrimEnd('/');
            }
        }

        throw new InvalidOperationException("opencode serve exited before printing its URL");
    }

    [GeneratedRegex(@"https?://127\.0\.0\.1:\d+")]
    private static partial Regex UrlRegex();
}
