using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using HostControl.Hub.Data;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Services;

/// <summary>What the registry says the newest image of a tag is. <see cref="Error"/> is set when it could not tell.</summary>
public sealed record RegistryImage(string Reference, string? Digest, string? Version, DateTimeOffset? Created, string? Error, DateTimeOffset CheckedAt);

/// <summary>
/// Asks the registry which image a tag points at now: digest of the manifest (list) plus version and build time
/// labels of its linux/amd64 image. Public ghcr.io repositories only (anonymous pull token); answers are kept for
/// ten minutes, errors for two.
/// </summary>
public sealed class RegistryClient(IHttpClientFactory httpFactory, ILogger<RegistryClient> log)
{
    public const string HttpClientName = "registry";
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan KeepError = TimeSpan.FromMinutes(2);
    private const string Accept =
        "application/vnd.oci.image.index.v1+json, application/vnd.docker.distribution.manifest.list.v2+json, " +
        "application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json";

    private readonly ConcurrentDictionary<string, RegistryImage> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public RegistryImage? Cached(string reference) => _cache.GetValueOrDefault(reference);

    /// <summary>Splits ghcr.io/owner/repo:tag; null (with the reason) for anything else.</summary>
    public static (string Host, string Repository, string Tag)? Parse(string reference, out string? why)
    {
        why = null;
        if (reference.Contains('@'))
        {
            why = "an einen festen Digest gebunden";
            return null;
        }
        var slash = reference.IndexOf('/');
        var host = slash > 0 ? reference[..slash] : "";
        if (host != "ghcr.io")
        {
            why = "nur Images von ghcr.io werden abgefragt";
            return null;
        }
        var rest = reference[(slash + 1)..];
        var colon = rest.LastIndexOf(':');
        var (repo, tag) = colon > rest.LastIndexOf('/') ? (rest[..colon], rest[(colon + 1)..]) : (rest, "latest");
        return (host, repo.ToLowerInvariant(), tag);
    }

    public async Task<RegistryImage> LatestAsync(string reference, CancellationToken ct)
    {
        if (Fresh(reference) is { } known) return known;
        var gate = _gates.GetOrAdd(reference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (Fresh(reference) is { } meanwhile) return meanwhile;
            RegistryImage image;
            try
            {
                image = await FetchAsync(reference, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException
                                           || ex is TaskCanceledException && !ct.IsCancellationRequested)
            {
                log.LogWarning("registry lookup of {Reference} failed: {Error}", reference, ex.Message);
                image = new RegistryImage(reference, null, null, null, "Registry nicht erreichbar: " + ex.Message, DateTimeOffset.UtcNow);
            }
            return _cache[reference] = image;
        }
        finally
        {
            gate.Release();
        }
    }

    private RegistryImage? Fresh(string reference) =>
        _cache.TryGetValue(reference, out var c) && DateTimeOffset.UtcNow - c.CheckedAt < (c.Error is null ? Keep : KeepError) ? c : null;

    private async Task<RegistryImage> FetchAsync(string reference, CancellationToken ct)
    {
        if (Parse(reference, out var why) is not { } r) return new RegistryImage(reference, null, null, null, why, DateTimeOffset.UtcNow);
        var http = httpFactory.CreateClient(HttpClientName);
        var baseUrl = $"https://{r.Host}/v2/{r.Repository}";

        using var tokenDoc = JsonDocument.Parse(await http.GetStringAsync(
            $"https://{r.Host}/token?scope=repository:{Uri.EscapeDataString(r.Repository)}:pull&service={r.Host}", ct));
        var token = tokenDoc.RootElement.GetProperty("token").GetString();

        async Task<(string? Digest, JsonDocument Body)> GetAsync(string url, bool manifest)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (manifest) request.Headers.TryAddWithoutValidation("Accept", Accept);
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException($"{url}: HTTP {(int)response.StatusCode}");
            var digest = response.Headers.TryGetValues("Docker-Content-Digest", out var d) ? d.FirstOrDefault() : null;
            return (digest, JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct)));
        }

        var (digest, top) = await GetAsync($"{baseUrl}/manifests/{Uri.EscapeDataString(r.Tag)}", manifest: true);
        using (top)
        {
            var root = top.RootElement;
            string? configDigest;
            if (root.TryGetProperty("manifests", out var manifests))
            {
                // A multi-arch index: the labels of the amd64 image (all platforms carry the same).
                var pick = manifests.EnumerateArray()
                    .OrderByDescending(m => m.TryGetProperty("platform", out var p) && p.GetProperty("architecture").GetString() == "amd64"
                                            && p.GetProperty("os").GetString() == "linux")
                    .First();
                var (_, platform) = await GetAsync($"{baseUrl}/manifests/{pick.GetProperty("digest").GetString()}", manifest: true);
                using (platform) configDigest = platform.RootElement.GetProperty("config").GetProperty("digest").GetString();
            }
            else
            {
                configDigest = root.GetProperty("config").GetProperty("digest").GetString();
            }
            var (_, config) = await GetAsync($"{baseUrl}/blobs/{configDigest}", manifest: false);
            using (config)
            {
                string? version = null, created = null;
                if (config.RootElement.TryGetProperty("config", out var cfg) && cfg.TryGetProperty("Labels", out var labels) && labels.ValueKind == JsonValueKind.Object)
                {
                    version = labels.TryGetProperty("org.opencontainers.image.version", out var v) ? v.GetString() : null;
                    created = labels.TryGetProperty("org.opencontainers.image.created", out var c) ? c.GetString() : null;
                }
                if (created is null && config.RootElement.TryGetProperty("created", out var cr)) created = cr.GetString();
                DateTimeOffset? at = DateTimeOffset.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
                return new RegistryImage(reference, digest, version, at, digest is null ? "Registry nennt keinen Digest" : null, DateTimeOffset.UtcNow);
            }
        }
    }
}

/// <summary>The image of one stage compared with the newest one of its tag. <see cref="State"/>: current, update, unknown or missing.</summary>
public sealed record StageImageState(StageImage Stage, RegistryImage? Latest, string State, string Text);

/// <summary>What the hub last learned about the images of one server; <see cref="Stages"/> is null when the agent did not answer.</summary>
public sealed record ServerImages(IReadOnlyList<StageImageState>? Stages, LegacyImageUpdaterInfo? Legacy, string? Error, DateTimeOffset FetchedAt)
{
    public int Updates => Stages?.Count(s => s.State == "update") ?? 0;

    public StageImageState? Stage(string name) => Stages?.FirstOrDefault(s => s.Stage.Name == name);
}

/// <summary>An image update the hub started and follows until it has finished.</summary>
public sealed record StartedImageUpdate(JobInfo Job, Task<ImageUpdateOutcome> Done);

/// <summary>
/// Image updates of dockerweb stages: the state per server (what each stage runs, what its tag has in the registry),
/// updates by hand or by <see cref="ImageAutoUpdateService"/>, and their history (table image_updates, audit log).
/// The agent does the update itself as a job (pull, recreate, wait for healthy, roll back); the hub follows the job
/// to its end - also when nobody watches the page - and writes the history entry.
/// </summary>
public sealed class ImageService(IServiceScopeFactory scopes, RegistryClient registry, JobAuditTracker audited, UnitCache units,
    IOptions<HubOptions> options, ILogger<ImageService> log)
{
    private readonly ConcurrentDictionary<Guid, ServerImages> _cache = new();
    // Stage → digest whose update failed there: the automatic run does not try that image again (a person can).
    private readonly ConcurrentDictionary<(Guid Server, string Stage), string> _failed = new();
    private readonly ConcurrentDictionary<(Guid Server, string Stage), byte> _running = new();
    // When the hub first saw a digest in the registry (for images without a build time label).
    private readonly ConcurrentDictionary<string, DateTimeOffset> _firstSeen = new(StringComparer.Ordinal);

    /// <summary>Pause between two looks at a running update job.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Longest an update job may take (pull of a big image, health wait, rollback).</summary>
    public TimeSpan JobTimeout { get; set; } = TimeSpan.FromMinutes(30);

    public ServerImages? Cached(Guid server) => _cache.GetValueOrDefault(server);

    public void Forget(Guid server) => _cache.TryRemove(server, out _);

    public bool IsRunning(Guid server, string stage) => _running.ContainsKey((server, stage));

    /// <summary>The digest whose update failed on this stage, if the last automatic attempt failed.</summary>
    public string? FailedDigest(Guid server, string stage) => _failed.GetValueOrDefault((server, stage));

    /// <summary>The cached state when it is at most <paramref name="maxAge"/> old, else asks the agent and the registry.</summary>
    public async Task<ServerImages> GetAsync(Server server, AgentClient agents, TimeSpan maxAge, CancellationToken ct) =>
        Cached(server.Id) is { } known && DateTimeOffset.UtcNow - known.FetchedAt <= maxAge ? known : await RefreshAsync(server, agents, ct);

    public async Task<ServerImages> RefreshAsync(Server server, AgentClient agents, CancellationToken ct)
    {
        var r = await agents.GetAsync(server, "v1/images", ProtocolJson.Default.ImagesStatus, ct);
        if (!r.Ok || r.Value is not { } status)
        {
            var error = r.Status == 404 ? "Der Agent kann das noch nicht (zu alt) – er bekommt das Update automatisch." : r.Error ?? "Agent nicht erreichbar";
            var previous = Cached(server.Id);
            return _cache[server.Id] = new ServerImages(previous?.Stages, previous?.Legacy, error, DateTimeOffset.UtcNow);
        }
        var latest = new Dictionary<string, RegistryImage>(StringComparer.Ordinal);
        foreach (var reference in status.Stages.Select(s => s.Reference).OfType<string>().Distinct())
        {
            var image = await registry.LatestAsync(reference, ct);
            latest[reference] = image;
            if (image.Digest is { } d) _firstSeen.TryAdd(d, DateTimeOffset.UtcNow);
        }
        var stages = status.Stages.Select(s =>
        {
            var l = s.Reference is null ? null : latest.GetValueOrDefault(s.Reference);
            var (state, text) = Compare(s, l);
            return new StageImageState(s, l, state, text);
        }).ToList();
        return _cache[server.Id] = new ServerImages(stages, status.Legacy, null, DateTimeOffset.UtcNow);
    }

    /// <summary>current, update, unknown (registry cannot tell) or missing (no container), with a German text.</summary>
    public static (string State, string Text) Compare(StageImage stage, RegistryImage? latest)
    {
        if (stage.Reference is null) return ("missing", "kein Container");
        if (latest is null) return ("unknown", "Registry noch nicht abgefragt");
        if (latest.Error is not null || latest.Digest is null) return ("unknown", latest.Error ?? "Registry nennt keinen Digest");
        if (stage.Digest == latest.Digest) return ("current", "aktuell");
        return ("update", $"{latest.Version ?? latest.Digest[..Math.Min(19, latest.Digest.Length)]} verfügbar");
    }

    /// <summary>When the newest image of a stage's tag was built (or first seen by the hub, without a build time label).</summary>
    public DateTimeOffset? PublishedAt(RegistryImage? latest) =>
        latest?.Created ?? (latest?.Digest is { } d && _firstSeen.TryGetValue(d, out var seen) ? seen : null);

    /// <summary>
    /// Orders the image update of one stage and follows it in the background until it has finished; null with the
    /// agent's error (and HTTP status) when the agent refused it. <paramref name="confirm"/> is the stage name for production stages.
    /// </summary>
    public async Task<(StartedImageUpdate? Started, string? Error, int Status)> StartAsync(Server server, string stage, string trigger, string? user,
        string? confirm, AgentClient agents, CancellationToken ct)
    {
        if (!_running.TryAdd((server.Id, stage), 0)) return (null, "für diese Stage läuft schon ein Image-Update", StatusCodes.Status409Conflict);
        var handedOver = false;
        try
        {
            var path = $"v1/units/{UnitKinds.Dockerweb}/{Uri.EscapeDataString(stage)}/image-update";
            var r = await agents.SendAsync(server, HttpMethod.Post, path, new ActionRequest(confirm?.Trim()), ProtocolJson.Default.JobInfo, ct);
            await using (var scope = scopes.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AuditService>().WriteAsync("image-update", r.Ok, server: server.Name,
                    unit: $"{UnitKinds.Dockerweb}/{stage}", detail: r.Ok ? $"{trigger}, job {r.Value!.Id}" : r.Error, user: user);
            if (!r.Ok || r.Value is not { } job) return (null, r.Error ?? "Agent nicht erreichbar", r.Status);
            // The unit page and the API's getJob would write a short "image-update-done" entry; the hub writes one with the outcome.
            audited.TryMarkAudited(server.Id, job.Id);
            units.Invalidate(server.Id);
            var known = Stage(server.Id, stage);
            var started = DateTimeOffset.UtcNow;
            Task<ImageUpdateOutcome> done;
            // Detached from the request: an update outlives the page request that started it.
            using (ExecutionContext.SuppressFlow())
                done = Task.Run(() => FollowAsync(server.Id, server.Name, stage, job, known, trigger, user, started));
            handedOver = true;
            return (new StartedImageUpdate(job, done), null, StatusCodes.Status202Accepted);
        }
        finally
        {
            if (!handedOver) _running.TryRemove((server.Id, stage), out _);
        }
    }

    private StageImageState? Stage(Guid server, string stage) => Cached(server)?.Stage(stage);

    /// <summary>
    /// Updates the given stages one after the other in the background (each waits for the one before), confirmed by
    /// the caller for production stages. Returns at once; the history shows the results.
    /// </summary>
    public Task UpdateAllAsync(Server server, IReadOnlyList<string> stages, string trigger, string? user)
    {
        Task run;
        using (ExecutionContext.SuppressFlow())
            run = Task.Run(async () =>
            {
                foreach (var stage in stages)
                {
                    try
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        var (started, error, _) = await StartAsync(server, stage, trigger, user, stage,
                            scope.ServiceProvider.GetRequiredService<AgentClient>(), CancellationToken.None);
                        if (started is null) log.LogWarning("image update of {Server} {Stage} not started: {Error}", server.Name, stage, error);
                        else await started.Done;
                    }
                    catch (Exception ex)
                    {
                        log.LogError(ex, "image update of {Server} {Stage} failed", server.Name, stage);
                    }
                }
            });
        return run;
    }

    private async Task<ImageUpdateOutcome> FollowAsync(Guid serverId, string serverName, string stage, JobInfo job, StageImageState? known,
        string trigger, string? user, DateTimeOffset started)
    {
        ImageUpdateOutcome outcome;
        try
        {
            outcome = await WaitAsync(serverId, job);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "image update of {Server} {Stage}: following the job failed", serverName, stage);
            outcome = new ImageUpdateOutcome("failed", known?.Stage.Reference, null, null, null, null, "Hub: " + ex.Message);
        }
        try
        {
            await RecordAsync(serverId, serverName, stage, job.Id, known, trigger, user, started, outcome);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "image update of {Server} {Stage}: history entry not written", serverName, stage);
        }
        finally
        {
            _running.TryRemove((serverId, stage), out _);
        }
        return outcome;
    }

    private async Task<ImageUpdateOutcome> WaitAsync(Guid serverId, JobInfo job)
    {
        var deadline = DateTimeOffset.UtcNow + JobTimeout;
        var misses = 0;
        while (true)
        {
            await Task.Delay(PollInterval);
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            var server = await db.Servers.AsNoTracking().FirstOrDefaultAsync(s => s.Id == serverId);
            if (server is null) return new ImageUpdateOutcome("failed", null, null, null, null, null, "Server wurde entfernt");
            var r = await scope.ServiceProvider.GetRequiredService<AgentClient>().GetAsync(server, $"v1/jobs/{job.Id}", ProtocolJson.Default.JobInfo, CancellationToken.None);
            if (r.Ok && r.Value is { } now)
            {
                misses = 0;
                if (now.State != JobStates.Running) return OutcomeOf(now);
            }
            else if (r.Status == 404 || ++misses >= 40)
            {
                return new ImageUpdateOutcome("failed", null, null, null, null, null,
                    r.Status == 404 ? "Auftrag auf dem Agent nicht mehr vorhanden (Agent neu gestartet?)" : "Agent antwortet nicht mehr: " + r.Error);
            }
            if (DateTimeOffset.UtcNow > deadline) return new ImageUpdateOutcome("failed", null, null, null, null, null, "keine Rückmeldung in " + JobTimeout.TotalMinutes + " min");
        }
    }

    /// <summary>The outcome line of a finished image-update job; without one (older agent, crash) from the job's state.</summary>
    public static ImageUpdateOutcome OutcomeOf(JobInfo job)
    {
        foreach (var line in job.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Reverse())
        {
            if (!line.StartsWith(ImageUpdateOutcome.Marker, StringComparison.Ordinal)) continue;
            try
            {
                if (JsonSerializer.Deserialize(line[ImageUpdateOutcome.Marker.Length..], ProtocolJson.Default.ImageUpdateOutcome) is { } o) return o;
            }
            catch (JsonException)
            {
                break;
            }
        }
        var tail = job.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return new ImageUpdateOutcome(job.State == JobStates.Succeeded ? "updated" : "failed", null, null, null, null, null, tail);
    }

    private async Task RecordAsync(Guid serverId, string serverName, string stage, string jobId, StageImageState? known, string trigger, string? user,
        DateTimeOffset started, ImageUpdateOutcome o)
    {
        var target = o.ToDigest ?? known?.Latest?.Digest;
        if (o.Result is "rolled-back" or "failed" && target is not null) _failed[(serverId, stage)] = target;
        else if (o.Result is "updated" or "current") _failed.TryRemove((serverId, stage), out _);

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
        db.ImageUpdates.Add(new ImageUpdate
        {
            ServerId = serverId,
            Server = serverName,
            Unit = stage,
            Container = known?.Stage.Container,
            Reference = Cut(o.Reference ?? known?.Stage.Reference, 255),
            FromVersion = Cut(o.FromVersion ?? known?.Stage.Version, 128),
            FromDigest = Cut(o.FromDigest ?? known?.Stage.Digest, 80),
            ToVersion = Cut(o.ToVersion, 128),
            ToDigest = Cut(o.ToDigest, 80),
            Result = o.Result,
            Trigger = trigger,
            User = Cut(user, 128),
            JobId = jobId,
            StartedAt = started,
            FinishedAt = DateTimeOffset.UtcNow,
            Detail = Cut(o.Detail, 2000),
        });
        await db.SaveChangesAsync();
        var text = o.Result switch
        {
            "updated" => $"{o.FromVersion ?? "?"} → {o.ToVersion ?? "?"}",
            "current" => $"{o.ToVersion ?? o.FromVersion ?? "?"} ist aktuell",
            _ => $"{o.Result}: {o.Detail}",
        };
        await scope.ServiceProvider.GetRequiredService<AuditService>().WriteAsync("image-update-done", o.Result is "updated" or "current",
            server: serverName, unit: $"{UnitKinds.Dockerweb}/{stage}", detail: $"{trigger}, job {jobId}: {text}", user: user);
        log.LogInformation("image update {Server} {Stage} ({Trigger}): {Result} {Text}", serverName, stage, trigger, o.Result, text);
        units.Invalidate(serverId);
        _cache.TryRemove(serverId, out _);
    }

    private static string? Cut(string? s, int max) => s is { Length: > 0 } ? s.Length > max ? s[..max] : s : null;

    /// <summary>
    /// Whether the automatic run may update this stage now, else why not (shown on the pages). Production units
    /// (server or stage profile prd) wait <see cref="HubOptions.ImageProductionDelayHours"/> and get no image whose update
    /// failed on another unit; DOCKERWEB_UPDATE_MIN_AGE of the stage replaces the wait.
    /// </summary>
    public string? AutoHold(Server server, StageImageState s, DateTimeOffset now)
    {
        if (s.State != "update") return s.State == "current" ? null : s.Text;
        if (!s.Stage.AutoUpdate) return "automatische Updates aus (DOCKERWEB_AUTOUPDATE=0)";
        if (s.Stage.State != "running") return $"Container {s.Stage.State}";
        var digest = s.Latest!.Digest!;
        if (FailedDigest(server.Id, s.Stage.Name) == digest) return "letztes Update dieses Images fehlgeschlagen – von Hand erneut auslösen";
        var production = ProductionRules.IsProduction(server, s.Stage.Profile);
        var wait = MinAge(s.Stage.MinAge) ?? (production ? TimeSpan.FromHours(Math.Max(0, options.Value.ImageProductionDelayHours)) : TimeSpan.Zero);
        if (PublishedAt(s.Latest) is { } published && published + wait > now)
            return $"kommt automatisch frühestens ab {(published + wait).ToLocalTime():dd.MM. HH:mm}";
        if (production && _failed.Any(f => f.Value == digest))
            return "für Produktion zurückgehalten, weil das Update dieses Images anderswo fehlgeschlagen ist";
        return null;
    }

    /// <summary>"24h", "2d", "90m", "3600" (seconds) as in dockerweb-update; null when empty or unreadable.</summary>
    public static TimeSpan? MinAge(string? value)
    {
        var v = value?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(v)) return null;
        var (number, unit) = char.IsAsciiLetter(v[^1]) ? (v[..^1], v[^1]) : (v, 's');
        if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
        return unit switch
        {
            'd' => TimeSpan.FromDays(n),
            'h' => TimeSpan.FromHours(n),
            'm' => TimeSpan.FromMinutes(n),
            's' => TimeSpan.FromSeconds(n),
            _ => null,
        };
    }

    /// <summary>Switches the host's own updater off or on again; written to the audit log.</summary>
    public async Task<(bool Ok, string Text)> SetLegacyAsync(Server server, bool enabled, AgentClient agents, AuditService audit, string? user, CancellationToken ct)
    {
        var r = await agents.SendAsync(server, HttpMethod.Post, $"v1/images/legacy/{(enabled ? "enable" : "disable")}", null, ProtocolJson.Default.ErrorResult, ct);
        var text = r.Ok ? r.Value?.Error ?? "" : r.Error ?? "Agent nicht erreichbar";
        await audit.WriteAsync(enabled ? "image-legacy-on" : "image-takeover", r.Ok, server: server.Name, detail: text, user: user);
        _cache.TryRemove(server.Id, out _);
        return (r.Ok, text);
    }
}

/// <summary>A daily local time span such as 03:00-05:00 (may span midnight) in a time zone.</summary>
public sealed record UpdateWindow(TimeOnly From, TimeOnly To, TimeZoneInfo Zone)
{
    public static UpdateWindow Parse(string? window, string? zone)
    {
        var tz = TimeZoneInfo.Utc;
        try
        {
            if (!string.IsNullOrWhiteSpace(zone)) tz = TimeZoneInfo.FindSystemTimeZoneById(zone.Trim());
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            // stays UTC
        }
        var parts = (window ?? "").Split('-', StringSplitOptions.TrimEntries);
        return parts.Length == 2 && TimeOnly.TryParse(parts[0], CultureInfo.InvariantCulture, out var from) && TimeOnly.TryParse(parts[1], CultureInfo.InvariantCulture, out var to)
            ? new UpdateWindow(from, to, tz)
            : new UpdateWindow(new TimeOnly(3, 0), new TimeOnly(5, 0), tz);
    }

    public bool Contains(DateTimeOffset at)
    {
        var local = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, Zone).DateTime);
        return From <= To ? local >= From && local < To : local >= From || local < To;
    }

    public override string ToString() => $"{From:HH\\:mm}–{To:HH\\:mm}";
}

/// <summary>
/// Looks at the images of all servers every few minutes (for the pages) and, with <see cref="HubOptions.ImageAutoUpdate"/>,
/// updates the stages inside the nightly window: other servers first, production servers after them; one stage
/// after the other on each server. It also switches the host's own updater off where one still runs.
/// </summary>
public sealed class ImageAutoUpdateService(ImageService images, IServiceScopeFactory scopes, IOptions<HubOptions> options, IHostApplicationLifetime lifetime,
    ILogger<ImageAutoUpdateService> log) : BackgroundService
{
    private static readonly TimeSpan TakeOverRetry = TimeSpan.FromHours(1);
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _takeOverTried = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        var window = UpdateWindow.Parse(o.ImageUpdateWindow, o.ImageUpdateTimeZone);
        log.LogInformation("image updates: {Mode}", o.ImageAutoUpdate ? $"automatic {window} ({window.Zone.Id})" : "by hand only");
        try
        {
            await HubStartup.WhenStartedAsync(lifetime, TimeSpan.FromSeconds(30), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunOnceAsync(DateTimeOffset.UtcNow, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning(ex, "image update round failed");
                }
                await Task.Delay(TimeSpan.FromMinutes(Math.Max(1, o.ImageCheckMinutes)), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // hub is shutting down
        }
    }

    internal async Task RunOnceAsync(DateTimeOffset now, CancellationToken ct)
    {
        var o = options.Value;
        List<Server> servers;
        await using (var scope = scopes.CreateAsyncScope())
            servers = await scope.ServiceProvider.GetRequiredService<HubDbContext>().Servers.AsNoTracking()
                .Where(s => s.AgentPublicKeyPem != null).OrderBy(s => s.Name).ToListAsync(ct);

        await Parallel.ForEachAsync(servers, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (server, token) =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var state = await images.RefreshAsync(server, scope.ServiceProvider.GetRequiredService<AgentClient>(), token);
            if (o.ImageAutoUpdate && o.ImageTakeOverLegacy && state.Legacy is { } legacy && (legacy.HousekeepingActive || legacy.TimerActive)
                && (!_takeOverTried.TryGetValue(server.Id, out var tried) || now - tried > TakeOverRetry))
            {
                var (ok, text) = await images.SetLegacyAsync(server, enabled: false, scope.ServiceProvider.GetRequiredService<AgentClient>(),
                    scope.ServiceProvider.GetRequiredService<AuditService>(), "auto", token);
                if (ok) _takeOverTried.TryRemove(server.Id, out _);
                else _takeOverTried[server.Id] = now;
                log.LogInformation("old image updater on {Server}: {Result}", server.Name, text);
            }
        });

        if (!o.ImageAutoUpdate || !UpdateWindow.Parse(o.ImageUpdateWindow, o.ImageUpdateTimeZone).Contains(now)) return;
        // Other servers first: a production unit holds back an image whose update failed there.
        foreach (var round in new[] { servers.Where(s => !s.Production), servers.Where(s => s.Production) })
            await Parallel.ForEachAsync(round, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (server, token) => await UpdateServerAsync(server, now, token));
    }

    private async Task UpdateServerAsync(Server server, DateTimeOffset now, CancellationToken ct)
    {
        if (images.Cached(server.Id)?.Stages is not { } stages) return;
        foreach (var s in stages.Where(s => s.State == "update"))
        {
            if (images.AutoHold(server, s, now) is not null || images.IsRunning(server.Id, s.Stage.Name)) continue;
            await using var scope = scopes.CreateAsyncScope();
            // The hub confirms production stages itself: the rules above decided that this one is due.
            var (started, error, _) = await images.StartAsync(server, s.Stage.Name, "auto", "auto", s.Stage.Name,
                scope.ServiceProvider.GetRequiredService<AgentClient>(), ct);
            if (started is null)
            {
                log.LogInformation("image update of {Server} {Stage} not started: {Error}", server.Name, s.Stage.Name, error);
                continue;
            }
            // One stage after the other: the next one only when this one is through.
            await started.Done.WaitAsync(ct);
        }
    }
}
