using System.Text.Json.Nodes;

namespace Aiflow.Plugins.Shared.Acp;

internal sealed record AcpSettings(
    string? Mode = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? ModeFallbacks = null,
    string? Model = null,
    string? Effort = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? EffortAliases = null,
    bool SplitEffortSuffix = false);

internal sealed record AcpToolInfo(string Kind, string Title, JsonNode? Input);

internal interface IAcpHost
{
    Task<JsonNode?> AskAsync(
        JsonObject ask,
        Func<IReadOnlyList<string>, string?, JsonNode?> answer,
        JsonNode? cancelled,
        CancellationToken cancellationToken = default);

    void Plan(JsonArray entries, string? text = null);
}

internal sealed class AcpAdapterOptions
{
    public required string Name { get; init; }

    public required string LoginHint { get; init; }

    public Func<IReadOnlyList<JsonObject>, string?>? AuthMethod { get; init; }

    public Func<string, JsonObject?, string>? FormatPrompt { get; init; }

    public bool Steers { get; init; }

    public bool Resumes { get; init; }

    public string? CompactCommand { get; init; }

    public Func<JsonObject?, AcpSettings>? GetSettings { get; init; }

    public Func<string, string?>? Advice { get; init; }

    public Func<AcpToolInfo, JsonObject?, bool>? AllowPermission { get; init; }

    public IReadOnlyDictionary<string, Func<JsonObject, IAcpHost, CancellationToken, Task<JsonNode?>>>? Extensions { get; init; }

    public Func<JsonObject, AcpUsage?>? ExtractUpdateUsage { get; init; }
}
