using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aiflow.Server.State;

namespace Aiflow.Server.Push;

/// <summary>Which events of the snapshots become notifications. It knows nothing about their texts or their delivery.</summary>
public static class PushEvents
{
    public const string Question = "question";
    public const string Plan = "plan";
    public const string Human = "human";
    public const string Failure = "failure";
    public const string Finished = "finished";
    public const string Queue = "queue";

    /// <summary>The groups that a user switches, each with its event kinds. A kind that is not here is never sent.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Groups = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        [Question] = ["needs_input", "plan_questions"],
        [Plan] = ["plan_ready", "plan_updated"],
        [Human] = ["needs_human", "base_red", "ci_no_runner", "amend_lost"],
        [Failure] = ["error", "after_merge_failed"],
        [Finished] = ["merged", "done", "answered", "goal_done", "batch_done"],
        [Queue] = ["paused", "unpaused", "foreign_comment"],
    };

    /// <summary>The groups of a new device: the events that wait for the user.</summary>
    public static readonly string[] Defaults = [Question, Plan, Human, Failure];

    /// <summary>An older event is news only while its task still waits for the user.</summary>
    public static readonly TimeSpan NewsAge = TimeSpan.FromMinutes(15);

    /// <summary>So many events of a project are remembered; a snapshot has the last 40.</summary>
    public const int MarkSize = 100;

    private static readonly Dictionary<string, string> ByKind =
        Groups.SelectMany(g => g.Value.Select(kind => (kind, g.Key))).ToDictionary(p => p.kind, p => p.Key, StringComparer.Ordinal);

    public static string? GroupOf(string kind) => ByKind.GetValueOrDefault(kind);

    /// <summary>The name of an event: the node gives it none.</summary>
    public static string HashOf(SnapshotEvent e) =>
        Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', e.At, e.Kind, e.Task, e.Text))).AsSpan(0, 16));

    /// <summary>
    /// The events of the project that are news, the oldest first, and its new mark. <paramref name="mark"/> has the hashes of
    /// the events seen before; null: the project is seen for the first time, and nothing is news. A mark of null in the
    /// answer: it does not change.
    /// </summary>
    public static (List<string>? Mark, List<SnapshotEvent> News) Look(
        IReadOnlyList<string>? mark, SnapshotProject project, DateTimeOffset now)
    {
        if (project.Failed)
        {
            return (null, []); // it has no events only because it could not be read
        }

        var hashes = new List<string>();
        var news = new List<SnapshotEvent>();
        var seen = new HashSet<string>(mark ?? [], StringComparer.Ordinal);
        var grown = mark is null;
        foreach (var e in project.Events.Reverse()) // the snapshot has the newest first
        {
            var hash = HashOf(e);
            hashes.Add(hash);
            if (!seen.Add(hash))
            {
                continue;
            }

            grown = true;
            if (mark is not null && IsNews(e, project, now))
            {
                news.Add(e);
            }
        }

        if (!grown)
        {
            return (null, news);
        }

        // what the snapshot still has goes last, so that it is never the part that is forgotten
        var next = (mark ?? []).Except(hashes, StringComparer.Ordinal).Concat(hashes.Distinct(StringComparer.Ordinal)).ToList();
        return (next[Math.Max(0, next.Count - Math.Max(MarkSize, hashes.Count))..], news);
    }

    private static bool IsNews(SnapshotEvent e, SnapshotProject project, DateTimeOffset now) =>
        (DateTimeOffset.TryParse(e.At, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) && now - at <= NewsAge)
        || (e.Task is { } task && project.Waiting.Contains(task));
}
