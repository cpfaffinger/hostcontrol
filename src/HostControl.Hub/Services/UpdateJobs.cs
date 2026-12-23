using System.Collections.Concurrent;
using HostControl.Hub.Data;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;

namespace HostControl.Hub.Services;

/// <summary>What following an image update (<see cref="ImageService"/>) and a compose update (<see cref="ComposeService"/>) has in common.</summary>
internal static class UpdateJobs
{
    /// <summary>How long a result is written again while the database does not answer (it may be part of the project being updated).</summary>
    public static readonly TimeSpan RecordTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Waits until the job of a history entry has finished. Without a job: why the hub no longer follows it, which says
    /// nothing about the image. An agent that does not answer and a database error both count as a miss.
    /// </summary>
    public static async Task<(JobInfo? Job, string? Problem)> WaitAsync(IServiceScopeFactory scopes, ILogger log, ImageUpdate entry,
        TimeSpan poll, TimeSpan timeout, int maxMisses)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        var misses = 0;
        while (true)
        {
            await Task.Delay(poll);
            string? miss = null;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var server = await scope.ServiceProvider.GetRequiredService<HubDbContext>().Servers.AsNoTracking().FirstOrDefaultAsync(s => s.Id == entry.ServerId);
                if (server is null) return (null, "Server wurde entfernt");
                var r = await scope.ServiceProvider.GetRequiredService<AgentClient>()
                    .GetAsync(server, $"v1/jobs/{entry.JobId}", ProtocolJson.Default.JobInfo, CancellationToken.None);
                if (r.Ok && r.Value is { } now)
                {
                    if (now.State != JobStates.Running) return (now, null);
                }
                else if (r.Status == 404) return (null, "Auftrag auf dem Agent nicht mehr vorhanden (Agent neu gestartet?)");
                else miss = "Agent antwortet nicht mehr: " + r.Error;
            }
            catch (Exception ex)
            {
                miss = "Hub: " + ex.Message;
                log.LogWarning("{Kind} update of {Server} {Unit}: {Error} - looking again", entry.Kind, entry.Server, entry.Unit, ex.Message);
            }
            misses = miss is null ? 0 : misses + 1;
            if (misses >= maxMisses) return (null, miss);
            if (DateTimeOffset.UtcNow > deadline)
                return (null, $"nach {timeout.TotalMinutes:0} min noch nicht fertig – der Hub verfolgt den Auftrag nicht weiter");
        }
    }

    /// <summary>
    /// Writes to the database in a scope of its own and tries again for <paramref name="limit"/> when that fails; false
    /// when it never worked. The write saves everything at once, so a repeated one does not leave a second entry.
    /// </summary>
    public static async Task<bool> PersistAsync(IServiceScopeFactory scopes, ILogger log, string what, TimeSpan pause, TimeSpan limit,
        Func<IServiceProvider, Task> write)
    {
        var until = DateTimeOffset.UtcNow + limit;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await write(scope.ServiceProvider);
                return true;
            }
            catch (Exception ex)
            {
                if (DateTimeOffset.UtcNow >= until)
                {
                    log.LogError(ex, "{What}: not written to the database", what);
                    return false;
                }
                if (attempt == 1) log.LogWarning(ex, "{What}: database error, trying again", what);
            }
            await Task.Delay(pause);
        }
    }

    /// <summary>
    /// History entry of an update that was asked for but not started: "Alle aktualisieren" promises a result for each
    /// unit. One the nightly run never got through with counts as failed, so that it is mailed. False when the database
    /// did not take it within <paramref name="limit"/>.
    /// </summary>
    public static Task<bool> RefusedAsync(IServiceScopeFactory scopes, ILogger log, TimeSpan pause, Server server, string kind, string unit,
        string trigger, string? user, string? error, string result = "skipped", TimeSpan? limit = null)
    {
        log.LogWarning("{Kind} update of {Server} {Unit} not started: {Error}", kind, server.Name, unit, error);
        return PersistAsync(scopes, log, $"{kind} update of {server.Name} {unit}", pause, limit ?? RecordTimeout, async services =>
        {
            var db = services.GetRequiredService<HubDbContext>();
            var now = DateTimeOffset.UtcNow;
            db.ImageUpdates.Add(new ImageUpdate
            {
                ServerId = server.Id,
                Server = server.Name,
                Kind = kind,
                Unit = unit,
                Result = result,
                Trigger = trigger,
                User = Cut(user, 128),
                StartedAt = now,
                FinishedAt = now,
                Detail = Cut("nicht gestartet: " + (error ?? "Agent nicht erreichbar"), 2000),
            });
            await db.SaveChangesAsync();
        });
    }

    /// <summary>
    /// A text of the agent for a column of this length, null when nothing is left. PostgreSQL refuses a NUL and half a
    /// character: with one of them the result could never be written, and the entry would stay "running".
    /// </summary>
    public static string? Cut(string? s, int max)
    {
        s = s?.Replace("\0", "");
        if (s is not { Length: > 0 }) return null;
        return s.Length <= max ? s : s[..(char.IsHighSurrogate(s[max - 1]) ? max - 1 : max)];
    }
}

/// <summary>Units of "Alle aktualisieren" that wait for their turn: per server one after the other, also over several lists.</summary>
internal sealed class UpdateQueue
{
    private readonly ConcurrentDictionary<(Guid Server, string Unit), byte> _waiting = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _turns = new();

    public bool Contains(Guid server, string unit) => _waiting.ContainsKey((server, unit));

    public void Forget(Guid server)
    {
        foreach (var key in _waiting.Keys.Where(k => k.Server == server)) _waiting.TryRemove(key, out _);
    }

    /// <summary>
    /// Queues the units that are neither waiting nor <paramref name="running"/> yet and updates them in the background.
    /// <paramref name="update"/> marks its unit as running before it first waits for something.
    /// </summary>
    public Task Run(Guid server, IEnumerable<string> units, Func<string, bool> running, Func<string, Task> update)
    {
        var mine = units.Where(u => !running(u) && _waiting.TryAdd((server, u), 0)).ToList();
        // Detached from the request that started it.
        using (ExecutionContext.SuppressFlow())
            return Task.Run(async () =>
            {
                var turn = _turns.GetOrAdd(server, _ => new SemaphoreSlim(1, 1));
                await turn.WaitAsync();
                try
                {
                    foreach (var unit in mine)
                    {
                        if (!Contains(server, unit)) continue; // the server was removed
                        var updating = update(unit);
                        _waiting.TryRemove((server, unit), out _);
                        await updating;
                    }
                }
                finally
                {
                    turn.Release();
                }
            });
    }
}
