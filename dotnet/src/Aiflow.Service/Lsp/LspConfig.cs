using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Tools.Sessions;

namespace Aiflow.Service.Lsp;

/// <summary>A language server definition: file extensions, candidate commands, and workspace root markers.</summary>
public sealed record LspServerSpec(
    string Id,
    IReadOnlyList<string> Extensions,
    IReadOnlyList<LspCommandCandidate> Candidates,
    IReadOnlyList<string> RootMarkers,
    bool HighestRoot = false,
    bool Disabled = false);

/// <summary>One candidate command to launch a language server, with optional Windows npm shim metadata.</summary>
public sealed record LspCommandCandidate(
    IReadOnlyList<string> Command,
    string? NpmPackage = null,
    string? NpmScript = null);

/// <summary>
/// Built-in multi-language LSP configuration with optional JSON overrides from
/// <c>&lt;home&gt;/lsp.json</c> and <c>&lt;cwd&gt;/.takt/lsp.json</c> (fallback <c>.aiflow/lsp.json</c>).
/// </summary>
public sealed class LspConfig
{
    private readonly Dictionary<string, LspServerSpec> _servers;
    private readonly Func<string, string?> _which;

    public LspConfig(IReadOnlyDictionary<string, LspServerSpec> servers, Func<string, string?>? which = null)
    {
        _servers = new Dictionary<string, LspServerSpec>(servers, StringComparer.OrdinalIgnoreCase);
        _which = which ?? DefaultWhich;
    }

    /// <summary>All configured server specs (including disabled ones).</summary>
    public IReadOnlyDictionary<string, LspServerSpec> Servers => _servers;

    /// <summary>Loads built-in defaults merged with optional <c>&lt;home&gt;/lsp.json</c> and <c>&lt;cwd&gt;/.aiflow/lsp.json</c>.</summary>
    public static LspConfig Load(string cwd, string? home = null, Func<string, string?>? which = null)
    {
        var map = BuiltIn();
        var userHome = home ?? AiflowPaths.Home();
        ApplyFile(map, Path.Combine(userHome, "lsp.json"));
        ApplyFile(map, Path.Combine(cwd, ".aiflow", "lsp.json"));
        ApplyFile(map, Path.Combine(cwd, ".takt", "lsp.json"));
        return new LspConfig(map, which);
    }

    /// <summary>Built-in language server definitions.</summary>
    public static Dictionary<string, LspServerSpec> BuiltIn() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["typescript"] = new LspServerSpec(
            "typescript",
            [".ts", ".tsx", ".mts", ".cts", ".js", ".jsx", ".mjs", ".cjs"],
            [
                new(["typescript-language-server", "--stdio"], "typescript-language-server", "lib/cli.mjs"),
                new(["vtsls", "--stdio"], "@vtsls/language-server", "bin/vtsls.js"),
            ],
            ["tsconfig.json", "jsconfig.json", "package.json"]),
        ["csharp"] = new LspServerSpec(
            "csharp",
            [".cs"],
            [
                new(["csharp-ls"]),
                new(["OmniSharp", "-lsp"]),
            ],
            [".slnx", ".sln", ".csproj"],
            HighestRoot: true),
        ["python"] = new LspServerSpec(
            "python",
            [".py", ".pyi"],
            [
                new(["pyright-langserver", "--stdio"], "pyright", "langserver.index.js"),
                new(["basedpyright-langserver", "--stdio"]),
                new(["pylsp"]),
            ],
            ["pyproject.toml", "pyrightconfig.json", "setup.py", "requirements.txt"]),
        ["go"] = new LspServerSpec(
            "go",
            [".go"],
            [new(["gopls"])],
            ["go.work", "go.mod"]),
        ["rust"] = new LspServerSpec(
            "rust",
            [".rs"],
            [new(["rust-analyzer"])],
            ["Cargo.toml"],
            HighestRoot: true),
    };

    /// <summary>Finds the enabled server spec matching the file's extension, or null.</summary>
    public LspServerSpec? ForFile(string filePath)
    {
        var ext = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(ext))
        {
            return null;
        }

        foreach (var spec in _servers.Values)
        {
            if (!spec.Disabled && spec.Extensions.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase)))
            {
                return spec;
            }
        }

        return null;
    }

    /// <summary>Resolves the first installed candidate command for <paramref name="spec"/>, or null if none is found.</summary>
    public IReadOnlyList<string>? ResolveCommand(LspServerSpec spec)
    {
        foreach (var candidate in spec.Candidates)
        {
            if (candidate.Command.Count == 0)
            {
                continue;
            }

            var exe = candidate.Command[0];
            string? resolved = null;
            if (Path.IsPathRooted(exe))
            {
                if (File.Exists(exe))
                {
                    resolved = exe;
                }
            }
            else
            {
                resolved = _which(exe);
            }

            if (resolved is null)
            {
                continue;
            }

            var tail = candidate.Command.Skip(1).ToArray();
            if (candidate.NpmPackage is not null && candidate.NpmScript is not null)
            {
                var expanded = HostedCli.NpmScript(resolved, exe, candidate.NpmPackage, candidate.NpmScript, _which);
                return [.. expanded, .. tail];
            }

            return [resolved, .. tail];
        }

        return null;
    }

    /// <summary>
    /// Walks up from <paramref name="filePath"/> to <paramref name="cwd"/> (never above <paramref name="cwd"/> when
    /// inside it) to locate the monorepo subproject root for <paramref name="spec"/>. When <paramref name="filePath"/>
    /// lies outside <paramref name="cwd"/> (e.g. plugin-only mode where the CLI launches the MCP server from the plugin
    /// directory, or an <c>--add-dir</c> path), walks up from the file's directory up to the enclosing git root.
    /// </summary>
    public static string ResolveRoot(string filePath, string cwd, LspServerSpec spec)
    {
        var rootBound = TrimSep(Path.GetFullPath(cwd));
        var start = TrimSep(Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? rootBound);
        var insideCwd = IsWithin(start, rootBound);

        var dirs = new List<string>();
        var current = start;
        for (var depth = 0; depth < 32; depth++)
        {
            dirs.Add(current);
            if (insideCwd ? PathsEqual(current, rootBound) : HasGitBoundary(current))
            {
                break;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || (insideCwd && !IsWithin(parent, rootBound)))
            {
                break;
            }

            current = TrimSep(parent);
        }

        var fallback = insideCwd ? rootBound : start;

        // For C#, prefer the highest .slnx/.sln over any nested .csproj.
        if (spec.Id.Equals("csharp", StringComparison.OrdinalIgnoreCase))
        {
            var slnMatch = dirs.LastOrDefault(d => HasMarker(d, ".slnx") || HasMarker(d, ".sln"));
            if (slnMatch is not null)
            {
                return slnMatch;
            }

            var csprojMatch = dirs.FirstOrDefault(d => HasMarker(d, ".csproj"));
            return csprojMatch ?? fallback;
        }

        if (spec.HighestRoot)
        {
            var highest = dirs.LastOrDefault(d => spec.RootMarkers.Any(m => HasMarker(d, m)));
            return highest ?? fallback;
        }

        var nearest = dirs.FirstOrDefault(d => spec.RootMarkers.Any(m => HasMarker(d, m)));
        return nearest ?? fallback;
    }

    private static bool HasGitBoundary(string dir)
    {
        var git = Path.Combine(dir, ".git");
        return Directory.Exists(git) || File.Exists(git);
    }

    /// <summary>Returns the LSP <c>languageId</c> for a file path.</summary>
    public static string LanguageId(string filePath) => Path.GetExtension(filePath).ToLowerInvariant() switch
    {
        ".ts" or ".mts" or ".cts" => "typescript",
        ".tsx" => "typescriptreact",
        ".js" or ".mjs" or ".cjs" => "javascript",
        ".jsx" => "javascriptreact",
        ".cs" => "csharp",
        ".py" or ".pyi" => "python",
        ".go" => "go",
        ".rs" => "rust",
        var ext when ext.StartsWith('.') && ext.Length > 1 => ext[1..],
        _ => "plaintext",
    };

    /// <summary>Locates an executable on PATH (checking PATHEXT and npm shims on Windows).</summary>
    public static string? DefaultWhich(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
        {
            return null;
        }

        var exts = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Append(".PS1")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [string.Empty];

        var hasExt = !string.IsNullOrEmpty(Path.GetExtension(name));
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                if (hasExt)
                {
                    var full = Path.Combine(dir, name);
                    if (File.Exists(full))
                    {
                        return full;
                    }

                    continue;
                }

                foreach (var ext in exts)
                {
                    var full = Path.Combine(dir, name + ext);
                    if (File.Exists(full))
                    {
                        return full;
                    }
                }
            }
            catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
            {
            }
        }

        return null;
    }

    private static bool HasMarker(string dir, string marker)
    {
        try
        {
            if (marker.StartsWith('.'))
            {
                return Directory.EnumerateFiles(dir, "*" + marker, SearchOption.TopDirectoryOnly).Any();
            }

            return File.Exists(Path.Combine(dir, marker));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void ApplyFile(Dictionary<string, LspServerSpec> map, string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        JsonObject? root;
        try
        {
            root = AiflowJson.Read(path) as JsonObject;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return;
        }

        if (root?["servers"] is not JsonObject servers)
        {
            return;
        }

        foreach (var (id, node) in servers)
        {
            if (node is not JsonObject obj)
            {
                continue;
            }

            map.TryGetValue(id, out var existing);
            var extensions = ReadStringList(obj["extensions"]) ?? existing?.Extensions ?? [];
            var markers = ReadStringList(obj["rootMarkers"]) ?? existing?.RootMarkers ?? [];
            var disabled = obj["disabled"] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : (existing?.Disabled ?? false);
            var command = ReadStringList(obj["command"]);
            var candidates = command is { Count: > 0 }
                ? [new LspCommandCandidate(command)]
                : existing?.Candidates ?? [];

            if (extensions.Count == 0 && !disabled)
            {
                continue;
            }

            map[id] = new LspServerSpec(id, extensions, candidates, markers, existing?.HighestRoot ?? false, disabled);
        }
    }

    private static IReadOnlyList<string>? ReadStringList(JsonNode? node)
    {
        if (node is not JsonArray arr)
        {
            return null;
        }

        var list = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            if (JsonRead.AsString(item) is { Length: > 0 } s)
            {
                list.Add(s);
            }
        }

        return list;
    }

    private static string TrimSep(string path) =>
        path.Length > 1 ? path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : path;

    private static bool PathsEqual(string a, string b) =>
        string.Equals(TrimSep(a), TrimSep(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool IsWithin(string path, string root)
    {
        var p = TrimSep(Path.GetFullPath(path));
        var r = TrimSep(Path.GetFullPath(root));
        if (PathsEqual(p, r))
        {
            return true;
        }

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return p.StartsWith(r + Path.DirectorySeparatorChar, cmp);
    }
}
