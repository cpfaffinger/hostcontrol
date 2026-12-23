using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HostControl.Protocol;

namespace HostControl.Agent;

/// <summary>Where the monitor keeps its files, and timing overrides for tests.</summary>
public sealed record MonitorOptions(string Dir)
{
    /// <summary>Wait before the first round after the agent started (containers come up after a reboot).</summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Factor for every wait of the monitor (tests use a tiny one).</summary>
    public double TimeScale { get; init; } = 1;

    /// <summary>The clock for the restart window (tests move it).</summary>
    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

    public string SendmailPath { get; init; } = "/usr/sbin/sendmail";
    /// <summary>Config file of the cron script this monitor replaces; its checks are taken over once.</summary>
    public string LegacyConfig { get; init; } = "/etc/pulseservice.conf";
}

/// <summary>
/// Watches the units of this host on its own, also while the hub is unreachable (it replaces the old
/// monitoring cron script). A unit is down when its check fails <see cref="MonitorSettings.Attempts"/> times
/// in a row. Then the monitor restarts it through its systemd service - at most MaxRestarts times within the
/// restart window, after that it only reports until the unit is healthy again - and mails the recipients.
/// Units whose systemd service is not active were stopped on purpose and are left alone, and nothing is
/// restarted while a job of the unit (backup, restore, start/stop) or an agent update runs, or while docker or
/// systemd do not say how the unit is. What is known about the units survives a restart of the agent.
/// </summary>
public sealed class UnitMonitor(AgentState agent, HostInventory inventory, UnitOperations ops, JobManager jobs, IProcessRunner runner,
    MonitorOptions options, ILogger<UnitMonitor> log) : BackgroundService
{
    private const int MaxEvents = 300;
    private const int MaxParallel = 4;
    private static readonly TimeSpan RestartJobTimeout = TimeSpan.FromMinutes(16);

    private readonly ConcurrentDictionary<string, UnitState> _states = LoadStates(options.Dir, log);
    /// <summary>Restarts under way, by unit. A round does not wait for them: one that hangs would leave the other units unwatched.</summary>
    private readonly ConcurrentDictionary<string, Task> _restarting = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _restartSlots = new(MaxParallel);
    private readonly object _saving = new();
    private string _saved = "";
    private readonly List<MonitorEvent> _events = LoadEvents(options.Dir);
    private readonly SemaphoreSlim _wake = new(0);
    private readonly HttpClient _http = CreateHttpClient();
    private MonitorSettings _settings = LoadSettings(options.Dir, log);
    private DateTimeOffset? _lastRunAt;

    /// <summary>
    /// What is wrong with a unit. <see cref="Silent"/>: who did not answer (docker, systemd), so that nobody knows whether
    /// a restart of the unit would help. <see cref="NoRestart"/>: it would not.
    /// </summary>
    private sealed record Failure(string Text, string? Silent = null, bool NoRestart = false);

    /// <summary>The incident of a unit whose state could not be found out (shown as "failing").</summary>
    private const string UnknownIncident = "unknown";

    /// <summary>What outlasts the agent process about a unit (monitor-state.json).</summary>
    public sealed record Memory(string Unit, string Status, string? Incident, string? Detail, DateTimeOffset? Since, IReadOnlyList<DateTimeOffset>? Restarts, DateTimeOffset? LastRestartAt);

    private sealed class UnitState
    {
        public string Mode = "off";
        public string? Url;
        public IReadOnlyList<string>? MoreUrls;
        public bool AutoRestart = true;
        public string Status = "pending";
        /// <summary>
        /// The last status that was a problem (failing, restarted, suspended, or <see cref="UnknownIncident"/>) until the unit
        /// is healthy, stopped or no longer watched. <see cref="Status"/> does not tell: it is "busy" while a job runs or
        /// systemd starts the unit.
        /// </summary>
        public string? Incident;
        public string? Detail;
        public DateTimeOffset? CheckedAt;
        public DateTimeOffset? Since;
        public readonly List<DateTimeOffset> Restarts = [];
        public DateTimeOffset? LastRestartAt;
    }

    public static string SettingsPath(string dir) => Path.Combine(dir, "monitor.json");
    public static string EventsPath(string dir) => Path.Combine(dir, "monitor-events.json");
    public static string StatePath(string dir) => Path.Combine(dir, "monitor-state.json");

    public MonitorSettings Settings => _settings;

    // --- settings ---------------------------------------------------------------------------------------------

    /// <summary>Checks and normalizes settings from the hub; returns the error text when they are not usable.</summary>
    public static (MonitorSettings? Settings, string? Error) Normalize(MonitorSettings? s)
    {
        if (s is null) return (null, "settings missing");
        if (s.IntervalSeconds is < 60 or > 3600) return (null, "intervalSeconds must be 60-3600");
        if (s.Attempts is < 1 or > 10) return (null, "attempts must be 1-10");
        if (s.RetryDelaySeconds is < 5 or > 120) return (null, "retryDelaySeconds must be 5-120");
        if (s.MaxRestarts is < 1 or > 20) return (null, "maxRestarts must be 1-20");
        if (s.RestartWindowMinutes is < 10 or > 1440) return (null, "restartWindowMinutes must be 10-1440");
        var mail = new List<string>();
        foreach (var raw in s.MailTo ?? [])
        {
            var m = raw?.Trim() ?? "";
            if (m.Length == 0) continue;
            if (!IsMailAddress(m)) return (null, $"not a mail address: '{m}'");
            if (!mail.Contains(m, StringComparer.OrdinalIgnoreCase)) mail.Add(m);
        }
        var from = string.IsNullOrWhiteSpace(s.MailFrom) ? null : s.MailFrom.Trim();
        if (from is not null && !IsMailAddress(from.Replace("{host}", "host", StringComparison.Ordinal))) return (null, $"not a sender address: '{from}'");
        var checks = new List<MonitorCheck>();
        foreach (var c in s.Checks ?? [])
        {
            var unit = c.Unit?.Trim() ?? "";
            var slash = unit.IndexOf('/');
            if (slash <= 0 || !UnitKinds.IsValid(unit[..slash]) || !UnitNames.IsValid(unit[(slash + 1)..])) return (null, $"unit must be kind/name: '{unit}'");
            if (checks.Any(x => x.Unit == unit)) return (null, $"unit listed twice: {unit}");
            var urls = new List<string>();
            foreach (var raw in MonitorCheck.AllUrls(c))
            {
                var url = raw?.Trim() ?? "";
                if (url.Length == 0) continue;
                if (!(Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && string.IsNullOrEmpty(u.UserInfo)))
                    return (null, $"url of {unit} must be an absolute http(s) URL: '{url}'");
                if (!urls.Contains(url, StringComparer.Ordinal)) urls.Add(url);
            }
            if (urls.Count > 10) return (null, $"at most 10 urls per unit ({unit})");
            checks.Add(new MonitorCheck(unit, urls.FirstOrDefault(), c.AutoRestart, c.Enabled, urls.Count > 1 ? urls[1..] : null));
        }
        return (s with { MailTo = mail, MailFrom = from, Checks = checks }, null);
    }

    private static bool IsMailAddress(string s) =>
        Regex.IsMatch(s, @"^[^@\s<>,;""]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}$") && s.Length <= 254;

    public void Apply(MonitorSettings normalized)
    {
        AgentConfig.WriteOwnerOnly(SettingsPath(options.Dir), JsonSerializer.Serialize(normalized, ProtocolJson.Default.MonitorSettings));
        _settings = normalized;
        log.LogInformation("monitor settings changed: {State}, {Checks} own checks", normalized.Enabled ? "on" : "off", normalized.Checks?.Count ?? 0);
        _wake.Release();
    }

    private static MonitorSettings LoadSettings(string dir, ILogger log)
    {
        try
        {
            var path = SettingsPath(dir);
            if (!File.Exists(path)) return new MonitorSettings();
            var (s, error) = Normalize(JsonSerializer.Deserialize(File.ReadAllText(path), ProtocolJson.Default.MonitorSettings));
            if (s is not null) return s;
            log.LogWarning("monitor settings ignored: {Error}", error);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            log.LogWarning("monitor settings unreadable: {Error}", ex.Message);
        }
        return new MonitorSettings();
    }

    private static List<MonitorEvent> LoadEvents(string dir)
    {
        try
        {
            var path = EventsPath(dir);
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), ProtocolJson.Default.ListMonitorEvent) ?? [] : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return [];
        }
    }

    /// <summary>
    /// Every release restarts the agent. Without this a suspended unit would be restarted again each time, and an
    /// incident that ended meanwhile would never be closed. Units that are gone go with the first round.
    /// </summary>
    private static ConcurrentDictionary<string, UnitState> LoadStates(string dir, ILogger log)
    {
        var states = new ConcurrentDictionary<string, UnitState>(StringComparer.Ordinal);
        try
        {
            var path = StatePath(dir);
            if (!File.Exists(path)) return states;
            foreach (var m in JsonSerializer.Deserialize(File.ReadAllText(path), AgentJson.Default.ListMemory) ?? [])
            {
                if (m?.Unit is null) continue;
                // A job or restart that was running then has ended with the agent.
                var status = m.Status is not (null or "busy") ? m.Status : m.Incident is null ? "pending" : ShownAs(m.Incident);
                var st = new UnitState { Status = status, Incident = m.Incident, Detail = m.Detail, Since = m.Since, LastRestartAt = m.LastRestartAt };
                st.Restarts.AddRange(m.Restarts ?? []);
                states[m.Unit] = st;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            log.LogWarning("monitor state unreadable, starting anew: {Error}", ex.Message);
        }
        return states;
    }

    private void SaveStates()
    {
        lock (_saving)
        {
            // ToArray of the dictionary itself, here and below: LINQ's copy fails when a round adds a unit at that moment.
            var memory = _states.ToArray().OrderBy(s => s.Key, StringComparer.Ordinal).Select(s =>
            {
                lock (s.Value) return new Memory(s.Key, s.Value.Status, s.Value.Incident, s.Value.Detail, s.Value.Since, [.. s.Value.Restarts], s.Value.LastRestartAt);
            }).ToList();
            var json = JsonSerializer.Serialize(memory, AgentJson.Default.ListMemory);
            if (json == _saved) return; // most rounds change nothing
            try
            {
                AgentConfig.WriteOwnerOnly(StatePath(options.Dir), json);
                _saved = json;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogWarning("monitor state not saved: {Error}", ex.Message);
            }
        }
    }

    // --- status -------------------------------------------------------------------------------------------------

    public MonitorStatus Status(LegacyMonitorInfo? legacy)
    {
        var units = _states.ToArray().OrderBy(s => s.Key, StringComparer.Ordinal).Select(s =>
        {
            var u = s.Value;
            lock (u)
            {
                if (u.CheckedAt is null) TakeOver(u, CheckFor(_settings, s.Key)); // known from before the agent started
                return new MonitorUnitState(s.Key, u.Mode, u.Url, u.AutoRestart, u.Status, u.Detail, u.CheckedAt, u.Since,
                    u.Restarts.Count(r => InWindow(r, _settings)), u.LastRestartAt, u.MoreUrls);
            }
        }).ToList();
        List<MonitorEvent> events;
        lock (_events) events = [.. _events];
        return new MonitorStatus(_settings, _lastRunAt, units, events, legacy);
    }

    /// <summary>Whether a restart still counts. One in the future (the clock was wrong then) would count until that day comes.</summary>
    private bool InWindow(DateTimeOffset restart, MonitorSettings s)
    {
        var now = options.Now();
        return restart <= now && restart > now - TimeSpan.FromMinutes(s.RestartWindowMinutes);
    }

    private void AddEvent(string unit, string type, string text)
    {
        SaveStates(); // what is reported must not be reported again by the next agent process
        lock (_events)
        {
            var id = _events.Count == 0 ? 1 : _events[^1].Id + 1;
            _events.Add(new MonitorEvent(id, DateTimeOffset.UtcNow, unit, type, text));
            if (_events.Count > MaxEvents) _events.RemoveRange(0, _events.Count - MaxEvents);
            try
            {
                AgentConfig.WriteOwnerOnly(EventsPath(options.Dir), JsonSerializer.Serialize(_events, ProtocolJson.Default.ListMonitorEvent));
            }
            catch (IOException ex)
            {
                log.LogWarning("monitor events not saved: {Error}", ex.Message);
            }
        }
        log.LogInformation("monitor {Unit}: {Type} - {Text}", unit, type, text);
    }

    // --- rounds -------------------------------------------------------------------------------------------------

    private TimeSpan Scaled(TimeSpan t) => TimeSpan.FromMilliseconds(Math.Max(1, t.TotalMilliseconds * options.TimeScale));

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            await _wake.WaitAsync(Scaled(options.StartDelay), stop);
            while (!stop.IsCancellationRequested)
            {
                var s = _settings;
                if (s.Enabled)
                {
                    try
                    {
                        await RunOnceAsync(stop);
                    }
                    catch (Exception ex) when (!stop.IsCancellationRequested)
                    {
                        log.LogWarning("monitor round failed: {Error}", ex.Message);
                    }
                }
                await _wake.WaitAsync(Scaled(TimeSpan.FromSeconds(s.Enabled ? s.IntervalSeconds : 60)), stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // agent stops
        }
        await RestartsDoneAsync(); // they end with the token, except for a mail that is on its way
    }

    /// <summary>One round over all units (public for tests).</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        var s = _settings;
        var defs = inventory.Discover();
        var (systemd, systemdError) = await inventory.SystemdAsync(defs.Select(d => d.SystemdUnit).ToList(), ct);
        if (systemdError is not null) log.LogWarning("monitor: {Error}", systemdError);
        IReadOnlyList<HostInventory.DockerContainer>? containers;
        try
        {
            containers = await inventory.ContainersAsync(ct);
        }
        catch (InvalidOperationException ex)
        {
            // docker does not answer: the units ask again on their own, those watched by URL do not need it.
            log.LogWarning("monitor: {Error}", ex.Message);
            containers = null;
        }
        await Parallel.ForEachAsync(defs, new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = ct },
            // Not the loop's token: it ends with the round, a restart does not.
            async (def, _) => await CheckUnitAsync(def, s, systemd, containers, ct));
        foreach (var gone in _states.Keys.Except(defs.Select(d => d.Key)).ToList()) _states.TryRemove(gone, out _);
        SaveStates();
        _lastRunAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Completes when no automatic restart is under way.</summary>
    internal Task RestartsDoneAsync() => Task.WhenAll(_restarting.Values);

    /// <summary>How the unit is checked: by its own entry, else by its containers when everything is watched.</summary>
    private static MonitorCheck? CheckFor(MonitorSettings s, string unit) =>
        s.Checks?.FirstOrDefault(c => c.Unit == unit) ?? (s.WatchAll ? new MonitorCheck(unit) : null);

    private static void TakeOver(UnitState st, MonitorCheck? check)
    {
        lock (st)
        {
            st.Mode = check is null || !check.Enabled ? "off" : MonitorCheck.AllUrls(check).Count == 0 ? "containers" : "url";
            st.Url = check?.Url;
            st.MoreUrls = check?.MoreUrls;
            st.AutoRestart = check?.AutoRestart ?? false;
        }
    }

    private async Task CheckUnitAsync(UnitDef def, MonitorSettings s, IReadOnlyDictionary<string, (string Active, string Enabled)> systemd,
        IReadOnlyList<HostInventory.DockerContainer>? containers, CancellationToken ct)
    {
        var st = _states.GetOrAdd(def.Key, _ => new UnitState());
        var check = CheckFor(s, def.Key);
        TakeOver(st, check);
        if (_restarting.ContainsKey(def.Key)) return; // "busy" until its restart is over, see RestartAsync
        if (check is null || !check.Enabled)
        {
            SetStatus(st, "off", null);
            return;
        }

        // Null: systemd did not say. Then the unit is checked all the same, but neither taken for stopped nor restarted.
        var active = systemd.TryGetValue(def.SystemdUnit, out var known) && known.Active != "unknown" ? known.Active : null;
        // First, as systemd reports a unit that is being restarted as inactive for a moment.
        if (NotToBeChecked(st, def, active)) return;
        // Stopped on purpose as far as anybody knows.
        if (active is null && st.Status == "stopped") return;

        var failure = await ProbeAsync(def, check, containers, ct);
        for (var attempt = 2; failure is not null && attempt <= s.Attempts; attempt++)
        {
            await Task.Delay(Scaled(TimeSpan.FromSeconds(s.RetryDelaySeconds)), ct);
            if (jobs.IsClosed || jobs.IsBusy(def))
            {
                SetStatus(st, "busy", "job running");
                return;
            }
            failure = await ProbeAsync(def, check, null, ct);
        }

        if (failure is null)
        {
            await HandleHealthyAsync(def, st, s);
            return;
        }
        // The attempts took a while: somebody may have stopped the unit on the shell since the round began.
        active = await inventory.ActiveStateAsync(def, ct);
        // The agent stops: the commands were cut off, which says nothing about the unit.
        ct.ThrowIfCancellationRequested();
        if (NotToBeChecked(st, def, active)) return;
        if (active is null && failure.Silent is null) failure = new Failure(failure.Text + "; systemd antwortet nicht", "systemd");
        await HandleDownAsync(def, st, check, s, failure, ct);
    }

    /// <summary>Sets the status of a unit that somebody works on, or has stopped, and returns true for it.</summary>
    private bool NotToBeChecked(UnitState st, UnitDef def, string? active)
    {
        var changing = active is "activating" or "deactivating" or "reloading" or "refreshing";
        if (changing || jobs.IsClosed || jobs.IsBusy(def)) SetStatus(st, "busy", changing ? $"systemd: {active}" : "job running");
        // A oneshot service stays "active" while its containers run; "inactive" means someone stopped the unit.
        else if (active is "inactive") SetStatus(st, "stopped", $"systemd: {active}");
        else return false;
        return true;
    }

    private async Task HandleHealthyAsync(UnitDef def, UnitState st, MonitorSettings s)
    {
        string? previous;
        lock (st) previous = st.Incident;
        SetStatus(st, "ok", null);
        if (previous is null) return;
        AddEvent(def.Key, "recovered", "läuft wieder");
        await MailAsync(s, def, "läuft wieder", $"{def.Key} ist wieder gesund (vorher: {StatusText(previous)}).");
    }

    private async Task HandleDownAsync(UnitDef def, UnitState st, MonitorCheck check, MonitorSettings s, Failure problem, CancellationToken ct)
    {
        var failure = problem.Text;
        string? previous;
        int restartsInWindow;
        lock (st)
        {
            previous = st.Incident;
            st.Restarts.RemoveAll(r => !InWindow(r, s));
            restartsInWindow = st.Restarts.Count;
        }
        var attempts = $"{s.Attempts}× im Abstand von {s.RetryDelaySeconds} s";

        if (problem.Silent is not null)
        {
            // Nobody knows how the unit is: an open incident stays as it is.
            SetStatus(st, previous ?? UnknownIncident, failure);
            if (previous is null)
            {
                AddEvent(def.Key, "down", failure);
                await MailAsync(s, def, "nicht prüfbar", $"{problem.Silent} antwortet nicht, der Zustand von {def.Key} ist unbekannt ({attempts} versucht): {failure}\nDie Unit wird deshalb nicht neu gestartet.");
            }
            return;
        }
        if (!check.AutoRestart || problem.NoRestart)
        {
            SetStatus(st, "failing", failure);
            // Also after "nicht prüfbar": only now it is known that the unit is down.
            if (previous != "failing")
            {
                AddEvent(def.Key, "down", failure);
                await MailAsync(s, def, "gestört", $"Die Prüfung von {def.Key} ist {attempts} fehlgeschlagen: {failure}\n" +
                    (check.AutoRestart ? "Ein Neustart würde daran nichts ändern." : "Automatischer Neustart ist für diese Unit aus."));
            }
            return;
        }
        // Once suspended until it is healthy again, also when the restarts are older than the window by then.
        if (previous == "suspended" || restartsInWindow >= s.MaxRestarts)
        {
            SetStatus(st, "suspended", failure);
            if (previous != "suspended")
            {
                AddEvent(def.Key, "suspended", $"{failure}; {restartsInWindow} Neustarts in {s.RestartWindowMinutes} min – keine weiteren automatischen Neustarts");
                await MailAsync(s, def, "automatische Neustarts ausgesetzt",
                    $"{def.Key} ist weiterhin gestört ({failure}), obwohl es in den letzten {s.RestartWindowMinutes} Minuten {restartsInWindow}-mal neu gestartet wurde.\n" +
                    "Weitere automatische Neustarts sind ausgesetzt, bis die Unit wieder gesund ist. Bitte selbst nachsehen.");
            }
            return;
        }

        SetStatus(st, "busy", "Neustart läuft");
        // Registered before it runs, as it takes itself off the list.
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _restarting[def.Key] = RestartDetachedAsync();
        registered.SetResult();

        async Task RestartDetachedAsync()
        {
            await registered.Task;
            try
            {
                await RestartAsync(def, st, check, s, problem, attempts, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // agent stops
            }
            catch (Exception ex)
            {
                log.LogWarning("monitor {Unit}: restart failed: {Error}", def.Key, ex.Message);
            }
            finally
            {
                _restarting.TryRemove(def.Key, out _);
                SaveStates();
            }
        }
    }

    /// <summary>Restarts a unit that is down and reports whether that helped. Runs next to the rounds, which leave the unit alone meanwhile.</summary>
    private async Task RestartAsync(UnitDef def, UnitState st, MonitorCheck check, MonitorSettings s, Failure problem, string attempts, CancellationToken ct)
    {
        var failure = problem.Text;
        int n;
        JobInfo? done;
        // Not all at once when everything is down (docker was restarted): that would only take the host down again.
        var waited = !_restartSlots.Wait(0, ct);
        if (waited) await _restartSlots.WaitAsync(ct);
        try
        {
            // The turn may have come minutes later: look again. When there is nothing (or nobody knows what) to restart any
            // more, the next round finds out how the unit is.
            if (waited && !(await ProbeAsync(def, check, null, ct) is { Silent: null, NoRestart: false } && await inventory.ActiveStateAsync(def, ct) is "active" or "failed")) return;
            var job = ops.Lifecycle(def, "restart");
            if (job is null) return; // somebody else works on it
            lock (st)
            {
                st.Restarts.Add(options.Now());
                st.LastRestartAt = options.Now();
                n = st.Restarts.Count;
                // Open until the outcome is known: should the agent end before that, the next one reports how it went on.
                st.Incident = "restarted";
            }
            SaveStates();
            log.LogWarning("monitor {Unit}: down ({Failure}) - restarting", def.Key, failure);
            done = await WaitForJobAsync(job.Id, ct);
        }
        finally
        {
            _restartSlots.Release();
        }
        if (done?.State != JobStates.Succeeded)
        {
            var tail = string.Join(" | ", (done?.Output ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(3));
            var text = $"{failure}; Neustart fehlgeschlagen (Exit {done?.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"}): {tail}";
            SetStatus(st, "failing", text);
            AddEvent(def.Key, "restart-failed", text);
            await MailAsync(s, def, "Neustart fehlgeschlagen", $"Die Prüfung von {def.Key} ist {attempts} fehlgeschlagen: {failure}\nDer automatische Neustart ist fehlgeschlagen:\n{done?.Output?.Trim()}");
            return;
        }

        // Give it time to come up, then say in one mail whether the restart helped.
        var after = problem;
        for (var i = 0; i < 4 && after is not null; i++)
        {
            await Task.Delay(Scaled(TimeSpan.FromSeconds(s.RetryDelaySeconds)), ct);
            after = await ProbeAsync(def, check, null, ct);
        }
        ct.ThrowIfCancellationRequested(); // as in CheckUnitAsync; the next agent process reports how it went on
        if (after is null)
        {
            SetStatus(st, "ok", null);
            AddEvent(def.Key, "restarted", $"{failure} – neu gestartet, läuft wieder");
            await MailAsync(s, def, "neu gestartet – läuft wieder",
                $"Die Prüfung von {def.Key} ist {attempts} fehlgeschlagen: {failure}\nDie Unit wurde über ihren systemd-Dienst neu gestartet und ist wieder gesund.\n" +
                $"Automatischer Neustart {n} von höchstens {s.MaxRestarts} in {s.RestartWindowMinutes} Minuten.");
        }
        else
        {
            SetStatus(st, "restarted", after.Text);
            AddEvent(def.Key, "restarted", $"{failure} – neu gestartet, weiterhin gestört: {after.Text}");
            await MailAsync(s, def, "neu gestartet – weiterhin gestört",
                $"Die Prüfung von {def.Key} ist {attempts} fehlgeschlagen: {failure}\nDie Unit wurde neu gestartet, ist aber noch nicht gesund: {after.Text}\n" +
                $"Automatischer Neustart {n} von höchstens {s.MaxRestarts} in {s.RestartWindowMinutes} Minuten; die nächste Runde prüft erneut.");
        }
    }

    private async Task<JobInfo?> WaitForJobAsync(string id, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow + RestartJobTimeout;
        while (DateTimeOffset.UtcNow < until)
        {
            var job = jobs.Get(id);
            if (job is null || job.State != JobStates.Running) return job;
            await Task.Delay(Scaled(TimeSpan.FromSeconds(2)), ct);
        }
        return jobs.Get(id);
    }

    /// <summary>The status the hub knows for an incident.</summary>
    private static string ShownAs(string incident) => incident == UnknownIncident ? "failing" : incident;

    private static void SetStatus(UnitState st, string status, string? detail)
    {
        lock (st)
        {
            st.Incident = status switch
            {
                "failing" or "restarted" or "suspended" or UnknownIncident => status,
                "busy" => st.Incident,
                _ => null,
            };
            status = ShownAs(status);
            if (st.Status != status) st.Since = DateTimeOffset.UtcNow;
            st.Status = status;
            st.Detail = detail;
            st.CheckedAt = DateTimeOffset.UtcNow;
        }
    }

    private static string StatusText(string status) => status switch
    {
        UnknownIncident => "nicht prüfbar",
        "failing" => "gestört",
        "restarted" => "neu gestartet, noch gestört",
        "suspended" => "Neustarts ausgesetzt",
        _ => status,
    };

    // --- probes -------------------------------------------------------------------------------------------------

    /// <summary>Null when healthy, else what is wrong.</summary>
    private async Task<Failure?> ProbeAsync(UnitDef def, MonitorCheck check, IReadOnlyList<HostInventory.DockerContainer>? containers, CancellationToken ct)
    {
        var urls = MonitorCheck.AllUrls(check);
        if (urls.Count > 0)
        {
            // All of them must answer; the first problem is enough (and names the URL when there are several).
            foreach (var url in urls)
            {
                if (await ProbeUrlAsync(url, ct) is { } problem)
                    return new Failure(urls.Count == 1 ? problem : $"{url}: {problem}", NoRestart: def.Twins.Count > 0 && await MayBeTakenAsync(def, containers, ct));
            }
            return null;
        }
        try
        {
            containers ??= await inventory.ContainersAsync(ct);
        }
        catch (InvalidOperationException ex)
        {
            return new Failure(ex.Message, "Docker");
        }
        if (HostInventory.TakenByTwin(def, containers) is not null)
            return new Failure($"Container {def.ContainerName} gehört zu einer anderen Stage mit demselben STAGENAME", NoRestart: true);
        return ContainerProblem(def, containers) is { } text ? new Failure(text) : null;
    }

    /// <summary>Whether the container of the stage belongs to another one with the same STAGENAME, or docker does not tell: a restart would take it down.</summary>
    private async Task<bool> MayBeTakenAsync(UnitDef def, IReadOnlyList<HostInventory.DockerContainer>? containers, CancellationToken ct)
    {
        try
        {
            return HostInventory.TakenByTwin(def, containers ?? await inventory.ContainersAsync(ct)) is not null;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    /// <summary>What is wrong with the containers of the unit, or null when they all run (or finished their one-shot job) and none is unhealthy.</summary>
    public static string? ContainerProblem(UnitDef def, IReadOnlyList<HostInventory.DockerContainer> all)
    {
        var mine = all.Where(c => HostInventory.Owns(def, c)).ToList();
        if (mine.Count == 0) return "keine Container";
        // A finished one-shot container (init, migration) is not down; restarting the unit for it would loop.
        var down = mine.Where(c => c.State != "running" && !c.Completed).ToList();
        if (down.Count > 0) return string.Join(", ", down.Select(c => $"Container {c.Name} {c.State}"));
        var unhealthy = mine.Where(c => c.Health == "unhealthy").ToList();
        return unhealthy.Count > 0 ? string.Join(", ", unhealthy.Select(c => $"Container {c.Name} unhealthy")) : null;
    }

    private async Task<string?> ProbeUrlAsync(string url, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return response.IsSuccessStatusCode ? null : $"HTTP {(int)response.StatusCode}";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "keine Antwort in 10 s";
        }
        catch (HttpRequestException ex)
        {
            return "nicht erreichbar: " + (ex.InnerException?.Message ?? ex.Message);
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            UseProxy = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            // Containers often publish only TLS with a self-signed certificate; the certificate is not what is watched.
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        };
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"hostcontrol-agent/{ProtocolInfo.ProductVersion} (monitor)");
        return http;
    }

    // --- mail ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// Mails all recipients through the local sendmail (Postfix), like the old cron script did. An agent that is being
    /// stopped still sends it: the incident is saved as reported, so nobody would send it later.
    /// </summary>
    private async Task MailAsync(MonitorSettings s, UnitDef def, string what, string text)
    {
        if (s.MailTo is not { Count: > 0 } to) return;
        var host = Dns.GetHostName();
        var link = string.IsNullOrEmpty(agent.Config.HubUrl) ? null : $"{agent.Config.HubUrl}/Units/{agent.Config.ServerId}/{def.Kind}/{def.Name}";
        var body = new StringBuilder()
            .AppendLine(text)
            .AppendLine()
            .AppendLine($"Server:  {agent.Config.Name} ({host})")
            .AppendLine($"Unit:    {def.Key} (systemd {def.SystemdUnit})")
            .AppendLine($"Zeit:    {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        if (link is not null) body.AppendLine($"Hub:     {link}");
        body.AppendLine().Append("Diese Mail kommt von der Überwachung des HostControl-Agents.");
        var (ok, error) = await SendMailAsync(s, to, $"[HostControl] {agent.Config.Name}: {def.Name} {what}", body.ToString(), def.Key, CancellationToken.None);
        if (!ok) AddEvent(def.Key, "mail-failed", error!);
    }

    public async Task<(bool Ok, string? Error)> SendMailAsync(MonitorSettings s, IReadOnlyList<string> to, string subject, string body, string? unit, CancellationToken ct)
    {
        var host = Dns.GetHostName();
        var slug = new string(host.ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.').ToArray());
        var from = (s.MailFrom ?? "hostcontrol@{host}").Replace("{host}", slug, StringComparison.Ordinal);
        var message = new StringBuilder()
            .Append("From: ").Append(from).Append('\n')
            .Append("To: ").Append(string.Join(", ", to)).Append('\n')
            .Append("Subject: ").Append(EncodeHeader(subject)).Append('\n')
            .Append("MIME-Version: 1.0\n")
            .Append("Content-Type: text/plain; charset=UTF-8\n")
            .Append("Content-Transfer-Encoding: 8bit\n")
            .Append("Auto-Submitted: auto-generated\n");
        if (unit is not null) message.Append("X-HostControl-Unit: ").Append(unit).Append('\n');
        message.Append('\n').Append(body.Replace("\r", "")).Append('\n');
        var r = await runner.RunAsync(options.SendmailPath, ["-t", "-i"], TimeSpan.FromSeconds(60), ct: ct, input: message.ToString());
        if (r.Ok) return (true, null);
        var error = r.ExitCode == ProcessRunner.CannotStart ? $"{options.SendmailPath} fehlt (Postfix installieren)" : $"sendmail Exit {r.ExitCode}: {r.Output.Trim()}";
        log.LogWarning("monitor mail failed: {Error}", error);
        return (false, error);
    }

    private static string EncodeHeader(string text) =>
        text.All(c => c < 128) ? text : "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "?=";

    public override void Dispose()
    {
        _http.Dispose();
        _wake.Dispose();
        _restartSlots.Dispose();
        base.Dispose();
    }
}

/// <summary>
/// The old monitoring cron script (a shell script in root's crontab with an ini file of URL checks and restart
/// commands): reads its checks so the monitor can take them over, and switches its cron entry off.
/// </summary>
public sealed class LegacyMonitor(IProcessRunner runner, HostInventory inventory, MonitorOptions options)
{
    private const string Marker = "#hostcontrol-off# ";
    private const string Script = "pulseservice.sh";
    // Every "crontab -l" is a line in the journal, and the hub asks every minute.
    private static readonly TimeSpan CronCache = TimeSpan.FromMinutes(30);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTimeOffset At, bool Active)? _cron;
    private static readonly Regex Restart = new(@"^systemctl\s+restart\s+(dockerweb|docker-compose)@([A-Za-z0-9][A-Za-z0-9._-]*?)(?:\.service)?\s*$", RegexOptions.CultureInvariant);

    /// <summary>The checks of the config file, mapped to units of this host, or null without config file.</summary>
    public async Task<LegacyMonitorInfo?> ReadAsync(CancellationToken ct)
    {
        if (!File.Exists(options.LegacyConfig)) return null;
        var (checks, unmapped) = Parse(await File.ReadAllTextAsync(options.LegacyConfig, ct), inventory.Discover());
        return new LegacyMonitorInfo(await CronActiveAsync(ct), checks, unmapped);
    }

    private async Task<bool> CronActiveAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_cron is { } known && options.Now() - known.At < CronCache) return known.Active;
            var cron = await runner.RunAsync("crontab", ["-l", "-u", "root"], TimeSpan.FromSeconds(10), ct: ct);
            var active = cron.Ok && IsActive(cron.Output);
            // Exit 1 is an answer, too: root has no crontab.
            if (!cron.TimedOut && !ct.IsCancellationRequested) _cron = (options.Now(), active);
            return active;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static (List<MonitorCheck> Checks, List<string> Unmapped) Parse(string conf, IReadOnlyList<UnitDef> units)
    {
        var checks = new List<MonitorCheck>();
        var unmapped = new List<string>();
        string? section = null, url = null, command = null;
        void Flush()
        {
            if (section is null || url is null || command is null) return;
            var m = Restart.Match(command);
            var unit = m.Success
                ? units.FirstOrDefault(u => u.SystemdUnit == $"{m.Groups[1].Value}@{m.Groups[2].Value}")
                : null;
            if (unit is null) unmapped.Add($"[{section}] {command}");
            else if (checks.FindIndex(c => c.Unit == unit.Key) is var i and >= 0)
            {
                // Several entries for one unit (e.g. web and ingest of one compose project): all URLs are checked.
                var c = checks[i];
                if (!MonitorCheck.AllUrls(c).Contains(url, StringComparer.Ordinal)) checks[i] = c with { MoreUrls = [.. c.MoreUrls ?? [], url] };
            }
            else checks.Add(new MonitorCheck(unit.Key, url));
        }
        foreach (var raw in conf.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line[0] == '[' && line[^1] == ']')
            {
                Flush();
                (section, url, command) = (line[1..^1], null, null);
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var (key, value) = (line[..eq].Trim(), line[(eq + 1)..].Trim());
            if (key == "url") url = value;
            else if (key == "command") command = value;
        }
        Flush();
        return (checks, unmapped);
    }

    public static bool IsActive(string crontab) =>
        crontab.Replace("\r", "").Split('\n').Any(l => !l.TrimStart().StartsWith('#') && l.Contains(Script, StringComparison.Ordinal));

    /// <summary>Comments out (or back in) root's crontab lines that run the old script. Returns what happened.</summary>
    public async Task<(bool Ok, string Text)> SetCronAsync(bool enabled, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await WriteCronAsync(enabled, ct);
        }
        finally
        {
            _cron = null;
            _gate.Release();
        }
    }

    private async Task<(bool Ok, string Text)> WriteCronAsync(bool enabled, CancellationToken ct)
    {
        var current = await runner.RunAsync("crontab", ["-l", "-u", "root"], TimeSpan.FromSeconds(10), ct: ct);
        if (!current.Ok) return (false, "crontab -l failed: " + current.Output.Trim());
        var changed = 0;
        var lines = current.Output.Replace("\r", "").TrimEnd('\n').Split('\n').Select(l =>
        {
            if (!enabled && !l.TrimStart().StartsWith('#') && l.Contains(Script, StringComparison.Ordinal)) { changed++; return Marker + l; }
            if (enabled && l.StartsWith(Marker, StringComparison.Ordinal)) { changed++; return l[Marker.Length..]; }
            return l;
        }).ToList();
        if (changed == 0) return (true, enabled ? "no line of the old monitoring script was switched off by HostControl" : "the old monitoring script is not in root's crontab (already off)");
        var write = await runner.RunAsync("crontab", ["-u", "root", "-"], TimeSpan.FromSeconds(10), ct: ct, input: string.Join('\n', lines) + "\n");
        return write.Ok
            ? (true, enabled ? $"old monitoring script switched on again ({changed} line(s))" : $"old monitoring script switched off ({changed} line(s), marked '{Marker.Trim()}')")
            : (false, "crontab write failed: " + write.Output.Trim());
    }
}
