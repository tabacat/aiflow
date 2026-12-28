using System.Text.Json;
using System.Text.Json.Nodes;

namespace RecurringTasks.Tests;

public sealed class RecordStoreTests : IDisposable
{
    private readonly Bench _bench = new();

    public void Dispose() => _bench.Dispose();

    [Fact]
    public async Task What_is_written_is_read_again()
    {
        var id = await _bench.AddAsync();
        await _bench.AskAsync("PUT", $"records/{id}", new { name = "Полить цветы", project = Bench.Project, text = "Все", schedule = new { kind = "week", days = new[] { 1, 3 }, time = "10:00" } });
        await _bench.AskAsync("POST", $"records/{id}/run");
        var before = JsonSerializer.Serialize(_bench.Records.All);

        _bench.Start();

        Assert.Equal(before, JsonSerializer.Serialize(_bench.Records.All));
        Assert.Equal("Полить цветы", _bench.Records.Find(id)!.Name);
        Assert.Contains("\"schema\": 1", await File.ReadAllTextAsync(_bench.FilePath), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "damaged")]
    [InlineData("null", "damaged")]
    [InlineData("[]", "damaged")]
    [InlineData("""{"schema":1}""", "damaged")]
    [InlineData("""{"schema":1,"records":[null]}""", "damaged")]
    [InlineData("""{"schema":1,"records":[{"id":"a"}]}""", "damaged")]
    [InlineData("""{"schema":1,"records":[{"id":"a","name":"A","project":"p","text":"t","schedule":{"kind":"moon"}}]}""", "damaged")]
    [InlineData("""{"schema":1,"records":[{"id":"a","name":"A","project":"p","text":"","run":"agent","agent":{"plugin":"acme"},"schedule":{"kind":"week","days":[1],"time":"09:00"}}]}""", "damaged")]
    [InlineData("""{"schema":2,"records":"in another place"}""", "newer")]
    public async Task A_file_that_cannot_be_read_is_a_failed_start_with_its_path_and_stays(string text, string says)
    {
        await File.WriteAllTextAsync(_bench.FilePath, text);

        var error = Assert.Throws<InvalidDataException>(() => new RecordStore(_bench.Folder));

        Assert.Contains(_bench.FilePath, error.Message, StringComparison.Ordinal);
        Assert.Contains(says, error.Message, StringComparison.Ordinal);
        Assert.Equal(text, await File.ReadAllTextAsync(_bench.FilePath));
    }

    /// <summary>A file as the version 1.1.0 wrote it.</summary>
    [Fact]
    public async Task The_records_of_a_version_without_agents_are_usual_tasks()
    {
        await File.WriteAllTextAsync(_bench.FilePath, """
            {
              "schema": 1,
              "records": [
                {
                  "id": "0123456789ab",
                  "name": "Update the libraries",
                  "project": "webshop",
                  "text": "Update them all.",
                  "schedule": { "kind": "cron", "days": [], "cron": "0 9 * * *" },
                  "paused": false,
                  "run": "task",
                  "since": "2029-12-31T09:00:00+00:00",
                  "last": 1,
                  "runs": [
                    { "number": 1, "planned": "2029-12-31T09:00:00+00:00", "reason": "schedule", "at": "2029-12-31T09:00:00+00:00",
                      "project": "webshop", "task": "old", "queued_at": "2029-12-31T09:00:00+00:00", "state": "done", "ended": "2029-12-31T10:00:00+00:00", "tries": 0 }
                  ]
                }
              ]
            }
            """);
        _bench.Start();

        await _bench.LookAtAsync(1, "09:00");

        Assert.Equal("0123456789ab-2", Assert.Single(_bench.Aiflow.Asked).Key);
        Assert.Empty(_bench.Aiflow.Log.Skip(1)); // the finished task has no result to read
    }

    [Fact]
    public void The_entry_DLL_uses_only_the_contracts_of_its_rights()
    {
        var used = typeof(RecurringTasksPlugin).Assembly.GetReferencedAssemblies().Select(a => a.Name!).Where(n => n.StartsWith("Aiflow", StringComparison.Ordinal));
        Assert.Equal(["Aiflow.Plugin", "Aiflow.Plugin.Agents.Shared", "Aiflow.Plugin.Projects", "Aiflow.Plugin.Tab", "Aiflow.Plugin.Tasks", "Aiflow.Plugin.Tasks.Create"], used.Order(StringComparer.Ordinal));

        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "plugin.json")))!;
        Assert.Equal(["projects", "tasks.read", "tasks.create", "agents.shared", "tab"], manifest["rights"]!.AsArray().Select(r => (string?)r));
    }
}
