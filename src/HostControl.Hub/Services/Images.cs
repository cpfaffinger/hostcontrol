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

    /// <summary>The newest image of the tag; with <paramref name="now"/> asked again even when the last answer is still fresh.</summary>
    public async Task<RegistryImage> LatestAsync(string reference, CancellationToken ct, bool now = false)
    {
        if (!now && Fresh(reference) is { } known) return known;
        var asked = DateTimeOffset.UtcNow;
        var gate = _gates.GetOrAdd(reference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (Fresh(reference) is { } meanwhile && (!now || meanwhile.CheckedAt >= asked)) return meanwhile;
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

/// <summary>An image that was applied successfully on a stage of a server not marked as production.</summary>
public sealed record ImageProof(string Reference, string Digest, DateTimeOffset At, string? Version = null);

/// <summary>
/// Image updates of dockerweb stages: the state per server (what each stage runs, what its tag has in the registry),
/// updates by hand or by <see cref="ImageAutoUpdateService"/>, and their history (table image_updates, audit log).
/// The agent does the update itself as a job (pull, recreate, wait for healthy, roll back); the hub follows the job
/// to its end - also when nobody watches the page. The history entry is written when the job starts (result running),
/// so a hub that restarts in between picks the job up again (<see cref="ResumeAsync"/>).
/// </summary>
public sealed class ImageService(IServiceScopeFactory scopes, RegistryClient registry, JobAuditTracker audited, UnitCache units,
    IOptions<HubOptions> options, ILogger<ImageService> log)
{
    private readonly ConcurrentDictionary<Guid, ServerImages> _cache = new();
    // Stage → digest that did not get healthy there: the automatic run does not try that image again (a person can).
    private readonly ConcurrentDictionary<(Guid Server, string Stage), string> _failed = new();
    // Stage → when the automatic run may try again after an update that failed for a reason other than the image.
    private readonly ConcurrentDictionary<(Guid Server, string Stage), DateTimeOffset> _retryAt = new();
    // Stages that did not take the ordered image because their .env names another tag now: the next update by hand
    // names no image, so the agent pulls what the stage asks for.
    private readonly ConcurrentDictionary<(Guid Server, string Stage), byte> _asksForOther = new();
    private volatile bool _failedRestored;
    private readonly ConcurrentDictionary<(Guid Server, string Stage), byte> _running = new();
    private readonly UpdateQueue _queue = new();
    // When the hub first saw a digest in the registry (for images without a build time label).
    private readonly ConcurrentDictionary<string, DateTimeOffset> _firstSeen = new(StringComparer.Ordinal);
    // Stage → the image it runs and when the first newer one was published, as long as it runs that image.
    private readonly ConcurrentDictionary<(Guid Server, string Stage), (string Image, DateTimeOffset Since)> _behind = new();
    // Automatic updates that failed before the hub started: the stages were already behind then.
    private volatile IReadOnlyList<(Guid Server, string Stage, string? Digest, string? Version, DateTimeOffset At)> _failedBefore = [];
    // Successful image updates on servers not marked as production (last ProofDays): when production may follow.
    private volatile IReadOnlyList<ImageProof> _proofs = [];

    /// <summary>How far back successful updates on other servers count for production.</summary>
    public const int ProofDays = 30;

    /// <summary>Pause between two looks at a running update job.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Longest the hub follows an update job; more than the agent's own limits add up to (pull 20 min, recreate and
    /// health wait 13 min, the same again for a rollback).
    /// </summary>
    public TimeSpan JobTimeout { get; set; } = TimeSpan.FromMinutes(60);

    /// <summary>After an update that failed for a reason other than the image, the automatic run leaves the stage alone for this long.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    public ServerImages? Cached(Guid server) => _cache.GetValueOrDefault(server);

    /// <summary>The server was removed: nothing that failed there holds production back any more.</summary>
    public void Forget(Guid server)
    {
        _cache.TryRemove(server, out _);
        _queue.Forget(server);
        foreach (var key in _failed.Keys.Where(k => k.Server == server)) _failed.TryRemove(key, out _);
        foreach (var key in _retryAt.Keys.Where(k => k.Server == server)) _retryAt.TryRemove(key, out _);
        foreach (var key in _asksForOther.Keys.Where(k => k.Server == server)) _asksForOther.TryRemove(key, out _);
        foreach (var key in _behind.Keys.Where(k => k.Server == server)) _behind.TryRemove(key, out _);
    }

    public bool IsRunning(Guid server, string stage) => _running.ContainsKey((server, stage));

    /// <summary>True while the stage waits for its turn in an <see cref="UpdateAllAsync"/> that is under way.</summary>
    public bool IsQueued(Guid server, string stage) => _queue.Contains(server, stage);

    /// <summary>The digest that did not get healthy on this stage (rolled back), unless a later update went well.</summary>
    public string? FailedDigest(Guid server, string stage) => _failed.GetValueOrDefault((server, stage));

    /// <summary>When the automatic run may try this stage again after an update that failed for a reason other than the image; null: any time.</summary>
    public DateTimeOffset? RetryAt(Guid server, string stage) => _retryAt.TryGetValue((server, stage), out var at) ? at : null;

    /// <summary>Successful updates on servers not marked as production, for <see cref="AutoHold"/>.</summary>
    public IReadOnlyList<ImageProof> Proofs
    {
        get => _proofs;
        set => _proofs = value;
    }

    /// <summary>Reads <see cref="Proofs"/> from the update history again.</summary>
    public async Task LoadProofsAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
        var since = DateTimeOffset.UtcNow - TimeSpan.FromDays(ProofDays);
        var production = db.Servers.Where(s => s.Production).Select(s => s.Id);
        var rows = await db.ImageUpdates.AsNoTracking()
            .Where(h => h.Kind == UnitKinds.Dockerweb && h.Result == "updated" && h.FinishedAt > since
                        && h.Reference != null && h.ToDigest != null && !production.Contains(h.ServerId))
            .Select(h => new { h.Reference, h.ToDigest, h.FinishedAt, h.ToVersion }).ToListAsync(ct);
        _proofs = rows.Select(r => new ImageProof(r.Reference!, r.ToDigest!, r.FinishedAt!.Value, r.ToVersion)).ToList();
    }

    /// <summary>
    /// Reads once after the hub's start which images did not get healthy on which stage: those whose last update that
    /// got as far as starting the image was rolled back. Otherwise a restart of the hub would try them again and let
    /// production have them. "failed" says nothing about the image (pull or agent problem) and only delays the next try.
    /// </summary>
    public async Task RestoreFailedAsync(CancellationToken ct)
    {
        if (_failedRestored) return;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
        var servers = db.Servers.Select(s => s.Id);
        var last = db.ImageUpdates
            .Where(h => h.Kind == UnitKinds.Dockerweb && servers.Contains(h.ServerId)
                        && (h.Result == "rolled-back" || h.Result == "rollback-failed" || h.Result == "updated" || h.Result == "current"))
            .GroupBy(h => new { h.ServerId, h.Unit }).Select(g => g.Max(h => h.Id));
        var rows = await db.ImageUpdates.AsNoTracking()
            .Where(h => last.Contains(h.Id) && (h.Result == "rolled-back" || h.Result == "rollback-failed") && h.ToDigest != null)
            .Select(h => new { h.ServerId, h.Unit, h.ToDigest }).ToListAsync(ct);
        var since = DateTimeOffset.UtcNow - TimeSpan.FromDays(ProofDays);
        var attempts = await db.ImageUpdates.AsNoTracking()
            .Where(h => h.Kind == UnitKinds.Dockerweb && h.Trigger == "auto" && h.StartedAt > since
                        && (h.Result == "failed" || h.Result == "skipped" || h.Result == "rolled-back" || h.Result == "rollback-failed"))
            .Select(h => new { h.ServerId, h.Unit, h.Result, h.FromDigest, h.FromVersion, h.StartedAt, h.FinishedAt }).ToListAsync(ct);
        // An update that finished meanwhile knows better.
        foreach (var r in rows) _failed.TryAdd((r.ServerId, r.Unit), r.ToDigest!);
        foreach (var a in attempts.Where(a => !IsBad(a.Result) && a.FinishedAt + RetryAfter > DateTimeOffset.UtcNow))
            _retryAt.TryAdd((a.ServerId, a.Unit), a.FinishedAt!.Value + RetryAfter);
        _failedBefore = attempts.Select(a => (a.ServerId, a.Unit, a.FromDigest, a.FromVersion, a.StartedAt)).ToList();
        _failedRestored = true;
    }

    /// <summary>Results that say the image itself is bad: its container did not get healthy.</summary>
    private static bool IsBad(string result) => result is "rolled-back" or "rollback-failed";

    /// <summary>Not stopped. A container in a restart loop gets new images as well: one of them may be what repairs it.</summary>
    public static bool IsUp(StageImage s) => s.State is "running" or "restarting";

    // Detail of the entry while the update runs, so that it is still known after a restart of the hub.
    private const string CrashedBefore = "Container war schon vor dem Update in einer Neustart-Schleife";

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
            latest[reference] = await LatestAsync(reference, now: false, ct);
        var stages = status.Stages.Select(s => StateOf(s, s.Reference is null ? null : latest.GetValueOrDefault(s.Reference))).ToList();
        foreach (var s in stages) NoteBehind(server.Id, s);
        return _cache[server.Id] = new ServerImages(stages, status.Legacy, null, DateTimeOffset.UtcNow);
    }

    private async Task<RegistryImage> LatestAsync(string reference, bool now, CancellationToken ct)
    {
        var image = await registry.LatestAsync(reference, ct, now);
        if (image.Digest is { } d) _firstSeen.TryAdd(d, DateTimeOffset.UtcNow);
        return image;
    }

    private static StageImageState StateOf(StageImage stage, RegistryImage? latest)
    {
        var (state, text) = Compare(stage, latest);
        return new StageImageState(stage, latest, state, text);
    }

    /// <summary>
    /// The stage compared with what its tag names in the registry right now. A round takes long enough for a new build
    /// to appear: production gets nothing that was not judged under the current state.
    /// </summary>
    public async Task<StageImageState> LookAgainAsync(StageImageState s, CancellationToken ct) =>
        s.Stage.Reference is { } reference ? StateOf(s.Stage, await LatestAsync(reference, now: true, ct)) : s;

    /// <summary>What the hub knew stays, but the next one who asks gets a fresh answer from the agent.</summary>
    private void MarkStale(Guid server)
    {
        if (_cache.TryGetValue(server, out var known)) _cache.TryUpdate(server, known with { FetchedAt = DateTimeOffset.MinValue }, known);
    }

    /// <summary>Remembers the first newer image a stage did not get: later builds must not make it look less behind.</summary>
    private void NoteBehind(Guid server, StageImageState s)
    {
        var key = (server, s.Stage.Name);
        if (s.State == "current") _behind.TryRemove(key, out _);
        if (s.State != "update" || PublishedAt(s.Latest) is not { } published) return;
        var image = RunningImage(s.Stage);
        _behind.AddOrUpdate(key, _ => (image, published), (_, known) => known.Image == image ? known : (image, published));
    }

    private static string RunningImage(StageImage s) => s.ImageId ?? s.Digest ?? s.Version ?? "";

    /// <summary>
    /// When the first image newer than the one the stage runs was published, as far as the hub knows: what it has seen
    /// since it started, else the earliest trace in the history (a newer image applied elsewhere, a failed update here).
    /// Null when the build time of the newest one is unknown.
    /// </summary>
    private DateTimeOffset? BehindSince(Server server, StageImageState s)
    {
        if (PublishedAt(s.Latest) is not { } since) return null;
        if (_behind.TryGetValue((server.Id, s.Stage.Name), out var b) && b.Image == RunningImage(s.Stage) && b.Since < since) since = b.Since;
        foreach (var p in NewerProofs(s))
            if (p.Digest != s.Latest!.Digest && p.At < since) since = p.At;
        foreach (var a in _failedBefore)
            if (a.Server == server.Id && a.Stage == s.Stage.Name && a.At < since
                && (a.Digest is not null && a.Digest == s.Stage.Digest || a.Version is not null && a.Version == s.Stage.Version)) since = a.At;
        return since;
    }

    /// <summary>
    /// Updates on servers without production to images newer than the one this stage runs: other than it and applied
    /// after it was built. Without a digest (an image whose tag has moved on can lose it) only what is certainly another
    /// image counts: the newest one of the tag, or another version label.
    /// </summary>
    private List<ImageProof> NewerProofs(StageImageState s) =>
        _proofs.Where(p => p.Reference == s.Stage.Reference && (s.Stage.Created is not { } built || p.At > built)
                           && (s.Stage.Digest is { } d ? p.Digest != d
                               : p.Digest == s.Latest?.Digest || p.Version is not null && s.Stage.Version is not null && p.Version != s.Stage.Version)).ToList();

    /// <summary>current, update, unknown (registry cannot tell) or missing (no container), with a German text.</summary>
    public static (string State, string Text) Compare(StageImage stage, RegistryImage? latest)
    {
        if (stage.Reference is null) return ("missing", "kein Container");
        if (latest is null) return ("unknown", "Registry noch nicht abgefragt");
        if (latest.Error is not null || latest.Digest is null) return ("unknown", latest.Error ?? "Registry nennt keinen Digest");
        if (stage.Digest == latest.Digest) return ("current", "aktuell");
        // An image can lose its digest when the tag moves on; version and build time label still tell the build.
        if (stage.Digest is null && stage.Version is not null && stage.Version == latest.Version && stage.Created is not null && stage.Created == latest.Created)
            return ("current", "aktuell");
        return ("update", $"{latest.Version ?? latest.Digest[..Math.Min(19, latest.Digest.Length)]} verfügbar");
    }

    /// <summary>When the newest image of a stage's tag was built (or first seen by the hub, without a build time label).</summary>
    public DateTimeOffset? PublishedAt(RegistryImage? latest) =>
        latest?.Created ?? (latest?.Digest is { } d && _firstSeen.TryGetValue(d, out var seen) ? seen : null);

    /// <summary>
    /// Orders the image update of one stage and follows it in the background until it has finished; null with the
    /// agent's error (and HTTP status) when the agent refused it. <paramref name="confirm"/> is the stage name for production stages.
    /// <paramref name="known"/> is the state the decision was made on (default: what the hub last saw): the order names exactly
    /// that image, so a build pushed in between is not installed unseen.
    /// </summary>
    public async Task<(StartedImageUpdate? Started, string? Error, int Status)> StartAsync(Server server, string stage, string trigger, string? user,
        string? confirm, AgentClient agents, CancellationToken ct, StageImageState? known = null)
    {
        if (!_running.TryAdd((server.Id, stage), 0)) return (null, "für diese Stage läuft schon ein Image-Update", StatusCodes.Status409Conflict);
        var handedOver = false;
        try
        {
            var images = await ImagesBeforeAsync(server, agents, ct);
            known ??= images?.Stage(stage);
            // Null: the agent pulls whatever the stage asks for.
            var target = known is { State: "update" } && (trigger == "auto" || !_asksForOther.ContainsKey((server.Id, stage))) ? known.Latest : null;
            var r = await agents.OrderImageUpdateAsync(server, stage, new ImageUpdateRequest(confirm?.Trim(),
                target is null ? null : known!.Stage.Reference, target?.Digest, KeepTag(server, stage, known?.Stage.Reference, images)), ct);
            var job = r.Ok ? r.Value : null;
            var entry = new ImageUpdate
            {
                ServerId = server.Id,
                Server = server.Name,
                Unit = stage,
                Container = UpdateJobs.Cut(known?.Stage.Container, 160),
                Reference = UpdateJobs.Cut(known?.Stage.Reference, 255),
                FromVersion = UpdateJobs.Cut(known?.Stage.Version, 128),
                FromDigest = UpdateJobs.Cut(known?.Stage.Digest, 80),
                // The image that was asked for; replaced by what the agent reports.
                ToVersion = UpdateJobs.Cut(target?.Version, 128),
                ToDigest = UpdateJobs.Cut(target?.Digest, 80),
                Result = "running",
                Trigger = trigger,
                User = UpdateJobs.Cut(user, 128),
                JobId = job?.Id,
                StartedAt = DateTimeOffset.UtcNow,
                Detail = known?.Stage.State == "restarting" ? CrashedBefore : null,
            };
            // The job runs whether or not the database takes the entry: it is followed either way and recorded at the end.
            await UpdateJobs.PersistAsync(scopes, log, $"start of the image update of {server.Name} {stage}", PollInterval, TimeSpan.Zero, async services =>
            {
                if (job is not null) services.GetRequiredService<HubDbContext>().ImageUpdates.Add(entry);
                await services.GetRequiredService<AuditService>().WriteAsync("image-update", job is not null, server: server.Name,
                    unit: $"{UnitKinds.Dockerweb}/{stage}", detail: job is not null ? $"{trigger}, job {job.Id}" : r.Error, user: user);
            });
            if (job is null) return (null, r.Error ?? "Agent nicht erreichbar", r.Status);
            // The unit page and the API's getJob would write a short "image-update-done" entry; the hub writes one with the outcome.
            audited.TryMarkAudited(server.Id, job.Id);
            units.Invalidate(server.Id);
            Task<ImageUpdateOutcome> done;
            // Detached from the request: an update outlives the page request that started it.
            using (ExecutionContext.SuppressFlow())
                done = Task.Run(() => FollowAsync(entry));
            handedOver = true;
            return (new StartedImageUpdate(job, done), null, StatusCodes.Status202Accepted);
        }
        finally
        {
            if (!handedOver) _running.TryRemove((server.Id, stage), out _);
        }
    }

    /// <summary>The images of the server's stages, read again when an update has changed them since; null when that is not possible.</summary>
    private async Task<ServerImages?> ImagesBeforeAsync(Server server, AgentClient agents, CancellationToken ct)
    {
        try
        {
            return await GetAsync(server, agents, TimeSpan.FromMinutes(5), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Only a look around: no reason not to update.
            log.LogWarning(ex, "images of {Server} not read before the update", server.Name);
            return Cached(server.Id);
        }
    }

    /// <summary>
    /// Whether the tag has to stay at the old image: another stage of this server with the same reference still waits
    /// for its turn by the rules, and any restart of it would install what the tag names. Stages that never update by
    /// themselves or are stopped do not count: for them the tag would stay behind for good, and every restart would
    /// put the other stages back on the old image.
    /// </summary>
    private bool KeepTag(Server server, string stage, string? reference, ServerImages? images) =>
        reference is not null && images?.Stages?.Any(o => o.Stage.Name != stage && o.Stage.Reference == reference && o.State == "update"
            && o.Stage.AutoUpdate && IsUp(o.Stage) && !IsQueued(server.Id, o.Stage.Name)
            && AutoHold(server, o, DateTimeOffset.UtcNow) is not null) == true;

    /// <summary>
    /// Updates the given stages one after the other in the background (each waits for the one before), confirmed by
    /// the caller for production stages; stages that already wait or are being updated are left out. Returns at once;
    /// the history shows the results, also for a stage whose update could not be started.
    /// </summary>
    public Task UpdateAllAsync(Server server, IReadOnlyList<string> stages, string trigger, string? user)
    {
        // What the person saw when they started it.
        var shown = Cached(server.Id);
        return _queue.Run(server.Id, stages, s => IsRunning(server.Id, s), async stage =>
        {
            string? error;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                (var started, error, _) = await StartAsync(server, stage, trigger, user, stage,
                    scope.ServiceProvider.GetRequiredService<AgentClient>(), CancellationToken.None, shown?.Stage(stage));
                if (started is not null)
                {
                    await started.Done;
                    return;
                }
            }
            catch (Exception ex)
            {
                log.LogError(ex, "image update of {Server} {Stage} failed", server.Name, stage);
                error = "Hub: " + ex.Message;
            }
            await UpdateJobs.RefusedAsync(scopes, log, PollInterval, server, UnitKinds.Dockerweb, stage, trigger, user, error);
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
        var open = await db.ImageUpdates.AsNoTracking().Where(h => h.Kind == UnitKinds.Dockerweb && h.Result == "running").ToListAsync(ct);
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
            log.LogInformation("image update {Server} {Stage}: following job {Job} again", h.Server, h.Unit, h.JobId);
            audited.TryMarkAudited(h.ServerId, h.JobId);
            using (ExecutionContext.SuppressFlow())
                _ = Task.Run(() => FollowAsync(h));
        }
    }

    private async Task<ImageUpdateOutcome> FollowAsync(ImageUpdate entry)
    {
        try
        {
            // 100 misses: at least five minutes, longer than a restart of the database or of the host takes.
            var (job, problem) = await UpdateJobs.WaitAsync(scopes, log, entry, PollInterval, JobTimeout, maxMisses: 100);
            var outcome = job is not null ? OutcomeOf(job) : new ImageUpdateOutcome("failed", null, null, null, null, null, problem);
            // It goes on crashing: no news about the image, and no reason to hold it back from the others.
            if (entry.Detail == CrashedBefore && IsBad(outcome.Result))
                outcome = outcome with { Result = "failed", Detail = $"{CrashedBefore}: {outcome.Detail}" };
            // First in memory: the rules must know it also while the database does not answer.
            Remember(entry, outcome);
            var target = (entry.ToVersion, entry.ToDigest);
            await UpdateJobs.PersistAsync(scopes, log, $"result of the image update of {entry.Server} {entry.Unit} ({outcome.Result})", PollInterval,
                UpdateJobs.RecordTimeout, services => RecordAsync(services, entry, target, outcome));
            if (outcome.Result == "updated")
            {
                try
                {
                    await LoadProofsAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    log.LogWarning(ex, "image proofs not read");
                }
            }
            return outcome;
        }
        finally
        {
            units.Invalidate(entry.ServerId);
            MarkStale(entry.ServerId);
            _running.TryRemove((entry.ServerId, entry.Unit), out _);
        }
    }

    private void Remember(ImageUpdate entry, ImageUpdateOutcome o)
    {
        var key = (entry.ServerId, entry.Unit);
        if (IsBad(o.Result))
        {
            // Without a name from the agent it is the image that was asked for.
            if ((o.ToDigest ?? entry.ToDigest) is { } digest) _failed[key] = digest;
        }
        else if (o.Result is "updated" or "current")
        {
            _failed.TryRemove(key, out _);
            _retryAt.TryRemove(key, out _);
            _asksForOther.TryRemove(key, out _);
        }
        else
        {
            _retryAt[key] = DateTimeOffset.UtcNow + RetryAfter;
            if (AsksForOther(entry, o)) _asksForOther[key] = 0;
        }
    }

    /// <summary>The agent did not take the order because the stage asks for another reference than its container was created from.</summary>
    private static bool AsksForOther(ImageUpdate entry, ImageUpdateOutcome o) =>
        o.Result == "skipped" && o.Reference is not null && entry.Reference is not null && o.Reference != entry.Reference;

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

    /// <summary>Writes the result into the history entry (a new one when the start could not be written) and the audit log, both or none.</summary>
    private async Task RecordAsync(IServiceProvider services, ImageUpdate entry, (string? Version, string? Digest) target, ImageUpdateOutcome o)
    {
        var db = services.GetRequiredService<HubDbContext>();
        var row = entry.Id > 0 ? await db.ImageUpdates.FirstOrDefaultAsync(h => h.Id == entry.Id) : null;
        if (row is null)
        {
            entry.Id = 0;
            db.ImageUpdates.Add(row = entry);
        }
        var detail = AsksForOther(row, o)
            ? $"{o.Detail} – von Hand ausgelöst holt das Update das Image, das die Stage jetzt verlangt" : o.Detail;
        // The image that was tried also when the agent did not get as far as naming it; RestoreFailedAsync needs the one that was rolled back.
        var tried = IsBad(o.Result) || o.Result == "failed";
        row.Result = o.Result;
        row.Reference = UpdateJobs.Cut(o.Reference, 255) ?? row.Reference;
        row.FromVersion = UpdateJobs.Cut(o.FromVersion, 128) ?? row.FromVersion;
        row.FromDigest = UpdateJobs.Cut(o.FromDigest, 80) ?? row.FromDigest;
        row.ToVersion = UpdateJobs.Cut(o.ToVersion, 128) ?? (tried && o.ToDigest is null ? target.Version : null);
        row.ToDigest = UpdateJobs.Cut(o.ToDigest, 80) ?? (tried ? target.Digest : null);
        row.FinishedAt = DateTimeOffset.UtcNow;
        row.Detail = UpdateJobs.Cut(detail, 2000);
        var text = o.Result switch
        {
            "updated" => $"{o.FromVersion ?? "?"} → {o.ToVersion ?? "?"}",
            "current" => $"{o.ToVersion ?? o.FromVersion ?? "?"} ist aktuell",
            _ => $"{o.Result}: {o.Detail}",
        };
        await services.GetRequiredService<AuditService>().WriteAsync("image-update-done", o.Result is "updated" or "current",
            server: entry.Server, unit: $"{UnitKinds.Dockerweb}/{entry.Unit}", detail: UpdateJobs.Cut($"{entry.Trigger}, job {entry.JobId}: {text}", 2000), user: entry.User);
        log.LogInformation("image update {Server} {Stage} ({Trigger}): {Result} {Text}", entry.Server, entry.Unit, entry.Trigger, o.Result, text);
    }

    /// <summary>
    /// Whether the automatic run may update this stage now, else why not (shown on the pages).
    /// Production units (server or stage profile prd) get no image whose update failed on another unit, and only
    /// an image that was applied successfully on a server not marked as production; they wait
    /// <see cref="HubOptions.ImageProductionDelayHours"/> from the first successful update there to any image newer
    /// than the one they run. So a series of builds does not keep production waiting: once newer images have run
    /// there for the delay, production takes the newest one that has run there, even if only since the same night.
    /// Without such updates of the image's tag (no stage on other servers) the delay counts from the build time.
    /// DOCKERWEB_UPDATE_MIN_AGE of the stage replaces all of this by a minimum age of the image. When builds come more
    /// often than that, it counts from the first build the stage missed; production then still needs the newest one to
    /// have run elsewhere. An image counts as failed only when its container did not get healthy
    /// and had not been in a restart loop before.
    /// </summary>
    public string? AutoHold(Server server, StageImageState s, DateTimeOffset now)
    {
        if (s.State != "update") return s.State == "current" ? null : s.Text;
        if (!s.Stage.AutoUpdate) return "automatische Updates aus (DOCKERWEB_AUTOUPDATE=0)";
        if (!IsUp(s.Stage)) return $"Container {s.Stage.State}";
        var digest = s.Latest!.Digest!;
        if (FailedDigest(server.Id, s.Stage.Name) == digest) return "letztes Update dieses Images fehlgeschlagen – von Hand erneut auslösen";
        var production = ProductionRules.IsProduction(server, s.Stage.Profile);
        var minAge = MinAge(s.Stage.MinAge);
        if (minAge is not null || !production)
        {
            var wait = minAge ?? TimeSpan.Zero;
            if (PublishedAt(s.Latest) is { } published && published + wait > now)
            {
                var ran = !production || _proofs.Any(p => p.Reference == s.Stage.Reference && p.Digest == digest);
                var open = (ran ? BehindSince(server, s) ?? published : published) + wait;
                if (open > now) return $"kommt automatisch frühestens ab {open.ToLocalTime():dd.MM. HH:mm}";
            }
            if (production && _failed.Any(f => f.Value == digest))
                return "für Produktion zurückgehalten, weil das Update dieses Images anderswo fehlgeschlagen ist";
            return null;
        }

        if (_failed.Any(f => f.Value == digest))
            return "für Produktion zurückgehalten, weil das Update dieses Images anderswo fehlgeschlagen ist";
        var delay = TimeSpan.FromHours(Math.Max(0, options.Value.ImageProductionDelayHours));
        var proofs = _proofs.Where(p => p.Reference == s.Stage.Reference && p.At <= now).ToList();
        if (proofs.Count == 0)
        {
            // Nothing runs this tag outside production: the delay counts from the build.
            if (PublishedAt(s.Latest) is { } published && published + delay > now)
                return $"kommt automatisch frühestens ab {(published + delay).ToLocalTime():dd.MM. HH:mm}";
            return null;
        }
        var newer = NewerProofs(s).Where(p => p.At <= now).ToList();
        if (newer.Count == 0 || !proofs.Any(p => p.Digest == digest))
            return "wartet, bis dieses Image auf einem Server ohne Produktion erfolgreich läuft";
        var from = newer.Min(p => p.At) + delay;
        return from > now ? $"kommt automatisch frühestens ab {from.ToLocalTime():dd.MM. HH:mm} ({options.Value.ImageProductionDelayHours} h nach dem ersten neueren Image auf einem Server ohne Produktion)" : null;
    }

    /// <summary>
    /// Since when the automatic run should have updated this stage by the rules of <see cref="AutoHold"/> (the nightly
    /// window aside); null when it is current, not updated automatically, stopped or the build time is unknown.
    /// For production that is the delay after the first newer image ran on a server without production, or after the
    /// build when there is none: a production stage that waits for servers without production counts as well. The build
    /// is the first one the stage missed, not the newest: otherwise every new build would restart the clock.
    /// </summary>
    public DateTimeOffset? DueSince(Server server, StageImageState s)
    {
        if (s.State != "update" || !s.Stage.AutoUpdate || !IsUp(s.Stage) || s.Latest?.Digest is null) return null;
        if (BehindSince(server, s) is not { } since) return null;
        var minAge = MinAge(s.Stage.MinAge);
        if (minAge is not null || !ProductionRules.IsProduction(server, s.Stage.Profile)) return since + (minAge ?? TimeSpan.Zero);
        var delay = TimeSpan.FromHours(Math.Max(0, options.Value.ImageProductionDelayHours));
        var newer = NewerProofs(s);
        return (newer.Count > 0 ? newer.Min(p => p.At) : since) + delay;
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
        MarkStale(server.Id);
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
/// Looks at the images of all servers every few minutes (for the pages) and, with <see cref="HubOptions.ImageAutoUpdate"/>
/// and <see cref="HubOptions.ComposeAutoUpdate"/>, updates inside the nightly window: other servers first, production
/// servers after them; on each server the stages one after the other, then the compose projects (each once a night);
/// the hub's own project when all servers are done. What failed in the night is mailed once the window has closed.
/// It also switches the host's own updaters (phases of docker-housekeeping) off where they still run.
/// </summary>
public sealed class ImageAutoUpdateService(ImageService images, ComposeService compose, ImageLagAlerts lagAlerts, MailService mail, IServiceScopeFactory scopes,
    IOptions<HubOptions> options, IHostApplicationLifetime lifetime, ILogger<ImageAutoUpdateService> log) : BackgroundService
{
    private static readonly TimeSpan TakeOverRetry = TimeSpan.FromHours(1);
    private readonly UpdateFailureAlerts _failureAlerts = new(mail, scopes, options, log);
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _takeOverTried = new();
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _composeTakeOverTried = new();
    // Updates of this window the agent did not take (not reachable, a long job on the unit), each round tries again:
    // since when, and the last answer.
    private readonly ConcurrentDictionary<(Guid Server, string Kind, string Unit), (Server Server, DateTimeOffset Since, string? Error)> _notStarted = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var o = options.Value;
        var window = UpdateWindow.Parse(o.ImageUpdateWindow, o.ImageUpdateTimeZone);
        log.LogInformation("image updates: {Mode}; compose updates: {Compose}", o.ImageAutoUpdate ? $"automatic {window} ({window.Zone.Id})" : "by hand only",
            o.ComposeAutoUpdate ? "automatic" : "by hand only");
        try
        {
            await HubStartup.WhenStartedAsync(lifetime, TimeSpan.FromSeconds(30), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    // Every round: an update whose result could not be written is picked up again without a restart.
                    await images.ResumeAsync(stoppingToken);
                    await compose.ResumeAsync(stoppingToken);
                    await RunOnceAsync(() => DateTimeOffset.UtcNow, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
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

    internal async Task RunOnceAsync(Func<DateTimeOffset> clock, CancellationToken ct)
    {
        var now = clock();
        var o = options.Value;
        List<Server> servers;
        await using (var scope = scopes.CreateAsyncScope())
            servers = await scope.ServiceProvider.GetRequiredService<HubDbContext>().Servers.AsNoTracking()
                .Where(s => s.AgentPublicKeyPem != null).OrderBy(s => s.Name).ToListAsync(ct);
        await images.LoadProofsAsync(ct);
        await images.RestoreFailedAsync(ct);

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

            var composeState = await compose.RefreshAsync(server, scope.ServiceProvider.GetRequiredService<AgentClient>(), token);
            if (o.ComposeAutoUpdate && o.ComposeTakeOverLegacy && composeState.Legacy is { HousekeepingActive: true }
                && (!_composeTakeOverTried.TryGetValue(server.Id, out var composeTried) || now - composeTried > TakeOverRetry))
            {
                var (ok, text) = await compose.SetLegacyAsync(server, enabled: false, scope.ServiceProvider.GetRequiredService<AgentClient>(),
                    scope.ServiceProvider.GetRequiredService<AuditService>(), "auto", token);
                if (ok) _composeTakeOverTried.TryRemove(server.Id, out _);
                else _composeTakeOverTried[server.Id] = now;
                log.LogInformation("compose phase of docker-housekeeping on {Server}: {Result}", server.Name, text);
            }
        });

        var inWindow = InWindow(clock());
        // Stages whose update is overdue: a warning mail (not while the window may still update them).
        if (o.ImageAutoUpdate && !inWindow)
        {
            try
            {
                await lagAlerts.CheckAsync(servers, now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "image lag check failed");
            }
        }
        if (!inWindow)
        {
            try
            {
                await RecordNotStartedAsync(ct);
                await _failureAlerts.CheckAsync(now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "check for failed updates failed");
            }
        }
        if (!o.ImageAutoUpdate && !o.ComposeAutoUpdate || !inWindow) return;
        // Other servers first: a production unit holds back an image whose update failed there.
        foreach (var round in new[] { servers.Where(s => !s.Production), servers.Where(s => s.Production) })
            await Parallel.ForEachAsync(round, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (server, token) =>
                {
                    try
                    {
                        await UpdateStagesAsync(server, clock, token);
                        await UpdateComposeAsync(server, hub: false, clock, token);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        // Must not end the round of the other servers; the next one goes on with the rest.
                        log.LogWarning(ex, "updates of {Server} aborted", server.Name);
                    }
                });
        // Updating the hub's own project restarts the hub: only when nothing else is under way.
        foreach (var server in servers) await UpdateComposeAsync(server, hub: true, clock, ct);
    }

    private void NotStarted(Server server, string kind, string unit, string? error)
    {
        log.LogInformation("{Kind} update of {Server} {Unit} not started: {Error}", kind, server.Name, unit, error);
        _notStarted.AddOrUpdate((server.Id, kind, unit), _ => (server, DateTimeOffset.UtcNow, error), (_, known) => (server, known.Since, error));
    }

    /// <summary>
    /// After the window: what is due and never got its turn belongs into the history (and so into the mail), unless a person
    /// has updated it meanwhile. Not when it ran and failed in the same night: that entry says more than a refused retry.
    /// </summary>
    private async Task RecordNotStartedAsync(CancellationToken ct)
    {
        foreach (var (key, (server, since, error)) in _notStarted.ToArray())
        {
            var due = key.Kind == UnitKinds.Compose
                // An agent that does not answer keeps the last word: it was due then.
                ? options.Value.ComposeAutoUpdate && (compose.Cached(key.Server) is not { Projects: { } projects } || projects.Any(p => p.Name == key.Unit && ComposeService.IsAutomatic(p)))
                : options.Value.ImageAutoUpdate && (images.Cached(key.Server) is not { Stages: { } stages }
                    || stages.Any(s => s.Stage.Name == key.Unit && s.State != "current" && s.Stage.AutoUpdate && ImageService.IsUp(s.Stage)
                        // The image may have failed elsewhere since: then the rules hold it back, and nobody should start it by hand.
                        && (s.State != "update" || images.AutoHold(server, s, DateTimeOffset.UtcNow) is null)));
            var done = !due;
            if (due) await using (var scope = scopes.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
                var night = since - TimeSpan.FromHours(20);
                done = !await db.Servers.AnyAsync(s => s.Id == key.Server, ct)
                    || await db.ImageUpdates.AnyAsync(h => h.ServerId == key.Server && h.Kind == key.Kind && h.Unit == key.Unit
                        && (h.StartedAt > since && (h.Result == "updated" || h.Result == "current" || h.Result == "running")
                            || h.StartedAt > night && h.Trigger == "auto" && h.JobId != null
                                && (h.Result == "failed" || h.Result == "partial" || h.Result == "rolled-back" || h.Result == "rollback-failed")), ct);
            }
            // Not written: the next round tries again.
            if (done || await UpdateJobs.RefusedAsync(scopes, log, TimeSpan.Zero, server, key.Kind, key.Unit, "auto", "auto", error, result: "failed", limit: TimeSpan.Zero))
                _notStarted.TryRemove(key, out _);
        }
    }

    private bool InWindow(DateTimeOffset at) => UpdateWindow.Parse(options.Value.ImageUpdateWindow, options.Value.ImageUpdateTimeZone).Contains(at);

    // A round takes as long as its updates: whether the window is still open and automatic updates are still on is
    // asked again before each one.
    private async Task UpdateComposeAsync(Server server, bool hub, Func<DateTimeOffset> clock, CancellationToken ct)
    {
        if (!options.Value.ComposeAutoUpdate || compose.Cached(server.Id) is not { Projects: not null } state) return;
        // Once a night: the window is at most a day long, a run counts for 20 hours.
        var since = clock() - TimeSpan.FromHours(20);
        HashSet<string> done;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            done = (await db.ImageUpdates.AsNoTracking()
                .Where(h => h.ServerId == server.Id && h.Kind == UnitKinds.Compose && h.Trigger == "auto" && h.JobId != null && h.StartedAt > since)
                .Select(h => h.Unit).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            // A run that found only what waits anyway leaves no entry in the history. The audit log has its start, also after a restart of the hub.
            const string prefix = UnitKinds.Compose + "/";
            done.UnionWith((await db.Audit.AsNoTracking()
                .Where(a => a.Action == "compose-update" && a.User == "auto" && a.Success && a.Server == server.Name && a.At > since && a.Unit != null && a.Unit.StartsWith(prefix))
                .Select(a => a.Unit!).ToListAsync(ct)).Select(u => u[prefix.Length..]));
        }
        foreach (var project in ComposeService.AutoCandidates(state, done).Select(p => state.Project(p)!).Where(p => ComposeService.IsHub(p) == hub))
        {
            if (!InWindow(clock()) || !options.Value.ComposeAutoUpdate) return;
            if (compose.IsRunning(server.Id, project.Name) || compose.IsQueued(server.Id, project.Name) || compose.CheckedSince(server.Id, project.Name, since)) continue;
            await using var scope = scopes.CreateAsyncScope();
            // The hub confirms production units itself; images whose update was rolled back are not applied again, and
            // new database images on production wait for a person (unless the setting says otherwise).
            var databases = server.Production && !options.Value.ComposeDatabaseAutoUpdate ? ComposeService.DatabaseReferences(project) : null;
            var (started, error, _) = await compose.StartAsync(server, project.Name, true, "auto", "auto", project.Name,
                scope.ServiceProvider.GetRequiredService<AgentClient>(), ct, compose.FailedImages(server.Id, project.Name), databases);
            if (started is null)
            {
                NotStarted(server, UnitKinds.Compose, project.Name, error);
                continue;
            }
            _notStarted.TryRemove((server.Id, UnitKinds.Compose, project.Name), out _);
            await started.Done.WaitAsync(ct);
        }
    }

    private async Task UpdateStagesAsync(Server server, Func<DateTimeOffset> clock, CancellationToken ct)
    {
        if (images.Cached(server.Id)?.Stages is not { } stages) return;
        foreach (var seen in stages.Where(s => s.State == "update"))
        {
            var (now, name, s) = (clock(), seen.Stage.Name, seen);
            if (!InWindow(now) || !options.Value.ImageAutoUpdate) return;
            if (images.IsRunning(server.Id, name) || images.IsQueued(server.Id, name) || images.RetryAt(server.Id, name) > now) continue;
            if (images.AutoHold(server, s, now) is not null) continue;
            if (ProductionRules.IsProduction(server, s.Stage.Profile))
            {
                s = await images.LookAgainAsync(s, ct);
                if (s.State != "update" || images.AutoHold(server, s, now) is not null) continue;
            }
            await using var scope = scopes.CreateAsyncScope();
            // The hub confirms production stages itself: the rules above decided that this one is due.
            var (started, error, _) = await images.StartAsync(server, name, "auto", "auto", name,
                scope.ServiceProvider.GetRequiredService<AgentClient>(), ct, s);
            if (started is null)
            {
                NotStarted(server, UnitKinds.Dockerweb, name, error);
                continue;
            }
            _notStarted.TryRemove((server.Id, UnitKinds.Dockerweb, name), out _);
            // One stage after the other: the next one only when this one is through.
            await started.Done.WaitAsync(ct);
        }
    }
}
