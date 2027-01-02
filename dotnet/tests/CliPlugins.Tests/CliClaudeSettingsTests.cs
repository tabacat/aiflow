using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;
using CliClaude;

namespace CliPlugins.Tests;

public sealed class CliClaudeSettingsTests
{
    private static CliClaudePlugin CreatePlugin() => new(
        (_, _, _, _, _) => Task.FromResult((0, $"{CliClaudePlugin.MinVersion} (Claude Code)", string.Empty)),
        name => name == "claude" ? "/usr/bin/claude" : null,
        _ => true);

    [Fact]
    public async Task PrepareSession_ReadsCacheTtlFromExtraWithFallbackToCacheTtl()
    {
        var plugin = CreatePlugin();
        var workDir = Path.Combine(Path.GetTempPath(), "takt-claude-settings-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(workDir);
        try
        {
            var fromExtra = await plugin.PrepareSessionAsync(new CliSessionRequest
            {
                SessionId = "s1",
                WorkFolder = workDir,
                Role = "worker",
                HolderExe = "/usr/bin/takt-holder",
                CacheTtl = "5m",
                Extra = new JsonObject { ["cache_ttl"] = "1h" },
            }, CancellationToken.None);

            Assert.Null(fromExtra.Error);
            var envExtra = fromExtra.AdapterConfig!["claude"]!["settings"]!["env"]!.AsObject();
            Assert.Equal("1h", (string)envExtra["CLAUDE_CODE_PROMPT_CACHE_TTL"]!);
            Assert.Equal("1h", (string)envExtra["TAKT_CACHE_TTL"]!);

            var fromFallback = await plugin.PrepareSessionAsync(new CliSessionRequest
            {
                SessionId = "s2",
                WorkFolder = workDir,
                Role = "worker",
                HolderExe = "/usr/bin/takt-holder",
                CacheTtl = "5m",
            }, CancellationToken.None);

            Assert.Null(fromFallback.Error);
            var envFallback = fromFallback.AdapterConfig!["claude"]!["settings"]!["env"]!.AsObject();
            Assert.Equal("5m", (string)envFallback["CLAUDE_CODE_PROMPT_CACHE_TTL"]!);
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public async Task PrepareReview_ReadsCacheTtlFromExtraWithFallbackToCacheTtl()
    {
        var plugin = CreatePlugin();
        var workDir = Path.Combine(Path.GetTempPath(), "takt-claude-review-settings-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(workDir);
        try
        {
            var fromExtra = await plugin.PrepareReviewAsync(new CliReviewRequest
            {
                SessionId = "r1",
                WorkFolder = workDir,
                HolderExe = "/usr/bin/takt-holder",
                CacheTtl = "5m",
                Extra = new JsonObject { ["cache_ttl"] = "1h" },
            }, CancellationToken.None);

            Assert.Null(fromExtra.Error);
            Assert.Equal("1h", fromExtra.Env!["CLAUDE_CODE_PROMPT_CACHE_TTL"]);

            var fromFallback = await plugin.PrepareReviewAsync(new CliReviewRequest
            {
                SessionId = "r2",
                WorkFolder = workDir,
                HolderExe = "/usr/bin/takt-holder",
                CacheTtl = "5m",
            }, CancellationToken.None);

            Assert.Null(fromFallback.Error);
            Assert.Equal("5m", fromFallback.Env!["CLAUDE_CODE_PROMPT_CACHE_TTL"]);
        }
        finally
        {
            Directory.Delete(workDir, recursive: true);
        }
    }
}
