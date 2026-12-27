using System.Text;
using System.Text.Json;

namespace Aiflow.Plugin.Tab;

/// <summary>The answer for the page.</summary>
public sealed class TabResponse
{
    /// <summary>The HTTP status, from 200 to 599.</summary>
    public int Status { get; init; } = 200;

    /// <summary>The type of the body, or empty.</summary>
    public string ContentType { get; init; } = string.Empty;

    /// <summary>The whole body, up to 4 MB.</summary>
    public ReadOnlyMemory<byte> Body { get; init; }

    /// <summary>The value as JSON; the names of properties become camelCase.</summary>
    public static TabResponse Json<T>(T value, int status = 200) => new()
    {
        Status = status,
        ContentType = "application/json",
        Body = JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web),
    };

    /// <summary>A plain text.</summary>
    public static TabResponse Text(string text, int status = 200) => new()
    {
        Status = status,
        ContentType = "text/plain; charset=utf-8",
        Body = Encoding.UTF8.GetBytes(text),
    };

    /// <summary>There is nothing at this path: 404.</summary>
    public static TabResponse NotFound() => new() { Status = 404 };
}
