using System.Net;
using System.Security.Cryptography;
using System.Text;
using Aiflow.Plugin;
using Aiflow.Plugin.Tab;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using static Aiflow.Core.Lang;

namespace Aiflow.PluginHost;

/// <summary>What the plugin registers through <see cref="ITab"/>.</summary>
public sealed class TabHandler : ITab
{
    private volatile Func<TabRequest, CancellationToken, Task<TabResponse>>? _handler;

    public void OnRequest(Func<TabRequest, CancellationToken, Task<TabResponse>> handler) => _handler = handler;

    /// <summary>The answer of the plugin; "not found" while it has no handler.</summary>
    internal Task<TabResponse> AnswerAsync(TabRequest request, CancellationToken cancellation) =>
        _handler?.Invoke(request, cancellation) ?? Task.FromResult(TabResponse.NotFound());
}

/// <summary>
/// The web server of the tab of a plugin, at <c>http://localhost:&lt;port&gt;/&lt;token&gt;/</c>: the files of <c>tab/</c>,
/// <c>aiflow.js</c> and <c>aiflow.css</c> of aiflow, and <c>api/</c> for the plugin. The token is in the path: a cookie of
/// <c>localhost</c> goes to every port, so to other plugins too. The checks keep the web pages of the browser away, not the
/// programs of the user.
/// </summary>
public sealed class TabServer : IAsyncDisposable
{
    /// <summary>The folder of the package with the page.</summary>
    public const string Folder = "tab";

    /// <summary>The page itself in <see cref="Folder"/>.</summary>
    public const string Index = "index.html";

    /// <summary>The limit of a body in each direction.</summary>
    public const int MaxBody = 4 * 1024 * 1024;

    private const string Api = "api/";

    /// <summary>How long the requests in work may finish: the plugin needs the rest of the time for its own stop.</summary>
    private static readonly TimeSpan LastRequests = TimeSpan.FromMilliseconds(500);

    private static readonly FileExtensionContentTypeProvider Types = new();

    private readonly WebApplication _app;
    private readonly byte[] _token;
    private readonly PhysicalFileProvider _files;
    private readonly TabHandler _handler;
    private readonly IPluginLog _log;
    private readonly CancellationToken _stopping;

    private TabServer(string folder, string token, TabHandler handler, IPluginLog log, CancellationToken stopping)
    {
        (_token, _handler, _log, _stopping) = (Encoding.UTF8.GetBytes(token), handler, log, stopping);
        _files = new PhysicalFileProvider(folder);

        // The empty builder: the working folder and the environment are those of the plugin, and no settings of a web server in them count.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddSingleton<IHostLifetime, NoLifetime>();
        builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = MaxBody;
            kestrel.Listen(IPAddress.Loopback, 0);
        });
        _app = builder.Build();
        _app.Run(AnswerAsync);
    }

    public int Port { get; private set; }

    /// <summary>Serves the page of the package <paramref name="package"/>.</summary>
    /// <param name="token">A new secret for each start.</param>
    /// <param name="stopping">Cancelled when the plugin has to stop: ends the work of its handler.</param>
    public static async Task<TabServer> StartAsync(string package, string token, TabHandler handler, IPluginLog log, CancellationToken stopping)
    {
        ArgumentException.ThrowIfNullOrEmpty(token);
        var server = new TabServer(Path.Combine(Path.GetFullPath(package), Folder), token, handler, log, stopping);
        try
        {
            await server._app.StartAsync(CancellationToken.None).ConfigureAwait(false);
            server.Port = new Uri(server._app.Urls.Single()).Port;
            return server;
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        using var limit = new CancellationTokenSource(LastRequests);
        try
        {
            await _app.StopAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // the connections are cut
        }

        await _app.DisposeAsync().ConfigureAwait(false);
        _files.Dispose();
    }

    private static bool IsRead(HttpRequest request) => HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);

    /// <summary>Only the page itself may call the plugin. A browser names the site that a request comes from.</summary>
    private static bool FromThePage(HttpRequest request, string own)
    {
        var origin = request.Headers.Origin;
        var site = request.Headers["Sec-Fetch-Site"];
        return (origin.Count == 0 ? IsRead(request) : origin == own) && (site.Count == 0 || site == "same-origin");
    }

    private async Task AnswerAsync(HttpContext context)
    {
        var (request, response) = (context.Request, context.Response);
        response.Headers.ContentSecurityPolicy = "frame-ancestors http://127.0.0.1:*";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.CacheControl = "no-store";

        var host = $"localhost:{context.Connection.LocalPort}";
        if (request.Host.Value != host)
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var path = (request.Path.Value ?? string.Empty).TrimStart('/');
        var end = path.IndexOf('/', StringComparison.Ordinal);
        if (end < 0 || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(path[..end]), _token))
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        path = path[(end + 1)..];
        if (!path.StartsWith(Api, StringComparison.Ordinal))
        {
            await FileAsync(context, path).ConfigureAwait(false);
        }
        else if (FromThePage(request, "http://" + host))
        {
            await CallAsync(context, path[Api.Length..]).ConfigureAwait(false);
        }
        else
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
        }
    }

    private async Task FileAsync(HttpContext context, string path)
    {
        var response = context.Response;
        if (!IsRead(context.Request))
        {
            response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        path = path.Length == 0 ? Index : path;
        await using var content = Open(path);
        if (content is null)
        {
            response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var type = Types.TryGetContentType(path, out var known) ? known : "application/octet-stream";
        response.ContentType = type.StartsWith("text/", StringComparison.Ordinal) ? type + "; charset=utf-8" : type;
        response.ContentLength = content.Length;
        if (HttpMethods.IsGet(context.Request.Method))
        {
            await content.CopyToAsync(response.Body, context.RequestAborted).ConfigureAwait(false);
        }
    }

    private Stream? Open(string path)
    {
        if (path is "takt.js" or "aiflow.js")
        {
            return typeof(TabServer).Assembly.GetManifestResourceStream("takt.js") ?? throw new InvalidOperationException("takt.js is not embedded");
        }

        if (path is "takt.css" or "aiflow.css")
        {
            return typeof(TabServer).Assembly.GetManifestResourceStream("takt.css") ?? throw new InvalidOperationException("takt.css is not embedded");
        }

        // the provider refuses what leaves its folder and hidden files; a backslash is a separator only on Windows
        return !path.Contains('\\', StringComparison.Ordinal) && _files.GetFileInfo(path) is { Exists: true, IsDirectory: false } file
            ? file.CreateReadStream()
            : null;
    }

    private async Task CallAsync(HttpContext context, string path)
    {
        var (request, response) = (context.Request, context.Response);
        using var work = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stopping);
        try
        {
            using var body = new MemoryStream();
            await request.Body.CopyToAsync(body, work.Token).ConfigureAwait(false);
            var answer = await _handler.AnswerAsync(new TabRequest
            {
                Method = request.Method,
                Path = path,
                Query = request.Query.ToDictionary(q => q.Key, q => q.Value.LastOrDefault() ?? string.Empty, StringComparer.Ordinal),
                ContentType = request.ContentType ?? string.Empty,
                Body = body.ToArray(),
            }, work.Token).ConfigureAwait(false);
            if (answer.Status is < 200 or > 599)
            {
                throw new InvalidOperationException(L($"статус ответа {answer.Status}, нужен 200–599", $"the status of the answer is {answer.Status}, it must be 200–599"));
            }

            if (answer.Body.Length > MaxBody)
            {
                throw new InvalidOperationException(L("ответ больше 4 МБ", "the answer is larger than 4 MB"));
            }

            response.StatusCode = answer.Status;
            response.ContentType = answer.ContentType.Length == 0 ? null : answer.ContentType;
            if (!answer.Body.IsEmpty)
            {
                response.ContentLength = answer.Body.Length;
                await response.Body.WriteAsync(answer.Body, work.Token).ConfigureAwait(false);
            }
        }
        catch (BadHttpRequestException e)
        {
            response.StatusCode = e.StatusCode; // the body is too large or broken
        }
        catch (Exception) when (work.IsCancellationRequested)
        {
            Fail(response); // nobody waits, or the plugin stops
        }
#pragma warning disable CA1031 // whatever the plugin throws, its process and its page go on
        catch (Exception e)
#pragma warning restore CA1031
        {
            _log.Error(L($"запрос страницы {request.Method} {Api}{path} не выполнен", $"the request of the page {request.Method} {Api}{path} failed"), e);
            Fail(response);
        }
    }

    private static void Fail(HttpResponse response)
    {
        if (!response.HasStarted)
        {
            (response.StatusCode, response.ContentType, response.ContentLength) = (StatusCodes.Status500InternalServerError, null, null);
        }
    }

    /// <summary>The signals of the process are not for this server: the usual lifetime of a host takes them.</summary>
    private sealed class NoLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
