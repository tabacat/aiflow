namespace Aiflow.Core;

/// <summary>
/// Shared constants for the built-in LSP MCP server (<c>aiflow lsp-mcp</c>).
/// </summary>
public static class LspMcp
{
    /// <summary>Hidden CLI verb that serves the LSP MCP server over stdio.</summary>
    public const string Command = "lsp-mcp";

    /// <summary>MCP server key for managed session LSP servers.</summary>
    public const string ManagedServer = "aiflow-lsp";

    /// <summary>MCP server key in plugin <c>mcp_config.json</c> for manual sessions.</summary>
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
}
