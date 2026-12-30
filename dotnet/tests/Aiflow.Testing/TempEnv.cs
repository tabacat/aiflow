using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Tools;

namespace Aiflow.Testing;

/// <summary>
/// Temporary folders for the aiflow home (<c>AIFLOW_HOME</c>), the Claude folder (<c>CLAUDE_CONFIG_DIR</c>) and the
/// data folder of opencode (<c>XDG_DATA_HOME</c>). The old values come back on dispose. The variables are process-wide:
/// a test that uses this runs in a collection without parallel runs.
/// </summary>
public sealed class TempEnv : IDisposable
{
    private static readonly string[] Names = ["AIFLOW_HOME", "CLAUDE_CONFIG_DIR", "XDG_DATA_HOME"];
    private readonly Dictionary<string, string?> _old = [];

    private readonly Aiflow.Core.CliTools.CliRegistry _savedRegistry;
    private readonly Aiflow.Core.CliTools.ICliPluginBridge? _savedBridge;

    public TempEnv()
    {
        Dir = Path.Combine(Path.GetTempPath(), "aiflow-env-" + Guid.NewGuid().ToString("N"));
        AiflowHome = Path.Combine(Dir, "aiflow-home");
        ClaudeDir = Path.Combine(Dir, "claude-home");
        DataHome = Path.Combine(Dir, "data");
        foreach (var (name, value) in Names.Zip([AiflowHome, ClaudeDir, DataHome]))
        {
            Directory.CreateDirectory(value);
            _old[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        _old["GIT_CONFIG_COUNT"] = Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT");
        Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", null);

        _savedRegistry = Aiflow.Core.CliTools.CliRegistry.Current;
        Aiflow.Core.CliTools.CliRegistry.Current = TestCliPlugins.DefaultRegistry();
        _savedBridge = Aiflow.Core.CliTools.CliBridge.Current;
        Aiflow.Core.CliTools.CliBridge.Current = TestCliPlugins.FakeBridge.SessionBridge(() => true, claudeDir: ClaudeDir);

        Transcripts.ForgetCaches();
    }

    /// <summary>The user accepted the trust prompt of Claude Code for <paramref name="folder"/>.</summary>
    public void Trust(string folder)
    {
        var file = Path.Combine(ClaudeDir, ".claude.json");
        var config = File.Exists(file) ? (JsonObject)AiflowJson.Read(file)! : new JsonObject { ["projects"] = new JsonObject() };
        config["projects"]![folder] = new JsonObject { ["hasTrustDialogAccepted"] = true };
        AiflowJson.Write(file, config);
    }

    /// <summary>The folder that holds the three others.</summary>
    public string Dir { get; }

    /// <summary><c>AIFLOW_HOME</c>.</summary>
    public string AiflowHome { get; }

    /// <summary><c>CLAUDE_CONFIG_DIR</c>.</summary>
    public string ClaudeDir { get; }

    /// <summary><c>XDG_DATA_HOME</c>.</summary>
    public string DataHome { get; }

    /// <summary>Writes <c>projects/&lt;project&gt;/&lt;relative path&gt;</c> of the Claude folder and gives its path.</summary>
    public string Transcript(string relative, string text, string project = "C--repo")
    {
        var path = Path.Combine(ClaudeDir, "projects", project, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    public void Dispose()
    {
        Aiflow.Core.CliTools.CliBridge.Current = _savedBridge;
        Aiflow.Core.CliTools.CliRegistry.Current = _savedRegistry;
        foreach (var (name, value) in _old)
        {
            Environment.SetEnvironmentVariable(name, value);
        }

        Transcripts.ForgetCaches();
        try
        {
            Directory.Delete(Dir, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
