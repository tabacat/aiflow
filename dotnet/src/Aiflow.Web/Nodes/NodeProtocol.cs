using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Aiflow.Server.Nodes;

/// <summary>Constants, JSON settings and error bodies of the node protocol v2.</summary>
public static class NodeProtocol
{
    public const string PathPrefix = "/node/v2";

    /// <summary>The paths of the first protocol: a node that still uses them is told to update.</summary>
    public const string RetiredPrefix = "/node/v1";

    public const string VersionHeader = "X-Takt-Protocol";

    public const string LegacyVersionHeader = "X-Aiflow-Protocol";

    public const int Version = 2;

    public static readonly int[] Supported = [Version];

    /// <summary>Request bodies of pair and session are capped at 16 KB.</summary>
    public const int MaxBodyBytes = 16 * 1024;

    /// <summary>
    /// Read-only from the start, with its resolver set: <c>Results.Json</c> otherwise sets the resolver
    /// on the shared instance, and that throws when a parallel request has already used it.
    /// </summary>
    public static readonly JsonSerializerOptions Json = CreateJson();

    private static JsonSerializerOptions CreateJson()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        };
        options.MakeReadOnly();
        return options;
    }

    /// <summary>ISO 8601 UTC ending with <c>Z</c>, as the protocol schemas require.</summary>
    public static string FormatTime(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static IResult Error(int status, string error, string message) =>
        Results.Json(new ErrorBody(error, message), Json, statusCode: status);

    /// <summary>
    /// Answers 426 to every <c>/node/v1/*</c> request and to a <c>/node/v2/*</c> request without a supported
    /// <c>X-Aiflow-Protocol</c> header, before routing to a handler.
    /// </summary>
    public static IApplicationBuilder UseNodeProtocolVersion(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var retired = context.Request.Path.StartsWithSegments(RetiredPrefix);
            var versionValues = context.Request.Headers.TryGetValue(VersionHeader, out var taktVersion)
                ? taktVersion
                : context.Request.Headers[LegacyVersionHeader];
            if (retired
                || (context.Request.Path.StartsWithSegments(PathPrefix) && !IsSupported(versionValues)))
            {
                context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
                await context.Response.WriteAsJsonAsync(
                    new UnsupportedBody(
                        "unsupported_protocol",
                        retired
                            ? "This server needs a newer Takt: update takt on this computer, then connect it again with a code from the panel of the server."
                            : $"Send the header {VersionHeader} with one of the supported versions.",
                        Supported),
                    Json);
                return;
            }

            await next(context);
        });

    private static bool IsSupported(Microsoft.Extensions.Primitives.StringValues values) =>
        values.Count == 1
        && int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var version)
        && Supported.Contains(version);

    public sealed record ErrorBody(string Error, string Message);

    public sealed record UnsupportedBody(string Error, string Message, int[] Supported);
}
