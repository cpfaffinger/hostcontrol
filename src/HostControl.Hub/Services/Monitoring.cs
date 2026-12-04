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

    public MonitorSnapshot? Get(Guid server) => _items.TryGetValue(server, out var s) ? s : null;

    public void Set(Guid server, MonitorStatus status) => _items[server] = new MonitorSnapshot(status, null, DateTimeOffset.UtcNow);

    public void SetError(Guid server, string error) =>
        _items.AddOrUpdate(server, _ => new MonitorSnapshot(null, error, DateTimeOffset.UtcNow), (_, old) => old with { Error = error, FetchedAt = DateTimeOffset.UtcNow });

    public void Forget(Guid server) => _items.TryRemove(server, out _);
}

/// <summary>Reads and changes the monitors of the agents; shared by the server page, the API and the CLI.</summary>
public sealed class MonitorService(AgentClient agents, MonitorCache cache, AuditService audit, IOptions<HubOptions> options)
{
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

    /// <summary>
    /// Saves new settings on the agent. Fills in the default recipients and sender when the monitor is on without any.
    /// <c>Refused</c>: the agent rejected the settings themselves (as opposed to not being reachable).
    /// </summary>
    public async Task<(MonitorStatus? Status, string? Error, bool Refused)> SaveAsync(Server server, MonitorSettings settings, string auditDetail, CancellationToken ct,
        string? user = null)
    {
        var o = options.Value;
        if (settings.Enabled && settings.MailTo is not { Count: > 0 } && o.MonitorMailToList.Count > 0) settings = settings with { MailTo = o.MonitorMailToList };
        if (string.IsNullOrWhiteSpace(settings.MailFrom) && !string.IsNullOrWhiteSpace(o.MonitorMailFrom)) settings = settings with { MailFrom = o.MonitorMailFrom };
        var r = await agents.SetMonitorAsync(server, settings, ct);
        // What the agent stored (it normalizes the list), else what was sent.
        var mail = (r.Value?.Settings.MailTo ?? settings.MailTo) is { Count: > 0 } to ? string.Join(", ", to) : "–";
        await audit.WriteAsync("monitor-settings", r.Ok, server: server.Name, detail: r.Ok ? $"{auditDetail}; Mail an {mail}" : r.Error, user: user);
        if (!r.Ok || r.Value is null) return (null, r.Error ?? "Agent nicht erreichbar", r.Status == 400);
        cache.Set(server.Id, r.Value);
        return (r.Value, null, false);
    }

    /// <summary>Takes the checks of the old pulseservice script into the settings (an existing check of the same unit is replaced) and switches the monitor on.</summary>
    public static MonitorSettings MergePulseservice(MonitorSettings settings, PulseserviceInfo pulse)
    {
        var checks = (settings.Checks ?? []).Where(c => pulse.Checks.All(p => p.Unit != c.Unit)).ToList();
        checks.AddRange(pulse.Checks.Select(p => new MonitorCheck(p.Unit, p.Url, AutoRestart: true, Enabled: true, MoreUrls: p.MoreUrls)));
        return settings with { Enabled = true, Checks = checks.OrderBy(c => c.Unit, StringComparer.Ordinal).ToList() };
    }

    /// <summary>What <see cref="TakeOverPulseserviceAsync"/> did.</summary>
    public enum TakeOver { Done, Unmapped, SaveFailed, CronFailed }

    /// <summary>
    /// Retires pulseservice on a server: takes its checks into the monitor (switching it on), and only when that
    /// worked switches pulseservice's cron line off. Nothing happens while an entry restarts something that is not a
    /// unit of the host: switching pulseservice off would leave that service unwatched.
    /// </summary>
    public async Task<(TakeOver Result, string Text)> TakeOverPulseserviceAsync(Server server, MonitorStatus status, string user, CancellationToken ct)
    {
        if (status.Pulseservice is not { } pulse) return (TakeOver.Done, "no pulseservice");
        if (pulse.Unmapped.Count > 0)
        {
            var text = $"pulseservice bleibt an: {pulse.Unmapped.Count} Einträge starten etwas anderes als eine Unit ({string.Join("; ", pulse.Unmapped)})";
            await audit.WriteAsync("pulseservice-takeover", false, server: server.Name, detail: text, user: user);
            return (TakeOver.Unmapped, text);
        }
        var merged = MergePulseservice(status.Settings, pulse);
        var (_, error, _) = await SaveAsync(server, merged, $"pulseservice übernommen: {pulse.Checks.Count} {(pulse.Checks.Count == 1 ? "Prüfung" : "Prüfungen")}", ct, user);
        if (error is not null)
        {
            await audit.WriteAsync("pulseservice-takeover", false, server: server.Name, detail: "Einstellungen nicht gespeichert: " + error, user: user);
            return (TakeOver.SaveFailed, error);
        }
        if (!pulse.CronActive) return (TakeOver.Done, "checks taken over; the cron was already off");
        var (ok, cron) = await SetPulseserviceCronAsync(server, enabled: false, ct, user);
        var detail = ok ? $"{pulse.Checks.Count} Prüfungen übernommen, Überwachung an, pulseservice-Cron aus" : $"Prüfungen übernommen, Cron nicht abgeschaltet: {cron}";
        await audit.WriteAsync("pulseservice-takeover", ok, server: server.Name, detail: detail, user: user);
        if (ok) await GetAsync(server, ct); // the cache shows the cron as off at once
        return (ok ? TakeOver.Done : TakeOver.CronFailed, detail);
    }

    public async Task<(bool Ok, string Text)> SetPulseserviceCronAsync(Server server, bool enabled, CancellationToken ct, string? user = null)
    {
        var r = await agents.SendAsync(server, HttpMethod.Post, $"v1/monitor/pulseservice/{(enabled ? "enable" : "disable")}", null, ProtocolJson.Default.ErrorResult, ct);
        var text = r.Ok ? r.Value?.Error ?? "" : r.Error ?? "Agent nicht erreichbar";
        await audit.WriteAsync("pulseservice-cron", r.Ok, server: server.Name, detail: text, user: user);
        return (r.Ok, text);
    }

    public async Task<(bool Ok, string Text)> TestMailAsync(Server server, string? to, CancellationToken ct)
    {
        var r = await agents.TestMailAsync(server, to, ct);
        var text = r.Ok ? r.Value?.Error ?? "" : r.Error ?? "Agent nicht erreichbar";
        await audit.WriteAsync("monitor-test-mail", r.Ok, server: server.Name, detail: text);
        return (r.Ok, text);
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
            if (status.Events.Count > 0) await ImportEventsAsync(db, scope.ServiceProvider.GetRequiredService<AuditService>(), server, status.Events);
            if (options.Value.MonitorTakeOverPulseservice && status.Pulseservice is { CronActive: true }
                && (!_takeOverTried.TryGetValue(server.Id, out var tried) || DateTimeOffset.UtcNow - tried > TakeOverRetry))
            {
                var (result, text) = await monitors.TakeOverPulseserviceAsync(server, status, "auto", token);
                if (result == MonitorService.TakeOver.Done) _takeOverTried.TryRemove(server.Id, out _);
                else _takeOverTried[server.Id] = DateTimeOffset.UtcNow;
                log.LogInformation("pulseservice on {Server}: {Result} - {Text}", server.Name, result, text);
            }
        });
    }

    internal static async Task ImportEventsAsync(HubDbContext db, AuditService audit, Server server, IReadOnlyList<MonitorEvent> events)
    {
        var last = server.MonitorEventId ?? 0;
        // The agent lost its event file (new installation): start over with what it has now.
        if (events[^1].Id < last) last = 0;
        var fresh = events.Where(e => e.Id > last).OrderBy(e => e.Id).ToList();
        if (fresh.Count == 0) return;
        foreach (var e in fresh)
        {
            var slash = e.Unit.IndexOf('/');
            await audit.WriteAsync("monitor-" + e.Type, e.Type is "restarted" or "recovered", server: server.Name,
                unit: slash > 0 ? e.Unit : null, detail: e.Text, user: "monitor", at: e.At);
        }
        server.MonitorEventId = fresh[^1].Id;
        await db.SaveChangesAsync();
    }
}
