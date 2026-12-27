using System.Text.Json;

namespace Aiflow.Plugin.Agents.Tools;

/// <summary>
/// The tools that the plugin gives to agents (the right <c>agents.tools</c>). They are declared in <c>tools</c> of
/// <c>plugin.json</c>; a tool without a script is a method, and it is registered here.
/// </summary>
public interface IAgentTools
{
    /// <summary>
    /// Sets the method of a tool. Call it in <c>StartAsync</c>, one time for each declared tool without a script on this
    /// system; a tool that is left without a method is a failed start. Calls come at the same time from several threads, at
    /// most 8 of one plugin. An exception is an error for the agent, and the log of the plugin gets it whole.
    /// <para>Throws <c>PluginException</c> when there is no such tool, it is a script, it has a method already, or the plugin
    /// has started already.</para>
    /// </summary>
    /// <param name="name">The name in <c>plugin.json</c>.</param>
    /// <param name="handler">The token is cancelled when the time limit of the tool is over or the plugin has to stop.</param>
    void OnCall(string name, Func<ToolCall, CancellationToken, Task<ToolResult>> handler);
}

/// <summary>A call of a tool.</summary>
public sealed record ToolCall
{
    /// <summary>The name of the tool.</summary>
    public string Tool { get; init; } = string.Empty;

    /// <summary>
    /// The arguments: the text of a JSON object, up to 256 KB. aiflow does not compare it with <c>input</c> of
    /// <c>plugin.json</c>: check it.
    /// </summary>
    public string Input { get; init; } = "{}";

    /// <summary>Who calls and for what.</summary>
    public ToolContext Context { get; init; } = new();

    /// <summary>The arguments as <typeparamref name="T"/>; the names of properties are camelCase.</summary>
    /// <exception cref="JsonException">The arguments are not such a JSON.</exception>
    public T? Json<T>() => JsonSerializer.Deserialize<T>(Input, JsonSerializerOptions.Web);
}

/// <summary>Who calls a tool and for what. Each value can be missing.</summary>
public sealed record ToolContext
{
    /// <summary>The id of the project.</summary>
    public string? Project { get; init; }

    /// <summary>The folder of the project.</summary>
    public string? ProjectFolder { get; init; }

    /// <summary>The id of the task in the project.</summary>
    public string? Task { get; init; }

    /// <summary>The folder where the agent works.</summary>
    public string? WorkFolder { get; init; }

    /// <summary>The id of the plugin whose agent calls.</summary>
    public string? Plugin { get; init; }

    /// <summary>The name of the agent.</summary>
    public string? Agent { get; init; }
}

/// <summary>The answer of a tool.</summary>
public sealed record ToolResult
{
    /// <summary>What the agent reads. After 100,000 characters it is cut.</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>The call failed, and the text says why.</summary>
    public bool IsError { get; init; }

    /// <summary>An answer.</summary>
    public static ToolResult Ok(string text) => new() { Text = text };

    /// <summary>An error with its reason: the agent can correct its call.</summary>
    public static ToolResult Fail(string reason) => new() { Text = reason, IsError = true };
}
