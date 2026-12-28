using System.Text.Json.Nodes;
using Aiflow.Core.CliTools;
using Aiflow.Tools.Sessions;

namespace Aiflow.Tools.Tests;

/// <summary>
/// Verifies that all hosted and holder agent CLIs create <c>&lt;jobDir&gt;/bin</c> <c>gh</c> shims, prepend them to
/// <c>PATH</c>, clean them up when <c>gh_account</c> is removed, and never write any token into <c>&lt;sid&gt;.json</c>.
/// </summary>
[Collection(ProcessStateCollection.Name)]
public sealed class GhShimSessionTests : IDisposable
{
    private readonly TempEnv _env = new();
    private readonly string _root;

    public GhShimSessionTests()
    {
        _root = Path.Combine(_env.Dir, "repo");
        Directory.CreateDirectory(Path.Combine(_root, ".aiflow"));
        AiflowJson.Write(Path.Combine(_root, ".aiflow", "config.json"), new JsonObject { ["gh_account"] = "tabacat" });
        _env.Trust(_root);
    }

    public void Dispose() => _env.Dispose();

    [Theory]
    [InlineData(CliCatalog.Antigravity)]
    [InlineData(CliCatalog.Opencode)]
    [InlineData(CliCatalog.Qwen)]
    [InlineData(CliCatalog.Cursor)]
    [InlineData(CliCatalog.Claude)]
    public void HolderCliPreparesShimAndPrependsPathWithoutWritingToken(string tool)
    {
        var fake = new FakeAgentCli(tool, _root) { Tracked = false };
        var (sid, output) = fake.Cli.Launch(new LaunchSpec { Name = "worker: t", Prompt = "do it" });

        Assert.Equal(string.Empty, output);
        Assert.NotNull(sid);

        var jobDir = HostedSessions.JobDir(sid!);
        var binDir = GhShim.BinDir(jobDir);
        Assert.True(File.Exists(Path.Combine(binDir, "gh")));
        Assert.False(File.Exists(Path.Combine(binDir, "gh.ps1")));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(File.Exists(Path.Combine(binDir, "gh.cmd")));
        }

        var launch = (JsonObject)fake.Turns[^1]["launch"]!;
        var path = JsonRead.Str(launch["env"]!["PATH"]);
        Assert.StartsWith(binDir + Path.PathSeparator, path, StringComparison.OrdinalIgnoreCase);

        var recordText = File.ReadAllText(HostedSessions.RecordPath(sid!));
        Assert.DoesNotContain("GH_TOKEN", recordText, StringComparison.Ordinal);
        Assert.DoesNotContain("gho_", recordText, StringComparison.Ordinal);

        // removing gh_account cleans up shim files and stops prepending PATH on next turn
        AiflowJson.Write(Path.Combine(_root, ".aiflow", "config.json"), new JsonObject());
        fake.Cli.Resume(sid!, "next", new LaunchSpec());
        Assert.False(File.Exists(Path.Combine(binDir, "gh")));
        Assert.False(File.Exists(Path.Combine(binDir, "gh.cmd")));
        var nextLaunch = (JsonObject)fake.Turns[^1]["launch"]!;
        var nextPath = JsonRead.AsString(nextLaunch["env"]!["PATH"]) ?? string.Empty;
        Assert.DoesNotContain(binDir, nextPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CodexCliPreparesShimAndPrependsPathWithoutWritingToken()
    {
        var seams = new HostedSeams
        {
            Aiflow = () => ["aiflow"],
            Which = name => name == "codex" ? "/fake/bin/codex" : null,
            Run = (cmd, _, _, _) => new ProcessResult(cmd, 0, "codex 0.1.0", string.Empty),
            Holder = _ => (FakeAgentCli.HolderExe, null),
            Spawn = (_, _, _) => 4343,
            Alive = _ => false,
        };
        var cli = new CodexCli(_root, seams);

        var (sid, output) = cli.Launch(new LaunchSpec { Name = "worker: codex", Prompt = "do it" });
        Assert.Equal(string.Empty, output);
        Assert.NotNull(sid);

        var binDir = GhShim.BinDir(HostedSessions.JobDir(sid!));
        Assert.True(File.Exists(Path.Combine(binDir, "gh")));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(File.Exists(Path.Combine(binDir, "gh.cmd")));
        }

        var record = HostedSessions.Read(sid!)!;
        var launchPath = JsonRead.Str(record["launch"]!["env"]!["PATH"]);
        Assert.StartsWith(binDir + Path.PathSeparator, launchPath, StringComparison.OrdinalIgnoreCase);

        var recordText = File.ReadAllText(HostedSessions.RecordPath(sid!));
        Assert.DoesNotContain("GH_TOKEN", recordText, StringComparison.Ordinal);
    }

    [Fact]
    public void CustomHostedCliPreparesShimAndPrependsTurnEnvPath()
    {
        var custom = new CustomCli(
            Id: CliCatalog.CustomPrefix + "mycli",
            Name: "My CLI",
            Run: "mycli -p {prompt}",
            Models: null,
            Enabled: true,
            Resume: "mycli -r {session} -p {prompt}",
            SessionRe: @"session: (\S+)");
        var seams = new HostedSeams
        {
            Aiflow = () => ["aiflow"],
            Which = name => name == "mycli" ? "/fake/bin/mycli" : null,
            Spawn = (_, _, _) => 4242,
            Alive = _ => false,
            Customs = () => [custom],
        };
        var cli = new CustomSessionCli(_root, custom.Id, custom, seams);

        var (sid, output) = cli.Launch(new LaunchSpec { Name = "worker: c", Prompt = "hello" });
        Assert.Equal(string.Empty, output);
        Assert.NotNull(sid);

        var binDir = GhShim.BinDir(HostedSessions.JobDir(sid!));
        Assert.True(File.Exists(Path.Combine(binDir, "gh")));
        if (OperatingSystem.IsWindows())
        {
            Assert.True(File.Exists(Path.Combine(binDir, "gh.cmd")));
        }

        var record = HostedSessions.Read(sid!)!;
        var turnPath = JsonRead.Str(record["turn"]!["env"]!["PATH"]);
        Assert.StartsWith(binDir + Path.PathSeparator, turnPath, StringComparison.OrdinalIgnoreCase);

        var recordText = File.ReadAllText(HostedSessions.RecordPath(sid!));
        Assert.DoesNotContain("GH_TOKEN", recordText, StringComparison.Ordinal);
    }
}
