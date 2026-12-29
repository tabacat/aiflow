using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;

namespace CliClaude;

internal sealed class ClaudeHarnessHelper(
    Func<string, IReadOnlyList<string>, string?, int, CancellationToken, Task<(int Code, string Stdout, string Stderr)>> runProcess,
    Func<string, string?> which,
    Func<string?>? appData = null,
    Func<string?>? localAppData = null,
    Func<string?>? userProfile = null)
{
    private static readonly JsonSerializerOptions IndentedJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public async Task<CliHarnessStatus> StatusAsync(CliHarnessRequest request, CancellationToken ct)
    {
        if (request.HarnessId == "claude-desktop")
        {
            var found = DesktopCandidates().FirstOrDefault(File.Exists);
            return new CliHarnessStatus
            {
                HarnessId = "claude-desktop",
                Installed = found is not null,
                UpToDate = found is not null,
                Path = found,
            };
        }

        var exe = which("claude");
        if (exe is null)
        {
            return new CliHarnessStatus { HarnessId = request.HarnessId, Installed = false };
        }

        var (code, stdout, _) = await runProcess(exe, ["plugin", "list", "--json"], null, 10_000, ct).ConfigureAwait(false);
        if (code != 0)
        {
            return new CliHarnessStatus { HarnessId = request.HarnessId, Installed = false, Error = "claude plugin list failed" };
        }

        try
        {
            if (JsonNode.Parse(stdout) is not JsonArray arr)
            {
                return new CliHarnessStatus { HarnessId = request.HarnessId, Installed = false, Error = "invalid plugin list JSON" };
            }

            foreach (var item in arr.OfType<JsonObject>())
            {
                var id = item["id"]?.GetValue<string>();
                if (id is not null && id.StartsWith("aiflow@", StringComparison.Ordinal))
                {
                    var version = ShortVersion(item["version"]?.GetValue<string>());
                    return new CliHarnessStatus
                    {
                        HarnessId = request.HarnessId,
                        Installed = true,
                        UpToDate = true,
                        InstalledVersion = version,
                        Path = exe,
                    };
                }
            }

            return new CliHarnessStatus { HarnessId = request.HarnessId, Installed = false, Path = exe };
        }
        catch (JsonException)
        {
            return new CliHarnessStatus { HarnessId = request.HarnessId, Installed = false, Error = "invalid plugin list JSON" };
        }
    }

    public async Task<CliHarnessActionResult> UpdateAsync(CliHarnessActionRequest request, CancellationToken ct)
    {
        if (request.HarnessId == "claude-desktop")
        {
            return new CliHarnessActionResult
            {
                Ok = false,
                Changed = false,
                Error = "Claude Desktop only supports MCP installation: run `aiflow mcp install --harness claude-desktop`",
            };
        }

        var exe = which("claude");
        if (exe is null)
        {
            return new CliHarnessActionResult { Ok = false, Changed = false, Error = "claude is not installed" };
        }

        var marketplaces = await MarketplacesAsync(exe, ct).ConfigureAwait(false);
        if (marketplaces.Count == 0)
        {
            return new CliHarnessActionResult
            {
                Ok = false,
                Changed = false,
                Error = "aiflow plugin is not installed in Claude Code",
                Manual =
                [
                    "claude plugin marketplace add <path or repository of the marketplace>",
                    "claude plugin install aiflow@<marketplace>",
                ],
            };
        }

        var manual = new List<string>();
        var ok = true;
        var changed = false;
        foreach (var mp in marketplaces)
        {
            var (uCode, _, uErr) = await runProcess(exe, ["plugin", "marketplace", "update", mp], null, 300_000, ct).ConfigureAwait(false);
            if (uCode != 0)
            {
                ok = false;
                manual.Add($"claude plugin marketplace update {mp}");
                manual.Add($"claude plugin update aiflow@{mp}");
                continue;
            }

            var (pCode, _, _) = await runProcess(exe, ["plugin", "update", $"aiflow@{mp}"], null, 300_000, ct).ConfigureAwait(false);
            if (pCode != 0)
            {
                ok = false;
                manual.Add($"claude plugin update aiflow@{mp}");
            }
            else
            {
                changed = true;
            }
        }

        return new CliHarnessActionResult
        {
            Ok = ok,
            Changed = changed,
            Message = ok ? "Updated aiflow plugin in Claude Code (open sessions keep old hooks until restarted)" : null,
            Error = ok ? null : "failed to update aiflow plugin in Claude Code",
            Manual = manual.Count > 0 ? manual : null,
        };
    }

    public async Task<CliHarnessActionResult> InstallMcpAsync(CliMcpInstallRequest request, CancellationToken ct)
    {
        var argv = request.AiflowArgv is { Count: > 0 }
            ? [.. request.AiflowArgv, "mcp"]
            : new List<string> { request.AiflowExe ?? "aiflow", "mcp" };
        var command = argv[0];
        var args = argv.Skip(1).ToList();

        if (request.Target == "claude-desktop")
        {
            return InstallDesktopMcp(command, args);
        }

        var exe = which("claude");
        if (exe is null)
        {
            return new CliHarnessActionResult { Ok = false, Changed = false, Error = "claude is not installed" };
        }

        var marketplaces = await MarketplacesAsync(exe, ct).ConfigureAwait(false);
        if (marketplaces.Count > 0)
        {
            return new CliHarnessActionResult
            {
                Ok = true,
                Changed = false,
                Message = "aiflow MCP server is already declared by the aiflow plugin: nothing changed",
            };
        }

        var (getCode, _, _) = await runProcess(exe, ["mcp", "get", "aiflow"], null, 15_000, ct).ConfigureAwait(false);
        if (getCode == 0)
        {
            return new CliHarnessActionResult
            {
                Ok = true,
                Changed = false,
                Message = "aiflow MCP server is already in Claude Code",
            };
        }

        var addArgs = new List<string> { "mcp", "add", "--transport", "stdio", "--scope", "user", "aiflow", "--", command };
        addArgs.AddRange(args);
        var (addCode, _, addErr) = await runProcess(exe, addArgs, null, 30_000, ct).ConfigureAwait(false);
        return new CliHarnessActionResult
        {
            Ok = addCode == 0,
            Changed = addCode == 0,
            Message = addCode == 0 ? "Added aiflow MCP server to Claude Code" : null,
            Error = addCode == 0 ? null : string.IsNullOrWhiteSpace(addErr) ? "claude mcp add failed" : addErr.Trim(),
        };
    }

    private CliHarnessActionResult InstallDesktopMcp(string command, IReadOnlyList<string> args)
    {
        var candidates = DesktopCandidates().Where(File.Exists).ToList();
        if (candidates.Count == 0)
        {
            var searched = string.Join(", ", DesktopSearched());
            return new CliHarnessActionResult
            {
                Ok = false,
                Changed = false,
                Error = $"Claude Desktop config not found (searched: {searched}). Open Claude Desktop → Settings → Developer → Edit Config.",
            };
        }

        var entry = new JsonObject
        {
            ["command"] = command,
            ["args"] = new JsonArray([.. args.Select(a => (JsonNode?)a)]),
        };

        var anyChanged = false;
        foreach (var file in candidates)
        {
            try
            {
                var raw = File.ReadAllText(file, Encoding.UTF8);
                var hadTrailingNl = raw.EndsWith('\n');
                var root = string.IsNullOrWhiteSpace(raw) ? new JsonObject() : JsonNode.Parse(raw) as JsonObject;
                if (root is null)
                {
                    return new CliHarnessActionResult { Ok = false, Changed = anyChanged, Error = $"Invalid JSON in {file}" };
                }

                if (root["mcpServers"] is not JsonObject servers)
                {
                    servers = [];
                    root["mcpServers"] = servers;
                }

                if (!JsonNode.DeepEquals(servers["aiflow"], entry))
                {
                    servers["aiflow"] = entry.DeepClone();
                    var text = root.ToJsonString(IndentedJson).Replace("\r\n", "\n", StringComparison.Ordinal);
                    if (hadTrailingNl && !text.EndsWith('\n'))
                    {
                        text += "\n";
                    }

                    File.WriteAllText(file, text, new UTF8Encoding(false));
                    anyChanged = true;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                return new CliHarnessActionResult { Ok = false, Changed = anyChanged, Error = $"Failed to update {file}: {e.Message}" };
            }
        }

        return new CliHarnessActionResult
        {
            Ok = true,
            Changed = anyChanged,
            Path = candidates[0],
            Message = anyChanged ? $"Updated aiflow MCP server in {candidates[0]}" : $"aiflow MCP server is already configured in {candidates[0]}",
        };
    }

    private async Task<List<string>> MarketplacesAsync(string exe, CancellationToken ct)
    {
        var (code, stdout, _) = await runProcess(exe, ["plugin", "list", "--json"], null, 15_000, ct).ConfigureAwait(false);
        if (code != 0)
        {
            return [];
        }

        try
        {
            if (JsonNode.Parse(stdout) is not JsonArray arr)
            {
                return [];
            }

            var list = new List<string>();
            foreach (var item in arr.OfType<JsonObject>())
            {
                var id = item["id"]?.GetValue<string>();
                if (id is not null && id.StartsWith("aiflow@", StringComparison.Ordinal))
                {
                    var mp = id["aiflow@".Length..];
                    if (mp.Length > 0 && !list.Contains(mp, StringComparer.Ordinal))
                    {
                        list.Add(mp);
                    }
                }
            }

            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public IReadOnlyList<string> DesktopCandidates()
    {
        var list = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            var roaming = appData?.Invoke() ?? Environment.GetEnvironmentVariable("APPDATA");
            if (!string.IsNullOrWhiteSpace(roaming))
            {
                list.Add(Path.Combine(roaming, "Claude", "claude_desktop_config.json"));
            }

            var local = localAppData?.Invoke() ?? Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (!string.IsNullOrWhiteSpace(local))
            {
                var pkgs = Path.Combine(local, "Packages");
                if (Directory.Exists(pkgs))
                {
                    foreach (var dir in Directory.GetDirectories(pkgs).Order(StringComparer.OrdinalIgnoreCase))
                    {
                        var name = Path.GetFileName(dir);
                        if (name.StartsWith("Claude", StringComparison.OrdinalIgnoreCase)
                            || name.StartsWith("AnthropicPBC.Claude", StringComparison.OrdinalIgnoreCase)
                            || name.StartsWith("Anthropic.Claude", StringComparison.OrdinalIgnoreCase))
                        {
                            list.Add(Path.Combine(dir, "LocalCache", "Roaming", "Claude", "claude_desktop_config.json"));
                        }
                    }
                }
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            var home = userProfile?.Invoke() ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
            {
                list.Add(Path.Combine(home, "Library", "Application Support", "Claude", "claude_desktop_config.json"));
            }
        }
        else
        {
            var home = userProfile?.Invoke() ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
            {
                list.Add(Path.Combine(home, ".config", "Claude", "claude_desktop_config.json"));
            }
        }

        return list;
    }

    private IReadOnlyList<string> DesktopSearched()
    {
        var candidates = DesktopCandidates();
        return candidates.Count > 0 ? candidates : ["claude_desktop_config.json"];
    }

    private static string? ShortVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var trimmed = version.Trim();
        return trimmed.Length >= 12 && trimmed.All(Uri.IsHexDigit) ? trimmed[..7] : trimmed;
    }
}
