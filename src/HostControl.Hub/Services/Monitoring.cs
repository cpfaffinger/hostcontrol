using System.Collections.Concurrent;
using HostControl.Hub.Data;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Services;

/// <summary>What the hub last learned about the monitor of one server.</summary>
public sealed record MonitorSnapshot(MonitorStatus? Status, string? Error, DateTimeOffset FetchedAt)
{
    public bool Enabled => Status?.Settings.Enabled == true;

    public MonitorUnitState? Unit(string kind, string name) => Status?.Units.FirstOrDefault(u => u.Unit == $"{kind}/{name}");

    public int Problems => Status?.Units.Count(u => u.Status is "failing" or "restarted" or "suspended") ?? 0;
}

/// <summary>
/// The monitors' state per server, for the overview and the unit pages. Filled by <see cref="MonitorRefreshService"/>
/// and by every page or API call that reads or changes a monitor.
/// </summary>
public sealed class MonitorCache
{
    private readonly ConcurrentDictionary<Guid, MonitorSnapshot> _items = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    /// <summary>Held while the settings of a server are read, changed and saved (see <see cref="MonitorService.ChangeAsync"/>).</summary>
    internal SemaphoreSlim Gate(Guid server) => _gates.GetOrAdd(server, _ => new SemaphoreSlim(1, 1));

    public MonitorSnapshot? Get(Guid server) => _items.TryGetValue(server, out var s) ? s : null;

    public void Set(Guid server, MonitorStatus status) => _items[server] = new MonitorSnapshot(status, null, DateTimeOffset.UtcNow);

    public void SetError(Guid server, string error) =>
        _items.AddOrUpdate(server, _ => new MonitorSnapshot(null, error, DateTimeOffset.UtcNow), (_, old) => old with { Error = error, FetchedAt = DateTimeOffset.UtcNow });

    public void Forget(Guid server) => _items.TryRemove(server, out _);
}

/// <summary>Reads and changes the monitors of the agents; shared by the server page, the API and the CLI.</summary>
public sealed class MonitorService(AgentClient agents, MonitorCache cache, AuditService audit, IOptions<HubOptions> options)
{
    /// <summary>
    /// What became of a change: the agent's new status, or an error. <c>Refused</c>: the settings themselves are not
    /// acceptable (sending them again is pointless), as opposed to an agent that could not be reached.
    /// </summary>
    public readonly record struct SaveResult(MonitorStatus? Status, string? Error, bool Refused = false)
    {
        /// <summary>For pages that only show the text.</summary>
        public void Deconstruct(out MonitorStatus? status, out string? error) => (status, error) = (Status, Error);
    }

    /// <summary>What became of a test mail; <c>Refused</c> as in <see cref="SaveResult"/> (e.g. no recipient).</summary>
    public readonly record struct MailResult(bool Ok, string Text, bool Refused = false)
    {
        public void Deconstruct(out bool ok, out string text) => (ok, text) = (Ok, Text);
    }

    /// <summary>The agent's monitor status; null with an error text when the agent cannot tell (also for agents older than API 3).</summary>
    public async Task<(MonitorStatus? Status, string? Error)> GetAsync(Server server, CancellationToken ct)
    {
        var r = await agents.GetAsync(server, "v1/monitor", ProtocolJson.Default.MonitorStatus, ct);
        if (r.Ok && r.Value is { } status)
        {
            cache.Set(server.Id, status);
            return (status, null);
        }
        var error = r.Status == 404 ? "Der Agent kann das noch nicht (zu alt) – er bekommt das Update automatisch." : r.Error ?? "Agent nicht erreichbar";
        cache.SetError(server.Id, error);
        return (null, error);
    }

    /// <summary>Replaces all settings on the agent. To change a part of them, use <see cref="ChangeAsync"/>.</summary>
    public async Task<SaveResult> SaveAsync(Server server, MonitorSettings settings, string auditDetail, CancellationToken ct, string? user = null)
    {
        var gate = cache.Gate(server.Id);
        await gate.WaitAsync(ct);
        try
        {
            return await StoreAsync(server, settings, auditDetail, ct, user);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Reads the settings, changes them and saves them, one change per server at a time: the agent only takes complete
    /// settings, so of two changes that started from the same ones the second would undo the first.
    /// <paramref name="change"/> returns the new settings, or null with the reason why not.
    /// </summary>
    public async Task<SaveResult> ChangeAsync(Server server, Func<MonitorSettings, (MonitorSettings? Settings, string? Error)> change,
        Func<MonitorSettings, string> auditDetail, CancellationToken ct, string? user = null)
    {
        var gate = cache.Gate(server.Id);
        await gate.WaitAsync(ct);
        try
        {
            var (status, error) = await GetAsync(server, ct);
            if (status is null) return new SaveResult(null, error);
            var (settings, refusal) = change(status.Settings);
            return settings is null ? new SaveResult(null, refusal, Refused: true) : await StoreAsync(server, settings, auditDetail(settings), ct, user);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Changes what applies to all units of the server (the form on its page); the checks of the units stay.</summary>
    public Task<SaveResult> SaveServerAsync(Server server, ServerValues values, CancellationToken ct) =>
        ChangeAsync(server, s => (WithServerValues(s, values), null), s => $"{(s.Enabled ? "an" : "aus")}, alle {s.IntervalSeconds / 60} min", ct);

    /// <summary>Fills in the default recipients and sender when the monitor is on without any, and sends the settings.</summary>
    private async Task<SaveResult> StoreAsync(Server server, MonitorSettings settings, string auditDetail, CancellationToken ct, string? user)
    {
        var o = options.Value;
        if (settings.Enabled && settings.MailTo is not { Count: > 0 } && o.MonitorMailToList.Count > 0) settings = settings with { MailTo = o.MonitorMailToList };
        if (string.IsNullOrWhiteSpace(settings.MailFrom) && !string.IsNullOrWhiteSpace(o.MonitorMailFrom)) settings = settings with { MailFrom = o.MonitorMailFrom };
        var r = await agents.SetMonitorAsync(server, settings, ct);
        // What the agent stored (it normalizes the list), else what was sent.
        var mail = (r.Value?.Settings.MailTo ?? settings.MailTo) is { Count: > 0 } to ? string.Join(", ", to) : "–";
        await audit.WriteAsync("monitor-settings", r.Ok, server: server.Name, detail: r.Ok ? $"{auditDetail}; Mail an {mail}" : r.Error, user: user);
        if (!r.Ok || r.Value is null) return new SaveResult(null, r.Error ?? "Agent nicht erreichbar", r.Status == 400);
        cache.Set(server.Id, r.Value);
        return new SaveResult(r.Value, null);
    }

    /// <summary>Takes the checks of the old cron script into the settings (an existing check of the same unit is replaced) and switches the monitor on.</summary>
    public static MonitorSettings MergeLegacy(MonitorSettings settings, LegacyMonitorInfo legacy)
    {
        var checks = (settings.Checks ?? []).Where(c => legacy.Checks.All(p => p.Unit != c.Unit)).ToList();
        checks.AddRange(legacy.Checks.Select(p => new MonitorCheck(p.Unit, p.Url, AutoRestart: true, Enabled: true, MoreUrls: p.MoreUrls)));
        return settings with { Enabled = true, Checks = checks.OrderBy(c => c.Unit, StringComparer.Ordinal).ToList() };
    }

    /// <summary>What <see cref="TakeOverLegacyAsync"/> did.</summary>
    public enum TakeOver { Done, Unmapped, SaveFailed, CronFailed }

    /// <summary>
    /// Replaces an old monitoring cron script on a server: takes its checks into the monitor (switching it on), and
    /// only when that worked switches the script's cron line off. Without <paramref name="force"/> nothing happens
    /// while an entry restarts something that is not a unit of the host: switching the script off would leave that
    /// service unwatched. An admin can still decide so.
    /// </summary>
    public async Task<(TakeOver Result, string Text)> TakeOverLegacyAsync(Server server, MonitorStatus status, string user, CancellationToken ct, bool force = false)
    {
        if (status.Legacy is not { } legacy) return (TakeOver.Done, "nothing to take over");
        if (legacy.Unmapped.Count > 0 && !force)
        {
            var text = $"altes Überwachungs-Skript bleibt an: {legacy.Unmapped.Count} Einträge starten etwas anderes als eine Unit ({string.Join("; ", legacy.Unmapped)})";
            await audit.WriteAsync("monitor-takeover", false, server: server.Name, detail: text, user: user);
            return (TakeOver.Unmapped, text);
        }
        var checks = $"{legacy.Checks.Count} {(legacy.Checks.Count == 1 ? "Prüfung" : "Prüfungen")}";
        var (_, error) = await ChangeAsync(server, s => (MergeLegacy(s, legacy), null), _ => $"aus dem alten Skript übernommen: {checks}", ct, user);
        if (error is not null)
        {
            await audit.WriteAsync("monitor-takeover", false, server: server.Name, detail: "Einstellungen nicht gespeichert: " + error, user: user);
            return (TakeOver.SaveFailed, error);
        }
        if (!legacy.CronActive) return (TakeOver.Done, "checks taken over; the old script was already off");
        var (ok, cron) = await SetLegacyCronAsync(server, enabled: false, ct, user);
        var dropped = legacy.Unmapped.Count > 0 ? $", nicht übernommen: {string.Join("; ", legacy.Unmapped)}" : "";
        var detail = ok ? $"{checks} übernommen, Überwachung an, altes Skript aus{dropped}" : $"{checks} übernommen, altes Skript nicht abgeschaltet: {cron}";
        await audit.WriteAsync("monitor-takeover", ok, server: server.Name, detail: detail, user: user);
        if (ok) await GetAsync(server, ct); // the cache shows the script as off at once
        return (ok ? TakeOver.Done : TakeOver.CronFailed, detail);
    }

    public async Task<(bool Ok, string Text)> SetLegacyCronAsync(Server server, bool enabled, CancellationToken ct, string? user = null)
    {
        var r = await agents.SendAsync(server, HttpMethod.Post, $"v1/monitor/legacy/{(enabled ? "enable" : "disable")}", null, ProtocolJson.Default.ErrorResult, ct);
        var text = r.Ok ? r.Value?.Error ?? "" : r.Error ?? "Agent nicht erreichbar";
        await audit.WriteAsync("monitor-legacy-cron", r.Ok, server: server.Name, detail: text, user: user);
        return (r.Ok, text);
    }

    /// <summary>
    /// Saves the monitoring of one unit: its check replaces the old one, everything else stays. A unit that only
    /// does what the server's default says gets no entry of its own.
    /// </summary>
    public Task<SaveResult> SaveUnitAsync(Server server, string unit, UnitCheck check, CancellationToken ct, string? user = null) =>
        ChangeAsync(server, s => WithUnit(s, unit, check), _ => $"{unit}: {Describe(check)}", ct, user);

    /// <summary>Removes the check of a unit that the server no longer has; refused when there is none.</summary>
    public Task<SaveResult> RemoveCheckAsync(Server server, string unit, CancellationToken ct) =>
        ChangeAsync(server, s => s.Checks?.Any(c => c.Unit == unit) == true
            ? (s with { Checks = s.Checks.Where(c => c.Unit != unit).ToList() }, null)
            : (null, $"unit {unit} not found"), _ => $"{unit}: Prüfung entfernt (Unit gibt es nicht mehr)", ct);

    /// <summary>How one unit is checked: by its containers, by URLs (all must answer 2xx), or not at all.</summary>
    public sealed record UnitCheck(string Mode, IReadOnlyList<string> Urls, bool AutoRestart);

    public static string Describe(UnitCheck c) => c.Mode switch
    {
        "url" => $"URL {string.Join(" ", c.Urls)}{(c.AutoRestart ? ", Neustart automatisch" : ", ohne Neustart")}",
        "off" => "nicht überwacht",
        _ => $"Container-Zustand{(c.AutoRestart ? ", Neustart automatisch" : ", ohne Neustart")}",
    };

    /// <summary>The unit's current check as the unit page shows it.</summary>
    public static UnitCheck CheckOf(MonitorSettings settings, string unit)
    {
        var c = settings.Checks?.FirstOrDefault(c => c.Unit == unit);
        if (c is null) return new UnitCheck(settings.WatchAll ? "containers" : "off", [], true);
        var urls = MonitorCheck.AllUrls(c);
        return new UnitCheck(!c.Enabled ? "off" : urls.Count == 0 ? "containers" : "url", urls, c.AutoRestart);
    }

    /// <summary>The settings with this unit's check replaced; an error text for an url check without URL.</summary>
    public static (MonitorSettings? Settings, string? Error) WithUnit(MonitorSettings settings, string unit, UnitCheck check)
    {
        var urls = check.Urls.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).ToList();
        MonitorCheck? entry = check.Mode switch
        {
            "url" when urls.Count == 0 => null,
            "url" => new MonitorCheck(unit, urls[0], check.AutoRestart, MoreUrls: urls.Count > 1 ? urls[1..] : null),
            "off" => settings.WatchAll ? new MonitorCheck(unit, null, check.AutoRestart, Enabled: false) : null,
            _ => settings.WatchAll && check.AutoRestart ? null : new MonitorCheck(unit, null, check.AutoRestart),
        };
        if (check.Mode == "url" && urls.Count == 0) return (null, "Für die URL-Prüfung eine Adresse eintragen, z. B. http://127.0.0.1:28001/health.php");
        var checks = (settings.Checks ?? []).Where(c => c.Unit != unit).ToList();
        if (entry is not null) checks.Add(entry);
        return (settings with { Checks = checks.OrderBy(c => c.Unit, StringComparer.Ordinal).ToList() }, null);
    }

    /// <summary>The settings with the server-wide values replaced; the checks of the units stay.</summary>
    public static MonitorSettings WithServerValues(MonitorSettings settings, ServerValues v)
    {
        var mail = (v.MailTo ?? "").Split([',', ';', ' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        return settings with
        {
            Enabled = v.Enabled,
            IntervalSeconds = Math.Clamp(v.IntervalMinutes, 1, 60) * 60,
            Attempts = Math.Clamp(v.Attempts, 1, 10),
            RetryDelaySeconds = Math.Clamp(v.RetryDelaySeconds, 5, 120),
            MaxRestarts = Math.Clamp(v.MaxRestarts, 1, 20),
            RestartWindowMinutes = Math.Clamp(v.RestartWindowHours, 1, 24) * 60,
            WatchAll = v.WatchAll,
            MailTo = mail,
            MailFrom = string.IsNullOrWhiteSpace(v.MailFrom) ? null : v.MailFrom.Trim(),
        };
    }

    /// <summary>What applies to all units of a server: on/off, timing, restart limit, mail.</summary>
    public sealed class ServerValues
    {
        public bool Enabled { get; set; }
        public int IntervalMinutes { get; set; } = 5;
        public int Attempts { get; set; } = 3;
        public int RetryDelaySeconds { get; set; } = 15;
        public int MaxRestarts { get; set; } = 3;
        public int RestartWindowHours { get; set; } = 6;
        public bool WatchAll { get; set; } = true;
        public string? MailTo { get; set; }
        public string? MailFrom { get; set; }

        public static ServerValues From(MonitorSettings s) => new()
        {
            Enabled = s.Enabled,
            IntervalMinutes = Math.Max(1, s.IntervalSeconds / 60),
            Attempts = s.Attempts,
            RetryDelaySeconds = s.RetryDelaySeconds,
            MaxRestarts = s.MaxRestarts,
            RestartWindowHours = Math.Max(1, s.RestartWindowMinutes / 60),
            WatchAll = s.WatchAll,
            MailTo = string.Join(", ", s.MailTo ?? []),
            MailFrom = s.MailFrom,
        };
    }

    public void Forget(Guid server) => cache.Forget(server);

    public async Task<MailResult> TestMailAsync(Server server, string? to, CancellationToken ct)
    {
        var r = await agents.TestMailAsync(server, to, ct);
        var text = r.Ok ? r.Value?.Error ?? "" : r.Error ?? "Agent nicht erreichbar";
        await audit.WriteAsync("monitor-test-mail", r.Ok, server: server.Name, detail: text);
        return new MailResult(r.Ok, text, r.Status == 400);
    }
}

/// <summary>
/// Fetches every agent's monitor state in the background for the overview, and writes the monitor's events
/// (restarts, recoveries, ...) into the audit log as user "monitor", each once.
/// </summary>
public sealed class MonitorRefreshService(IServiceScopeFactory scopes, IOptions<HubOptions> options, IHostApplicationLifetime lifetime,
    ILogger<MonitorRefreshService> log) : BackgroundService
{
    // A takeover that could not finish (entries that are no unit, agent errors) is tried again only after this
    // long, so the audit log gets one entry per hour at most instead of one per minute.
    private static readonly TimeSpan TakeOverRetry = TimeSpan.FromHours(1);
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _takeOverTried = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(options.Value.MonitorRefreshSeconds);
        if (interval <= TimeSpan.Zero) return;
        try
        {
            await HubStartup.WhenStartedAsync(lifetime, TimeSpan.FromSeconds(15), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning(ex, "background refresh of the monitors failed");
                }
                await Task.Delay(interval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // hub is shutting down
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        List<Guid> ids;
        await using (var scope = scopes.CreateAsyncScope())
            ids = await scope.ServiceProvider.GetRequiredService<HubDbContext>().Servers
                .Where(s => s.AgentPublicKeyPem != null).Select(s => s.Id).ToListAsync(ct);
        await Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (id, token) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            var server = await db.Servers.FirstOrDefaultAsync(s => s.Id == id, token);
            if (server is null) return;
            var monitors = scope.ServiceProvider.GetRequiredService<MonitorService>();
            var (status, _) = await monitors.GetAsync(server, token);
            if (status is null) return;
            await ImportEventsAsync(db, scope.ServiceProvider.GetRequiredService<AuditService>(), server, status.Events);
            if (options.Value.MonitorTakeOverLegacy && status.Legacy is { CronActive: true }
                && (!_takeOverTried.TryGetValue(server.Id, out var tried) || DateTimeOffset.UtcNow - tried > TakeOverRetry))
            {
                var (result, text) = await monitors.TakeOverLegacyAsync(server, status, "auto", token);
                if (result == MonitorService.TakeOver.Done) _takeOverTried.TryRemove(server.Id, out _);
                else _takeOverTried[server.Id] = DateTimeOffset.UtcNow;
                log.LogInformation("old monitoring script on {Server}: {Result} - {Text}", server.Name, result, text);
            }
        });
    }

    internal static async Task ImportEventsAsync(HubDbContext db, AuditService audit, Server server, IReadOnlyList<MonitorEvent> events)
    {
        if (events.Count == 0)
        {
            // The agent has no event file (any more): its next event is number 1.
            if (server.MonitorEventId is null) return;
            server.MonitorEventId = null;
            await db.SaveChangesAsync();
            return;
        }
        // The database keeps microseconds, the agent's times are finer.
        var tolerance = TimeSpan.FromMilliseconds(1);
        async Task<List<AuditEntry>> LoggedAsync(DateTimeOffset from, DateTimeOffset to)
        {
            var (min, max) = (from - tolerance, to + tolerance);
            return await db.Audit.AsNoTracking().Where(a => a.User == "monitor" && a.Server == server.Name && a.At >= min && a.At <= max).ToListAsync();
        }
        bool IsLogged(List<AuditEntry> logged, MonitorEvent e) =>
            logged.Any(a => a.Action == "monitor-" + e.Type && (a.At - e.At).Duration() <= tolerance && a.Unit == UnitOf(e));

        var last = server.MonitorEventId ?? 0;
        // The agent lost its event file and counts from 1 again: the newest number is smaller than the last one seen, or
        // the counter has caught up and the event with that number is another one than the one in the log.
        if (events[^1].Id < last || events.FirstOrDefault(e => e.Id == last) is { } seen && !IsLogged(await LoggedAsync(seen.At, seen.At), seen)) last = 0;
        var fresh = events.Where(e => e.Id > last).OrderBy(e => e.Id).ToList();
        if (fresh.Count == 0) return;
        // A list read from the start can hold events that are in the log already (server enrolled again, same file).
        var known = await LoggedAsync(fresh.Min(e => e.At), fresh.Max(e => e.At));
        foreach (var e in fresh.Where(e => !IsLogged(known, e)))
            audit.Add("monitor-" + e.Type, e.Type is "restarted" or "recovered", server: server.Name, unit: UnitOf(e), detail: e.Text, user: "monitor", at: e.At);
        server.MonitorEventId = fresh[^1].Id;
        // Entries and number together: a hub that stops in between must not write them again.
        await db.SaveChangesAsync();
    }

    private static string? UnitOf(MonitorEvent e) => e.Unit.IndexOf('/') > 0 ? e.Unit : null;
}
