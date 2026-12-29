using System.Text.Json.Nodes;

namespace Aiflow.Core;

/// <summary>
/// Shared constants for the built-in LSP MCP server (<c>aiflow lsp-mcp</c>) and Antigravity CLI custom subagents.
/// </summary>
public static class LspMcp
{
    /// <summary>Hidden CLI verb that serves the LSP MCP server over stdio.</summary>
    public const string Command = "lsp-mcp";

    /// <summary>Managed Antigravity workspace plugin directory name under <c>.agents/plugins/</c>.</summary>
    public const string WorkspacePlugin = "aiflow-session";

    /// <summary>MCP server key written to <c>.agents/plugins/aiflow-session/mcp_config.json</c> for managed Antigravity sessions.</summary>
    public const string ManagedServer = "aiflow-lsp";

    /// <summary>MCP server key in the Antigravity plugin <c>mcp_config.json</c> for manual sessions.</summary>
    public const string PluginServer = "lsp";

    /// <summary>Tool name: go to definition.</summary>
    public const string Definition = "lsp_definition";

    /// <summary>Tool name: find references.</summary>
    public const string References = "lsp_references";

    /// <summary>Tool name: document or workspace symbols.</summary>
    public const string Symbols = "lsp_symbols";

    /// <summary>Tool name: type/signature hover info.</summary>
    public const string Hover = "lsp_hover";

    /// <summary>Tool name: file diagnostics.</summary>
    public const string Diagnostics = "lsp_diagnostics";

    /// <summary>All read-only LSP MCP tool names in registration order.</summary>
    public static readonly IReadOnlyList<string> Tools =
    [
        Definition,
        References,
        Symbols,
        Hover,
        Diagnostics,
    ];

    /// <summary>Custom Antigravity subagent names bundled in <c>plugins/aiflow/cli/antigravity/agents/</c>.</summary>
    public static readonly IReadOnlyList<string> Agents = ["explorer", "researcher"];

    /// <summary>The <c>tools</c> map that marks every LSP MCP tool eager in Antigravity <c>mcp_config.json</c>.</summary>
    public static JsonObject EagerTools()
    {
        var tools = new JsonObject();
        foreach (var tool in Tools)
        {
            tools[tool] = new JsonObject { ["eager"] = true };
        }

        return tools;
    }
}
