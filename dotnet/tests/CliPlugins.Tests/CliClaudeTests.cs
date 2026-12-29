using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;
using CliClaude;

namespace CliPlugins.Tests;

[Collection(PluginEnvCollection.Name)]
public sealed class CliClaudeTests
{
    [Fact]
    public async Task DetectAsync_FlagsOldVersionWithUpdateHint()
    {
        var plugin = new CliClaudePlugin(
            run: (_, args, _, _, _) => Task.FromResult(args[0] == "--version"
                ? (0, "2.1.100 (Claude Code)", "")
                : (0, "{}", "")),
            which: name => name == "claude" ? "/usr/bin/claude" : null,
            isTrusted: _ => true);

        var res = await plugin.DetectAsync(new CliDetectRequest(), CancellationToken.None);
        Assert.True(res.Installed);
        Assert.Equal("2.1.100", res.Version);
        Assert.NotNull(res.Error);
        Assert.Contains(CliClaudePlugin.MinVersion, res.Error, StringComparison.Ordinal);
        Assert.Contains("claude update", res.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckLaunchAsync_EnforcesTrustUnlessFixedLaunch()
    {
        var plugin = new CliClaudePlugin(
            run: (_, _, _, _, _) => Task.FromResult((0, $"{CliClaudePlugin.MinVersion} (Claude Code)", "")),
            which: name => name == "claude" ? "/usr/bin/claude" : null,
            isTrusted: folder => folder.EndsWith("/trusted", StringComparison.Ordinal));

        var untrusted = await plugin.CheckLaunchAsync(new CliLaunchCheckRequest { WorkFolder = "/repo/untrusted", FixedLaunch = false }, CancellationToken.None);
        Assert.False(untrusted.Ok);
        Assert.False(untrusted.Trusted);
        Assert.Equal("untrusted", untrusted.Code);
        Assert.Contains(ClaudeTrustHelper.Refusal, untrusted.Error, StringComparison.OrdinalIgnoreCase);

        var fixedLaunch = await plugin.CheckLaunchAsync(new CliLaunchCheckRequest { WorkFolder = "/repo/untrusted", FixedLaunch = true }, CancellationToken.None);
        Assert.True(fixedLaunch.Ok);

        var trusted = await plugin.CheckLaunchAsync(new CliLaunchCheckRequest { WorkFolder = "/repo/trusted", FixedLaunch = false }, CancellationToken.None);
        Assert.True(trusted.Ok);
        Assert.True(trusted.Trusted);
    }

    [Fact]
    public async Task PrepareSessionAndReview_SetBunBeBunAndAdapterConfig()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aiflow-cliclude-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var plugin = new CliClaudePlugin(
                run: (_, _, _, _, _) => Task.FromResult((0, $"{CliClaudePlugin.MinVersion} (Claude Code)", "")),
                which: name => name == "claude" ? "/usr/bin/claude" : null,
                isTrusted: _ => true,
                pluginFolder: "/plugins/cli-claude");

            var session = await plugin.PrepareSessionAsync(new CliSessionRequest
            {
                SessionId = "s1",
                WorkFolder = dir,
                JobDir = Path.Combine(dir, "job"),
                HolderExe = "/bin/aiflow-holder",
                Window = 300_000,
                CacheTtl = "1h",
                Access = "read",
                McpServers = [new CliMcpServer { Name = "aiflow_run", Command = "aiflow", Args = ["agent-run"], TimeoutSeconds = 120 }],
            }, CancellationToken.None);

            Assert.Null(session.Error);
            Assert.Equal("adapter", session.Harness);
            Assert.Equal(["/bin/aiflow-holder", Path.Combine("/plugins/cli-claude", "adapter", "claude-adapter.mjs")], session.AdapterArgv);
            Assert.Equal("1", session.Env?["BUN_BE_BUN"]);
            Assert.Equal("1", session.Env?["CLAUDE_CODE_DISABLE_AUTO_MEMORY"]);
            var claudeCfg = session.AdapterConfig?["claude"] as JsonObject;
            Assert.NotNull(claudeCfg);
            Assert.Equal(300_000, claudeCfg["autocompact"]?.GetValue<long>());
            Assert.Equal("dontAsk", claudeCfg["permissionMode"]?.GetValue<string>());
            Assert.True(claudeCfg["strictMcpConfig"]?.GetValue<bool>());

            var review = await plugin.PrepareReviewAsync(new CliReviewRequest
            {
                SessionId = "r1",
                WorkFolder = dir,
                JobDir = Path.Combine(dir, "rev"),
                HolderExe = "/bin/aiflow-holder",
                CacheTtl = "5m",
            }, CancellationToken.None);

            Assert.Null(review.Error);
            Assert.Equal("adapter", review.Harness);
            Assert.Equal("1", review.Env?["BUN_BE_BUN"]);
            Assert.Equal("5m", review.Env?["CLAUDE_CODE_PROMPT_CACHE_TTL"]);
            var revDeny = (review.AdapterConfig?["claude"]?["settings"]?["permissions"]?["deny"] as JsonArray ?? [])
                .Select(n => n?.GetValue<string>())
                .ToList();
            Assert.Contains("Bash(git *--output*)", revDeny);
            Assert.Contains("Bash(gh api:*)", revDeny);
            Assert.Contains("Bash(aiflow:*)", revDeny);
            Assert.Contains("Bash(git push:*)", revDeny);
            Assert.Contains("PowerShell", revDeny);

            var readDeny = (claudeCfg["disallowedTools"] as JsonArray ?? []).Select(n => n?.GetValue<string>()).ToList();
            Assert.Contains("BashOutput", readDeny);
            Assert.Contains("Skill", readDeny);
            Assert.Contains("AskUserQuestion", readDeny);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task DesktopHarness_UpdatesMcpConfigIdempotently()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aiflow-cdesk-test-" + Guid.NewGuid().ToString("N")[..8]);
        var claudeDir = Path.Combine(dir, "Claude");
        Directory.CreateDirectory(claudeDir);
        var cfgPath = Path.Combine(claudeDir, "claude_desktop_config.json");
        File.WriteAllText(cfgPath, "{}\n", new UTF8Encoding(false));
        try
        {
            var helper = new ClaudeHarnessHelper(
                runProcess: (_, _, _, _, _) => Task.FromResult((0, "[]", "")),
                which: _ => null,
                appData: () => dir,
                localAppData: () => dir,
                userProfile: () => dir);

            if (OperatingSystem.IsWindows())
            {
                var first = await helper.InstallMcpAsync(new CliMcpInstallRequest
                {
                    Target = "claude-desktop",
                    AiflowArgv = ["/bin/aiflow"],
                }, CancellationToken.None);
                Assert.True(first.Ok);
                Assert.True(first.Changed);

                var second = await helper.InstallMcpAsync(new CliMcpInstallRequest
                {
                    Target = "claude-desktop",
                    AiflowArgv = ["/bin/aiflow"],
                }, CancellationToken.None);
                Assert.True(second.Ok);
                Assert.False(second.Changed);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task LimitsHelper_ReadsAccountUuidsAndHandlesApiAndDipGuard()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aiflow-clim-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, ".claude.json"),
                """{"oauthAccount":{"accountUuid":"acct-uuid-1","organizationUuid":"org-uuid-2"}}""");
            File.WriteAllText(Path.Combine(dir, ".credentials.json"),
                """{"claudeAiOauth":{"accessToken":"tok-1"}}""");

            var callCount = 0;
            var helper = new ClaudeLimitsHelper(
                httpFactory: () => new StubHttpHandler(_ =>
                {
                    callCount++;
                    var util = callCount == 1 ? 42.0 : 40.0; // 2pp dip -> guarded!
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "{\"five_hour\":{\"utilization\":" + util + ",\"resets_at\":\"2026-12-30T10:00:00Z\"}}",
                            Encoding.UTF8,
                            "application/json"),
                    };
                }),
                claudeConfigDir: () => dir);

            var r1 = await helper.ReadAsync(new CliLimitsRequest { Home = dir, PollApi = true }, CancellationToken.None);
            Assert.Equal("ok", r1.State);
            Assert.Equal("acct-uuid-1", r1.AccountId);
            Assert.Equal("org-uuid-2", r1.UserId);
            Assert.Equal(42.0, Assert.Single(r1.Windows).UsedPercent);

            var r2 = await helper.ReadAsync(new CliLimitsRequest { Home = dir, PollApi = true }, CancellationToken.None);
            Assert.Equal(42.0, Assert.Single(r2.Windows).UsedPercent); // dip < 5pp stays at 42

            // Default account file path uses <UserProfile>/.claude.json (not ~/.claude/.claude.json)
            var prevCfg = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", null);
            try
            {
                var defaultFile = ClaudeLimitsHelper.ResolveClaudeAccountFile();
                Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json"), defaultFile);
            }
            finally
            {
                Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", prevCfg);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task ClaudeCodeHarness_StatusUpdateAndMcpInstall()
    {
        var calls = new List<string>();
        var helper = new ClaudeHarnessHelper(
            runProcess: (_, args, _, _, _) =>
            {
                var cmd = string.Join(' ', args);
                calls.Add(cmd);
                if (cmd == "plugin list --json")
                {
                    return Task.FromResult((0, """[{"id":"aiflow@aiflow-local","version":"abcdef1234567890"}]""", ""));
                }

                return Task.FromResult((0, "", ""));
            },
            which: name => name == "claude" ? "/usr/bin/claude" : null);

        var status = await helper.StatusAsync(new CliHarnessRequest { HarnessId = "claude-code" }, CancellationToken.None);
        Assert.True(status.Installed);
        Assert.Equal("abcdef1", status.InstalledVersion);

        var update = await helper.UpdateAsync(new CliHarnessActionRequest { HarnessId = "claude-code" }, CancellationToken.None);
        Assert.True(update.Ok);
        Assert.True(update.Changed);
        Assert.Contains("plugin marketplace update aiflow-local", calls);
        Assert.Contains("plugin update aiflow@aiflow-local", calls);

        var mcp = await helper.InstallMcpAsync(new CliMcpInstallRequest { Target = "claude-code", AiflowArgv = ["/bin/aiflow"] }, CancellationToken.None);
        Assert.True(mcp.Ok);
        Assert.False(mcp.Changed); // already declared by aiflow plugin
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
