using System.Collections.Concurrent;
using HostControl.Hub.Data;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Services;

/// <summary>What the hub last learned about the units of one server.</summary>
/// <param name="Units">Null when the agent did not answer (see <paramref name="Error"/>).</param>
/// <param name="LastKnownUnits">After a failed fetch: the list of the last successful one, for the web UI (not the API).</param>
/// <param name="Outdated">The units changed since: too old for every reader.</param>
public sealed record UnitSnapshot(IReadOnlyList<UnitSummary>? Units, string? Error, DateTimeOffset FetchedAt,
    IReadOnlyList<UnitSummary>? LastKnownUnits = null, DateTimeOffset? LastKnownAt = null, bool Outdated = false)
{
    public TimeSpan Age => Outdated ? TimeSpan.MaxValue : DateTimeOffset.UtcNow - FetchedAt;
}

public static class HubStartup
{
    /// <summary>
    /// Waits until the web host has started, and a little longer. Background work that starts earlier competes for
    /// the CPU with the hub's own start (a loaded host needs well over 20 s for it) and runs into its timeouts.
    /// </summary>
    public static async Task WhenStartedAsync(IHostApplicationLifetime lifetime, TimeSpan extra, CancellationToken ct)
    {
        var started = new TaskCompletionSource();
        await using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
        await using (ct.Register(() => started.TrySetCanceled(ct)))
            await started.Task;
        await Task.Delay(extra, ct);
    }
}

/// <summary>
/// Unit lists of all servers, kept by the hub so that the overview does not wait for every agent on every view.
/// Readers ask for a maximum age; an older list is fetched again, once per server however many readers ask at the
/// same time (they all wait for the same call). <see cref="UnitRefreshService"/> keeps the lists warm.
/// </summary>
public sealed class UnitCache(IServiceScopeFactory scopes, IHostApplicationLifetime lifetime, ILogger<UnitCache> log)
{
    /// <summary>How long one fetch waits for an agent. A dead agent behind Cloudflare can take far longer to fail.</summary>
    public TimeSpan AgentWait { get; internal set; } = TimeSpan.FromSeconds(8);
    // A failed fetch waits up to twice AgentWait (one retry after a timeout).

    private readonly ConcurrentDictionary<Guid, UnitSnapshot> _snapshots = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();
    // Counts Invalidate per server: a list that was being read meanwhile is outdated when it arrives.
    private readonly ConcurrentDictionary<Guid, int> _changes = new();

    public UnitSnapshot? Get(Guid serverId) => _snapshots.GetValueOrDefault(serverId);

    /// <summary>
    /// The cached list when it is at most <paramref name="maxAge"/> old, else a fresh one. Readers of the same
    /// server queue up: whoever comes after a fetch that started after their own request takes its result.
    /// </summary>
    public async Task<UnitSnapshot> GetAsync(Guid serverId, TimeSpan maxAge, CancellationToken ct)
    {
        var asked = DateTimeOffset.UtcNow;
        if (Get(serverId) is { } known && known.Age <= maxAge) return known;
        var gate = _gates.GetOrAdd(serverId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (Get(serverId) is { } meanwhile && (meanwhile.Age <= maxAge || !meanwhile.Outdated && meanwhile.FetchedAt >= asked)) return meanwhile;
            // Not bound to the reader: a fetch that has started finishes for those who wait behind it. It ends
            // after AgentWait at the latest, or when the hub shuts down.
            return await FetchAsync(serverId);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The server's units changed (an action ran): the next reader fetches them again, the old list stays visible meanwhile.</summary>
    public void Invalidate(Guid serverId)
    {
        _changes.AddOrUpdate(serverId, 1, (_, n) => n + 1);
        MarkOutdated(serverId);
    }

    private void MarkOutdated(Guid serverId)
    {
        if (_snapshots.TryGetValue(serverId, out var known))
            _snapshots.TryUpdate(serverId, known with { Outdated = true }, known);
    }

    public void Forget(Guid serverId)
    {
        _snapshots.TryRemove(serverId, out _);
        // A fetch that holds the gate keeps its own reference; later readers of a re-added server get a new one.
        _gates.TryRemove(serverId, out _);
    }

    private async Task<UnitSnapshot> FetchAsync(Guid serverId)
    {
        var changes = _changes.GetValueOrDefault(serverId);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            var server = await db.Servers.FirstOrDefaultAsync(s => s.Id == serverId, lifetime.ApplicationStopping);
            if (server is null)
            {
                Forget(serverId);
                return new UnitSnapshot(null, "server not found", DateTimeOffset.UtcNow);
            }
            if (!server.IsEnrolled) return Store(serverId, new UnitSnapshot(null, "not enrolled yet", DateTimeOffset.UtcNow), changes);

            var agents = scope.ServiceProvider.GetRequiredService<AgentClient>();
            AgentResult<List<UnitSummary>> r = null!;
            // A single slow answer (a loaded hub or host) is tried once more before the server counts as unreachable.
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
                timeout.CancelAfter(AgentWait);
                try
                {
                    r = await agents.GetAsync(server, "v1/units", ProtocolJson.Default.ListUnitSummary, timeout.Token);
                }
                catch (OperationCanceledException) when (!lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    r = AgentResult<List<UnitSummary>>.Fail(0, "agent did not answer in time");
                }
                lifetime.ApplicationStopping.ThrowIfCancellationRequested();
                if (r.Ok || !timeout.IsCancellationRequested) break;
                if (attempt == 1) log.LogInformation("unit list of {Server}: no answer within {Seconds} s, trying once more", server.Name, AgentWait.TotalSeconds);
            }
            var now = DateTimeOffset.UtcNow;
            var snapshot = r.Ok ? new UnitSnapshot(r.Value, null, now) : Failed(serverId, r.Error ?? "agent error", now);

            // The overview shows when an agent was last reached and why not.
            server.LastError = snapshot.Error;
            if (snapshot.Error is null) server.LastSeenAt = now;
            try
            {
                // Not cut short by the agent's timeout: the answer is in, only the bookkeeping is left.
                await db.SaveChangesAsync(lifetime.ApplicationStopping);
            }
            catch (DbUpdateConcurrencyException)
            {
                // deleted meanwhile
            }
            return Store(serverId, snapshot, changes);
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return new UnitSnapshot(Get(serverId)?.Units, "hub is shutting down", DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            // Details only in the log: exception texts can contain internals (connection strings, paths).
            log.LogWarning(ex, "unit list of server {Server} failed", serverId);
            return Store(serverId, Failed(serverId, "the hub could not read the unit list (see the hub log)", DateTimeOffset.UtcNow), changes);
        }
    }

    /// <summary>No list this time; the last one that arrived stays known.</summary>
    private UnitSnapshot Failed(Guid serverId, string error, DateTimeOffset now)
    {
        var previous = Get(serverId);
        return new UnitSnapshot(null, error, now, previous?.Units ?? previous?.LastKnownUnits,
            previous?.Units is not null ? previous.FetchedAt : previous?.LastKnownAt);
    }

    private UnitSnapshot Store(Guid serverId, UnitSnapshot snapshot, int changes)
    {
        _snapshots[serverId] = snapshot;
        if (_changes.GetValueOrDefault(serverId) != changes) MarkOutdated(serverId);
        return snapshot;
    }
}

/// <summary>Refreshes the unit lists of all enrolled servers in the background, so the overview opens with a recent state.</summary>
public sealed class UnitRefreshService(UnitCache cache, IServiceScopeFactory scopes, IOptions<HubOptions> options, IHostApplicationLifetime lifetime,
    ILogger<UnitRefreshService> log) : BackgroundService
{
    private const int Concurrency = 8;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(options.Value.UnitRefreshSeconds);
        if (interval <= TimeSpan.Zero) return;
        try
        {
            await HubStartup.WhenStartedAsync(lifetime, TimeSpan.FromSeconds(5), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    List<Guid> ids;
                    await using (var scope = scopes.CreateAsyncScope())
                        ids = await scope.ServiceProvider.GetRequiredService<HubDbContext>().Servers
                            .Where(s => s.AgentPublicKeyPem != null).Select(s => s.Id).ToListAsync(stoppingToken);
                    // Slightly below the interval: a list a viewer fetched a moment ago is not fetched again.
                    var maxAge = interval * 0.8;
                    await Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = stoppingToken },
                        async (id, ct) => await cache.GetAsync(id, maxAge, ct));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning(ex, "background refresh of the unit lists failed");
                }
                await Task.Delay(interval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // hub is shutting down
        }
    }
}
