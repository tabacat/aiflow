using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Testing;

namespace Aiflow.Core.Tests;

/// <summary>Automatic migration of <c>~/.aiflow</c> to <c>~/.takt</c> and rewriting of cached hosted session paths.</summary>
[Collection(LanguageCollection.Name)]
public sealed class AiflowPathsTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "takt-paths-" + Guid.NewGuid().ToString("N"));

    public AiflowPathsTests() => Directory.CreateDirectory(_tmp);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tmp, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void MigrateHomeIfNeeded_MovesLegacyHomeStopsLegacyFirstAndRewritesHostedSessionPaths()
    {
        var oldHome = Path.Combine(_tmp, ".aiflow");
        var newHome = Path.Combine(_tmp, ".takt");
        var hostedDir = Path.Combine(oldHome, "sessions", "hosted");
        Directory.CreateDirectory(hostedDir);

        File.WriteAllText(Path.Combine(oldHome, "config.json"), "{}");
        var hostedFile = Path.Combine(hostedDir, "s1.json");
        var oldJobDir = Path.Combine(oldHome, "sessions", "hosted", "s1.job");
        var oldPromptDir = Path.Combine(oldHome, "app", "1.0", "prompts");
        AiflowJson.Write(hostedFile, new JsonObject
        {
            ["job_dir"] = oldJobDir,
            ["unrelated"] = Path.Combine(_tmp, "other", "file.txt"),
            ["nested"] = new JsonObject
            {
                ["prompt_dir"] = oldPromptDir,
            },
            ["argv"] = new JsonArray("takt", Path.Combine(oldHome, "sessions", "hosted", "s1.job", "settings.json")),
        });

        string? stoppedHome = null;
        bool existedWhenStopping = false;
        var logs = new List<string>();

        var result = AiflowPaths.TryMigrateHomeIfNeeded(
            log: logs.Add,
            stopLegacy: home =>
            {
                stoppedHome = home;
                existedWhenStopping = Directory.Exists(oldHome) && !Directory.Exists(newHome);
                return true;
            },
            legacyHome: oldHome,
            targetHome: newHome);

        Assert.Equal(HomeMigrationResult.Moved, result);
        Assert.Equal(oldHome, stoppedHome);
        Assert.True(existedWhenStopping);
        Assert.False(Directory.Exists(oldHome));
        Assert.True(Directory.Exists(newHome));
        Assert.True(File.Exists(Path.Combine(newHome, "config.json")));

        var migratedHosted = JsonNode.Parse(File.ReadAllText(Path.Combine(newHome, "sessions", "hosted", "s1.json")))!.AsObject();
        Assert.Equal(Path.Combine(newHome, "sessions", "hosted", "s1.job"), (string?)migratedHosted["job_dir"]);
        Assert.Equal(Path.Combine(_tmp, "other", "file.txt"), (string?)migratedHosted["unrelated"]);
        Assert.Equal(Path.Combine(newHome, "app", "1.0", "prompts"), (string?)migratedHosted["nested"]!["prompt_dir"]);
        Assert.Equal(Path.Combine(newHome, "sessions", "hosted", "s1.job", "settings.json"), (string?)migratedHosted["argv"]![1]);
        Assert.Contains(logs, l => l.Contains("Migrated home directory", StringComparison.Ordinal));

        Assert.Equal(HomeMigrationResult.Nothing, AiflowPaths.TryMigrateHomeIfNeeded(
            legacyHome: oldHome,
            targetHome: newHome));
    }

    [Theory]
    [InlineData("TAKT_HOME")]
    [InlineData("AIFLOW_HOME")]
    public void MigrateHomeIfNeeded_SkipsWhenHomeOverrideEnvIsSet(string envVar)
    {
        var prevTakt = Environment.GetEnvironmentVariable("TAKT_HOME");
        var prevAiflow = Environment.GetEnvironmentVariable("AIFLOW_HOME");
        try
        {
            Environment.SetEnvironmentVariable("TAKT_HOME", null);
            Environment.SetEnvironmentVariable("AIFLOW_HOME", null);
            Environment.SetEnvironmentVariable(envVar, Path.Combine(_tmp, "custom-home"));

            Assert.True(AiflowPaths.HasHomeOverride());
            var stopCalled = false;
            var result = AiflowPaths.TryMigrateHomeIfNeeded(stopLegacy: _ =>
            {
                stopCalled = true;
                return true;
            });

            Assert.Equal(HomeMigrationResult.Nothing, result);
            Assert.False(stopCalled);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TAKT_HOME", prevTakt);
            Environment.SetEnvironmentVariable("AIFLOW_HOME", prevAiflow);
        }
    }

    [Fact]
    public void MigrateHomeIfNeeded_SkipsWhenTargetAlreadyHasState()
    {
        var oldHome = Path.Combine(_tmp, "old-aiflow");
        var newHome = Path.Combine(_tmp, "new-takt");
        Directory.CreateDirectory(oldHome);
        Directory.CreateDirectory(newHome);
        File.WriteAllText(Path.Combine(oldHome, "config.json"), "{\"old\":true}");
        File.WriteAllText(Path.Combine(newHome, "config.json"), "{\"new\":true}");

        var stopCalled = false;
        var result = AiflowPaths.TryMigrateHomeIfNeeded(
            stopLegacy: _ =>
            {
                stopCalled = true;
                return true;
            },
            legacyHome: oldHome,
            targetHome: newHome);

        Assert.Equal(HomeMigrationResult.Nothing, result);
        Assert.False(stopCalled);
        Assert.True(Directory.Exists(oldHome));
        Assert.Equal("{\"new\":true}", File.ReadAllText(Path.Combine(newHome, "config.json")));
    }

    [Fact]
    public void MigrateHomeIfNeeded_SkipsWhenStopLegacyReturnsFalse()
    {
        var oldHome = Path.Combine(_tmp, "running-aiflow");
        var newHome = Path.Combine(_tmp, "running-takt");
        Directory.CreateDirectory(oldHome);
        File.WriteAllText(Path.Combine(oldHome, "config.json"), "{}");

        var stopCalled = false;
        var result = AiflowPaths.TryMigrateHomeIfNeeded(
            stopLegacy: _ =>
            {
                stopCalled = true;
                return false;
            },
            legacyHome: oldHome,
            targetHome: newHome);

        Assert.Equal(HomeMigrationResult.Deferred, result);
        Assert.True(stopCalled);
        Assert.True(Directory.Exists(oldHome));
        Assert.False(Directory.Exists(newHome));
        Assert.False(AiflowPaths.MigrateHomeIfNeeded(
            stopLegacy: _ => false,
            legacyHome: oldHome,
            targetHome: newHome));
    }

    [Theory]
    [InlineData("0.0.0-dev")]
    [InlineData("0.0.0")]
    public void MigrateHomeIfNeeded_SkipsDevBuildAndDoesNotCallStopLegacy(string devVersion)
    {
        var oldHome = Path.Combine(_tmp, "dev-aiflow-" + devVersion);
        var newHome = Path.Combine(_tmp, "dev-takt-" + devVersion);
        Directory.CreateDirectory(oldHome);
        File.WriteAllText(Path.Combine(oldHome, "config.json"), "{}");

        var stopCalled = false;
        var result = AiflowPaths.TryMigrateHomeIfNeeded(
            stopLegacy: _ =>
            {
                stopCalled = true;
                return true;
            },
            legacyHome: oldHome,
            targetHome: newHome,
            currentVersion: devVersion);

        Assert.Equal(HomeMigrationResult.Nothing, result);
        Assert.False(stopCalled);
        Assert.True(Directory.Exists(oldHome));
        Assert.False(Directory.Exists(newHome));
    }

    [Fact]
    public void TryMigrateHomeIfNeeded_MigratesWhenTargetHasOnlyInstallerToastIcon()
    {
        var oldHome = Path.Combine(_tmp, "toast-only-aiflow");
        var newHome = Path.Combine(_tmp, "toast-only-takt");
        Directory.CreateDirectory(oldHome);
        File.WriteAllText(Path.Combine(oldHome, "config.json"), """{"lang":"ru"}""");
        Directory.CreateDirectory(newHome);
        File.WriteAllBytes(Path.Combine(newHome, "takt-toast.ico"), [1, 2, 3]);

        var result = AiflowPaths.TryMigrateHomeIfNeeded(
            stopLegacy: _ => true,
            legacyHome: oldHome,
            targetHome: newHome);

        Assert.Equal(HomeMigrationResult.Moved, result);
        Assert.False(Directory.Exists(oldHome));
        Assert.Equal("""{"lang":"ru"}""", File.ReadAllText(Path.Combine(newHome, "config.json")));
    }
}
