using System.Text.Json.Nodes;
using Aiflow.Plugin.Cli;
using CliQwen;

namespace CliPlugins.Tests;

public sealed class CliQwenTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aiflow-cliqwen-{Guid.NewGuid():N}");

    public CliQwenTests()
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
    public async Task DetectAsync_ReturnsNotInstalled_WhenBinaryMissing()
    {
        var plugin = new CliQwenPlugin(
            (_, _, _, _) => throw new InvalidOperationException("should not run"),
            _ => null,
            _ => null,
            () => _tempDir);

        var res = await plugin.DetectAsync(new CliDetectRequest(), CancellationToken.None);

        Assert.False(res.Installed);
        Assert.False(res.SignedIn);
    }

    [Fact]
    public async Task DetectAsync_ReturnsSignedInTrue_WhenVersionSucceeds()
    {
        var plugin = new CliQwenPlugin(
            (argv, _, _, _) => Task.FromResult(new QwenCommandResult(0, "qwen-code 0.4.2\n", string.Empty)),
            name => name == "qwen" ? "/usr/local/bin/qwen" : null,
            _ => null,
            () => _tempDir);

        var res = await plugin.DetectAsync(new CliDetectRequest(), CancellationToken.None);

        Assert.True(res.Installed);
        Assert.True(res.SignedIn);
        Assert.Equal("0.4.2", res.Version);
        Assert.Equal("/usr/local/bin/qwen", res.Executable);
    }

    [Fact]
    public async Task LoginAsync_ReturnsInteractiveCommand()
    {
        var plugin = new CliQwenPlugin(
            (_, _, _, _) => Task.FromResult(new QwenCommandResult(0, string.Empty, string.Empty)),
            name => name == "qwen" ? "/bin/qwen" : null,
            _ => null,
            () => _tempDir);

        var res = await plugin.LoginAsync(new CliLoginRequest(), CancellationToken.None);

        Assert.True(res.Ok);
        Assert.Equal(["/bin/qwen"], res.Command);
    }

    [Fact]
    public void ResolveProgram_ResolvesWindowsNpmShimToNodeAndCliJs()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var npmBin = Path.Combine(_tempDir, "npm");
        var cliJs = Path.Combine(npmBin, "node_modules", "@qwen-code", "qwen-code", "cli.js");
        Directory.CreateDirectory(Path.GetDirectoryName(cliJs)!);
        File.WriteAllText(cliJs, "// fake");
        var shim = Path.Combine(npmBin, "qwen.cmd");
        File.WriteAllText(shim, "@echo off");

        var plugin = new CliQwenPlugin(
            (_, _, _, _) => Task.FromResult(new QwenCommandResult(0, string.Empty, string.Empty)),
            name => name switch
            {
                "qwen" => shim,
                "node" => @"C:\Program Files\nodejs\node.exe",
                _ => null,
            },
            _ => null,
            () => _tempDir);

        var prog = plugin.ResolveProgram(null);
        Assert.Equal([@"C:\Program Files\nodejs\node.exe", cliJs], prog);
    }

    [Fact]
    public async Task PrepareSessionAndReview_StageSettingsAndQwenMdWithoutDoublePreface()
    {
        var sysSettings = Path.Combine(_tempDir, "machine-settings.json");
        File.WriteAllText(sysSettings, """{"theme":"dark"}""");
        var jobDir = Path.Combine(_tempDir, "job-1");
        var extraDir = Path.Combine(_tempDir, "extra");
        Directory.CreateDirectory(extraDir);

        var plugin = new CliQwenPlugin(
            (_, _, _, _) => Task.FromResult(new QwenCommandResult(0, string.Empty, string.Empty)),
            name => name == "qwen" ? "/bin/qwen" : null,
            k => k == CliQwenPlugin.SettingsVariable ? sysSettings : null,
            () => _tempDir);

        var session = await plugin.PrepareSessionAsync(new CliSessionRequest
        {
            SessionId = "s1",
            WorkFolder = _tempDir,
            Role = "worker",
            Model = "qwen3-coder",
            PermissionMode = "acceptEdits",
            SystemPrompt = "BODY RULES",
            Preface = "PREAMBLE SHOULD NOT BE DUPLICATED",
            JobDir = jobDir,
            AiflowArgv = ["dotnet", "/app/Aiflow.dll"],
            AdditionalDirs = [extraDir],
        }, CancellationToken.None);

        Assert.Null(session.Error);
        Assert.Equal("acp", session.Harness);
        Assert.NotNull(session.Acp);
        Assert.False(session.Acp!.ApplySettings);
        Assert.Equal("openai", session.Acp.AuthMethod);
        Assert.Contains("--acp", session.ServeArgv!);
        Assert.Contains("auto-edit", session.ServeArgv!);
        Assert.Contains("-m", session.ServeArgv!);
        Assert.Contains("qwen3-coder", session.ServeArgv!);
        Assert.Equal("BODY RULES", File.ReadAllText(Path.Combine(jobDir, "QWEN.md")));

        var writtenSettings = JsonNode.Parse(File.ReadAllText(Path.Combine(jobDir, "settings.json")))!.AsObject();
        Assert.Equal("dark", writtenSettings["theme"]!.GetValue<string>());
        Assert.True(writtenSettings["context"]!["loadFromIncludeDirectories"]!.GetValue<bool>());
        Assert.True(writtenSettings["context"]!["loadMemoryFromIncludeDirectories"]!.GetValue<bool>());
        Assert.False(writtenSettings["security"]!["folderTrust"]!["enabled"]!.GetValue<bool>());
        Assert.Equal("dotnet", writtenSettings["mcpServers"]!["aiflow"]!["command"]!.GetValue<string>());
        Assert.NotNull(writtenSettings["hooks"]!["PreToolUse"]);

        // Agent run omits mcpServers.aiflow and allows mcp__aiflow_run
        var runJobDir = Path.Combine(_tempDir, "job-run");
        var runLaunch = await plugin.PrepareSessionAsync(new CliSessionRequest
        {
            SessionId = "s2",
            WorkFolder = _tempDir,
            Role = "agent",
            Access = "write",
            JobDir = runJobDir,
            AiflowArgv = ["aiflow"],
        }, CancellationToken.None);
        Assert.Null(runLaunch.Error);
        var runSettings = JsonNode.Parse(File.ReadAllText(Path.Combine(runJobDir, "settings.json")))!.AsObject();
        Assert.Null(runSettings["mcpServers"]);
        Assert.Contains("mcp__aiflow_run", runSettings["permissions"]!["allow"]!.AsArray().Select(n => n!.GetValue<string>()));

        // Review uses plan mode and has no aiflow hooks or MCP
        var revJobDir = Path.Combine(_tempDir, "job-rev");
        var review = await plugin.PrepareReviewAsync(new CliReviewRequest
        {
            WorkFolder = _tempDir,
            Model = "qwen3-coder",
            SystemPrompt = "REVIEW INSTRUCTIONS",
            JobDir = revJobDir,
            AdditionalDirs = [extraDir],
        }, CancellationToken.None);

        Assert.Null(review.Error);
        Assert.Equal("acp", review.Harness);
        Assert.Contains("plan", review.ServeArgv!);
        var revSettings = JsonNode.Parse(File.ReadAllText(Path.Combine(revJobDir, "settings.json")))!.AsObject();
        Assert.Null(revSettings["hooks"]);
        Assert.Null(revSettings["mcpServers"]);
    }

    [Fact]
    public async Task HookInAndOut_NormalizeToolsAndPassThroughOutput()
    {
        var plugin = new CliQwenPlugin(
            (_, _, _, _) => Task.FromResult(new QwenCommandResult(0, string.Empty, string.Empty)),
            _ => null,
            _ => null,
            () => _tempDir);

        var shellIn = await plugin.HookInAsync(new CliHookInRequest
        {
            Event = "search-guard",
            SessionId = "sid-1",
            PayloadJson = """{"tool_name":"run_shell_command","tool_input":{"command":"rg Foo"}}""",
        }, CancellationToken.None);

        Assert.False(shellIn.PassThrough);
        var parsed = JsonNode.Parse(shellIn.CanonicalJson!)!.AsObject();
        Assert.Equal("sid-1", parsed["session_id"]!.GetValue<string>());
        Assert.Equal("Bash", parsed["tool_name"]!.GetValue<string>());
        Assert.Equal("rg Foo", parsed["tool_input"]!["command"]!.GetValue<string>());

        var editIn = await plugin.HookInAsync(new CliHookInRequest
        {
            Event = "search-guard",
            SessionId = "sid-1",
            PayloadJson = """{"tool_name":"replace","tool_input":{"absolute_path":"/a/b.cs"}}""",
        }, CancellationToken.None);
        var editParsed = JsonNode.Parse(editIn.CanonicalJson!)!.AsObject();
        Assert.Equal("Edit", editParsed["tool_name"]!.GetValue<string>());
        Assert.Equal("/a/b.cs", editParsed["tool_input"]!["file_path"]!.GetValue<string>());

        var hookOut = await plugin.HookOutAsync(new CliHookOutRequest
        {
            Event = "search-guard",
            CanonicalResultJson = """{"hookSpecificOutput":{"permissionDecision":"deny"}}""",
        }, CancellationToken.None);
        Assert.Equal(0, hookOut.ExitCode);
        Assert.Contains("deny", hookOut.OutputJson);
    }

    [Fact]
    public async Task HarnessInstallAndStatus_StageSharedAssetsAndRunQwenExtensions()
    {
        var sharedDir = Path.Combine(_tempDir, "shared");
        Directory.CreateDirectory(Path.Combine(sharedDir, "skills", "aiflow"));
        File.WriteAllText(Path.Combine(sharedDir, "AIFLOW.md"), "# shared");
        File.WriteAllText(Path.Combine(sharedDir, "skills", "aiflow", "SKILL.md"), "# skill");

        var pluginDir = Path.Combine(_tempDir, "plugin");
        Directory.CreateDirectory(Path.Combine(pluginDir, "harness", "hooks"));
        File.WriteAllText(Path.Combine(pluginDir, "plugin.json"), """{"version":"1.2.3"}""");
        File.WriteAllText(Path.Combine(pluginDir, "harness", "qwen-extension.json"),
            """{"name":"aiflow","version":"0.0.0","mcpServers":{"aiflow":{"command":"aiflow","args":["mcp"]}}}""");
        File.WriteAllText(Path.Combine(pluginDir, "harness", "hooks", "hooks.json"), """{"hooks":{}}""");

        IReadOnlyList<string>? capturedArgv = null;
        var plugin = new CliQwenPlugin(
            (argv, _, _, _) =>
            {
                capturedArgv = argv;
                return Task.FromResult(new QwenCommandResult(0, "ok", string.Empty));
            },
            name => name == "qwen" ? "/bin/qwen" : null,
            _ => null,
            () => _tempDir,
            pluginDir);

        var statusBefore = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "qwen" }, CancellationToken.None);
        Assert.False(statusBefore.Installed);
        Assert.Equal("1.2.3", statusBefore.AvailableVersion);

        var installRes = await plugin.HarnessInstallAsync(new CliHarnessActionRequest
        {
            HarnessId = "qwen",
            SharedAssetsDir = sharedDir,
            AiflowArgv = ["/opt/aiflow"],
        }, CancellationToken.None);

        Assert.True(installRes.Ok);
        Assert.NotNull(capturedArgv);
        Assert.Equal(["/bin/qwen", "extensions", "install"], capturedArgv!.Take(3).ToArray());
        var stagedDir = capturedArgv![3];
        Assert.True(File.Exists(Path.Combine(stagedDir, "AIFLOW.md")));
        Assert.True(File.Exists(Path.Combine(stagedDir, "skills", "aiflow", "SKILL.md")));
        var extJson = JsonNode.Parse(File.ReadAllText(Path.Combine(stagedDir, "qwen-extension.json")))!.AsObject();
        Assert.Equal("1.2.3", extJson["version"]!.GetValue<string>());
        Assert.Equal("/opt/aiflow", extJson["mcpServers"]!["aiflow"]!["command"]!.GetValue<string>());
    }

    [Fact]
    public async Task DefaultConstructor_ResolvesPluginAssemblyDirectory()
    {
        var plugin = new CliQwenPlugin();
        var status = await plugin.HarnessStatusAsync(new CliHarnessRequest { HarnessId = "qwen" }, CancellationToken.None);

        var expectedDir = Path.GetDirectoryName(typeof(CliQwenPlugin).Assembly.Location)!;
        var expectedVersion = JsonNode.Parse(File.ReadAllText(Path.Combine(expectedDir, "plugin.json")))!["version"]!.GetValue<string>();
        Assert.Equal(expectedVersion, status.AvailableVersion);
        Assert.True(Directory.Exists(Path.Combine(expectedDir, "harness")));
    }
}
