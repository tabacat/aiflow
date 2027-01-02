using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Tools;
using Aiflow.Tools.Sessions;

namespace Aiflow.View.Tests;

/// <summary>The report of the page «Расход»: periods, rows by task and model, the reviewer, the coordinator, the totals.</summary>
[Collection(ProcessStateCollection.Name)]
public sealed class UsageReportTests : ViewCase
{
    // the clock of the case: Monday 2026-12-14 12:00 at +03:00
    [Fact]
    public void ThePeriodsStartOnMondayThirtyDaysBackOrNever()
    {
        Assert.Equal("2026-12-13T21:00:00+00:00", Time.Iso(UsageReport.Since("week", Clock)!.Value));
        Assert.Equal("2026-11-14T21:00:00+00:00", Time.Iso(UsageReport.Since("month", Clock)!.Value));
        Assert.Null(UsageReport.Since("all", Clock));
        Assert.Equal("week", UsageReport.Period("year"));
        Assert.Equal("week", UsageReport.Period(string.Empty));
        Assert.Equal("all", UsageReport.Period("all"));
    }

    [Fact]
    public void AMessageCountsInThePeriodOfItsOwnTime()
    {
        Worker("a", "s-a");
        Env.Transcript("s-a.jsonl", Lines(
            Message("m1", At(0, 1)),     // today: this week
            Message("m2", At(1, 23)),    // Sunday: last week, in the 30 days
            Message("m3", At(29, 1)),    // the first of the 30 days
            Message("m4", At(30, 23)))); // before the 30 days
        Assert.Equal(1, N(Single(Build("week"))["cycles"]));
        Assert.Equal(3, N(Single(Build("month"))["cycles"]));
        Assert.Equal(4, N(Single(Build("all"))["cycles"]));
    }

    [Fact]
    public void ATaskWithoutUsageInThePeriodHasNoRow()
    {
        Worker("a", "s-a");
        Env.Transcript("s-a.jsonl", Lines(Message("m1", At(3))));
        Add("b");
        Assert.Empty(Tasks(Build("week")));
        Assert.Single(Tasks(Build("month")));
    }

    [Fact]
    public void OneRowPerTaskAndModel()
    {
        Add("a", J("""{"sessions": {"planner": [{"session_id": "s-plan"}], "worker": [{"session_id": "s-work"}]}}"""));
        Env.Transcript("s-plan.jsonl", Lines(Message("m1", At(0, 2), model: "claude-opus-5-5")));
        Env.Transcript("s-work.jsonl", Lines(Message("m2", At(0, 3), inp: 10, output: 20, cacheRead: 30, cacheWrite: 40),
            Message("m3", At(0, 4), inp: 1, output: 2, cacheRead: 3, cacheWrite: 4)));
        var rows = Tasks(Build("week"));
        Assert.Equal(2, rows.Count);
        var sonnet = rows.First(r => (string)r["model"]! == "claude-sonnet-5-5");
        Assert.Equal(["a", "a", "task"], [(string)sonnet["id"]!, (string)sonnet["label"]!, (string)sonnet["kind"]!]);
        Assert.Equal([2L, 11L, 22L, 33L, 44L],
            [N(sonnet["cycles"]), N(sonnet["input"]), N(sonnet["output"]), N(sonnet["cache_read"]), N(sonnet["cache_write"])]);
        Assert.True(sonnet["cost"]!.GetValue<double>() > 0);
        Assert.Contains(rows, r => (string)r["model"]! == "claude-opus-5-5" && N(r["cycles"]) == 1 && (string)r["label"]! == "a");
    }

    [Fact]
    public void TheDesignerHasItsOwnRow()
    {
        Add("a", J("""{"sessions": {"planner": [{"session_id": "s-plan"}], "designer": [{"session_id": "s-design"}]}}"""));
        Env.Transcript("s-plan.jsonl", Lines(Message("m1", At(0, 2), inp: 10)));
        Env.Transcript("s-design.jsonl", Lines(Message("m2", At(0, 3), inp: 20)));
        var rows = Tasks(Build("week"));
        Assert.Equal(["task a 10", "designer a · дизайн 20"], rows.Select(r => $"{r["kind"]} {r["label"]} {N(r["input"])}"));
    }

    [Fact]
    public void AResumedSessionCountsAMessageOnce()
    {
        Add("a", J("""{"sessions": {"worker": [{"session_id": "s1"}, {"session_id": "s2"}]}}"""));
        Env.Transcript("s1.jsonl", Lines(Message("m1", At(0, 2))));
        Env.Transcript("s2.jsonl", Lines(Message("m1", At(0, 2)), Message("m2", At(0, 3))));
        var row = Single(Build("week"));
        Assert.Equal(2, N(row["cycles"]));
        Assert.Equal(2000, N(row["input"]));
    }

    [Fact]
    public void TheReviewerHasItsStepsAndItsOwnPrice()
    {
        Add("a");
        Directory.CreateDirectory(Path.Combine(Store.Runs, "a"));
        AiflowJson.Write(Path.Combine(Store.Runs, "a", "reviewer.json"), J($$$"""
            {"runs": [
              {"at": "{{{At(0, 2)}}}", "model": "deepseek-v4", "steps": 7, "input": 100, "output": 10, "cache_read": 50, "cache_write": 5, "cost": 0.25},
              {"at": "{{{At(0, 5)}}}", "model": "deepseek-v4", "steps": 3, "input": 1, "output": 1, "cache_read": 0, "cache_write": 0, "cost": 0.5},
              {"at": "{{{At(3)}}}", "model": "deepseek-v4", "steps": 99, "input": 9, "output": 9, "cache_read": 0, "cache_write": 0, "cost": 9}
            ]}
            """));
        var row = Single(Build("week"));
        Assert.Equal(
            """{"id":"a","label":"a·ревью","kind":"reviewer","model":"deepseek-v4·opencode","cycles":10,"input":101,"output":11,"cache_read":50,"cache_write":5,"cost":0.75}""",
            Compact(row));
    }

    [Fact]
    public void AReviewerRunWithCostZeroIsPricedFromItsTokens()
    {
        Add("a");
        Directory.CreateDirectory(Path.Combine(Store.Runs, "a"));
        AiflowJson.Write(Path.Combine(Store.Runs, "a", "reviewer.json"), J($$$"""
            {"runs": [{"at": "{{{At(0, 2)}}}", "model": "opencode-go/deepseek-v4.1-flash", "steps": 1, "input": 1000000, "output": 1000000, "cache_read": 0, "cache_write": 0, "cost": 0.0}]}
            """));
        Assert.Equal(0.75, Single(Build("week"))["cost"]!.GetValue<double>(), 6);
    }

    [Fact]
    public void TheCoordinatorHasARowPerModel()
    {
        Usage.TrackCoordinator(Store, "s-coord", "c1", Clock);
        Env.Transcript("s-coord.jsonl", Lines(Message("m1", At(0, 2), inp: 5, output: 6)));
        var row = Single(Build("week"));
        Assert.Equal("coordinator", (string)row["kind"]!);
        Assert.Equal("координатор", (string)row["label"]!);
        Assert.Null(row["id"]);
        Assert.Equal(6, N(row["output"]));
    }

    [Fact]
    public void AnUnknownModelIsUnpricedAndHasNullCost()
    {
        Worker("a", "s-a");
        Env.Transcript("s-a.jsonl", Lines(Message("m1", At(0, 2), model: "mystery-model")));
        var built = Build("week");
        Assert.Equal("""["mystery-model"]""", Compact(built["unpriced"]));
        Assert.Null(Single(built)["cost"]);
        Assert.Null(UsageReport.Totals(Tasks(built))["cost"]);
    }

    [Fact]
    public void HostedAntigravitySessionsAreIncludedWithPeriodFilterAndBuiltInCost()
    {
        var sid = "antigravity-a1b2c3d4";
        Worker("a", sid);
        HostedSessions.Write(new JsonObject
        {
            ["sid"] = sid,
            ["tool"] = "antigravity",
            ["format"] = HolderEvents.Format,
            ["model"] = "gemini-4-neon",
            ["status"] = HostedSessions.Idle,
        });
        JsonObject[] events =
        [
            new() { ["v"] = 1, ["seq"] = 1, ["at"] = At(0, 2), ["turn"] = 1, ["kind"] = "turn_start", ["model"] = "gemini-4-neon" },
            new() { ["v"] = 1, ["seq"] = 2, ["at"] = At(0, 2), ["turn"] = 1, ["kind"] = "usage", ["id"] = "1:usage", ["input"] = 12026, ["output"] = 51, ["reasoning"] = 217, ["cache_read"] = 0, ["cache_write"] = 0 },
            new() { ["v"] = 1, ["seq"] = 3, ["at"] = At(0, 2), ["turn"] = 1, ["kind"] = "usage", ["id"] = "1:usage", ["input"] = 37276, ["output"] = 279, ["reasoning"] = 921, ["cache_read"] = 20286, ["cache_write"] = 0 },
            new() { ["v"] = 1, ["seq"] = 4, ["at"] = At(0, 2), ["turn"] = 1, ["kind"] = "turn_end", ["reason"] = "stop" },
            new() { ["v"] = 1, ["seq"] = 5, ["at"] = At(10), ["turn"] = 2, ["kind"] = "turn_start", ["model"] = "gemini-4-neon" },
            new() { ["v"] = 1, ["seq"] = 6, ["at"] = At(10), ["turn"] = 2, ["kind"] = "usage", ["id"] = "2:usage", ["input"] = 28207, ["output"] = 106, ["reasoning"] = 43, ["cache_read"] = 12003, ["cache_write"] = 0 },
            new() { ["v"] = 1, ["seq"] = 7, ["at"] = At(10), ["turn"] = 2, ["kind"] = "turn_end", ["reason"] = "stop" },
        ];
        File.WriteAllText(HostedSessions.EventLog(sid), string.Concat(events.Select(e => AiflowJson.Line(e) + "\n")));

        var week = Build("week");
        var weekRow = Single(week);
        var expectedWeekCost = Math.Round((16990 * 3.0 + 1200 * 15.0 + 20286 * 0.15) / 1_000_000, 4);
        Assert.Equal("[]", Compact(week["unpriced"]));
        Assert.Equal([1L, 16990L, 1200L, 20286L, 0L],
            [N(weekRow["cycles"]), N(weekRow["input"]), N(weekRow["output"]), N(weekRow["cache_read"]), N(weekRow["cache_write"])]);
        Assert.Equal(expectedWeekCost, weekRow["cost"]!.GetValue<double>(), 6);
        Assert.Equal(expectedWeekCost, UsageReport.Totals(Tasks(week))["cost"]!.GetValue<double>(), 6);

        var month = Build("month");
        var monthRow = Single(month);
        var expectedMonthCost = Math.Round((33194 * 3.0 + 1349 * 15.0 + 32289 * 0.15) / 1_000_000, 4);
        Assert.Equal("[]", Compact(month["unpriced"]));
        Assert.Equal([2L, 33194L, 1349L, 32289L, 0L],
            [N(monthRow["cycles"]), N(monthRow["input"]), N(monthRow["output"]), N(monthRow["cache_read"]), N(monthRow["cache_write"])]);
        Assert.Equal(expectedMonthCost, monthRow["cost"]!.GetValue<double>(), 6);
    }

    [Fact]
    public void HostedAntigravitySessionsWithUnknownModelHaveNullCost()
    {
        var sid = "antigravity-e5f6a7b8";
        Worker("a", sid);
        HostedSessions.Write(new JsonObject
        {
            ["sid"] = sid,
            ["tool"] = "antigravity",
            ["format"] = HolderEvents.Format,
            ["model"] = "custom-unpriced-model",
            ["status"] = HostedSessions.Idle,
        });
        JsonObject[] events =
        [
            new() { ["v"] = 1, ["seq"] = 1, ["at"] = At(0, 2), ["turn"] = 1, ["kind"] = "turn_start", ["model"] = "custom-unpriced-model" },
            new() { ["v"] = 1, ["seq"] = 2, ["at"] = At(0, 2), ["turn"] = 1, ["kind"] = "usage", ["id"] = "1:usage", ["input"] = 1000, ["output"] = 100, ["cache_read"] = 0, ["cache_write"] = 0 },
            new() { ["v"] = 1, ["seq"] = 3, ["at"] = At(0, 2), ["turn"] = 1, ["kind"] = "turn_end", ["reason"] = "stop" },
        ];
        File.WriteAllText(HostedSessions.EventLog(sid), string.Concat(events.Select(e => AiflowJson.Line(e) + "\n")));

        var week = Build("week");
        Assert.Equal("""["custom-unpriced-model"]""", Compact(week["unpriced"]));
        Assert.Null(Single(week)["cost"]);
        Assert.Null(UsageReport.Totals(Tasks(week))["cost"]);
    }

    [Fact]
    public void TheTotalsSplitClaudeAndTheReviewer()
    {
        var totals = UsageReport.Totals(
        [
            J("""{"kind": "task", "input": 10, "output": 20, "cache_read": 60, "cache_write": 30, "cost": 1.5}"""),
            J("""{"kind": "coordinator", "input": 1, "output": 1, "cache_read": 0, "cache_write": 0, "cost": 0.25}"""),
            J("""{"kind": "reviewer", "input": 100, "output": 10, "cache_read": 300, "cache_write": 0, "cost": 0.5}"""),
        ]);
        Assert.Equal(
            """{"claude_tokens":62,"opencode_tokens":110,"opencode_tasks":1,"input":111,"output":31,"cache_read":360,"cache_write":30,"cache_percent":72,"cost":2.25}""",
            Compact(totals));
        Assert.Null(UsageReport.Totals([J("""{"kind": "task", "input": 0, "output": 5, "cache_read": 0, "cache_write": 0, "cost": 0}""")])["cache_percent"]);
        Assert.Null(UsageReport.Totals([])["cache_percent"]);
        Assert.Equal(0.0, UsageReport.Totals([])["cost"]!.GetValue<double>());
        Assert.Null(UsageReport.Totals([J("""{"kind": "task", "input": 10, "output": 5, "cache_read": 0, "cache_write": 0, "cost": null}""")])["cost"]);
        Assert.Equal(1.5, UsageReport.Totals([
            J("""{"kind": "task", "input": 10, "output": 5, "cache_read": 0, "cache_write": 0, "cost": null}"""),
            J("""{"kind": "task", "input": 10, "output": 5, "cache_read": 0, "cache_write": 0, "cost": 1.5}"""),
        ])["cost"]!.GetValue<double>());
    }

    [Fact]
    public void TheReportPutsTheDearestProjectFirstAndLeavesOutTheEmpty()
    {
        JsonObject Built(params double[] costs) => new()
        {
            ["tasks"] = new JsonArray([.. costs.Select((c, i) => (JsonNode?)J($$"""{"id": "t{{i}}", "label": "t{{i}}", "kind": "task", "model": "m", "cycles": 1, "input": 1, "output": 1, "cache_read": 0, "cache_write": 0, "cost": {{c.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}"""))]),
            ["unpriced"] = new JsonArray("x"),
        };
        var report = UsageReport.Report("bogus", null, [("cheap", "cheap"), ("dear", "dear"), ("none", "none")],
            [("cheap", "cheap", Built(0.5)), ("dear", "dear", Built(1, 3)), ("none", "none", Built())]);
        Assert.Equal("week", (string)report["period"]!);
        Assert.Null(report["since"]);
        Assert.Equal(3, ((JsonArray)report["projects"]!).Count);
        Assert.Equal("""["x"]""", Compact(report["unpriced"]));
        var rows = ((JsonArray)report["rows"]!).OfType<JsonObject>().ToList();
        Assert.Equal(["dear", "cheap"], rows.Select(r => (string)r["project"]!));
        Assert.Equal(["t1", "t0"], ((JsonArray)rows[0]["tasks"]!).Select(t => (string)t!["label"]!));
        Assert.Equal(4.5, report["totals"]!["cost"]!.GetValue<double>());
    }

    [Fact]
    public void ThePluginAgentHasARowOfItsOwn()
    {
        Add("a", J("""{"sessions": {"agent": [{"session_id": "s-agent"}], "worker": [{"session_id": "s-work"}]}}"""));
        Env.Transcript("s-agent.jsonl", Lines(Message("m1", At(0, 1), inp: 700, output: 70)));
        Env.Transcript("s-work.jsonl", Lines(Message("m2", At(0, 1))));
        var rows = Tasks(Build("week"));
        var agent = Assert.Single(rows, r => (string)r["kind"]! == "agent");
        Assert.Equal(("a · агент", 700L), ((string)agent["label"]!, N(agent["input"])));
        Assert.Equal([700L, 1000L], rows.Select(r => N(r["input"])).Order());
    }

    private JsonObject Build(string period) => UsageReport.Build(Store, period, null, Clock);

    private static List<JsonObject> Tasks(JsonObject built) => ((JsonArray)built["tasks"]!).OfType<JsonObject>().ToList();

    private static JsonObject Single(JsonObject built) => Assert.Single(Tasks(built));

    private void Worker(string tid, string sessionId) =>
        Add(tid, J($$$"""{"sessions": {"worker": [{"session_id": "{{{sessionId}}}"}]}}"""));

    private static string Lines(params string[] messages) => string.Join("\n", messages) + "\n";

    private static string Message(string id, string at, long inp = 1000, long output = 500, long cacheRead = 0, long cacheWrite = 0,
        string model = "claude-sonnet-5-5") =>
        new JsonObject
        {
            ["type"] = "assistant",
            ["timestamp"] = at,
            ["message"] = new JsonObject
            {
                ["id"] = id,
                ["model"] = model,
                ["role"] = "assistant",
                ["content"] = new JsonArray(),
                ["usage"] = new JsonObject
                {
                    ["input_tokens"] = inp,
                    ["output_tokens"] = output,
                    ["cache_read_input_tokens"] = cacheRead,
                    ["cache_creation_input_tokens"] = cacheWrite,
                },
            },
        }.ToJsonString();
}
