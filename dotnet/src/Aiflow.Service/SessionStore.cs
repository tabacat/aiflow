using System.Globalization;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Tools;
using Microsoft.Data.Sqlite;

namespace Aiflow.Service;

/// <summary>
/// The computed numbers of the Claude sessions in <c>&lt;home&gt;/aiflow.db</c> (SQLite, WAL), table
/// <c>session_meter</c>: a restarted service shows the context, cost and tokens at once instead of parsing every
/// transcript again. Cost and context share are not stored: they are derived from the usage per model at read time.
/// Only the service writes the database; <c>aiflow status</c> reads it (<see cref="SeedFrom"/>). A corrupt file is moved aside (<c>aiflow.db.bad</c>) and created again; a
/// database of a newer schema is left alone and the store is not used.
/// </summary>
public sealed class SessionStore : IDisposable
{
    /// <summary>The schema version in <c>PRAGMA user_version</c>.</summary>
    public const int SchemaVersion = 2;

    /// <summary>How long recorded <c>limit_samples</c> rows are kept before pruning.</summary>
    public static readonly TimeSpan LimitSampleRetention = TimeSpan.FromDays(90);

    private const double SampleDedupeThreshold = 0.05;

    /// <summary>The file name in the Takt home.</summary>
    public const string FileName = "takt.db";

    /// <summary>Legacy database file name migrated to <see cref="FileName"/> on first open.</summary>
    public const string LegacyFileName = "aiflow.db";

    private readonly SqliteConnection _db;
    private readonly object _gate = new();
    private DateTimeOffset _lastPrunedAt = DateTimeOffset.MinValue;

    private SessionStore(SqliteConnection db) => _db = db;

    /// <summary>The path of the database in <paramref name="home"/>.</summary>
    public static string PathIn(string home) => Path.Combine(home, FileName);

    /// <summary>Renames <c>aiflow.db</c> (and WAL/SHM sidecars) to <c>takt.db</c> when <c>takt.db</c> does not yet exist.</summary>
    public static void MigrateDbIfNeeded(string home)
    {
        var fresh = Path.Combine(home, FileName);
        var legacy = Path.Combine(home, LegacyFileName);
        if (File.Exists(fresh) || !File.Exists(legacy))
        {
            return;
        }

        try
        {
            File.Move(legacy, fresh);
            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                var oldSidecar = legacy + suffix;
                var newSidecar = fresh + suffix;
                if (File.Exists(oldSidecar) && !File.Exists(newSidecar))
                {
                    File.Move(oldSidecar, newSidecar);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // fall through to normal open
        }
    }

    /// <summary>
    /// Opens or creates the database of <paramref name="home"/>. Null: the store is not used (a newer schema, or the file
    /// cannot be opened even after it was moved aside); <paramref name="log"/> gets one line about it.
    /// </summary>
    public static SessionStore? Open(string home, Action<string> log)
    {
        MigrateDbIfNeeded(home);
        var path = PathIn(home);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            SqliteConnection? db = null;
            try
            {
                Directory.CreateDirectory(home);
                db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
                db.Open();
                var version = Convert.ToInt64(Scalar(db, "PRAGMA user_version;"), CultureInfo.InvariantCulture);
                if (version > SchemaVersion)
                {
                    log($"{FileName}: schema {version} is newer than {SchemaVersion}, the session numbers are not stored");
                    db.Dispose();
                    return null;
                }

                Exec(db, "PRAGMA journal_mode=WAL;");
                Exec(db, """
                    CREATE TABLE IF NOT EXISTS session_meter (
                        session_id TEXT PRIMARY KEY,
                        file_key TEXT NOT NULL,
                        models TEXT NOT NULL,
                        last_model TEXT NULL,
                        last_input INTEGER NOT NULL,
                        tokens INTEGER NOT NULL,
                        measured_at TEXT NOT NULL
                    );
                    """);
                Exec(db, """
                    CREATE TABLE IF NOT EXISTS limit_samples (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        provider TEXT NOT NULL,
                        account TEXT NULL,
                        plan TEXT NULL,
                        window TEXT NOT NULL,
                        resets_at TEXT NOT NULL,
                        duration_minutes INTEGER NULL,
                        used_percent REAL NOT NULL,
                        fetched_at TEXT NOT NULL
                    );
                    """);
                Exec(db, "CREATE INDEX IF NOT EXISTS idx_limit_samples_fetched_at ON limit_samples (fetched_at);");
                Exec(db, "CREATE INDEX IF NOT EXISTS idx_limit_samples_window ON limit_samples (provider, window, resets_at);");
                Exec(db, $"PRAGMA user_version={SchemaVersion};");
                // most damage of the pages comes back as rows of the check, not as an error
                if (Scalar(db, "PRAGMA quick_check;") is not "ok" and var check)
                {
                    throw new SqliteException($"quick_check: {check}", 11); // SQLITE_CORRUPT
                }

                return new SessionStore(db);
            }
            catch (SqliteException e)
            {
                db?.Dispose();
                if (attempt > 0)
                {
                    log($"{FileName}: cannot be opened ({e.Message}), the session numbers are not stored");
                    return null;
                }

                log($"{FileName}: unreadable ({e.Message}), moved to {FileName}.bad and created again");
                MoveAside(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                db?.Dispose();
                log($"{FileName}: cannot be opened ({e.Message}), the session numbers are not stored");
                return null;
            }
        }

        return null;
    }

    /// <summary>Every stored session: its file key and totals (null totals: the session had no usage).</summary>
    public List<(string SessionId, string Key, MeterTotals? Totals)> All()
    {
        var rows = new List<(string, string, MeterTotals?)>();
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT session_id, file_key, models, last_model, last_input, tokens FROM session_meter;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var models = AiflowJson.TryParse(reader.GetString(2), out var node) ? node as JsonObject : null;
                MeterTotals? totals = models is { Count: > 0 }
                    ? new MeterTotals(models, reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4), reader.GetInt64(5))
                    : null;
                rows.Add((reader.GetString(0), reader.GetString(1), totals));
            }
        }

        return rows;
    }

    /// <summary>Stores one computed session (an upsert).</summary>
    public void Save(string sessionId, MeterRow row, TimeProvider clock)
    {
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO session_meter (session_id, file_key, models, last_model, last_input, tokens, measured_at)
                VALUES ($id, $key, $models, $model, $input, $tokens, $at)
                ON CONFLICT(session_id) DO UPDATE SET file_key = excluded.file_key, models = excluded.models,
                    last_model = excluded.last_model, last_input = excluded.last_input, tokens = excluded.tokens,
                    measured_at = excluded.measured_at;
                """;
            cmd.Parameters.AddWithValue("$id", sessionId);
            cmd.Parameters.AddWithValue("$key", row.Key);
            cmd.Parameters.AddWithValue("$models", row.Totals?.Models.ToJsonString() ?? "{}");
            cmd.Parameters.AddWithValue("$model", (object?)row.Totals?.LastModel ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$input", row.Totals?.LastInput ?? 0);
            cmd.Parameters.AddWithValue("$tokens", row.Totals?.Tokens ?? 0);
            cmd.Parameters.AddWithValue("$at", Time.Iso(clock));
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Appends fresh limit window snapshots to <c>limit_samples</c>, skipping consecutive snapshots for the same
    /// <c>(provider, window)</c> whose <c>resets_at</c> is within 60 s and <c>used_percent</c> changed by less than 0.05.
    /// Periodically prunes samples older than <see cref="LimitSampleRetention"/>.
    /// </summary>
    public void RecordLimitSamples(IEnumerable<LimitSample> samples, DateTimeOffset now)
    {
        var list = samples as IReadOnlyList<LimitSample> ?? samples.ToList();
        if (list.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_lastPrunedAt == DateTimeOffset.MinValue || now - _lastPrunedAt >= TimeSpan.FromDays(1))
            {
                PruneLimitSamplesLocked(now);
                _lastPrunedAt = now;
            }

            using var tx = _db.BeginTransaction();
            foreach (var sample in list)
            {
                if (IsDuplicateSampleLocked(sample))
                {
                    continue;
                }

                using var cmd = _db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO limit_samples (provider, account, plan, window, resets_at, duration_minutes, used_percent, fetched_at)
                    VALUES ($provider, $account, $plan, $window, $resetsAt, $durationMinutes, $usedPercent, $fetchedAt);
                    """;
                cmd.Parameters.AddWithValue("$provider", sample.Provider);
                cmd.Parameters.AddWithValue("$account", (object?)sample.Account ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$plan", (object?)sample.Plan ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$window", sample.Window);
                cmd.Parameters.AddWithValue("$resetsAt", Time.Iso(sample.ResetsAt.ToUniversalTime()));
                cmd.Parameters.AddWithValue("$durationMinutes", (object?)sample.DurationMinutes ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$usedPercent", sample.UsedPercent);
                cmd.Parameters.AddWithValue("$fetchedAt", Time.Iso(sample.FetchedAt.ToUniversalTime()));
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    /// <summary>Reads recorded limit snapshots with <c>fetched_at &gt;= since</c>, oldest first.</summary>
    public IReadOnlyList<LimitSample> ReadLimitSamples(DateTimeOffset since)
    {
        var rows = new List<LimitSample>();
        var cutoff = Time.Iso(since.ToUniversalTime());
        lock (_gate)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT provider, account, plan, window, resets_at, duration_minutes, used_percent, fetched_at
                FROM limit_samples
                WHERE fetched_at >= $since
                ORDER BY fetched_at ASC, id ASC;
                """;
            cmd.Parameters.AddWithValue("$since", cutoff);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var resetsAt = Time.ParseIso(reader.GetString(4));
                var fetchedAt = Time.ParseIso(reader.GetString(7));
                if (resetsAt is not { } r || fetchedAt is not { } f)
                {
                    continue;
                }

                rows.Add(new LimitSample(
                    reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetString(3),
                    r,
                    reader.IsDBNull(5) ? null : reader.GetInt32(5),
                    reader.GetDouble(6),
                    f));
            }
        }

        return rows;
    }

    /// <summary>Deletes recorded limit snapshots older than <see cref="LimitSampleRetention"/> relative to <paramref name="now"/>.</summary>
    public int PruneLimitSamples(DateTimeOffset now)
    {
        lock (_gate)
        {
            var deleted = PruneLimitSamplesLocked(now);
            _lastPrunedAt = now;
            return deleted;
        }
    }

    private bool IsDuplicateSampleLocked(LimitSample sample)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = """
            SELECT account, resets_at, used_percent
            FROM limit_samples
            WHERE provider = $provider AND window = $window
            ORDER BY id DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$provider", sample.Provider);
        cmd.Parameters.AddWithValue("$window", sample.Window);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return false;
        }

        var prevAccount = reader.IsDBNull(0) ? null : reader.GetString(0);
        if (!string.Equals(prevAccount, sample.Account, StringComparison.Ordinal))
        {
            return false;
        }

        var prevResets = Time.ParseIso(reader.GetString(1));
        var prevUsed = reader.GetDouble(2);
        return prevResets is { } pr
            && (sample.ResetsAt - pr).Duration() <= LimitWindowLength.SameWindow
            && Math.Abs(sample.UsedPercent - prevUsed) < SampleDedupeThreshold;
    }

    private int PruneLimitSamplesLocked(DateTimeOffset now)
    {
        var cutoff = Time.Iso((now - LimitSampleRetention).ToUniversalTime());
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "DELETE FROM limit_samples WHERE fetched_at < $cutoff;";
        cmd.Parameters.AddWithValue("$cutoff", cutoff);
        return cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// <see cref="SeedMeter"/> for a command beside the running service: the database of <paramref name="home"/> is opened
    /// read only and never created or repaired. Without it (no file, a newer schema, an error) nothing is seeded, and the
    /// command parses the transcripts itself.
    /// </summary>
    public static int SeedFrom(string home)
    {
        var path = PathIn(home);
        if (!File.Exists(path))
        {
            return 0;
        }

        try
        {
            var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            using var store = new SessionStore(db);
            db.Open();
            var version = Convert.ToInt64(Scalar(db, "PRAGMA user_version;"), CultureInfo.InvariantCulture);
            return version is >= 1 and <= SchemaVersion ? store.SeedMeter() : 0;
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>Puts every stored session into the meter cache: a row stands until its transcript files change.</summary>
    public int SeedMeter()
    {
        var rows = All();
        foreach (var (sid, key, totals) in rows)
        {
            SessionMeter.Seed(sid, key, totals);
        }

        return rows.Count;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _db.Dispose();
        }
    }

    private static void MoveAside(string path)
    {
        try
        {
            foreach (var suffix in (string[])["-wal", "-shm"])
            {
                if (File.Exists(path + suffix))
                {
                    File.Delete(path + suffix);
                }
            }

            if (File.Exists(path))
            {
                File.Move(path, path + ".bad", overwrite: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static object? Scalar(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
