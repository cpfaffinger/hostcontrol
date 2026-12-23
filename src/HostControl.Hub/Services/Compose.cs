using System.Collections.Concurrent;
using System.Text.Json;
using HostControl.Hub.Data;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Services;

/// <summary>What the hub last learned about the compose projects of one server; <see cref="Projects"/> is null when the agent did not answer.</summary>
public sealed record ServerCompose(IReadOnlyList<ComposeProjectImages>? Projects, LegacyComposeUpdaterInfo? Legacy, string? Error, DateTimeOffset FetchedAt)
{
    public ComposeProjectImages? Project(string name) => Projects?.FirstOrDefault(p => p.Name == name);
}

/// <summary>A compose update the hub started and follows until it has finished.</summary>
public sealed record StartedComposeUpdate(JobInfo Job, Task<ComposeUpdateOutcome> Done);

/// <summary>
/// Updates of compose projects: the agent pulls and builds the project's images, recreates the containers whose image
/// changed and rolls back when they do not get healthy (ComposeOperations on the agent). The hub starts them (by hand
/// or <see cref="ImageAutoUpdateService"/> at night), follows the job to its end and keeps the history in image_updates
/// (kind compose). The history entry is written when the job starts (result running), so a hub that restarts in
/// between - it may be part of the project being updated - picks the job up again (<see cref="ResumeAsync"/>).
/// </summary>
public sealed class ComposeService(IServiceScopeFactory scopes, JobAuditTracker audited, UnitCache units, IOptions<HubOptions> options, ILogger<ComposeService> log)
{
    private readonly ConcurrentDictionary<Guid, ServerCompose> _cache = new();
    private readonly ConcurrentDictionary<(Guid Server, string Project), byte> _running = new();
    // "server id/project" → image ids whose update was rolled back there: the automatic run does not apply them again
    // (a person can). Kept in a file: the history holds the ids only of updates with a single changed image.
    private readonly Lock _failedGate = new();
    private Dictionary<string, string[]>? _failed;

    private string FailedPath => Path.Combine(options.Value.DataPath, "compose-failed-images.json");

    /// <summary>Pause between two looks at a running job.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Longest a compose job may take (pulls, builds, health wait, rollback).</summary>
    public TimeSpan JobTimeout { get; set; } = TimeSpan.FromMinutes(120);

    public ServerCompose? Cached(Guid server) => _cache.GetValueOrDefault(server);

    /// <summary>The server was removed.</summary>
    public void Forget(Guid server)
    {
        _cache.TryRemove(server, out _);
        ChangeFailed(failed =>
        {
            var keys = failed.Keys.Where(k => k.StartsWith($"{server}/", StringComparison.Ordinal)).ToList();
            foreach (var key in keys) failed.Remove(key);
            return keys.Count > 0;
        });
    }

    public bool IsRunning(Guid server, string project) => _running.ContainsKey((server, project));

    /// <summary>True while the project waits for its turn in an <see cref="UpdateAllAsync"/> that is under way.</summary>
    public bool IsQueued(Guid server, string project) => false;

    /// <summary>Image ids whose update was rolled back on this project (not applied again automatically).</summary>
    public IReadOnlyList<string> FailedImages(Guid server, string project)
    {
        lock (_failedGate) return LoadFailed().GetValueOrDefault($"{server}/{project}") ?? [];
    }

    /// <summary>Applies a change (true: something changed) and saves it.</summary>
    private void ChangeFailed(Func<Dictionary<string, string[]>, bool> change)
    {
        lock (_failedGate)
        {
            var failed = LoadFailed();
            if (!change(failed)) return;
            try
            {
                Directory.CreateDirectory(options.Value.DataPath);
                var tmp = FailedPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(failed));
                File.Move(tmp, FailedPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogWarning(ex, "{Path} not written", FailedPath);
            }
        }
    }

    private Dictionary<string, string[]> LoadFailed()
    {
        if (_failed is not null) return _failed;
        try
        {
            if (File.Exists(FailedPath)) _failed = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(FailedPath));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "{Path} unreadable, no images are held back", FailedPath);
        }
        return _failed ??= [];
    }

    public async Task<ServerCompose> GetAsync(Server server, AgentClient agents, TimeSpan maxAge, CancellationToken ct) =>
        Cached(server.Id) is { } known && DateTimeOffset.UtcNow - known.FetchedAt <= maxAge ? known : await RefreshAsync(server, agents, ct);

    public async Task<ServerCompose> RefreshAsync(Server server, AgentClient agents, CancellationToken ct)
    {
        var r = await agents.GetAsync(server, "v1/compose", ProtocolJson.Default.ComposeStatus, ct);
        if (!r.Ok || r.Value is not { } status)
        {
            var error = r.Status == 404 ? "Der Agent kann das noch nicht (zu alt) – er bekommt das Update automatisch." : r.Error ?? "Agent nicht erreichbar";
            var previous = Cached(server.Id);
            return _cache[server.Id] = new ServerCompose(previous?.Projects, previous?.Legacy, error, DateTimeOffset.UtcNow);
        }
        return _cache[server.Id] = new ServerCompose(status.Projects, status.Legacy, null, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Orders the update (<paramref name="apply"/> false: only pull and build) of one project and follows it in the
    /// background; null with the agent's error (and HTTP status) when it was refused. <paramref name="confirm"/> is the
    /// project name for production servers.
    /// </summary>
    public async Task<(StartedComposeUpdate? Started, string? Error, int Status)> StartAsync(Server server, string project, bool apply, string trigger, string? user,
        string? confirm, AgentClient agents, CancellationToken ct, IReadOnlyList<string>? hold = null)
    {
        if (!_running.TryAdd((server.Id, project), 0)) return (null, "für dieses Projekt läuft schon ein Update", StatusCodes.Status409Conflict);
        var handedOver = false;
        try
        {
            var action = apply ? "compose-update" : "compose-check";
            var r = await agents.OrderComposeUpdateAsync(server, project, new ComposeUpdateRequest(confirm?.Trim(), apply, hold is { Count: > 0 } ? hold : null), ct);
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AuditService>().WriteAsync(action, r.Ok, server: server.Name,
                unit: $"{UnitKinds.Compose}/{project}", detail: r.Ok ? $"{trigger}, job {r.Value!.Id}" : r.Error, user: user);
            if (!r.Ok || r.Value is not { } job)
                return (null, r.Error?.Contains("unknown action", StringComparison.Ordinal) == true
                    ? "Der Agent kann das noch nicht (zu alt) – er bekommt das Update automatisch." : r.Error ?? "Agent nicht erreichbar", r.Status);
            // The unit page and the API's getJob would write a short "...-done" entry; the hub writes one with the outcome.
            audited.TryMarkAudited(server.Id, job.Id);
            units.Invalidate(server.Id);
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            var entry = new ImageUpdate
            {
                ServerId = server.Id,
                Server = server.Name,
                Kind = UnitKinds.Compose,
                Unit = project,
                Result = "running",
                Trigger = trigger,
                User = Cut(user, 128),
                JobId = job.Id,
                StartedAt = DateTimeOffset.UtcNow,
                Detail = apply ? null : "nur prüfen",
            };
            db.ImageUpdates.Add(entry);
            await db.SaveChangesAsync(CancellationToken.None);
            Task<ComposeUpdateOutcome> done;
            // Detached from the request: an update outlives the page request that started it.
            using (ExecutionContext.SuppressFlow())
                done = Task.Run(() => FollowAsync(entry.Id, server.Id, server.Name, project, job.Id, trigger, user));
            handedOver = true;
            return (new StartedComposeUpdate(job, done), null, StatusCodes.Status202Accepted);
        }
        finally
        {
            if (!handedOver) _running.TryRemove((server.Id, project), out _);
        }
    }

    /// <summary>Updates the given projects one after the other in the background. Returns at once; the history shows the results.</summary>
    public Task UpdateAllAsync(Server server, IReadOnlyList<string> projects, string trigger, string? user)
    {
        Task run;
        using (ExecutionContext.SuppressFlow())
            run = Task.Run(async () =>
            {
                foreach (var project in projects)
                {
                    try
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        var (started, error, _) = await StartAsync(server, project, true, trigger, user, project,
                            scope.ServiceProvider.GetRequiredService<AgentClient>(), CancellationToken.None);
                        if (started is null) log.LogWarning("compose update of {Server} {Project} not started: {Error}", server.Name, project, error);
                        else await started.Done;
                    }
                    catch (Exception ex)
                    {
                        log.LogError(ex, "compose update of {Server} {Project} failed", server.Name, project);
                    }
                }
            });
        return run;
    }

    /// <summary>Follows the jobs of history entries still marked running (the hub restarted while they ran). Called once at the start.</summary>
    public async Task ResumeAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var open = await scope.ServiceProvider.GetRequiredService<HubDbContext>().ImageUpdates.AsNoTracking()
            .Where(h => h.Kind == UnitKinds.Compose && h.Result == "running").ToListAsync(ct);
        foreach (var h in open)
        {
            if (h.JobId is null || !_running.TryAdd((h.ServerId, h.Unit), 0)) continue;
            log.LogInformation("compose update {Server} {Project}: following job {Job} again after the hub restart", h.Server, h.Unit, h.JobId);
            using (ExecutionContext.SuppressFlow())
                _ = Task.Run(() => FollowAsync(h.Id, h.ServerId, h.Server, h.Unit, h.JobId, h.Trigger, h.User));
        }
    }

    private async Task<ComposeUpdateOutcome> FollowAsync(long entryId, Guid serverId, string serverName, string project, string jobId, string trigger, string? user)
    {
        ComposeUpdateOutcome outcome;
        try
        {
            outcome = await WaitAsync(serverId, jobId);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "compose update of {Server} {Project}: following the job failed", serverName, project);
            outcome = new ComposeUpdateOutcome("failed", [], [], "Hub: " + ex.Message);
        }
        try
        {
            await RecordAsync(entryId, serverId, serverName, project, jobId, trigger, user, outcome);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "compose update of {Server} {Project}: history entry not written", serverName, project);
        }
        finally
        {
            _running.TryRemove((serverId, project), out _);
        }
        return outcome;
    }

    private async Task<ComposeUpdateOutcome> WaitAsync(Guid serverId, string jobId)
    {
        var deadline = DateTimeOffset.UtcNow + JobTimeout;
        var misses = 0;
        while (true)
        {
            await Task.Delay(PollInterval);
            await using var scope = scopes.CreateAsyncScope();
            var server = await scope.ServiceProvider.GetRequiredService<HubDbContext>().Servers.AsNoTracking().FirstOrDefaultAsync(s => s.Id == serverId);
            if (server is null) return new ComposeUpdateOutcome("failed", [], [], "Server wurde entfernt");
            var r = await scope.ServiceProvider.GetRequiredService<AgentClient>().GetAsync(server, $"v1/jobs/{jobId}", ProtocolJson.Default.JobInfo, CancellationToken.None);
            if (r.Ok && r.Value is { } now)
            {
                misses = 0;
                if (now.State != JobStates.Running) return OutcomeOf(now);
            }
            // A compose project can take the network down for a while (or the hub itself): be patient.
            else if (r.Status == 404 || ++misses >= 60)
            {
                return new ComposeUpdateOutcome("failed", [], [],
                    r.Status == 404 ? "Auftrag auf dem Agent nicht mehr vorhanden (Agent neu gestartet?)" : "Agent antwortet nicht mehr: " + r.Error);
            }
            if (DateTimeOffset.UtcNow > deadline) return new ComposeUpdateOutcome("failed", [], [], "keine Rückmeldung in " + JobTimeout.TotalMinutes + " min");
        }
    }

    /// <summary>The outcome line of a finished compose job; without one (crash) from the job's state.</summary>
    public static ComposeUpdateOutcome OutcomeOf(JobInfo job)
    {
        var lines = job.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines.Reverse())
        {
            if (!line.StartsWith(ComposeUpdateOutcome.Marker, StringComparison.Ordinal)) continue;
            try
            {
                if (JsonSerializer.Deserialize(line[ComposeUpdateOutcome.Marker.Length..], ProtocolJson.Default.ComposeUpdateOutcome) is { } o) return o;
            }
            catch (JsonException)
            {
                break;
            }
        }
        return new ComposeUpdateOutcome(job.State == JobStates.Succeeded ? "updated" : "failed", [], [], lines.LastOrDefault());
    }

    /// <summary>The history entry's text for an outcome: what changed, pull and build errors, the note.</summary>
    public static string? DetailOf(ComposeUpdateOutcome o)
    {
        var parts = new List<string>();
        if (o.Detail is { Length: > 0 } d && !o.Errors.Contains(d) && d != string.Join("; ", o.Errors)) parts.Add(d);
        parts.AddRange(o.Errors);
        parts.AddRange(o.Changes.Select(c => $"{c.Service}: {c.Reference} {Short(c.FromVersion, c.FromImageId)} → {Short(c.ToVersion, c.ToImageId)}"));
        return parts.Count == 0 ? null : string.Join("\n", parts);

        static string Short(string? version, string? id) =>
            version ?? (id is null ? "?" : (id.StartsWith("sha256:", StringComparison.Ordinal) ? id[7..] : id) is var x && x.Length > 12 ? x[..12] : x);
    }

    private async Task RecordAsync(long entryId, Guid serverId, string serverName, string project, string jobId, string trigger, string? user, ComposeUpdateOutcome o)
    {
        var key = $"{serverId}/{project}";
        if (o.Result == "rolled-back")
            ChangeFailed(failed =>
            {
                failed[key] = o.Changes.Select(c => c.ToImageId).OfType<string>().ToArray();
                return true;
            });
        else if (o.Result is "updated" or "partial" or "current") ChangeFailed(failed => failed.Remove(key));

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
        var entry = await db.ImageUpdates.FirstOrDefaultAsync(h => h.Id == entryId);
        if (entry is null)
        {
            entry = new ImageUpdate { ServerId = serverId, Server = serverName, Kind = UnitKinds.Compose, Unit = project, Trigger = trigger, User = Cut(user, 128), JobId = jobId };
            db.ImageUpdates.Add(entry);
        }
        var single = o.Changes.Count == 1 ? o.Changes[0] : null;
        entry.Result = o.Result;
        entry.FinishedAt = DateTimeOffset.UtcNow;
        entry.Container = Cut(string.Join(", ", o.Changes.Select(c => c.Service).Distinct()), 160);
        entry.Reference = Cut(string.Join(", ", o.Changes.Select(c => c.Reference).OfType<string>().Distinct()), 255);
        entry.FromVersion = Cut(single?.FromVersion, 128);
        entry.ToVersion = Cut(single?.ToVersion, 128);
        entry.FromDigest = Cut(single?.FromImageId, 80);
        entry.ToDigest = Cut(single?.ToImageId, 80);
        entry.Detail = Cut(DetailOf(o), 2000);
        await db.SaveChangesAsync();

        var changed = o.Changes.Select(c => c.Service).Distinct().ToList();
        var text = o.Result switch
        {
            "updated" or "partial" or "pending" or "held" => $"{o.Result}: {string.Join(", ", changed)}" + (o.Errors.Count > 0 ? $"; {string.Join("; ", o.Errors)}" : ""),
            "current" => "aktuell",
            _ => $"{o.Result}: {o.Detail}",
        };
        await scope.ServiceProvider.GetRequiredService<AuditService>().WriteAsync("compose-update-done", o.Result is "updated" or "current" or "pending",
            server: serverName, unit: $"{UnitKinds.Compose}/{project}", detail: Cut($"{trigger}, job {jobId}: {text}", 2000), user: user);
        log.LogInformation("compose update {Server} {Project} ({Trigger}): {Result} {Text}", serverName, project, trigger, o.Result, text);
        units.Invalidate(serverId);
        _cache.TryRemove(serverId, out _);
    }

    private static string? Cut(string? s, int max) => s is { Length: > 0 } ? s.Length > max ? s[..max] : s : null;

    /// <summary>Switches docker-housekeeping's compose phase off or on again; written to the audit log.</summary>
    public async Task<(bool Ok, string Text)> SetLegacyAsync(Server server, bool enabled, AgentClient agents, AuditService audit, string? user, CancellationToken ct)
    {
        var r = await agents.SendAsync(server, HttpMethod.Post, $"v1/compose/legacy/{(enabled ? "enable" : "disable")}", null, ProtocolJson.Default.ErrorResult, ct);
        var text = r.Ok ? r.Value?.Error ?? "" : r.Error ?? "Agent nicht erreichbar";
        await audit.WriteAsync(enabled ? "compose-legacy-on" : "compose-takeover", r.Ok, server: server.Name, detail: text, user: user);
        _cache.TryRemove(server.Id, out _);
        return (r.Ok, text);
    }

    /// <summary>
    /// Projects the nightly run updates on this server, in order: running (or partly running), not switched off in
    /// their .env (HOSTCONTROL_AUTOUPDATE=0), not done tonight yet. The hub's own project comes last: updating it
    /// restarts the hub.
    /// </summary>
    public static IReadOnlyList<string> AutoCandidates(ServerCompose state, IReadOnlySet<string> doneTonight) =>
        (state.Projects ?? [])
        .Where(p => p.AutoUpdate && p.State is "running" or "partial" && !doneTonight.Contains(p.Name))
        .OrderBy(p => p.Services.Any(s => s.Reference?.Contains("/hostcontrol", StringComparison.Ordinal) == true) ? 1 : 0)
        .ThenBy(p => p.Name, StringComparer.Ordinal)
        .Select(p => p.Name).ToList();
}
