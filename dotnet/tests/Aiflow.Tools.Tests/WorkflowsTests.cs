using System.Text.Json.Nodes;

namespace Aiflow.Tools.Tests;

/// <summary>The manual trigger in the text of a workflow file.</summary>
public sealed class ManualTriggerTests
{
    [Theory]
    [InlineData("on: workflow_dispatch", true)]
    [InlineData("'on': workflow_dispatch", true)]
    [InlineData("on: [push, workflow_dispatch]", true)]
    [InlineData("on:\n  - workflow_dispatch", true)]
    [InlineData("on:\n  push:\n  workflow_dispatch:", true)]
    [InlineData("on:\n  workflow_dispatch: {}", true)]
    [InlineData("on: push", false)]
    [InlineData("on:\n  push:\n  workflow_call:", false)]
    [InlineData("name: workflow_dispatch", false)]
    [InlineData("on: {workflow_dispatch", false)]
    [InlineData("a: 1\na: 2\non: workflow_dispatch", false)]
    [InlineData("on:\n  workflow_dispatch: *missing", false)]
    [InlineData("", false)]
    public void TheTriggerIsFoundInEachForm(string yaml, bool manual)
    {
        var inputs = ManualTrigger.Inputs(yaml);
        Assert.Equal(manual, inputs is not null);
        Assert.Empty(inputs ?? []);
    }

    [Fact]
    public void EachInputHasItsTypeAndDefault()
    {
        var inputs = ManualTrigger.Inputs("""
            on:
              workflow_dispatch:
                inputs:
                  plain:
                  version: { description: " Version ", required: true, default: 1.10 }
                  dry: { type: boolean, default: True }
                  bare: { type: boolean }
                  target: { type: choice, options: &places [staging, production, staging], default: staging }
                  source: { type: choice, options: *places, default: ~ }
                  count: { type: number, default: 2 }
                  place: { type: environment }
                  odd: { type: teapot, options: [a], default: "null" }
            """)!;
        Assert.Equal(
            [
                "plain|string||False||", "version|string|Version|True|1.10|", "dry|boolean||False|true|", "bare|boolean||False||",
                "target|choice||False|staging|staging,production", "source|choice||False||staging,production", "count|number||False|2|",
                "place|environment||False||", "odd|string||False|null|",
            ],
            inputs.Select(i => string.Join('|', i["name"], i["type"], i["description"], (bool)i["required"]!, i["default"], string.Join(',', i["options"]!.AsArray()))));
    }
}

/// <summary>The workflows of GitHub: which ones start by hand, their last runs and the start.</summary>
public sealed class WorkflowsTests
{
    private const string Manual = "on: workflow_dispatch";

    private readonly Dictionary<string, string> _base = new() { ["deploy.yml"] = "on:\n  workflow_dispatch:\n    inputs:\n      target:" };
    private readonly Dictionary<string, string> _default = new() { ["deploy.yml"] = Manual };
    private JsonArray _list = [Workflow(5, "deploy")];
    private string _permission = "WRITE";
    private bool _listDown;
    private bool _filesDown;
    private readonly RecordingRunner _runner;
    private readonly GH _gh;

    public WorkflowsTests()
    {
        _runner = new RecordingRunner(call => call.Cmd.Skip(1).Take(2).ToList() switch
        {
            ["workflow", "list"] => RecordingRunner.Result(call, _listDown ? 1 : 0, AiflowJson.Line(_list)),
            ["repo", "view"] => RecordingRunner.Result(call, stdout: "acme/webshop"),
            _ => RecordingRunner.Result(call, _filesDown ? 1 : 0, AiflowJson.Line(new JsonObject
            {
                ["data"] = new JsonObject
                {
                    ["repository"] = new JsonObject { ["viewerPermission"] = _permission, ["base"] = Files(_base), ["default"] = Files(_default) },
                },
            })),
        });
        _gh = new GH(".", "gh", _runner, _ => { });
    }

    private static JsonObject Workflow(int id, string name, string state = "active", string folder = ".github/workflows") => new()
    {
        ["id"] = id,
        ["name"] = name,
        ["path"] = $"{folder}/{name}.yml",
        ["state"] = state,
    };

    private static JsonObject Files(Dictionary<string, string> files) => new()
    {
        ["entries"] = new JsonArray([.. files.Select(f => (JsonNode)new JsonObject
        {
            ["name"] = f.Key,
            ["object"] = new JsonObject { ["text"] = f.Value, ["isTruncated"] = false },
        })]),
    };

    private List<string>? Names() => _gh.ManualWorkflows("release/1")?.Select(w => JsonRead.Str(w["name"])).ToList();

    [Fact]
    public void AWorkflowWithTheTriggerHasTheInputsOfTheBaseBranch()
    {
        var w = Assert.Single(_gh.ManualWorkflows("release/1")!);
        Assert.Equal(("5", ".github/workflows/deploy.yml", "deploy"), (JsonRead.Str(w["id"]), JsonRead.Str(w["path"]), JsonRead.Str(w["name"])));
        Assert.Equal("target", JsonRead.Str(w["inputs"]![0]!["name"]));
        Assert.Contains("base=refs/heads/release/1:.github/workflows", _runner.Args[^1]);
        Assert.Contains("default=HEAD:.github/workflows", _runner.Args[^1]);
    }

    [Fact]
    public void OnlyWhatGitHubWouldStartIsListed()
    {
        _list = [Workflow(1, "off", "disabled_manually"), Workflow(2, "new"), Workflow(3, "old"), Workflow(4, "broken"), Workflow(5, "deploy"),
            Workflow(6, "scan", folder: "dynamic/scanning")];
        foreach (var name in new[] { "off", "new", "broken", "scan" })
        {
            _base[$"{name}.yml"] = name == "broken" ? "on: [" : Manual;
        }

        foreach (var name in new[] { "off", "old", "broken", "scan" })
        {
            _default[$"{name}.yml"] = Manual;
        }

        Assert.Equal(["deploy"], Names()); // "new" is not on the default branch, "old" not on the base branch
    }

    [Fact]
    public void WithoutTheRightToWriteNothingIsListed()
    {
        _permission = "READ";
        Assert.Empty(Names()!);
    }

    [Fact]
    public void AFailedReadIsUnknownAndARepositoryWithoutWorkflowsIsNotAskedForFiles()
    {
        _filesDown = true;
        Assert.Null(Names());
        _listDown = true;
        Assert.Null(Names());
        _listDown = false;
        _list = [];
        var calls = _runner.Calls.Count;
        Assert.Empty(Names()!);
        Assert.Equal(calls + 1, _runner.Calls.Count);
    }

    [Fact]
    public void TheNewestRunOfEachWorkflowIsOfAnyEvent()
    {
        JsonObject Run(int id, string ev, int run) => new() { ["workflowDatabaseId"] = id, ["workflowName"] = $"w{id}", ["event"] = ev, ["databaseId"] = run };
        var runs = new JsonArray(Run(1, "schedule", 30), Run(2, "workflow_dispatch", 20), Run(1, "push", 10), Run(2, "workflow_dispatch", 9));
        var gh = new GH(".", "gh", new RecordingRunner(call => RecordingRunner.Result(call, stdout: AiflowJson.Line(runs))), _ => { });

        var read = gh.Runs("master")!;

        Assert.Equal(["30", "20"], read.Newest.Select(r => JsonRead.Str(r["databaseId"])));
        Assert.Equal(["10"], read.OnPush.Select(r => JsonRead.Str(r["databaseId"])));
    }

    [Fact]
    public void TheStartSendsEachValueAsText()
    {
        var runner = new RecordingRunner(call => RecordingRunner.Result(call, stdout: "https://github.com/acme/webshop/actions/runs/77\n"));
        var url = new GH(".", "gh", runner, _ => { }).RunWorkflow(".github/workflows/deploy.yml", "main",
            new Dictionary<string, string> { ["target"] = "@x=1", ["dry"] = "true" });

        Assert.Equal("https://github.com/acme/webshop/actions/runs/77", url);
        Assert.Equal(["workflow", "run", "deploy.yml", "--ref", "main", "-f", "target=@x=1", "-f", "dry=true"], Assert.Single(runner.Args));
        Assert.Null(new GH(".", "gh", new RecordingRunner(), _ => { }).RunWorkflow("a.yml", "main", new Dictionary<string, string>()));
    }

    [Fact]
    public void ARefusalHasTheTextOfGh()
    {
        var gh = new GH(".", "gh", new RecordingRunner(call => RecordingRunner.Result(call, 1, stderr: new string('x', 400))), _ => { });
        var e = Assert.Throws<AiflowError>(() => gh.RunWorkflow("a.yml", "main", new Dictionary<string, string>()));
        Assert.Equal(new string('x', 300), e.Message);
    }
}
