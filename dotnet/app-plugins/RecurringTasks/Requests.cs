using System.Security.Cryptography;
using System.Text.Json;
using Aiflow.Plugin.Agents.Shared;
using Aiflow.Plugin.Projects;
using Aiflow.Plugin.Tab;

namespace RecurringTasks;

/// <summary>
/// What the page asks for below <c>api/</c>. An error is a status with a <see cref="Problem"/>: the page has the words for its code.
/// </summary>
internal sealed class Requests(RecordStore records, Runner runner, IProjects projects, ISharedAgents agents, TimeProvider clock)
{
    private const int Shown = 5;

    public async Task<TabResponse> AnswerAsync(TabRequest request, CancellationToken cancellation)
    {
        try
        {
            return (request.Method, request.Path.Split('/')) switch
            {
                ("GET", ["state"]) => TabResponse.Json(await StateAsync(cancellation).ConfigureAwait(false)),
                ("POST", ["schedule"]) => Preview(request.Json<Schedule>()),
                ("POST", ["records"]) => await AddAsync(request.Json<Form>(), cancellation).ConfigureAwait(false),
                (_, ["records", var id, ..]) when records.Find(id) is null => Refuse(404, "gone"),
                ("GET", ["records", var id]) => await DetailAsync(id, cancellation).ConfigureAwait(false),
                ("PUT", ["records", var id]) => await ChangeAsync(id, request.Json<Form>(), cancellation).ConfigureAwait(false),
                ("DELETE", ["records", var id]) => records.Remove(id) ? new TabResponse { Status = 204 } : Refuse(404, "gone"),
                ("POST", ["records", var id, "pause"]) => await PauseAsync(id, cancellation).ConfigureAwait(false),
                ("POST", ["records", var id, "resume"]) => await ResumeAsync(id, cancellation).ConfigureAwait(false),
                ("POST", ["records", var id, "run"]) => await RunAsync(id, cancellation).ConfigureAwait(false),
                _ => TabResponse.NotFound(),
            };
        }
        catch (JsonException)
        {
            return Refuse(400, "json");
        }
    }

    private static TabResponse Refuse(int status, string code) => TabResponse.Json(new Problem(code), status);

    private async Task<object> StateAsync(CancellationToken cancellation)
    {
        var known = await projects.ListAsync(cancellation).ConfigureAwait(false);
        var offered = await agents.ListAsync(cancellation).ConfigureAwait(false);
        var rows = new List<object>();
        foreach (var record in records.All)
        {
            // the list has the reasons already; only what is not in it is asked for by its name
            var agent = record.What == TaskRecord.AgentRun ? offered.FirstOrDefault(a => Name(a) == record.Agent) : null;
            rows.Add(Row(record, agent is null ? await runner.ProblemAsync(record, cancellation).ConfigureAwait(false) : agent.Problem));
        }

        return new { Projects = known.Select(p => new { p.Id, p.Name }), Agents = offered, Records = rows };
    }

    private static AgentName Name(SharedAgent agent) => new(agent.Plugin, agent.Name);

    /// <summary>A record without its text: all texts together can be more than an answer may have.</summary>
    private object Row(TaskRecord record, string? problem)
    {
        var (now, zone) = (clock.GetUtcNow(), clock.LocalTimeZone);
        return new
        {
            record.Id,
            record.Name,
            record.Project,
            record.Schedule,
            record.Paused,
            Run = record.What,
            record.Agent,
            Problem = problem,
            Next = record.Paused || !record.Startable ? null : record.Schedule.Next(now, zone),
            Waits = record.Pending is not null || record.Due(now, zone) is not null,
            Last = record.Runs.LastOrDefault(),
        };
    }

    private async Task<TabResponse> DetailAsync(string id, CancellationToken cancellation, int status = 200)
    {
        if (records.Find(id) is not { } record)
        {
            return Refuse(404, "gone");
        }

        var problem = await runner.ProblemAsync(record, cancellation).ConfigureAwait(false);
        return TabResponse.Json(new { Record = Row(record, problem), record.Text, Runs = record.Runs.Reverse() }, status);
    }

    /// <summary>The next runs of a schedule that is not saved.</summary>
    private TabResponse Preview(Schedule? asked)
    {
        var (at, zone) = (clock.GetUtcNow(), clock.LocalTimeZone);
        var schedule = (asked ?? new Schedule()).Clean();
        if (schedule.Problem(at, zone) is { } wrong)
        {
            return Refuse(400, wrong);
        }

        var next = new List<DateTimeOffset>();
        while (next.Count < Shown && schedule.Next(at, zone) is { } run)
        {
            next.Add(run);
            at = run;
        }

        return TabResponse.Json(new { Next = next });
    }

    private async Task<TabResponse> AddAsync(Form? form, CancellationToken cancellation)
    {
        var now = clock.GetUtcNow();
        if (await WrongAsync(form, null, cancellation).ConfigureAwait(false) is { } wrong)
        {
            return Refuse(400, wrong);
        }

        var record = form!.On(new TaskRecord
        {
            Id = RandomNumberGenerator.GetHexString(12, lowercase: true),
            Name = string.Empty,
            Project = string.Empty,
            Text = string.Empty,
            Schedule = new Schedule(),
        }, now);
        return records.Add(record) ? await DetailAsync(record.Id, cancellation, 201).ConfigureAwait(false) : Refuse(409, "too_many");
    }

    private async Task<TabResponse> ChangeAsync(string id, Form? form, CancellationToken cancellation)
    {
        if (await WrongAsync(form, records.Find(id), cancellation).ConfigureAwait(false) is { } wrong)
        {
            return Refuse(400, wrong);
        }

        records.Update(id, r => form!.On(r, clock.GetUtcNow()));
        return await DetailAsync(id, cancellation).ConfigureAwait(false);
    }

    /// <summary>The first field that is wrong, or null. A record can keep a project and an agent that are gone.</summary>
    private async Task<string?> WrongAsync(Form? form, TaskRecord? old, CancellationToken cancellation)
    {
        if (form is null)
        {
            return "json";
        }

        if (form.What is not (TaskRecord.Task or TaskRecord.AgentRun) && form.What != old?.What)
        {
            return "agent";
        }

        if (form.What == TaskRecord.AgentRun && (form.Agent is null || (form.Agent != old?.Agent
            && (await agents.ListAsync(cancellation).ConfigureAwait(false)).All(a => Name(a) != form.Agent))))
        {
            return "agent";
        }

        if (form.Project is null || (form.Project != old?.Project
            && (await projects.ListAsync(cancellation).ConfigureAwait(false)).All(p => p.Id != form.Project)))
        {
            return "project";
        }

        return form.CleanName().Length is 0 or > TaskRecord.MaxName ? "name"
            : form.CleanText().Length > TaskRecord.MaxText || (form.CleanText().Length == 0 && form.What != TaskRecord.AgentRun) ? "text"
            : form.CleanSchedule().Problem(clock.GetUtcNow(), clock.LocalTimeZone);
    }

    /// <summary>A run without a task is dropped; the task in the queue goes on.</summary>
    private Task<TabResponse> PauseAsync(string id, CancellationToken cancellation)
    {
        records.Update(id, r => r.Paused ? r : r with { Paused = true, Runs = [.. r.Runs.Where(run => !run.Waits)] });
        return DetailAsync(id, cancellation);
    }

    private Task<TabResponse> ResumeAsync(string id, CancellationToken cancellation)
    {
        records.Update(id, r => r.Paused ? r with { Paused = false, Since = clock.GetUtcNow() } : r);
        return DetailAsync(id, cancellation);
    }

    private async Task<TabResponse> RunAsync(string id, CancellationToken cancellation)
    {
        var started = await runner.RunNowAsync(id, cancellation).ConfigureAwait(false);
        return started.Result switch
        {
            StartResult.Queued or StartResult.Refused => await DetailAsync(id, cancellation).ConfigureAwait(false), // the row says that it waits and why
            StartResult.Unfinished => TabResponse.Json(new Problem("unfinished", started.Task!.Project, started.Task.Id), 409),
            StartResult.NoProject => Refuse(409, "no_project"),
            StartResult.NoAgent => TabResponse.Json(new Problem("no_agent", Reason: started.Reason), 409),
            StartResult.Unknown => Refuse(409, "unknown"),
            _ => Refuse(409, "changed"),
        };
    }

    /// <summary>An error for the page: a field of the form or what is in the way, with the unfinished task or the reason of the agent.</summary>
    private sealed record Problem(string Code, string? Project = null, string? Task = null, string? Reason = null);

    /// <summary>What the user fills in.</summary>
    private sealed record Form(string? Name, string? Project, string? Text, Schedule? Schedule, string? Run, AgentName? Agent)
    {
        public string What => Run ?? TaskRecord.Task;

        public string CleanName() => string.Join(' ', (Name ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        public string CleanText() => (Text ?? string.Empty).Trim();

        public Schedule CleanSchedule() => (Schedule ?? new Schedule()).Clean();

        /// <summary>The record with these fields. Only a new schedule begins to count from now.</summary>
        public TaskRecord On(TaskRecord record, DateTimeOffset now)
        {
            var schedule = CleanSchedule();
            return record with
            {
                Name = CleanName(),
                What = What,
                Agent = What == TaskRecord.Task ? null : Agent,
                Project = Project!,
                Text = CleanText(),
                Schedule = schedule,
                Since = schedule.Same(record.Schedule) ? record.Since : now,
            };
        }
    }
}
