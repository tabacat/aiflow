using System.Text.Json.Nodes;
using Aiflow.Plugin;
using Aiflow.Plugin.Cli;
using CliAntigravity;

namespace CliPlugins.Tests;

public sealed class CliAntigravityHarnessTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aiflow-cliagy-h-{Guid.NewGuid():N}");

    public CliAntigravityHarnessTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (Exception)
        {
        }
    }

    [Fact]
    public async Task DefaultPluginDir_ResolvesAssemblyDirectoryAndAdapterArgv()
    {
        var plugin = new CliAntigravityPlugin(
            (argv, _, _, _) =>
            {
                if (argv.Contains("--version"))
                {
                    return Task.FromResult(new AgyCommandResult(0, "1.6.0", string.Empty));
                }

                if (argv.Contains("--help"))
                {
                    return Task.FromResult(new AgyCommandResult(0, "acp mode", string.Empty));
                }

                return Task.FromResult(new AgyCommandResult(0, "[]", string.Empty));
            },
            name => name == "agy" ? "/bin/agy" : null,
            (_, _) => false,
            pluginDirOverride: null);

        var expectedDir = Path.GetDirectoryName(typeof(CliAntigravityPlugin).Assembly.Location)!;
        var expectedVersion = JsonNode.Parse(File.ReadAllText(Path.Combine(expectedDir, "plugin.json")))!["version"]!.GetValue<string>();

        var status = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "antigravity" }, CancellationToken.None);
        Assert.Equal(expectedVersion, status.AvailableVersion);
        Assert.True(Directory.Exists(Path.Combine(expectedDir, "harness")));

        var jobDir = Path.Combine(_tempDir, "job-dir");
        Directory.CreateDirectory(jobDir);
        var session = await plugin.PrepareSessionAsync(new CliSessionRequest
        {
            SessionId = "s-dir",
            WorkFolder = _tempDir,
            JobDir = jobDir,
            AiflowArgv = ["/opt/aiflow"],
        }, CancellationToken.None);

        Assert.NotNull(session.AdapterArgv);
        var folderIdx = session.AdapterArgv!.ToList().IndexOf("--folder");
        Assert.True(folderIdx >= 0);
        Assert.Equal(expectedDir, session.AdapterArgv![folderIdx + 1]);
    }

    [Fact]
    public async Task HarnessStatusAndInstall_StagesSharedAssetsMcpConfigAndHandlesErrors()
    {
        var sharedDir = Path.Combine(_tempDir, "shared");
        Directory.CreateDirectory(Path.Combine(sharedDir, "skills", "takt"));
        File.WriteAllText(Path.Combine(sharedDir, "TAKT.md"), "# Shared takt rules\n");
        File.WriteAllText(Path.Combine(sharedDir, "skills", "takt", "SKILL.md"), "# Skill\n");

        var dataDir = Path.Combine(_tempDir, "data");
        Directory.CreateDirectory(dataDir);

        string? installedPath = null;
        IReadOnlyList<string>? installArgv = null;
        var plugin = new CliAntigravityPlugin(
            (argv, _, _, _) =>
            {
                if (argv.SequenceEqual(["/bin/agy", "plugin", "list", "--json"]))
                {
                    if (installedPath is null)
                    {
                        return Task.FromResult(new AgyCommandResult(0, "[]", string.Empty));
                    }

                    // Omit version in list JSON to also exercise ReadStamp fallback
                    var listJson = new JsonArray(new JsonObject
                    {
                        ["name"] = "takt",
                        ["path"] = installedPath,
                    }).ToJsonString();
                    return Task.FromResult(new AgyCommandResult(0, listJson, string.Empty));
                }

                if (argv.Count == 4 && argv[1] == "plugin" && argv[2] == "install")
                {
                    installArgv = argv;
                    installedPath = argv[3];
                    return Task.FromResult(new AgyCommandResult(0, "installed", string.Empty));
                }

                return Task.FromResult(new AgyCommandResult(1, string.Empty, "unexpected"));
            },
            name => name == "agy" ? "/bin/agy" : null,
            (_, _) => false,
            pluginDirOverride: null);

        await plugin.StartAsync(new StubPluginContext(dataDir, "en"), CancellationToken.None);

        var expectedDir = Path.GetDirectoryName(typeof(CliAntigravityPlugin).Assembly.Location)!;
        var expectedVersion = JsonNode.Parse(File.ReadAllText(Path.Combine(expectedDir, "plugin.json")))!["version"]!.GetValue<string>();

        var before = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "antigravity" }, CancellationToken.None);
        Assert.False(before.Installed);
        Assert.Equal(expectedVersion, before.AvailableVersion);

        var install = await plugin.HarnessInstallAsync(new CliHarnessActionRequest
        {
            HarnessId = "antigravity",
            SharedAssetsDir = sharedDir,
            AiflowArgv = ["/opt/aiflow", "--flag"],
        }, CancellationToken.None);

        Assert.True(install.Ok, install.Error);
        Assert.NotNull(installArgv);
        var stagedDir = installArgv![3];
        Assert.True(File.Exists(Path.Combine(stagedDir, "rules", "AGENTS.md")));
        Assert.True(File.Exists(Path.Combine(stagedDir, "skills", "takt", "SKILL.md")));

        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(stagedDir, "plugin.json")))!.AsObject();
        Assert.Equal(expectedVersion, manifest["version"]!.GetValue<string>());

        var mcp = JsonNode.Parse(File.ReadAllText(Path.Combine(stagedDir, "mcp_config.json")))!.AsObject();
        var servers = mcp["mcpServers"]!.AsObject();
        Assert.Equal("/opt/aiflow", servers["takt"]!["command"]!.GetValue<string>());
        Assert.Contains("--flag", servers["takt"]!["args"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("/opt/aiflow", servers["lsp"]!["command"]!.GetValue<string>());

        var after = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "antigravity" }, CancellationToken.None);
        Assert.True(after.Installed);
        Assert.True(after.UpToDate);
        Assert.Equal(expectedVersion, after.InstalledVersion);
        Assert.Equal(stagedDir, after.Path);

        // Missing agy error path
        var missingAgy = new CliAntigravityPlugin(
            (_, _, _, _) => Task.FromResult(new AgyCommandResult(0, string.Empty, string.Empty)),
            _ => null,
            (_, _) => false,
            pluginDirOverride: null);
        await missingAgy.StartAsync(new StubPluginContext(dataDir, "en"), CancellationToken.None);
        var missingRes = await missingAgy.HarnessInstallAsync(new CliHarnessActionRequest { HarnessId = "antigravity" }, CancellationToken.None);
        Assert.False(missingRes.Ok);
        Assert.Contains("not found", missingRes.Error, StringComparison.OrdinalIgnoreCase);

        // Install command failure path
        var failingAgy = new CliAntigravityPlugin(
            (_, _, _, _) => Task.FromResult(new AgyCommandResult(2, string.Empty, "disk full")),
            name => name == "agy" ? "/bin/agy" : null,
            (_, _) => false,
            pluginDirOverride: null);
        await failingAgy.StartAsync(new StubPluginContext(dataDir, "en"), CancellationToken.None);
        var failRes = await failingAgy.HarnessInstallAsync(new CliHarnessActionRequest { HarnessId = "antigravity" }, CancellationToken.None);
        Assert.False(failRes.Ok);
        Assert.Contains("disk full", failRes.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HarnessUpdate_FallsBackToInPlaceSyncWhenInstallLockedByAnotherProcess()
    {
        var userProfile = Path.Combine(_tempDir, "profile");
        var installedDir = Path.Combine(userProfile, ".gemini", "config", "plugins", "takt");
        Directory.CreateDirectory(Path.Combine(installedDir, "skills", "obsolete"));
        File.WriteAllText(Path.Combine(installedDir, "plugin.json"), """{"name":"takt","version":"1.0.1"}""");
        File.WriteAllText(Path.Combine(installedDir, "takt-version"), "1.0.1\n");
        File.WriteAllText(Path.Combine(installedDir, "skills", "obsolete", "SKILL.md"), "# old\n");

        var sharedDir = Path.Combine(_tempDir, "shared-lock");
        Directory.CreateDirectory(Path.Combine(sharedDir, "skills", "takt"));
        File.WriteAllText(Path.Combine(sharedDir, "TAKT.md"), "# Updated rules\n");
        File.WriteAllText(Path.Combine(sharedDir, "skills", "takt", "SKILL.md"), "# New skill\n");

        var dataDir = Path.Combine(_tempDir, "data-lock");
        Directory.CreateDirectory(dataDir);

        const string lockError = "Error: plugin is in use by another process: another Antigravity process is running it; failed to copy plugin: moving the installed plugin aside: The process cannot access the file because it is being used by another process.";

        var plugin = new CliAntigravityPlugin(
            (argv, _, _, _) =>
            {
                if (argv.SequenceEqual(["/bin/agy", "plugin", "list", "--json"]))
                {
                    var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(installedDir, "plugin.json")))!.AsObject();
                    var listJson = new JsonArray(new JsonObject
                    {
                        ["name"] = "takt",
                        ["version"] = manifest["version"]!.GetValue<string>(),
                        ["path"] = installedDir,
                    }).ToJsonString();
                    return Task.FromResult(new AgyCommandResult(0, listJson, string.Empty));
                }

                if (argv.Count == 4 && argv[1] == "plugin" && argv[2] == "install")
                {
                    return Task.FromResult(new AgyCommandResult(1, string.Empty, lockError));
                }

                return Task.FromResult(new AgyCommandResult(1, string.Empty, "unexpected"));
            },
            name => name == "agy" ? "/bin/agy" : null,
            (_, _) => false,
            pluginDirOverride: null,
            userProfile: userProfile);

        await plugin.StartAsync(new StubPluginContext(dataDir, "en"), CancellationToken.None);

        var expectedDir = Path.GetDirectoryName(typeof(CliAntigravityPlugin).Assembly.Location)!;
        var expectedVersion = JsonNode.Parse(File.ReadAllText(Path.Combine(expectedDir, "plugin.json")))!["version"]!.GetValue<string>();

        var update = await plugin.HarnessUpdateAsync(new CliHarnessActionRequest
        {
            HarnessId = "antigravity",
            SharedAssetsDir = sharedDir,
            AiflowArgv = ["/opt/takt"],
        }, CancellationToken.None);

        Assert.True(update.Ok, update.Error);
        Assert.True(update.Changed);
        Assert.Equal(installedDir, update.Path);
        Assert.True(Directory.Exists(installedDir));
        Assert.True(File.Exists(Path.Combine(installedDir, "skills", "takt", "SKILL.md")));
        Assert.False(File.Exists(Path.Combine(installedDir, "skills", "obsolete", "SKILL.md")));
        Assert.False(Directory.Exists(Path.Combine(installedDir, "skills", "obsolete")));

        var updatedManifest = JsonNode.Parse(File.ReadAllText(Path.Combine(installedDir, "plugin.json")))!.AsObject();
        Assert.Equal(expectedVersion, updatedManifest["version"]!.GetValue<string>());
        Assert.Equal(expectedVersion, File.ReadAllText(Path.Combine(installedDir, "takt-version")).Trim());

        var status = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "antigravity" }, CancellationToken.None);
        Assert.True(status.Installed);
        Assert.True(status.UpToDate);
        Assert.Equal(expectedVersion, status.InstalledVersion);
    }

    [Fact]
    public async Task HarnessInstall_LockErrorWithoutExistingPlugin_FailsCleanly()
    {
        var userProfile = Path.Combine(_tempDir, "empty-profile");
        Directory.CreateDirectory(userProfile);

        var dataDir = Path.Combine(_tempDir, "data-empty-lock");
        Directory.CreateDirectory(dataDir);

        var plugin = new CliAntigravityPlugin(
            (argv, _, _, _) =>
            {
                if (argv.SequenceEqual(["/bin/agy", "plugin", "list", "--json"]))
                {
                    return Task.FromResult(new AgyCommandResult(0, "[]", string.Empty));
                }

                return Task.FromResult(new AgyCommandResult(1, string.Empty, "Error: plugin is in use by another process"));
            },
            name => name == "agy" ? "/bin/agy" : null,
            (_, _) => false,
            pluginDirOverride: null,
            userProfile: userProfile);

        await plugin.StartAsync(new StubPluginContext(dataDir, "en"), CancellationToken.None);

        var res = await plugin.HarnessInstallAsync(new CliHarnessActionRequest { HarnessId = "antigravity" }, CancellationToken.None);
        Assert.False(res.Ok);
        Assert.Contains("in use by another process", res.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CleanLegacyMcpConfig_DoesNotRewriteFormattedTrackedFileWithoutManagedKeys()
    {
        var workDir = Path.Combine(_tempDir, "repo");
        var agentsDir = Path.Combine(workDir, ".agents");
        var jobDir = Path.Combine(_tempDir, "job-mcp");
        Directory.CreateDirectory(agentsDir);
        Directory.CreateDirectory(jobDir);

        var mcpPath = Path.Combine(agentsDir, "mcp_config.json");
        var originalContent = "{\r\n    \"mcpServers\": {\r\n        \"custom\": { \"command\": \"my-mcp\" }\r\n    }\r\n}\r\n";
        File.WriteAllText(mcpPath, originalContent);
        var fixedTime = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(mcpPath, fixedTime);

        var plugin = new CliAntigravityPlugin(
            (argv, _, _, _) =>
            {
                if (argv.Contains("--version"))
                {
                    return Task.FromResult(new AgyCommandResult(0, "1.6.0", string.Empty));
                }

                return Task.FromResult(new AgyCommandResult(0, "acp mode", string.Empty));
            },
            name => name == "agy" ? "/bin/agy" : null,
            (_, rel) => rel == ".agents/mcp_config.json",
            pluginDirOverride: null);

        await plugin.PrepareSessionAsync(new CliSessionRequest
        {
            SessionId = "s-mcp",
            WorkFolder = workDir,
            JobDir = jobDir,
            AiflowArgv = ["/opt/aiflow"],
        }, CancellationToken.None);

        Assert.Equal(originalContent, File.ReadAllText(mcpPath));
        Assert.Equal(fixedTime, File.GetLastWriteTimeUtc(mcpPath));
    }

    [Fact]
    public async Task PrepareSession_UnsupportedEffort_ReturnsEmptyStringToClearFallback()
    {
        var jobDir = Path.Combine(_tempDir, "job-effort");
        Directory.CreateDirectory(jobDir);

        var plugin = new CliAntigravityPlugin(
            (argv, _, _, _) =>
            {
                if (argv.Contains("--version"))
                {
                    return Task.FromResult(new AgyCommandResult(0, "1.6.0", string.Empty));
                }

                return Task.FromResult(new AgyCommandResult(0, "acp mode", string.Empty));
            },
            name => name == "agy" ? "/bin/agy" : null,
            (_, _) => false,
            pluginDirOverride: null);

        var res = await plugin.PrepareSessionAsync(new CliSessionRequest
        {
            SessionId = "s-effort",
            WorkFolder = _tempDir,
            JobDir = jobDir,
            Effort = "minimal",
            AiflowArgv = ["/opt/aiflow"],
        }, CancellationToken.None);

        Assert.Equal(string.Empty, res.Effort);
    }

    [Fact]
    public async Task Limits_LocalizesNotesForRussianAndEnglish()
    {
        var dataDir = Path.Combine(_tempDir, "lang-data");
        Directory.CreateDirectory(dataDir);

        async Task<string?> GetNoteAsync(string language, string stderr)
        {
            var plugin = new CliAntigravityPlugin(
                (_, _, _, _) => Task.FromResult(new AgyCommandResult(1, string.Empty, stderr)),
                name => name == "agy" ? "/bin/agy" : null,
                (_, _) => false,
                pluginDirOverride: null);
            await plugin.StartAsync(new StubPluginContext(dataDir, language), CancellationToken.None);
            var res = await plugin.LimitsAsync(new CliLimitsRequest { WorkFolder = _tempDir }, CancellationToken.None);
            return res?.Note;
        }

        var ruLogin = await GetNoteAsync("ru", "not signed in");
        var enLogin = await GetNoteAsync("en", "not signed in");
        Assert.Contains("Google", ruLogin);
        Assert.Contains("выполните agy login", ruLogin);
        Assert.Contains("run agy login", enLogin);

        var ruNoLimits = await GetNoteAsync("ru", "no quota");
        var enNoLimits = await GetNoteAsync("en", "no quota");
        Assert.Contains("квот подписки", ruNoLimits);
        Assert.Contains("subscription quotas", enNoLimits);
    }

    private sealed class StubPluginContext(string dataFolder, string language) : IPluginContext
    {
        public string Id => "cli-antigravity";
        public string Version => "1.0.0";
        public string Language => language;
        public string DataFolder => dataFolder;
        public IPluginLog Log => null!;
        public T Api<T>() where T : class => (T)(object)new NoopCliHost();
    }

    private sealed class NoopCliHost : ICliHost
    {
        public void Register(ICliIntegration integration) { }
    }
}
