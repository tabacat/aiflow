using System.Text;
using System.Text.Json;

namespace Aiflow.Plugin.Tab;

/// <summary>A request of the page.</summary>
public sealed class TabRequest
{
    /// <summary><c>GET</c>, <c>POST</c> and so on, in capital letters.</summary>
    public string Method { get; init; } = "GET";

    /// <summary>The decoded path without <c>api/</c>: <c>items/7</c> for the address <c>api/items/7</c>.</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>The decoded parameters of the address. Of a repeated name the last value counts.</summary>
    public IReadOnlyDictionary<string, string> Query { get; init; } = new Dictionary<string, string>();

    /// <summary>The type of the body as the page gave it, or empty.</summary>
    public string ContentType { get; init; } = string.Empty;

    /// <summary>The whole body, up to 4 MB.</summary>
    public ReadOnlyMemory<byte> Body { get; init; }

    /// <summary>The body as a UTF-8 text.</summary>
    public string Text() => Encoding.UTF8.GetString(Body.Span);

    /// <summary>The body read as JSON; the names of properties are camelCase.</summary>
    /// <exception cref="JsonException">The body is not such a JSON.</exception>
    public T? Json<T>() => JsonSerializer.Deserialize<T>(Body.Span, JsonSerializerOptions.Web);
}
