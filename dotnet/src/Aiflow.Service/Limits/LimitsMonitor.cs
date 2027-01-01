using System.Globalization;
using System.Text.Json.Nodes;
using Aiflow.Core;
using Aiflow.Core.CliTools;
using Aiflow.Server.Panel;
using Aiflow.Tools.Sessions;
using static Aiflow.Core.Lang;

namespace Aiflow.Service.Limits;

/// <summary>
/// The usage limits of the service: while Claude Code is enabled, the Claude windows that the holder sessions saw
/// (<see cref="ClaudeSnapshot"/>) and the Claude usage endpoint (<see cref="ClaudeUsage"/>, with
/// <c>claude_usage_poll</c> on), the opencode Go usage, while Codex is enabled and found what Codex tells
/// (<see cref="CodexUsage"/>), and while Antigravity CLI is enabled and found what Antigravity tells
/// (<see cref="AntigravityUsage"/>). The fetches run beside the loop, each in its
/// own slot: at most every 5 min, at once on a refresh (opencode also after a key change), never two of one kind at a
/// time. The Claude value shown is merged per window from the poll and the snapshot (<see cref="Choose"/>) and goes down
/// within one window only after a redeemed limit reset (<see cref="ClaudeSnapshot.WasReset"/>). A Codex window is the
/// newest value of the last good read and of the sessions after it; a failed read changes nothing. Each round
/// (<see cref="Tick"/>) it notifies once per provider, window, reset and state (high, pace, out), again after a redeemed
/// reset, and, with <c>limits_on_exhausted: pause</c>, pauses every project of the service until the Claude reset. It
/// also keeps the holds of <c>limits_approval</c> (<see cref="LimitHolds"/>): the queues, the reviews and the waiting
/// messages read them from their file. A Codex or Antigravity account without limits (an API key / ADC / PAYG) ends its
/// holds.
/// </summary>
public sealed class LimitsMonitor : IPanelLimits
{
    /// <summary>A drop in used_percent larger than this within one window indicates a redeemed limit reset.</summary>
    public const double DipPoints = 5;

    /// <summary>Whether <paramref name="now"/> dropped enough below <paramref name="before"/> to indicate a redeemed limit reset.</summary>
    public static bool WasReset(double before, double now) => before - now > DipPoints;

    /// <summary>The cadence of plugin limit fetches.</summary>
    public static readonly TimeSpan FetchEvery = TimeSpan.FromMinutes(5);

    /// <summary>Two reset times within this span are the same window.</summary>
    public static readonly TimeSpan SameWindow = LimitHolds.SameWindow;

    /// <summary>How long the number of the waiting tasks is kept: the panel asks for the limits every few seconds.</summary>
    private static readonly TimeSpan CountEvery = TimeSpan.FromSeconds(5);

    private readonly object _lock = new();
    private readonly HashSet<string> _told = new(StringComparer.Ordinal);
    private readonly ServiceSeams _seams;
    private readonly string _home;
    private readonly Func<IReadOnlyList<string>> _roots;
    private readonly Action<string> _hurry;
    private readonly Func<string?> _link;
    private readonly Action<Action> _run;
    private readonly Action<string> _log;
    private readonly Action _holdsChanged;
    private readonly Func<SessionStore?>? _sessionStore;
    private string? _pausedUntil;
    private (DateTimeOffset At, Dictionary<string, int> Tasks)? _waiting;

    // the use per provider and window at the last round: a fall makes its notifications and pause due again
    private readonly Dictionary<string, double> _acted = new(StringComparer.Ordinal);

    /// <param name="seams">The clock and notifications.</param>
    /// <param name="home">The aiflow home.</param>
    /// <param name="roots">The projects of the service: a pause goes to each.</param>
    /// <param name="hurry">Passes a project at once (the pause applies without waiting for the round).</param>
    /// <param name="link">The address of a click on a notification: the panel.</param>
    /// <param name="run">Runs the fetch beside the loop; null: the thread pool.</param>
    /// <param name="log">A line of the service log.</param>
    /// <param name="holdsChanged">A subscription started or stopped to wait for the user.</param>
    /// <param name="sessionStore">Optional accessor for the SQLite session store used to record and read limit samples.</param>
    public LimitsMonitor(ServiceSeams seams, string home, Func<IReadOnlyList<string>> roots, Action<string> hurry,
        Func<string?> link, Action<Action>? run = null, Action<string>? log = null, Action? holdsChanged = null,
        Func<SessionStore?>? sessionStore = null)
    {
        _seams = seams;
        _home = home;
        _roots = roots;
        _hurry = hurry;
        _link = link;
        _run = run ?? (work => ThreadPool.QueueUserWorkItem(_ => work()));
        _log = log ?? (_ => { });
        _holdsChanged = holdsChanged ?? (() => { });
        _sessionStore = sessionStore;
    }

    private DateTimeOffset Now => _seams.Clock.GetUtcNow();

    /// <inheritdoc/>
    public JsonNode? Limits() => WithHolds(Compute(GlobalSettings.Read(_home)));

    /// <inheritdoc/>
    public IReadOnlyList<LimitSample> Samples(DateTimeOffset since)
    {
        try
        {
            return _sessionStore?.Invoke()?.ReadLimitSamples(since) ?? [];
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException)
        {
            _log($"{SessionStore.FileName}: {e.Message}");
            return [];
        }
    }

    /// <summary>One round: due plugin fetches, holds, notifications and pause.</summary>
    public void Tick()
    {
        var settings = GlobalSettings.Read(_home);
        AskPlugins(force: false, inline: false);
        var limits = Compute(settings);
        var held = Hold(limits);
        List<string> pluginNoLimits;
        lock (_lock)
        {
            pluginNoLimits = [.. _pluginLimits.Values.SelectMany(m => m.Values)
                .Where(p => p.Reason == LimitReasons.NoLimits)
                .Select(p => p.Id)];
        }

        foreach (var pid in pluginNoLimits)
        {
            EndPluginHold(pid);
        }

        Act(limits, settings, held);
    }

    /// <summary>
    /// <c>allow_limit</c>, the permission of the user: the windows he saw are allowed until their reset, for every
    /// project at once. Throws <see cref="IOException"/> when the file of the holds is busy.
    /// </summary>
    public void Allow(string provider, IEnumerable<string> windows)
    {
        if (LimitHolds.Allow(provider, windows, _home) is not { Count: > 0 } lifted)
        {
            return;
        }

        _log($"лимит {Subscriptions.Name(provider)}: работа разрешена до сброса ({string.Join(", ", lifted)})");
        _holdsChanged();
        foreach (var root in _roots())
        {
            _hurry(root);
        }
    }

    // the holds of the current use; → those that started now
    private IReadOnlyList<LimitHolds.Started> Hold(JsonObject limits)
    {
        try
        {
            var before = HeldWindows();
            var change = LimitHolds.Update(limits, GlobalSettings.ReadApproval(_home), Now, _home);
            if (change.Damaged)
            {
                _log("пауза по лимиту: файл limits/approval.json повреждён, записан заново по текущему расходу");
            }

            foreach (var hold in change.New)
            {
                _log($"лимит {Subscriptions.Name(hold.Provider)}: порог достигнут, новые ходы ждут разрешения");
            }

            if (HeldWindows() != before)
            {
                _holdsChanged();
            }

            return change.New;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log($"пауза по лимиту не записана: {e.Message}");
            return [];
        }
    }

    // the held windows without their use, which changes all the time
    private string HeldWindows() => string.Join(' ', LimitHolds.Read(_home)
        .SelectMany(hold => ((JsonObject)hold.Value!["windows"]!).Select(w => $"{hold.Key}/{w.Key}")).Order(StringComparer.Ordinal));

    // a redeemed reset ends the permission of the window as its usual reset does, but keeps the reset time
    private void Forget(string provider, string window)
    {
        try
        {
            LimitHolds.Forget(provider, window, _home);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log($"разрешение по лимиту не снято после сброса: {e.Message}");
        }
    }

    // holds: [ { provider, name, at, windows: [ { id, used_percent, threshold_percent, resets_at } ], waiting } ]
    private JsonObject WithHolds(JsonObject limits)
    {
        var holds = new JsonArray();
        var waiting = new Dictionary<string, int>();
        var file = LimitHolds.Read(_home);
        if (file.Count > 0)
        {
            waiting = Waiting();
        }

        foreach (var provider in Subscriptions.AllProviders().Select(s => s.Id).Where(file.ContainsKey))
        {
            var windows = (JsonObject)file[provider]!["windows"]!;
            holds.Add(new JsonObject
            {
                ["provider"] = provider,
                ["name"] = Subscriptions.Name(provider),
                ["at"] = file[provider]!["at"]?.DeepClone(),
                ["windows"] = new JsonArray([.. Subscriptions.Find(provider)!.Windows.Where(windows.ContainsKey).Select(id =>
                {
                    var w = new JsonObject { ["id"] = id };
                    foreach (var key in new[] { "used_percent", "threshold_percent", "resets_at" })
                    {
                        w[key] = windows[id]![key]?.DeepClone();
                    }

                    return (JsonNode?)w;
                })]),
                ["waiting"] = waiting.GetValueOrDefault(provider),
            });
        }

        limits["holds"] = holds;
        return limits;
    }

    // how many tasks of all projects wait for each subscription (limit_hold, written by the queues)
    private Dictionary<string, int> Waiting()
    {
        lock (_lock)
        {
            if (_waiting is { } known && (Now - known.At).Duration() < CountEvery)
            {
                return known.Tasks;
            }
        }

        var counts = new Dictionary<string, int>();
        foreach (var root in _roots())
        {
            try
            {
                foreach (var t in new Store(root, _seams.Clock).Tasks())
                {
                    if (TaskStates.HeldBy(t) is { } provider)
                    {
                        counts[provider] = counts.GetValueOrDefault(provider) + 1;
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or AiflowError)
            {
                // the folder of the project is not there: it has no waiting tasks
            }
        }

        lock (_lock)
        {
            _waiting = (Now, counts);
        }

        return counts;
    }

    /// <summary>
    /// <c>refresh_limits</c>: queries enabled CLI plugins with limits now (on this thread); → the limits.
    /// </summary>
    public JsonObject Refresh()
    {
        var settings = GlobalSettings.Read(_home);
        AskPlugins(force: true, inline: true);
        return WithHolds(Compute(settings));
    }

    /// <summary>
    /// The key was set or deleted: clears cached limits for key-backed plugins and refreshes them at once.
    /// </summary>
    public void KeyChanged()
    {
        lock (_lock)
        {
            foreach (var d in Core.CliTools.CliRegistry.Current.Enabled.Where(d => d.Limits?.RequiresKeyFile is { Length: > 0 }))
            {
                _pluginLimits.Remove(d.PluginId);
                _pluginAskedAt.Remove(d.PluginId);
                _pluginKeyGen[d.PluginId] = _pluginKeyGen.GetValueOrDefault(d.PluginId) + 1;
            }
        }

        AskPlugins(force: true, inline: false);
    }

    private JsonObject Compute(GlobalSettings.Values settings)
    {
        List<ProviderData> providers = [];
        MergePluginProviders(providers);
        return LimitStates.Limits(providers, Now, settings.WarnPercent);
    }

    private readonly Dictionary<string, Dictionary<string, ProviderData>> _pluginLimits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _pluginAskedAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _pluginKeyGen = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pluginReading = new(StringComparer.Ordinal);

    private void AskPlugins(bool force, bool inline)
    {
        var bridge = Core.CliTools.CliBridge.Current;
        if (bridge is null)
        {
            return;
        }

        var toolsConfig = GlobalSettings.ReadTools(_home);
        var activePlugins = new HashSet<string>(StringComparer.Ordinal);
        var toRun = new List<CliDescriptor>();

        foreach (var d in Core.CliTools.CliRegistry.Current.Enabled)
        {
            if (d.Limits is null || Core.CliTools.CliToolConfig.Enabled(toolsConfig, d.CliId) == false)
            {
                continue;
            }

            activePlugins.Add(d.PluginId);
            lock (_lock)
            {
                var now = Now;
                if (_pluginReading.Contains(d.PluginId)
                    || (!force && _pluginAskedAt.TryGetValue(d.PluginId, out var askedAt) && now - askedAt < FetchEvery))
                {
                    continue;
                }

                _pluginReading.Add(d.PluginId);
                _pluginAskedAt[d.PluginId] = now;
            }

            toRun.Add(d);
        }

        lock (_lock)
        {
            foreach (var stale in _pluginLimits.Keys.Where(k => !activePlugins.Contains(k)).ToList())
            {
                _pluginLimits.Remove(stale);
                _pluginAskedAt.Remove(stale);
            }
        }

        foreach (var d in toRun)
        {
            if (inline)
            {
                PluginLimitsFinish(bridge, d);
            }
            else
            {
                var captured = d;
                _run(() => PluginLimitsFinish(bridge, captured));
            }
        }
    }

    private void PluginLimitsFinish(ICliPluginBridge bridge, CliDescriptor d)
    {
        var lim = d.Limits!;
        int keyGen;
        lock (_lock)
        {
            keyGen = _pluginKeyGen.GetValueOrDefault(d.PluginId);
        }

        JsonObject? res = null;
        string? rpcError = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var payload = new JsonObject
            {
                ["home"] = _home,
                ["poll_api"] = GlobalSettings.Read(_home).ClaudeUsagePoll,
            };
            res = bridge.CallAsync(d.PluginId, "cli.limits", payload, cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            rpcError = e is AiflowError ? e.Message : e.GetType().Name;
        }

        var dropHolds = new List<string>();
        var samplesToRecord = new List<LimitSample>();
        var retryForKeyChange = false;
        lock (_lock)
        {
            _pluginReading.Remove(d.PluginId);
            if (_pluginKeyGen.GetValueOrDefault(d.PluginId) != keyGen)
            {
                _pluginAskedAt.Remove(d.PluginId);
                retryForKeyChange = true;
            }
            else if (res is null)
            {
                // Plugin runner not started yet (no RPC error): do not throttle for FetchEvery so the next tick polls once it is ready.
                if (rpcError is null)
                {
                    _pluginAskedAt.Remove(d.PluginId);
                    return;
                }

                _pluginLimits.TryGetValue(d.PluginId, out var errPrevMap);
                if (errPrevMap is { Count: > 0 })
                {
                    var updated = new Dictionary<string, ProviderData>(StringComparer.Ordinal);
                    foreach (var (pid, prev) in errPrevMap)
                    {
                        updated[pid] = prev with { Status = "error", Reason = LimitReasons.Network };
                    }

                    _pluginLimits[d.PluginId] = updated;
                }

                return;
            }
            else
            {
                _pluginLimits.TryGetValue(d.PluginId, out var prevMap);
                prevMap ??= new Dictionary<string, ProviderData>(StringComparer.Ordinal);

                var nextMap = new Dictionary<string, ProviderData>(StringComparer.Ordinal);
                var primaryState = JsonRead.AsString(res["state"]) ?? LimitReasons.Unavailable;
                prevMap.TryGetValue(lim.Provider, out var prevPrimary);
                var primary = ParsePluginProvider(d, lim.Provider, lim.Name, lim.SourceLabel ?? d.Name, res, prevPrimary);
                nextMap[lim.Provider] = primary;

                var seenExtra = new HashSet<string>(StringComparer.Ordinal);
                if (res["additional_providers"] is JsonArray extras)
                {
                    foreach (var item in extras.OfType<JsonObject>())
                    {
                        var extraId = JsonRead.AsString(item["provider"]);
                        if (extraId is not { Length: > 0 } || extraId == lim.Provider)
                        {
                            continue;
                        }

                        var extraDesc = lim.ExtraProviders?.FirstOrDefault(e => e.Provider == extraId);
                        var extraName = extraDesc?.Name ?? extraId;
                        prevMap.TryGetValue(extraId, out var prevExtra);
                        var extraData = ParsePluginProvider(d, extraId, extraName, lim.SourceLabel ?? d.Name, item, prevExtra);
                        nextMap[extraId] = extraData;
                        seenExtra.Add(extraId);
                        if (extraData.Reason == LimitReasons.NoLimits)
                        {
                            dropHolds.Add(extraId);
                        }
                    }
                }

                if (primaryState == LimitReasons.NoLimits)
                {
                    dropHolds.Add(lim.Provider);
                    foreach (var extra in lim.ExtraProviders ?? [])
                    {
                        dropHolds.Add(extra.Provider);
                    }
                }
                else if (primaryState == "ok")
                {
                    foreach (var extra in lim.ExtraProviders ?? [])
                    {
                        if (!seenExtra.Contains(extra.Provider))
                        {
                            dropHolds.Add(extra.Provider);
                        }
                    }
                }
                else if (primary.Status == "error")
                {
                    // Transient error on primary: preserve prior extra provider windows too
                    foreach (var (pid, prev) in prevMap)
                    {
                        if (pid != lim.Provider && !nextMap.ContainsKey(pid))
                        {
                            nextMap[pid] = prev with { Status = "error", Reason = primary.Reason };
                        }
                    }
                }

                _pluginLimits[d.PluginId] = nextMap;
                CollectActiveSamples(nextMap.Values, Now, samplesToRecord);
            }
        }

        if (samplesToRecord.Count > 0)
        {
            RecordSamples(samplesToRecord, Now);
        }

        if (retryForKeyChange)
        {
            AskPlugins(force: true, inline: false);
            return;
        }

        foreach (var pid in dropHolds.Distinct(StringComparer.Ordinal))
        {
            EndPluginHold(pid);
        }
    }

    private static void CollectActiveSamples(IEnumerable<ProviderData> providers, DateTimeOffset now, List<LimitSample> dest)
    {
        foreach (var p in providers)
        {
            if (p.Status != "ok" || p.FetchedAt is not { } fetchedAt)
            {
                continue;
            }

            foreach (var w in p.Windows)
            {
                if (w.NotStarted || w.ResetsAt is not { } resetsAt || resetsAt <= fetchedAt || resetsAt <= now)
                {
                    continue;
                }

                dest.Add(new LimitSample(
                    p.Id,
                    p.Account,
                    p.Plan,
                    w.Id,
                    resetsAt,
                    w.DurationMinutes,
                    Math.Clamp(w.UsedPercent, 0, 100),
                    fetchedAt));
            }
        }
    }

    private void RecordSamples(IReadOnlyList<LimitSample> samples, DateTimeOffset now)
    {
        try
        {
            _sessionStore?.Invoke()?.RecordLimitSamples(samples, now);
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException)
        {
            _log($"{SessionStore.FileName}: {e.Message}");
        }
    }

    private ProviderData ParsePluginProvider(
        CliDescriptor d,
        string providerId,
        string providerName,
        string sourceLabel,
        JsonObject res,
        ProviderData? prev)
    {
        var state = JsonRead.AsString(res["state"]) ?? LimitReasons.Unavailable;
        var ok = state == "ok";
        var isError = state is LimitReasons.Unavailable or LimitReasons.Network or LimitReasons.BadResponse
            or LimitReasons.Unauthorized or LimitReasons.NotCovered or LimitReasons.RateLimited;
        var status = ok ? "ok" : isError ? "error" : "no_data";
        var reason = ok ? null : state;
        var complete = JsonRead.Truthy(res["complete"]);
        var note = JsonRead.AsString(res["note"]);
        var rawAccount = JsonRead.AsString(res["account_id"]);
        var rawUser = JsonRead.AsString(res["user_id"]);
        var account = rawUser is { Length: > 0 }
            ? SubscriptionAccount.Of(providerId, rawAccount, rawUser)
            : SubscriptionAccount.Of(providerId, rawAccount);
        var source = JsonRead.AsString(res["source"]) is { Length: > 0 } customSource
            ? customSource
            : $"plugin:{d.PluginId}";
        var resolvedSourceLabel = JsonRead.AsString(res["source_label"]) is { Length: > 0 } customLabel
            ? customLabel
            : sourceLabel;

        var windows = new List<LimitWindowData>();
        foreach (var w in (res["windows"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (JsonRead.AsString(w["key"]) is not { Length: > 0 } wKey)
            {
                continue;
            }

            var used = JsonRead.Float(w["used_percent"]) ?? JsonRead.Int(w["used_percent"]) ?? 0;
            var resetsAt = Time.ParseIso(JsonRead.AsString(w["resets_at"]));
            var durationMinutes = JsonRead.Int(w["duration_minutes"]) is { } dm and > 0 ? (int)dm : (int?)null;
            var notStarted = JsonRead.Truthy(w["not_started"]);
            windows.Add(new LimitWindowData(wKey, used, resetsAt, NotStarted: notStarted, DurationMinutes: durationMinutes));
        }

        if (isError && windows.Count == 0 && prev is { Windows.Count: > 0 })
        {
            return prev with
            {
                Status = "error",
                Reason = reason,
                Note = note ?? prev.Note,
            };
        }

        var fetchedAt = Time.ParseIso(JsonRead.AsString(res["fetched_at"])) ?? (ok || windows.Count > 0 ? Now : prev?.FetchedAt);
        return new ProviderData(
            providerId,
            providerName,
            JsonRead.AsString(res["plan"]),
            source,
            status,
            reason,
            fetchedAt,
            windows,
            Complete: complete,
            Account: account ?? prev?.Account,
            SourceLabel: resolvedSourceLabel,
            Note: note);
    }

    private void EndPluginHold(string subscription)
    {
        try
        {
            if (!LimitHolds.Drop(subscription, _home))
            {
                return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log($"пауза по лимиту {Subscriptions.Name(subscription)} не снята: {e.Message}");
            return;
        }

        _log($"лимит {Subscriptions.Name(subscription)}: у аккаунта нет лимитов подписки, пауза снята");
        _holdsChanged();
        foreach (var root in _roots())
        {
            _hurry(root);
        }
    }

    private void MergePluginProviders(List<ProviderData> providers)
    {
        List<ProviderData> pluginData;
        lock (_lock)
        {
            if (_pluginLimits.Count == 0)
            {
                return;
            }

            pluginData = [.. _pluginLimits.Values.SelectMany(m => m.Values)];
        }

        foreach (var p in pluginData)
        {
            var idx = providers.FindIndex(existing => existing.Id == p.Id);
            if (idx >= 0)
            {
                providers[idx] = p;
            }
            else
            {
                providers.Add(p);
            }
        }
    }

    // the notifications and the pause of the computed limits; held: the holds that started in this round
    private void Act(JsonObject limits, GlobalSettings.Values settings, IReadOnlyList<LimitHolds.Started> held)
    {
        var toasts = new List<ToastItem>();
        if (settings.DesktopNotify)
        {
            toasts.AddRange(held.Select(h => new ToastItem("Takt", HoldText(limits, h), _link(), [], Loud: true, Tag: null)));
        }

        foreach (var p in (limits["providers"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var id = JsonRead.AsString(p["id"]) ?? string.Empty;
            var name = JsonRead.AsString(p["name"]) ?? id;
            var pauseProvider = IsPauseOnExhausted(id);
            var outs = new List<DateTimeOffset>();
            foreach (var w in (p["windows"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var state = JsonRead.AsString(w["state"]);
                var window = JsonRead.AsString(w["id"]) ?? string.Empty;
                var resets = Time.ParseIso(JsonRead.AsString(w["resets_at"]));
                if (JsonRead.Float(w["used_percent"]) is { } used)
                {
                    if (_acted.TryGetValue($"{id}|{window}", out var last) && WasReset(last, used))
                    {
                        _told.RemoveWhere(t => t.StartsWith($"{id}|{window}|", StringComparison.Ordinal));
                        Forget(id, window);
                        if (pauseProvider && resets is { } same && Time.Iso(same) == _pausedUntil)
                        {
                            _pausedUntil = null;
                        }
                    }

                    _acted[$"{id}|{window}"] = used;
                }

                if (state is not ("high" or "pace" or "out") || (state == "pace" && !settings.PaceNotify))
                {
                    continue;
                }

                if (state == "out" && resets is { } r)
                {
                    outs.Add(r);
                }

                if (!_told.Add($"{id}|{window}|{JsonRead.AsString(w["resets_at"])}|{state}"))
                {
                    continue;
                }

                // the notification of the hold says it already
                var said = state != "out" && held.Any(h => h.Provider == id);
                if (settings.DesktopNotify && !said)
                {
                    var pause = pauseProvider && state == "out" && settings.OnExhausted == "pause";
                    toasts.Add(new ToastItem("Takt", Text(name, window, state, w, resets, pause), _link(), [],
                        Loud: false, Tag: null));
                }
            }

            if (pauseProvider && outs.Count > 0 && settings.OnExhausted == "pause")
            {
                Pause(outs.Max());
            }
        }

        if (toasts.Count > 0)
        {
            _seams.ShowToasts(toasts);
        }
    }

    private static bool IsPauseOnExhausted(string providerId) =>
        Core.CliTools.CliRegistry.Current.FindLimitsProvider(providerId)?.Limits is { Provider: var p, PauseOnExhausted: true }
        && p == providerId;

    // limit_pause into every project of the service, once per reset
    private void Pause(DateTimeOffset until)
    {
        var at = Time.Iso(until);
        if (_pausedUntil == at)
        {
            return;
        }

        _pausedUntil = at;
        foreach (var root in _roots())
        {
            try
            {
                new Store(root, _seams.Clock).Command(new JsonObject { ["cmd"] = "limit_pause", ["until"] = at });
                _hurry(root);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log($"лимит Claude: пауза проекта {root} не записана: {e.Message}");
            }
        }

        _log($"лимит Claude исчерпан: очередь на паузе до {at}");
    }

    // the text about a hold that started: the use of its windows and what the user must do
    private static string HoldText(JsonObject limits, LimitHolds.Started hold)
    {
        var name = Subscriptions.Name(hold.Provider);
        var windows = (limits["providers"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(p => JsonRead.AsString(p["id"]) == hold.Provider)
            .SelectMany(p => (p["windows"] as JsonArray ?? []).OfType<JsonObject>())
            .Where(w => hold.Windows.Contains(JsonRead.AsString(w["id"])))
            .Select(w =>
            {
                var used = ((double?)w["used_percent"] ?? 0).ToString("0", CultureInfo.InvariantCulture);
                var span = Span(JsonRead.AsString(w["id"]) ?? string.Empty);
                return L($"{used}% лимита {span}", $"{used}% of the limit of {span}");
            });
        return L($"{name}: использовано {string.Join(", ", windows)}. Новые шаги на этой подписке ждут вашего разрешения в панели",
            $"{name}: {string.Join(", ", windows)} is used. New steps on this subscription wait for your permission in the panel");
    }

    private static string Span(string window) => window switch
    {
        "five_hour" => L("5 часов", "5 hours"),
        "week" => L("недели", "the week"),
        _ => L("месяца", "the month"),
    };

    /// <summary>The text of a limit notification.</summary>
    public static string Text(string name, string window, string state, JsonObject w, DateTimeOffset? resets, bool pause)
    {
        var span = Span(window);
        var when = resets is { } r
            ? r.ToLocalTime().ToString(window == "five_hour" ? "HH:mm" : "dd.MM HH:mm", CultureInfo.InvariantCulture)
            : "?";
        var used = ((double?)w["used_percent"] ?? 0).ToString("0", CultureInfo.InvariantCulture);
        return state switch
        {
            "out" => pause
                ? L($"{name}: лимит {span} исчерпан до {when}. Очередь на паузе до сброса",
                    $"{name}: the limit of {span} is used up until {when}. The queue is paused until the reset")
                : L($"{name}: лимит {span} исчерпан до {when}", $"{name}: the limit of {span} is used up until {when}"),
            "high" => L($"{name}: использовано {used}% лимита {span}, сброс в {when}",
                $"{name}: {used}% of the limit of {span} is used, reset at {when}"),
            _ => L($"{name}: лимит {span} расходуется быстрее времени ({used}%, сброс в {when})",
                $"{name}: the limit of {span} is used faster than time passes ({used}%, reset at {when})"),
        };
    }
}
