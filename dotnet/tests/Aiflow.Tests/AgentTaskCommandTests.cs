using System.Text.Json.Nodes;
using Aiflow.Core;

namespace Aiflow.Tests;

/// <summary>The commands that a run of a plugin agent does not take: the plugin sets its work, model and rights.</summary>
public sealed class AgentTaskCommandTests : CliCase
{
    public AgentTaskCommandTests()
    {
        Add("run", new JsonObject { ["state"] = TaskStates.AgentWorking });
        var t = Task("run");
        t["kind"] = TaskStates.AgentKind;
        Store.SaveTask(t);
        Add("other", new JsonObject { ["amendments"] = new JsonArray(new JsonObject { ["n"] = 1, ["text"] = "x" }) });
    }

    [Theory]
    [InlineData("amend", "run", "more")]
    [InlineData("amend", "other", "--moved", "1", "--to", "run")]
    [InlineData("report", "run", "--role", "worker", "--status", "done", "--summary", "x")]
    [InlineData("start-pr", "run", "--role", "worker", "--title", "x")]
    [InlineData("approve", "run")]
    [InlineData("auto-approve", "run")]
    [InlineData("after", "run", "other")]
    [InlineData("model", "run", "--worker", "haiku")]
    [InlineData("allow-path", "run", "x/**")]
    public void Refused(params string[] args)
    {
        var before = AiflowJson.Dumps(Task("run"));

        var (code, stdout, stderr) = Run(args);

        Assert.Equal(1, code);
        Assert.Contains("агента плагина", stdout + stderr, StringComparison.Ordinal); // auto-approve lists the skipped tasks
        Assert.Equal(before, AiflowJson.Dumps(Task("run")));
        Assert.False(File.Exists(Path.Combine(Store.Runs, "run", "report.json")));
    }

    [Fact]
    public void EnqueueRefusesTheKind()
    {
        var file = Path.Combine(Tmp, "task.json");
        File.WriteAllText(file, """[{"id":"mine","text":"x","kind":"agent"}]""");

        Assert.Equal(1, Run("enqueue", file).Code);
        Assert.Null(Store.Task("mine"));
    }
}
