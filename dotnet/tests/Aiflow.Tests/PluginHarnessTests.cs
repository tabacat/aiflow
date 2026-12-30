using Aiflow.Service.Harness;

namespace Aiflow.Tests;

/// <summary>Shared plugin staging (`PluginStage.StageShared`) for CLI plugins.</summary>
public sealed class PluginHarnessTests : CliCase
{
    private const string Version = "2.1.0";

    [Fact]
    public void StageShared_writes_shared_skills_and_aiflow_md_once_per_version()
    {
        var dir = PluginStage.StageShared(Env.AiflowHome, Version);

        Assert.True(File.Exists(Path.Combine(dir, "AIFLOW.md")));
        Assert.True(Directory.Exists(Path.Combine(dir, "skills")));
        Assert.Equal(Version, PluginStage.Version(dir));

        // Second call with same version is a no-op
        var stampPath = Path.Combine(dir, "aiflow-version");
        var firstWrite = File.GetLastWriteTimeUtc(stampPath);
        PluginStage.StageShared(Env.AiflowHome, Version);
        Assert.Equal(firstWrite, File.GetLastWriteTimeUtc(stampPath));
    }
}
