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
    private readonly UpdateQueue _queue = new();
    // Last nightly run per project: one that only found what is held back anyway leaves no history entry.
    private readonly ConcurrentDictionary<(Guid Server, string Project), DateTimeOffset> _checked = new();
    // "server id/project" → image ids whose update was rolled back there: the automatic run does not apply them again
    // (a person can). Kept in a file: the history holds the ids only of updates with a single changed image.
    private readonly Lock _failedGate = new();
    private Dictionary<string, string[]>? _failed;

    private string FailedPath => Path.Combine(options.Value.DataPath, "compose-failed-images.json");

    /// <summary>Pause between two looks at a running job.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Longest the hub follows a compose job; more than the agent's own limits add up to (pull 20 min, build 45 min,
    /// up and health wait 20 min, the same again for a rollback).
    /// </summary>
    public TimeSpan JobTimeout { get; set; } = TimeSpan.FromMinutes(150);

    public ServerCompose? Cached(Guid server) => _cache.GetValueOrDefault(server);

    /// <summary>The server was removed.</summary>
    public void Forget(Guid server)
    {
        _cache.TryRemove(server, out _);
        _queue.Forget(server);
        foreach (var key in _checked.Keys.Where(k => k.Server == server)) _checked.TryRemove(key, out _);
        ChangeFailed(failed =>
        {
            var keys = failed.Keys.Where(k => k.StartsWith($"{server}/", StringComparison.Ordinal)).ToList();
            foreach (var key in keys) failed.Remove(key);
            return keys.Count > 0;
        });
    }

    public bool IsRunning(Guid server, string project) => _running.ContainsKey((server, project));

    /// <summary>True while the project waits for its turn in an <see cref="UpdateAllAsync"/> that is under way.</summary>
    public bool IsQueued(Guid server, string project) => _queue.Contains(server, project);

    /// <summary>True when the nightly run has had this project since then (a run without history entry; the others are in the database).</summary>
    public bool CheckedSince(Guid server, string project, DateTimeOffset since) => _checked.TryGetValue((server, project), out var at) && at > since;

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
    /// project name for production servers; image ids in <paramref name="hold"/> and references in
    /// <paramref name="holdReferences"/> are not applied (the nightly run; a person's update applies everything).
    /// </summary>
    public async Task<(StartedComposeUpdate? Started, string? Error, int Status)> StartAsync(Server server, string project, bool apply, string trigger, string? user,
        string? confirm, AgentClient agents, CancellationToken ct, IReadOnlyList<string>? hold = null, IReadOnlyList<string>? holdReferences = null)
    {
        if (!_running.TryAdd((server.Id, project), 0)) return (null, "für dieses Projekt läuft schon ein Update", StatusCodes.Status409Conflict);
        var handedOver = false;
        try
        {
            var r = await agents.OrderComposeUpdateAsync(server, project, new ComposeUpdateRequest(confirm?.Trim(), apply, hold is { Count: > 0 } ? hold : null,
                holdReferences is { Count: > 0 } ? holdReferences : null), ct);
            var job = r.Ok ? r.Value : null;
            var entry = new ImageUpdate
            {
                ServerId = server.Id,
                Server = server.Name,
                Kind = UnitKinds.Compose,
                Unit = project,
                Result = "running",
                Trigger = trigger,
                User = UpdateJobs.Cut(user, 128),
                JobId = job?.Id,
                StartedAt = DateTimeOffset.UtcNow,
                Detail = apply ? null : "nur prüfen",
            };
            // The job runs whether or not the database takes the entry: it is followed either way and recorded at the end.
            await UpdateJobs.PersistAsync(scopes, log, $"start of the compose update of {server.Name} {project}", PollInterval, TimeSpan.Zero, async services =>
            {
                if (job is not null) services.GetRequiredService<HubDbContext>().ImageUpdates.Add(entry);
                await services.GetRequiredService<AuditService>().WriteAsync(apply ? "compose-update" : "compose-check", job is not null, server: server.Name,
                    unit: $"{UnitKinds.Compose}/{project}", detail: job is not null ? $"{trigger}, job {job.Id}" : r.Error, user: user);
            });
            if (job is null)
                return (null, r.Error?.Contains("unknown action", StringComparison.Ordinal) == true
                    ? "Der Agent kann das noch nicht (zu alt) – er bekommt das Update automatisch." : r.Error ?? "Agent nicht erreichbar", r.Status);
            // The unit page and the API's getJob would write a short "...-done" entry; the hub writes one with the outcome.
            audited.TryMarkAudited(server.Id, job.Id);
            units.Invalidate(server.Id);
            if (trigger == "auto") _checked[(server.Id, project)] = entry.StartedAt;
            Task<ComposeUpdateOutcome> done;
            // Detached from the request: an update outlives the page request that started it.
            using (ExecutionContext.SuppressFlow())
                done = Task.Run(() => FollowAsync(entry));
            handedOver = true;
            return (new StartedComposeUpdate(job, done), null, StatusCodes.Status202Accepted);
        }
        finally
        {
            if (!handedOver) _running.TryRemove((server.Id, project), out _);
        }
    }

    /// <summary>
    /// Updates the given projects one after the other in the background, the hub's own last (updating it restarts the
    /// hub and with it ends this list); projects that already wait or are being updated are left out. Returns at once;
    /// the history shows the results, also for a project whose update could not be started.
    /// </summary>
    public Task UpdateAllAsync(Server server, IReadOnlyList<string> projects, string trigger, string? user)
    {
        var known = Cached(server.Id);
        return _queue.Run(server.Id, projects.OrderBy(p => known?.Project(p) is { } x && IsHub(x) ? 1 : 0), p => IsRunning(server.Id, p), async project =>
        {
            string? error;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                (var started, error, _) = await StartAsync(server, project, true, trigger, user, project,
                    scope.ServiceProvider.GetRequiredService<AgentClient>(), CancellationToken.None);
                if (started is not null)
                {
                    await started.Done;
                    return;
                }
            }
            catch (Exception ex)
            {
                log.LogError(ex, "compose update of {Server} {Project} failed", server.Name, project);
                error = "Hub: " + ex.Message;
            }
            await UpdateJobs.RefusedAsync(scopes, log, PollInterval, server, UnitKinds.Compose, project, trigger, user, error);
        });
    }

    /// <summary>
    /// Follows the jobs of history entries still marked running that nobody follows: the hub restarted while they ran,
    /// or could not write their result.
    /// </summary>
    public async Task ResumeAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
        var open = await db.ImageUpdates.AsNoTracking().Where(h => h.Kind == UnitKinds.Compose && h.Result == "running").ToListAsync(ct);
        foreach (var h in open)
        {
            var key = (h.ServerId, h.Unit);
            if (h.JobId is null || !_running.TryAdd(key, 0)) continue;
            // Its follower may have finished since the entries were read.
            if (!await db.ImageUpdates.AnyAsync(x => x.Id == h.Id && x.Result == "running", ct))
            {
                _running.TryRemove(key, out _);
                continue;
            }
            log.LogInformation("compose update {Server} {Project}: following job {Job} again", h.Server, h.Unit, h.JobId);
            audited.TryMarkAudited(h.ServerId, h.JobId);
            using (ExecutionContext.SuppressFlow())
                _ = Task.Run(() => FollowAsync(h));
        }
    }

    private async Task<ComposeUpdateOutcome> FollowAsync(ImageUpdate entry)
    {
        try
        {
            // 120 misses: at least ten minutes. A compose project can take the network down for a while, or the hub's own database.
            var (job, problem) = await UpdateJobs.WaitAsync(scopes, log, entry, PollInterval, JobTimeout, maxMisses: 120);
            var outcome = job is not null ? OutcomeOf(job) : new ComposeUpdateOutcome("failed", [], [], problem);
            var failedBefore = FailedImages(entry.ServerId, entry.Unit);
            RememberFailed(entry, outcome);
            await UpdateJobs.PersistAsync(scopes, log, $"result of the compose update of {entry.Server} {entry.Unit} ({outcome.Result})", PollInterval,
                UpdateJobs.RecordTimeout, services => RecordAsync(services, entry, outcome, failedBefore));
            return outcome;
        }
        finally
        {
            units.Invalidate(entry.ServerId);
            MarkStale(entry.ServerId);
            _running.TryRemove((entry.ServerId, entry.Unit), out _);
        }
    }

    /// <summary>What the hub knew stays, but the next one who asks gets a fresh answer from the agent.</summary>
    private void MarkStale(Guid server)
    {
        if (_cache.TryGetValue(server, out var known)) _cache.TryUpdate(server, known with { FetchedAt = DateTimeOffset.MinValue }, known);
    }

    /// <summary>
    /// After a rollback the images that did not get healthy are added to those not applied again automatically (all new
    /// ones when the agent does not know which; otherwise the same update would fail again every night). One that was
    /// applied after all is taken off the list; the others stay on it.
    /// </summary>
    private void RememberFailed(ImageUpdate entry, ComposeUpdateOutcome o)
    {
        var key = $"{entry.ServerId}/{entry.Unit}";
        var changed = o.Changes.Select(c => c.ToImageId).OfType<string>().ToList();
        if (o.Result is "rolled-back" or "rollback-failed")
            ChangeFailed(failed =>
            {
                failed[key] = failed.GetValueOrDefault(key, []).Union(o.FailedImages is { Count: > 0 } bad ? bad : changed).TakeLast(MaxFailed).ToArray();
                return true;
            });
        else if (o.Result is "updated" or "partial")
            ChangeFailed(failed =>
            {
                if (!failed.TryGetValue(key, out var known)) return false;
                var left = known.Except(changed).ToArray();
                if (left.Length == 0) failed.Remove(key);
                else failed[key] = left;
                return left.Length != known.Length;
            });
    }

    // Ids of images that no longer exist stay on the list until it is full.
    private const int MaxFailed = 50;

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

    /// <summary>The history entry's text for an outcome: what changed, pull and build errors, the note, what was held back.</summary>
    public static string? DetailOf(ComposeUpdateOutcome o, IReadOnlyCollection<string>? failedBefore = null)
    {
        var parts = new List<string>();
        var held = HeldText(o, failedBefore ?? []);
        // "held" says it all in the lines about the images, which come first then.
        if (o.Result == "held")
        {
            parts.AddRange(held);
            // Behind the general words of the agent: what else a person has to know, e.g. that a restart installs the image.
            if (parts.Count > 0 && o.Detail?.IndexOf("; ", StringComparison.Ordinal) is > 0 and var more) parts.Add(o.Detail[(more + 2)..]);
        }
        else if (o.Detail is { Length: > 0 } d && !o.Errors.Contains(d) && d != string.Join("; ", o.Errors)) parts.Add(d);
        parts.AddRange(o.Errors);
        if (o.Result == "held") return parts.Count == 0 ? o.Detail : string.Join("\n", parts);
        parts.AddRange(o.Changes.Select(c => $"{c.Service}: {c.Reference} {Short(c.FromVersion, c.FromImageId)} → {Short(c.ToVersion, c.ToImageId)}"));
        parts.AddRange(held);
        return parts.Count == 0 ? null : string.Join("\n", parts);
    }

    private static string Short(string? version, string? id) =>
        version ?? (id is null ? "?" : (id.StartsWith("sha256:", StringComparison.Ordinal) ? id[7..] : id) is var x && x.Length > 12 ? x[..12] : x);

    /// <summary>One line per image the run left out, with the reason. An agent before <see cref="ComposeUpdateOutcome.Held"/> lists them as changes.</summary>
    private static List<string> HeldText(ComposeUpdateOutcome o, IReadOnlyCollection<string> failedBefore) =>
        HeldOf(o).GroupBy(c => (c.Reference, c.ToImageId, c.ToVersion)).Select(g =>
        {
            var why = g.Key.ToImageId is { } id && failedBefore.Contains(id) ? "Zurückgehalten, weil das Update hier schon einmal zurückgerollt wurde"
                : g.Key.Reference is { } r && IsDatabase(r) ? "Neues Datenbank-Image wartet auf ein Update von Hand"
                : "Zurückgehalten";
            var from = g.Select(c => Short(c.FromVersion, c.FromImageId)).Distinct();
            return $"{why}: {g.Key.Reference} ({string.Join(", ", g.Select(c => c.Service).Distinct())}) {string.Join(", ", from)} → {Short(g.Key.ToVersion, g.Key.ToImageId)}";
        }).ToList();

    private static IReadOnlyList<ComposeImageChange> HeldOf(ComposeUpdateOutcome o) => o.Held ?? (o.Result == "held" ? o.Changes : []);

    /// <summary>
    /// Writes the result into the history entry (a new one when the start could not be written) and the audit log, both
    /// or none. A nightly run that found only what waited already the last time leaves no entry of its own.
    /// </summary>
    private async Task RecordAsync(IServiceProvider services, ImageUpdate entry, ComposeUpdateOutcome o, IReadOnlyList<string> failedBefore)
    {
        var db = services.GetRequiredService<HubDbContext>();
        var detail = UpdateJobs.Cut(DetailOf(o, failedBefore), 2000);
        var row = entry.Id > 0 ? await db.ImageUpdates.FirstOrDefaultAsync(h => h.Id == entry.Id) : null;
        var known = entry.Trigger == "auto" && o is { Result: "held", Errors.Count: 0 } && detail == await db.ImageUpdates.AsNoTracking()
            .Where(h => h.ServerId == entry.ServerId && h.Kind == UnitKinds.Compose && h.Unit == entry.Unit && h.Result == "held")
            .OrderByDescending(h => h.Id).Select(h => h.Detail).FirstOrDefaultAsync();
        if (known)
        {
            if (row is not null) db.ImageUpdates.Remove(row);
        }
        else
        {
            if (row is null)
            {
                entry.Id = 0;
                db.ImageUpdates.Add(row = entry);
            }
            var shown = o.Changes.Count > 0 ? o.Changes : HeldOf(o);
            var single = shown.Count == 1 ? shown[0] : null;
            row.Result = o.Result;
            row.FinishedAt = DateTimeOffset.UtcNow;
            row.Container = UpdateJobs.Cut(string.Join(", ", shown.Select(c => c.Service).Distinct()), 160);
            row.Reference = UpdateJobs.Cut(string.Join(", ", shown.Select(c => c.Reference).OfType<string>().Distinct()), 255);
            row.FromVersion = UpdateJobs.Cut(single?.FromVersion, 128);
            row.ToVersion = UpdateJobs.Cut(single?.ToVersion, 128);
            row.FromDigest = UpdateJobs.Cut(single?.FromImageId, 80);
            row.ToDigest = UpdateJobs.Cut(single?.ToImageId, 80);
            row.Detail = detail;
        }

        var changed = o.Changes.Select(c => c.Service).Distinct().ToList();
        var text = o.Result switch
        {
            "updated" or "partial" or "pending" => $"{o.Result}: {string.Join(", ", changed)}" + (o.Errors.Count > 0 ? $"; {string.Join("; ", o.Errors)}" : ""),
            "held" => "held: " + detail?.ReplaceLineEndings("; "),
            "current" => "aktuell",
            _ => $"{o.Result}: {o.Detail}",
        };
        await services.GetRequiredService<AuditService>().WriteAsync("compose-update-done", o.Result is "updated" or "current" or "pending" or "held",
            server: entry.Server, unit: $"{UnitKinds.Compose}/{entry.Unit}", detail: UpdateJobs.Cut($"{entry.Trigger}, job {entry.JobId}: {text}", 2000), user: entry.User);
        log.LogInformation("compose update {Server} {Project} ({Trigger}): {Result} {Text}", entry.Server, entry.Unit, entry.Trigger, o.Result, text);
    }

    /// <summary>Switches docker-housekeeping's compose phase off or on again; written to the audit log.</summary>
    public async Task<(bool Ok, string Text)> SetLegacyAsync(Server server, bool enabled, AgentClient agents, AuditService audit, string? user, CancellationToken ct)
    {
        var r = await agents.SendAsync(server, HttpMethod.Post, $"v1/compose/legacy/{(enabled ? "enable" : "disable")}", null, ProtocolJson.Default.ErrorResult, ct);
        var text = r.Ok ? r.Value?.Error ?? "" : r.Error ?? "Agent nicht erreichbar";
        await audit.WriteAsync(enabled ? "compose-legacy-on" : "compose-takeover", r.Ok, server: server.Name, detail: text, user: user);
        MarkStale(server.Id);
        return (r.Ok, text);
    }

    /// <summary>
    /// Projects the nightly run updates on this server, in order: running (or partly running), not switched off in
    /// their .env (HOSTCONTROL_AUTOUPDATE=0), not done tonight yet. The hub's own project comes last: updating it
    /// restarts the hub.
    /// </summary>
    public static IReadOnlyList<string> AutoCandidates(ServerCompose state, IReadOnlySet<string> doneTonight) =>
        (state.Projects ?? [])
        .Where(p => IsAutomatic(p) && !doneTonight.Contains(p.Name))
        .OrderBy(p => IsHub(p) ? 1 : 0)
        .ThenBy(p => p.Name, StringComparer.Ordinal)
        .Select(p => p.Name).ToList();

    /// <summary>Whether the nightly run updates this project: running (or partly running) and not switched off in its .env.</summary>
    public static bool IsAutomatic(ComposeProjectImages project) => project.AutoUpdate && project.State is "running" or "partial";

    /// <summary>The project this hub runs in: updating it restarts the hub.</summary>
    public static bool IsHub(ComposeProjectImages project) =>
        project.Services.Any(s => s.Reference?.Contains("/hostcontrol", StringComparison.Ordinal) == true);

    // Repository names (last part of the path) of database servers. Exact names: "postgres-exporter" or "mongo-express" is none.
    // Caches (redis, valkey, memcached) do not count: a newer image reads their data or starts empty.
    private static readonly HashSet<string> DatabaseRepositories = new(StringComparer.Ordinal)
    {
        "postgres", "postgresql", "postgresql-ha", "postgresql-repmgr", "postgis", "timescaledb", "timescaledb-ha", "pgvector", "pgvecto-rs", "spilo",
        "mariadb", "mariadb-galera", "mysql", "mysql-server", "mysql-cluster", "percona", "percona-server", "percona-xtradb-cluster",
        "mongo", "mongodb", "mongodb-community-server", "mongodb-enterprise-server", "percona-server-mongodb",
        "clickhouse", "clickhouse-server", "influxdb", "influxdb3-core", "couchdb", "couchbase", "cockroach", "cockroachdb", "yugabyte",
        "mssql", "mssql-server", "azure-sql-edge", "oracle-free", "oracle-xe", "neo4j", "cassandra", "scylla", "arangodb", "rethinkdb",
        "elasticsearch", "opensearch", "surrealdb", "firebird",
    };

    /// <summary>Whether a reference such as docker.io/library/postgres:18-alpine names a database server, by its repository name.</summary>
    public static bool IsDatabase(string reference)
    {
        var path = reference.Split('@')[0].ToLowerInvariant().Split('/');
        path[^1] = path[^1].Split(':')[0];
        // Microsoft's SQL Server is mssql/server (or mssql/rhel/server).
        return DatabaseRepositories.Contains(path[^1]) || path[^1] == "server" && path.Contains("mssql");
    }

    /// <summary>The database images of a project. Every service that uses one of them (backup, init container, ...) is held back with it.</summary>
    public static IReadOnlyList<string> DatabaseReferences(ComposeProjectImages project) =>
        project.Services.Select(s => s.Reference).OfType<string>().Where(IsDatabase).Distinct(StringComparer.Ordinal).ToList();
}
