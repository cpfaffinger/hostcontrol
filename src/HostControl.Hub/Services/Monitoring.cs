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
    public async Task<(MonitorStatus? Status, string? Error, bool Refused)> SaveAsync(Server server, MonitorSettings settings, string auditDetail, CancellationToken ct)
    {
        var o = options.Value;
        if (settings.Enabled && settings.MailTo is not { Count: > 0 } && o.MonitorMailToList.Count > 0) settings = settings with { MailTo = o.MonitorMailToList };
        if (string.IsNullOrWhiteSpace(settings.MailFrom) && !string.IsNullOrWhiteSpace(o.MonitorMailFrom)) settings = settings with { MailFrom = o.MonitorMailFrom };
        var r = await agents.SetMonitorAsync(server, settings, ct);
        var mail = settings.MailTo is { Count: > 0 } to ? string.Join(", ", to) : "–";
        await audit.WriteAsync("monitor-settings", r.Ok, server: server.Name, detail: r.Ok ? $"{auditDetail}; Mail an {mail}" : r.Error);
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

    public async Task<(bool Ok, string Text)> SetPulseserviceCronAsync(Server server, bool enabled, CancellationToken ct)
    {
        var r = await agents.SendAsync(server, HttpMethod.Post, $"v1/monitor/pulseservice/{(enabled ? "enable" : "disable")}", null, ProtocolJson.Default.ErrorResult, ct);
        var text = r.Ok ? r.Value?.Error ?? "" : r.Error ?? "Agent nicht erreichbar";
        await audit.WriteAsync("pulseservice-cron", r.Ok, server: server.Name, detail: text);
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
public sealed class MonitorRefreshService(MonitorCache cache, IServiceScopeFactory scopes, IOptions<HubOptions> options, ILogger<MonitorRefreshService> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(options.Value.MonitorRefreshSeconds);
        if (interval <= TimeSpan.Zero) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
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
            var (status, _) = await scope.ServiceProvider.GetRequiredService<MonitorService>().GetAsync(server, token);
            if (status is null || status.Events.Count == 0) return;
            await ImportEventsAsync(db, scope.ServiceProvider.GetRequiredService<AuditService>(), server, status.Events);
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
