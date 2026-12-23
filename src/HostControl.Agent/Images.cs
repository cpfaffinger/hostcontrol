using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using HostControl.Protocol;

namespace HostControl.Agent;

/// <summary>Timing and paths of the image updates; tests shorten the waits and point the paths elsewhere.</summary>
public sealed record ImageOptions(string Dir)
{
    /// <summary>How long a recreated container may take to become healthy before the old image is put back.</summary>
    public TimeSpan HealthTimeout { get; init; } = TimeSpan.FromSeconds(180);

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long a container without a health check must run without a restart before it counts as fine: many crash
    /// only seconds after the start (missing setting, failed migration).
    /// </summary>
    public TimeSpan StablePeriod { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan PullTimeout { get; init; } = TimeSpan.FromMinutes(20);

    /// <summary>How long the containers of a compose project may take to become healthy after an update.</summary>
    public TimeSpan ComposeHealthTimeout { get; init; } = TimeSpan.FromSeconds(300);

    /// <summary>Longest "docker compose build" of one project.</summary>
    public TimeSpan BuildTimeout { get; init; } = TimeSpan.FromMinutes(45);

    /// <summary>Config of docker-housekeeping, whose "dockerweb" phase runs dockerweb-update every night.</summary>
    public string HousekeepingConfig { get; init; } = "/etc/docker-housekeeping.conf";

    /// <summary>docker-housekeeping itself; without it its config switches nothing.</summary>
    public string HousekeepingScript { get; init; } = "/usr/local/sbin/docker-housekeeping";

    /// <summary>The updater of the dockerweb repository (host/install.sh).</summary>
    public string UpdaterScript { get; init; } = "/usr/local/sbin/dockerweb-update";

    public const string Timer = "dockerweb-update.timer";
}

/// <summary>Image references as docker writes them: registry/owner/repo:tag or ...@sha256:...</summary>
public static class ImageRef
{
    /// <summary>The repository of a reference, without tag and digest: ghcr.io/x/dockerweb:php85 → ghcr.io/x/dockerweb.</summary>
    public static string Repository(string reference)
    {
        var r = reference;
        var at = r.IndexOf('@');
        if (at >= 0) r = r[..at];
        var colon = r.LastIndexOf(':');
        return colon > r.LastIndexOf('/') ? r[..colon] : r;
    }

    /// <summary>The digest of <paramref name="repoDigests"/> (docker's "repo@sha256:..." entries) that belongs to the reference's repository.</summary>
    public static string? DigestFor(string? reference, IEnumerable<string>? repoDigests)
    {
        if (reference is null || repoDigests is null) return null;
        var repo = Repository(reference);
        foreach (var entry in repoDigests)
        {
            var at = entry.IndexOf('@');
            if (at > 0 && string.Equals(entry[..at], repo, StringComparison.Ordinal)) return entry[(at + 1)..];
        }
        return null;
    }

    /// <summary>One spelling for references docker treats alike: postgres, postgres:latest and docker.io/library/postgres:latest.</summary>
    public static string Normalize(string reference)
    {
        var r = reference;
        foreach (var prefix in new[] { "docker.io/", "library/" })
            if (r.StartsWith(prefix, StringComparison.Ordinal)) r = r[prefix.Length..];
        return IsPinned(r) || r != Repository(r) ? r : r + ":latest";
    }

    public static bool Same(string a, string b) => string.Equals(Normalize(a), Normalize(b), StringComparison.Ordinal);

    /// <summary>name@sha256:... names one image for ever; there is no tag that could move or be put back.</summary>
    public static bool IsPinned(string reference) => reference.Contains('@');
}

/// <summary>
/// Tells when a container without a health check has settled: running with the same start time and restart count for a
/// whole period. A look alone says nothing, a crash often comes seconds after the start.
/// </summary>
internal sealed class Settling(TimeSpan period)
{
    private readonly Dictionary<string, (string Start, DateTimeOffset Since)> _seen = new(StringComparer.Ordinal);

    public bool Done(string container, string? startedAt, int restarts)
    {
        var start = $"{startedAt} {restarts}";
        var now = DateTimeOffset.UtcNow;
        if (!_seen.TryGetValue(container, out var seen) || seen.Start != start) _seen[container] = seen = (start, now);
        return now - seen.Since >= period;
    }
}

/// <summary>
/// The images of the dockerweb stages: what each one runs, and the image update (pull the stage's tag, recreate the
/// container when the image changed, wait for healthy, otherwise put the old image back). This replaces
/// dockerweb-update on the host, which docker-housekeeping runs every night (<see cref="LegacyImageUpdater"/>).
/// <para>
/// A tag is shared by all units of the host, and whatever it names is installed by the next "docker compose up" of any
/// of them (restart, monitor, reboot). So an update that is not applied, or rolled back, never leaves its image under
/// the tag (<see cref="PutBackAsync"/>), and jobs that move the same tag wait for each other (<see cref="LockAsync"/>).
/// <see cref="ComposeOperations"/> follows the same rules with the methods here.
/// </para>
/// </summary>
public sealed partial class ImageOperations(HostInventory inventory, IProcessRunner runner, JobManager jobs, ImageOptions options)
{
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ComposeTimeout = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    /// <summary>An image on this host. <paramref name="Digest"/> is its registry digest where the image store itself knows it (containerd).</summary>
    public sealed record ImageInfo(string Id, IReadOnlyList<string> RepoDigests, string? Version, DateTimeOffset? Created, string? Digest = null);

    /// <summary>A container of the unit being updated, as it was before: the reference it was created from and the image it can go back to.</summary>
    public sealed record UnitImage(string Container, string Reference, string ImageId);

    public async Task<IReadOnlyList<StageImage>> StagesAsync(CancellationToken ct)
    {
        var stages = inventory.Discover().Where(d => d.Kind == UnitKinds.Dockerweb).ToList();
        if (stages.Count == 0) return [];
        var containers = await inventory.ContainersAsync(ct);
        // The container of a copied stage directory with the same STAGENAME belongs to the stage it was started from.
        var mine = stages.ToDictionary(s => s.Name, s => containers.FirstOrDefault(c => c.Name == s.ContainerName
            && !stages.Any(o => o.Path != s.Path && ComposeOperations.SamePath(c.WorkingDir, o.Path))));
        var ids = mine.Values.Select(c => c?.ImageId).Where(id => !string.IsNullOrEmpty(id)).Distinct().Cast<string>().ToList();
        var images = await InspectImagesAsync(ids, ct);
        var result = new List<StageImage>();
        foreach (var s in stages)
        {
            var c = mine[s.Name];
            var image = c?.ImageId is { } id ? images.GetValueOrDefault(id) : null;
            var digest = c?.ImageId is { Length: > 0 } running ? await DigestAsync(c.Name, running, c.Image, image, ct) : null;
            result.Add(new StageImage(s.Name, s.ContainerName!, c?.Image, c?.ImageId, digest,
                image?.Version ?? c?.ImageVersion, image?.Created, AutoUpdate(s), MinAge(s), c?.State ?? "missing", s.Profile));
        }
        return result;
    }

    public static bool AutoUpdate(UnitDef stage) =>
        stage.Env.GetValueOrDefault("DOCKERWEB_AUTOUPDATE")?.Trim().ToLowerInvariant() is not ("0" or "off" or "no" or "false");

    public static string? MinAge(UnitDef stage) =>
        stage.Env.GetValueOrDefault("DOCKERWEB_UPDATE_MIN_AGE") is { Length: > 0 } v ? v.Trim() : null;

    // ---- images and tags ----

    /// <summary>
    /// The whole document of an image. Not a template with the single fields: docker evaluates it on its typed answer
    /// only when every field exists there under that name (.Id is called .ID) and else on the raw JSON, where the
    /// labels of an image without any (postgres, redis) are "no entry for key", exit 1.
    /// </summary>
    private const string ImageFormat = "{{json .}}";

    /// <summary>The images with these ids; ids docker does not know are left out.</summary>
    public async Task<Dictionary<string, ImageInfo>> InspectImagesAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        var result = new Dictionary<string, ImageInfo>(StringComparer.Ordinal);
        if (ids.Count == 0) return result;
        var r = await runner.RunAsync("docker", ["image", "inspect", "--format", ImageFormat, .. ids], QueryTimeout, ct: ct);
        foreach (var image in ParseImages(r.Output)) result.TryAdd(image.Id, image);
        return result;
    }

    /// <summary>What a reference (or id) names on this host. Neither image nor error: nothing, it does not exist.</summary>
    public async Task<(ImageInfo? Image, string? Error)> InspectAsync(string reference, CancellationToken ct)
    {
        var r = await runner.RunAsync("docker", ["image", "inspect", "--format", ImageFormat, reference], QueryTimeout, ct: ct);
        if (ParseImages(r.Output).FirstOrDefault() is { } image) return (image, null);
        return (null, r.Output.Contains("no such image", StringComparison.OrdinalIgnoreCase) ? null : Reason(r));
    }

    private static string Reason(ProcResult r) =>
        r.TimedOut ? "docker does not answer"
        : r.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? $"exit {r.ExitCode}";

    /// <summary>Parses the lines written with <see cref="ImageFormat"/>; other lines (stderr) are skipped.</summary>
    public static List<ImageInfo> ParseImages(string output)
    {
        var list = new List<ImageInfo>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line[0] != '{') continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var e = doc.RootElement;
                var id = Text(e, "Id");
                if (string.IsNullOrEmpty(id)) continue;
                var digests = e.TryGetProperty("RepoDigests", out var d) && d.ValueKind == JsonValueKind.Array
                    ? d.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                    : [];
                var labels = Object(Object(e, "Config"), "Labels");
                DateTimeOffset? created = DateTimeOffset.TryParse(Text(labels, "org.opencontainers.image.created"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var c) ? c : null;
                list.Add(new ImageInfo(id, digests, Text(labels, "org.opencontainers.image.version") is { Length: > 0 } v ? v : null, created,
                    Text(Object(e, "Descriptor"), "digest")));
            }
            catch (JsonException)
            {
                // not one of our lines (stderr)
            }
        }
        return list;

        static JsonElement Object(JsonElement e, string property) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var v) ? v : default;

        static string? Text(JsonElement e, string property) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>
    /// The registry digest of the image a container runs. On hosts with the containerd image store docker forgets the
    /// repo digest once the tag has moved on, but the image id is that digest there. (The ids of the old store are
    /// digests of the image config, which no registry knows; it keeps the repo digest.)
    /// </summary>
    private async Task<string?> DigestAsync(string container, string imageId, string? reference, ImageInfo? image, CancellationToken ct) =>
        ImageRef.DigestFor(reference, image?.RepoDigests) ?? image?.Digest
        ?? (image is null && await ManifestAsync(container, ct) is not null ? imageId : null);

    /// <summary>The platform manifest a container runs; only the containerd image store knows it.</summary>
    private async Task<string?> ManifestAsync(string container, CancellationToken ct)
    {
        var r = await runner.RunAsync("docker", ["inspect", "-f", "{{with .ImageManifestDescriptor}}{{index . \"digest\"}}{{end}}", container], QueryTimeout, ct: ct);
        return r.Ok && r.Output.Trim() is { } digest && digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest : null;
    }

    private string? _platform;

    /// <summary>
    /// Whether a container really runs other content than the image its reference names, when the ids differ. With the
    /// containerd image store an id is the digest of the manifest or of the index around it, so the same build can have
    /// two ids (one with provenance attestations, one without). Then the platform manifests are the same, or at least
    /// layers and config: that is not an update and must not recreate the container every night.
    /// </summary>
    public async Task<bool> DiffersAsync(string container, string imageId, string reference, string tagId, CancellationToken ct)
    {
        if (await ManifestAsync(container, ct) is { } manifest)
        {
            _platform ??= (await runner.RunAsync("docker", ["version", "-f", "{{.Server.Os}}/{{.Server.Arch}}"], QueryTimeout, ct: ct)) is { Ok: true } v ? v.Output.Trim() : "";
            if (_platform.Length > 0)
            {
                var tag = await runner.RunAsync("docker", ["image", "inspect", "--platform", _platform, "-f", "{{.Id}}", reference], QueryTimeout, ct: ct);
                if (tag.Ok && tag.Output.Trim() == manifest) return false;
            }
        }
        const string fingerprint = "{{.RootFS.Layers}}|{{.Config.Entrypoint}}|{{.Config.Cmd}}|{{.Config.Env}}|{{.Config.WorkingDir}}|{{.Config.User}}|" +
                                   "{{.Config.ExposedPorts}}|{{.Config.Volumes}}|{{.Config.Healthcheck}}|{{.Config.Labels}}";
        var a = await runner.RunAsync("docker", ["image", "inspect", "-f", fingerprint, imageId], QueryTimeout, ct: ct);
        var b = await runner.RunAsync("docker", ["image", "inspect", "-f", fingerprint, tagId], QueryTimeout, ct: ct);
        return !(a.Ok && b.Ok && a.Output.Trim().Length > 0 && a.Output.Trim() == b.Output.Trim());
    }

    /// <summary>
    /// Takes the references for one job, from before its pull to its end: another job that moves the same tag would
    /// remember, test or put back the wrong image. Always in the same order, so two jobs cannot block each other.
    /// </summary>
    public async Task<IDisposable> LockAsync(IEnumerable<string> references, Action<string> append, CancellationToken ct)
    {
        var held = new Held();
        try
        {
            foreach (var reference in references.Select(ImageRef.Normalize).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                var gate = _locks.GetOrAdd(reference, _ => new SemaphoreSlim(1, 1));
                if (!gate.Wait(0, CancellationToken.None))
                {
                    append($"[hostcontrol] waiting for another update that uses {reference}");
                    await gate.WaitAsync(ct);
                }
                held.Gates.Add(gate);
            }
            return held;
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    private sealed class Held : IDisposable
    {
        public readonly List<SemaphoreSlim> Gates = [];

        public void Dispose()
        {
            foreach (var gate in Gates) gate.Release();
            Gates.Clear();
        }
    }

    /// <summary>docker tag; null when it worked, else what is wrong. A failure must never pass for a rollback.</summary>
    public async Task<string?> TagAsync(string source, string target, Action<string>? append, CancellationToken ct)
    {
        append?.Invoke($"$ docker tag {source} {target}");
        var r = await runner.RunAsync("docker", ["tag", source, target], QueryTimeout, onLine: append, ct: ct);
        return r.Ok ? null : $"docker tag {source} {target}: {Reason(r)}";
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NotInName();

    /// <summary>The own tag an image is kept under during the update of a service.</summary>
    public static string KeepName(UnitDef unit, string service) =>
        "hostcontrol-rollback/" + NotInName().Replace($"{unit.Kind}-{unit.Name}-{service}".ToLowerInvariant(), "-").Trim('-');

    /// <summary>
    /// The image a container can go back to, kept as <paramref name="keepAs"/>: a rebuild that takes its tag away can
    /// make docker (containerd image store) forget the image even though the container runs it. When that has happened
    /// already, the image its tag names now is as good if it has the same content. Null: there is no way back.
    /// </summary>
    public async Task<string?> RollbackImageAsync(string container, string imageId, string reference, string keepAs, CancellationToken ct)
    {
        var id = (await InspectAsync(imageId, ct)).Image?.Id;
        if (id is null && (await InspectAsync(reference, ct)).Image is { } tag && !await DiffersAsync(container, imageId, reference, tag.Id, ct)) id = tag.Id;
        return id is not null && await TagAsync(id, keepAs, null, ct) is null ? id : null;
    }

    /// <summary>Removes the tags images were kept under. By force: docker otherwise refuses the last tag of an image in use; that one stays.</summary>
    public async Task ForgetAsync(IReadOnlyCollection<string> kept, CancellationToken ct)
    {
        if (kept.Count > 0) await runner.RunAsync("docker", ["image", "rm", "-f", .. kept], QueryTimeout, ct: ct);
    }

    /// <summary>
    /// Points a tag whose new image was not applied at what the next "compose up" may start: the image all containers
    /// of the host with this reference run, or, when they run different ones, what it named <paramref name="before"/>
    /// the job, or, when it named nothing, the image of the unit's own containers. Null when that worked, or when there
    /// is nothing to put back.
    /// <para>
    /// A <paramref name="failed"/> image, with which the unit did not get healthy, is never chosen, also when the tag named
    /// it before because another unit runs it already: the next restart would install it here, unseen. That unit then gets
    /// the old image at its next restart, which <paramref name="note"/> is told. Only for images without data of their own:
    /// an older database may not start with what a newer one has written.
    /// </para>
    /// </summary>
    public async Task<string?> PutBackAsync(string reference, string? before, IReadOnlyList<UnitImage> own, Action<string> append, CancellationToken ct,
        string? failed = null, Action<string>? note = null)
    {
        var others = await OthersAsync(reference, own.Select(o => o.Container).ToList(), append, ct);
        var inUse = others is null ? null : own.Where(o => ImageRef.Same(o.Reference, reference)).Select(o => o.ImageId).Concat(others).Distinct().ToList();
        // A new reference whose pull failed names nothing, and the old image must not get its name: the next unit of the
        // host that asks for it would start that image instead of pulling.
        if (before is null && inUse is [] && (await InspectAsync(reference, ct)).Image is null) return null;
        // Services that ran different images under other names have no common image one reference could name.
        var mine = own.Select(o => o.ImageId).Distinct().ToList() is [var only] ? only : null;
        var candidates = new[] { inUse is [var one] ? one : null, before }.Concat(inUse ?? []).Append(mine).Where(id => failed is null || id != failed);
        if (await PointAsync(reference, candidates, append, ct) is { } error) return error;
        if (failed is not null && others?.Contains(failed) == true)
        {
            var text = $"{reference} names the old image again, also for the units of this host that run the new one: a restart puts them back on the old one, too";
            append("[hostcontrol] " + text);
            note?.Invoke(text);
        }
        return null;
    }

    /// <summary>Images of the host's other containers created from this reference, the most used first; null when docker does not tell.</summary>
    private async Task<List<string>?> OthersAsync(string reference, IReadOnlyList<string> own, Action<string> append, CancellationToken ct)
    {
        try
        {
            return (await inventory.ContainersAsync(ct)).Where(c => c.ImageId is { Length: > 0 } && c.Image.Length > 0 && !own.Contains(c.Name) && ImageRef.Same(c.Image, reference))
                .GroupBy(c => c.ImageId!).OrderByDescending(g => g.Count()).Select(g => g.Key).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The containers of the unit are done already: this must not turn into the outcome of the job.
            append("[hostcontrol] " + ex.Message);
            return null;
        }
    }

    /// <summary>Points a tag at the first of these images that still exists; null when it names it now (or there is none to choose).</summary>
    public async Task<string?> PointAsync(string reference, IEnumerable<string?> images, Action<string> append, CancellationToken ct)
    {
        if (ImageRef.IsPinned(reference)) return null;
        var now = (await InspectAsync(reference, ct)).Image?.Id;
        string? error = null;
        foreach (var id in images.Where(i => !string.IsNullOrEmpty(i)).Distinct())
        {
            if (id == now) return null;
            error = await TagAsync(id!, reference, append, ct);
            if (error is null) return null;
        }
        return error is null ? null : $"{reference} could not be put back ({error})";
    }

    // ---- the update of a stage ----

    /// <summary>Starts the image update of a stage as a job; null when a job of the stage is running.</summary>
    public JobInfo? Update(UnitDef stage, ImageUpdateRequest? order = null) =>
        jobs.Start(stage, "image-update", async (append, ct) =>
        {
            ImageUpdateOutcome outcome;
            try
            {
                outcome = await RunUpdateAsync(stage, order ?? new ImageUpdateRequest(), append, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                outcome = new ImageUpdateOutcome("failed", null, null, null, null, null, ex.Message);
            }
            append(ImageUpdateOutcome.Marker + JsonSerializer.Serialize(outcome, ProtocolJson.Default.ImageUpdateOutcome));
            return outcome.Result is "updated" or "current" ? 0 : 1;
        });

    private sealed record StageContainer(string ImageId, string State, string Service, string Reference, string? Version, string Created, string StartedAt,
        int RestartCount, string? Health)
    {
        public bool Healthy => State == "running" && Health != "unhealthy";
    }

    private async Task<StageContainer?> ContainerAsync(string name, CancellationToken ct) => (await LookAsync(name, ct)).Container;

    /// <summary>The container, and whether it is known to be stopped or gone: docker that does not answer says neither.</summary>
    private async Task<(StageContainer? Container, bool Stopped)> LookAsync(string name, CancellationToken ct)
    {
        var r = await runner.RunAsync("docker", ["inspect", "-f",
            "{{.Image}}|{{.State.Status}}|{{index .Config.Labels \"com.docker.compose.service\"}}|{{.Config.Image}}|" +
            "{{index .Config.Labels \"org.opencontainers.image.version\"}}|{{.Created}}|{{.State.StartedAt}}|{{.RestartCount}}|" +
            "{{if .State.Health}}{{.State.Health.Status}}{{end}}", name], QueryTimeout, ct: ct);
        var p = r.Output.Trim().Split('|');
        if (!r.Ok || p.Length < 9) return (null, !r.TimedOut && r.Output.Contains("no such", StringComparison.OrdinalIgnoreCase));
        return (new StageContainer(p[0], p[1], p[2].Length > 0 ? p[2] : "web", p[3], p[4].Length > 0 ? p[4] : null, p[5], p[6],
            int.TryParse(p[7], out var n) ? n : 0, p[8].Length > 0 ? p[8] : null), p[1] is not ("running" or "restarting"));
    }

    private async Task<ImageUpdateOutcome> RunUpdateAsync(UnitDef stage, ImageUpdateRequest order, Action<string> append, CancellationToken ct)
    {
        var container = stage.ContainerName!;
        if (await ContainerAsync(container, ct) is not { } c) return Skipped(null, $"container {container} does not exist - start the stage first");
        // One in a restart loop is not stopped: the new image may be what repairs it.
        if (c.State is not ("running" or "restarting")) return Skipped(c.Reference, $"container {container} is {c.State} - start the stage first");

        // The tag the stage asks for now (DOCKERWEB_TAG in its .env may have changed since the container was created).
        // Not "config --images <service>": that also lists the images of the services it depends on, in random order.
        var config = await runner.RunAsync("docker", ["compose", "config", "--format", "json"], QueryTimeout, workDir: stage.Path, ct: ct);
        var reference = (config.Ok ? ComposeOperations.ServiceImage(config.Output, c.Service) : null) ?? c.Reference;
        if (order.Reference is { Length: > 0 } ordered && !ImageRef.Same(ordered, reference))
            return Skipped(reference, $"the update was ordered for {ordered}, but the stage asks for {reference} now - restart the stage to change over");

        using var exclusive = await LockAsync([reference], append, ct);
        // The wait can be long: what somebody has stopped meanwhile stays stopped.
        var (still, stopped) = await LookAsync(container, ct);
        if (stopped) return Skipped(reference, $"container {container} was stopped meanwhile");
        c = still ?? c;
        var before = (await InspectAsync(reference, ct)).Image?.Id;
        var old = (await InspectAsync(c.ImageId, ct)).Image;
        var (fromVersion, fromDigest) = (old?.Version ?? c.Version, await DigestAsync(container, c.ImageId, reference, old, ct));
        append($"[hostcontrol] {stage.Key} runs {fromVersion ?? c.ImageId[..Math.Min(19, c.ImageId.Length)]}");

        string[] kept = [KeepName(stage, c.Service) + ":latest", KeepName(stage, c.Service) + ":before"];
        var rollback = await RollbackImageAsync(container, c.ImageId, c.Reference, kept[0], ct);
        if (before is not null && before != rollback) await TagAsync(before, kept[1], null, ct);
        UnitImage[] own = [new(container, c.Reference, rollback ?? c.ImageId)];
        try
        {
            var source = order.Digest is { Length: > 0 } digest ? $"{ImageRef.Repository(reference)}@{digest}" : reference;
            append($"$ docker pull {source}");
            var pull = await runner.RunAsync("docker", ["pull", source], options.PullTimeout, onLine: append, ct: ct);
            if (!pull.Ok) return await NotAppliedAsync(pull.TimedOut ? "docker pull timed out" : "docker pull failed: " + Reason(pull));

            var (fresh, error) = await InspectAsync(source, ct);
            if (fresh is null) return await NotAppliedAsync(error is null ? $"image {source} not found after the pull" : $"image {source} cannot be read: {error}");
            var (toVersion, toDigest) = (fresh.Version, order.Digest is { Length: > 0 } exact ? exact : ImageRef.DigestFor(reference, fresh.RepoDigests) ?? fresh.Digest);
            if (fresh.Id == c.ImageId)
            {
                append($"[hostcontrol] {source} is what {container} runs - nothing to do");
                return Outcome("current", toVersion, toDigest, order.KeepTag ? await KeepTagAsync(fresh.Id) : await PutBackAsync(reference, before, own, append, ct));
            }
            if (rollback is null && c.Healthy)
                return await NotAppliedAsync($"no rollback image for {container}: docker does not have the image it runs any more - restart the stage to get the one {c.Reference} names");
            // The pull takes a while as well.
            if ((await LookAsync(container, ct)).Stopped) return await NotAppliedAsync($"container {container} was stopped meanwhile", "skipped");
            if (source != reference && await TagAsync(source, reference, append, ct) is { } failed) return await NotAppliedAsync(failed);

            append($"[hostcontrol] {fromVersion ?? "?"} → {toVersion ?? "?"}: recreating {container}");
            var problem = await RecreateAsync(stage, c, container, append, ct);
            if (problem is null)
            {
                append($"[hostcontrol] {container} is healthy with {toVersion ?? reference}");
                return Outcome("updated", toVersion, toDigest, order.KeepTag ? await KeepTagAsync(fresh.Id) : null);
            }

            // Back to the image that ran before; the tag has to name it while compose recreates the container.
            append($"[hostcontrol] {problem} - rolling back to {fromVersion ?? c.ImageId}");
            var after = rollback is null ? "docker does not have the old image any more" : await TagAsync(rollback, reference, append, ct);
            after ??= await RecreateAsync(stage, c, container, append, ct);
            append(after is null ? $"[hostcontrol] {container} runs the old image again" : $"[hostcontrol] after the rollback: {after}");
            var tag = new List<string>();
            if (await PutBackAsync(reference, before, own, append, ct, fresh.Id, tag.Add) is { } notBack) tag.Add(notBack);
            return Outcome(after is null ? "rolled-back" : "rollback-failed", toVersion, toDigest,
                string.Join("; ", [problem, .. after is null ? [] : new[] { $"after the rollback: {after}" }, .. tag]));

            // The digest stays out of a "failed": nothing is known about the image itself.
            async Task<ImageUpdateOutcome> NotAppliedAsync(string why, string result = "failed") =>
                Outcome(result, null, null, await PutBackAsync(reference, before, own, append, ct) is { } left ? $"{why}; {left}" : why);

            // The other stages still wait for this image: their tag must not name it yet, also when it did so before the
            // job (after an update by an older agent or a pull by hand). What they all run is right for them in any case,
            // also when that is the new image: with several updates ordered at the same time nobody waits after the last one.
            async Task<string?> KeepTagAsync(string id)
            {
                var others = await OthersAsync(reference, [container], append, ct) ?? [];
                List<string?> waiting = others is [var one] ? one == id ? [] : [one, before] : [before, .. others];
                waiting.RemoveAll(w => w is null || w == id);
                if (await PointAsync(reference, [.. waiting, id], append, ct) is { } left) return left;
                return waiting.Count > 0
                    ? $"{reference} names the image of the other stages of this host, as they still wait for the new one; until they get it, a restart of this stage starts that one, too"
                    : null;
            }
        }
        finally
        {
            await ForgetAsync(kept, ct);
        }

        ImageUpdateOutcome Outcome(string result, string? version, string? digest, string? detail) =>
            new(result, reference, fromVersion, fromDigest, version, digest, detail);
    }

    private static ImageUpdateOutcome Skipped(string? reference, string why) => new("skipped", reference, null, null, null, null, why);

    /// <summary>Recreates the stage's container with the image its tag points at; null when it got healthy, else what is wrong.</summary>
    private async Task<string?> RecreateAsync(UnitDef stage, StageContainer before, string container, Action<string> append, CancellationToken ct)
    {
        append($"$ docker compose up -d --no-deps {before.Service}  (in {stage.Path})");
        var up = await runner.RunAsync("docker", ["compose", "up", "-d", "--no-deps", before.Service], ComposeTimeout, workDir: stage.Path, onLine: append, ct: ct);
        if (!up.Ok) return $"docker compose up failed (exit {up.ExitCode})";
        var deadline = DateTimeOffset.UtcNow + options.HealthTimeout;
        var settling = new Settling(options.StablePeriod);
        while (true)
        {
            var c = await ContainerAsync(container, ct);
            if (c is { State: "exited" or "dead" or "restarting" }) return $"container {container} {c.State}";
            if (c is not null && c.RestartCount > (c.Created == before.Created ? before.RestartCount : 0)) return $"container {container} crashed and was restarted by docker";
            if (c is { State: "running" } && (c.Health == "healthy" || c.Health is null && settling.Done(container, c.StartedAt, c.RestartCount))) return null;
            if (DateTimeOffset.UtcNow >= deadline)
                return $"container {container} not healthy after {options.HealthTimeout.TotalSeconds:0} s ({c?.Health ?? c?.State ?? "missing"})";
            await Task.Delay(options.PollInterval, ct);
        }
    }
}

/// <summary>
/// Switches one phase of docker-housekeeping (/etc/docker-housekeeping.conf, run nightly by cron) off or on again
/// by its variable (DOCKERWEB_ENABLED, COMPOSE_ENABLED). Off: the existing lines of the variable stay, commented
/// with a marker, and a line of HostControl at the end sets it to "false" (bash takes the last one). On: exactly that
/// is undone.
/// </summary>
public static partial class HousekeepingSwitch
{
    public const string OffMarker = "#hostcontrol-off# ";
    public const string OwnMarker = "#hostcontrol#";

    /// <summary>The effective value of the variable (the last assignment wins, as in bash), default auto.</summary>
    public static string Value(string conf, string variable)
    {
        var value = "auto";
        foreach (var raw in conf.Replace("\r", "").Split('\n'))
        {
            if (!Assigns(raw, variable)) continue;
            var v = raw[(raw.IndexOf('=') + 1)..];
            var hash = v.IndexOf(" #", StringComparison.Ordinal);
            if (hash >= 0) v = v[..hash];
            value = v.Trim().Trim('"', '\'').ToLowerInvariant();
        }
        return value;
    }

    /// <summary>True when HostControl switched the variable off in this config.</summary>
    public static bool IsOurs(string conf, string variable) =>
        conf.Replace("\r", "").Split('\n').Any(l => IsOwnLine(l, variable));

    [GeneratedRegex(@"^\s*(?:export\s+)?(\w+)=")]
    private static partial Regex Assignment();

    private static bool Assigns(string line, string variable) => Assignment().Match(line) is { Success: true } m && m.Groups[1].Value == variable;

    private static bool IsOwnLine(string line, string variable) => Assigns(line, variable) && line.Contains(OwnMarker, StringComparison.Ordinal);

    /// <summary>The config with the phase switched off (or on again); null when nothing changes.</summary>
    public static string? Rewrite(string conf, string variable, string reason, bool enabled)
    {
        var text = conf.Replace("\r", "").TrimEnd('\n');
        var lines = text.Length == 0 ? [] : text.Split('\n').ToList();
        var changed = false;
        if (!enabled)
        {
            // An own line alone is not enough: one that was added behind it (or an edit) switches the phase on again.
            if (lines.FindLast(l => Assigns(l, variable)) is { } last && IsOwnLine(last, variable) && Value(conf, variable) == "false") return null;
            lines.RemoveAll(l => IsOwnLine(l, variable));
            for (var i = 0; i < lines.Count; i++)
                if (Assigns(lines[i], variable)) lines[i] = OffMarker + lines[i];
            lines.Add($"{variable}=\"false\"   {OwnMarker} {reason}");
            changed = true;
        }
        else
        {
            var before = lines.Count;
            lines.RemoveAll(l => IsOwnLine(l, variable));
            changed = lines.Count != before;
            for (var i = 0; i < lines.Count; i++)
            {
                if (!lines[i].StartsWith(OffMarker, StringComparison.Ordinal)
                    || !Assigns(lines[i][OffMarker.Length..], variable)) continue;
                lines[i] = lines[i][OffMarker.Length..];
                changed = true;
            }
        }
        return changed ? string.Join('\n', lines) + "\n" : null;
    }

    /// <summary>
    /// Rewrites the config file; Changed is false when it says so already. The new file replaces the old one in one step (a crash
    /// or full disk leaves no half config) and has its owner and mode from the start: it can hold an SMTP password.
    /// Without a config docker-housekeeping runs with its defaults ("auto"), so switching off creates one, if the
    /// script is there at all.
    /// </summary>
    public static async Task<(bool Ok, bool Changed, string? Error)> SetAsync(ImageOptions options, IProcessRunner runner, string variable, string reason,
        bool enabled, CancellationToken ct)
    {
        var path = options.HousekeepingConfig;
        try
        {
            if (!File.Exists(path))
            {
                if (enabled || !File.Exists(options.HousekeepingScript)) return (true, false, null);
                AgentConfig.WriteOwnerOnly(path, Rewrite("", variable, reason, enabled: false)!);
                return (true, true, null);
            }
            path = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
            if (Rewrite(await File.ReadAllTextAsync(path, ct), variable, reason, enabled) is not { } updated) return (true, false, null);
            var temp = path + ".hostcontrol-new";
            File.Delete(temp);
            try
            {
                // .NET cannot set the owner of a file.
                var cp = await runner.RunAsync("cp", ["--attributes-only", "--preserve=mode,ownership", path, temp], TimeSpan.FromSeconds(10), ct: ct);
                if (!cp.Ok) return (false, false, $"{path}: {cp.Output.Trim()}");
                await using (var file = new FileStream(temp, FileMode.Open, FileAccess.Write))
                {
                    await file.WriteAsync(System.Text.Encoding.UTF8.GetBytes(updated), ct);
                    file.Flush(flushToDisk: true);
                }
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                File.Delete(temp);
            }
            return (true, true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, false, $"{path}: {ex.Message}");
        }
    }
}

/// <summary>
/// The host's own updater that HostControl replaces: docker-housekeeping (cron, nightly) runs dockerweb-update in
/// its "dockerweb" phase, older hosts use dockerweb-update.timer. Switching off sets DOCKERWEB_ENABLED="false" in
/// the housekeeping config (see <see cref="HousekeepingSwitch"/>) and disables the timer; switching on undoes
/// exactly that. The rest of docker-housekeeping keeps running.
/// </summary>
public sealed class LegacyImageUpdater(IProcessRunner runner, ImageOptions options)
{
    private const string Variable = "DOCKERWEB_ENABLED";
    private const string Reason = "dockerweb image updates are done by HostControl";
    private string TimerMarker => Path.Combine(options.Dir, "legacy-image-timer-off");

    public async Task<LegacyImageUpdaterInfo?> ReadAsync(CancellationToken ct)
    {
        var conf = File.Exists(options.HousekeepingConfig) ? await File.ReadAllTextAsync(options.HousekeepingConfig, ct) : null;
        var timer = await runner.RunAsync("systemctl", ["is-enabled", ImageOptions.Timer], TimeSpan.FromSeconds(10), ct: ct);
        var timerEnabled = timer.Output.Trim() == "enabled";
        var updater = File.Exists(options.UpdaterScript);
        // Without the script and its timer there is nothing left to run or to switch on again (removed from the host).
        if (!updater && !timerEnabled) return null;
        // Without a config docker-housekeeping runs with its defaults.
        var value = conf is not null || File.Exists(options.HousekeepingScript) ? Enabled(conf ?? "") : null;
        var active = value is "true" or "yes" or "1" or "on" || value is "auto" && updater;
        var ours = conf is not null && HousekeepingSwitch.IsOurs(conf, Variable) || File.Exists(TimerMarker);
        return new LegacyImageUpdaterInfo(active, timerEnabled, ours);
    }

    /// <summary>The effective DOCKERWEB_ENABLED of a housekeeping config, default auto.</summary>
    public static string Enabled(string conf) => HousekeepingSwitch.Value(conf, Variable);

    /// <summary>The config with the dockerweb phase switched off (or on again); null when nothing changes.</summary>
    public static string? Rewrite(string conf, bool enabled) => HousekeepingSwitch.Rewrite(conf, Variable, Reason, enabled);

    /// <summary>Switches the old updater off (or what HostControl switched off on again). Returns what happened.</summary>
    public async Task<(bool Ok, string Text)> SetAsync(bool enabled, CancellationToken ct)
    {
        var done = new List<string>();
        var (ok, changed, error) = await HousekeepingSwitch.SetAsync(options, runner, Variable, Reason, enabled, ct);
        if (!ok) return (false, error!);
        if (changed) done.Add(enabled ? "docker-housekeeping runs dockerweb-update again" : "dockerweb phase of docker-housekeeping switched off");

        var timer = await runner.RunAsync("systemctl", ["is-enabled", ImageOptions.Timer], TimeSpan.FromSeconds(10), ct: ct);
        if (!enabled && timer.Output.Trim() == "enabled")
        {
            var r = await runner.RunAsync("systemctl", ["disable", "--now", ImageOptions.Timer], TimeSpan.FromSeconds(30), ct: ct);
            if (!r.Ok) return (false, "systemctl disable failed: " + r.Output.Trim());
            AgentConfig.WriteOwnerOnly(TimerMarker, DateTimeOffset.UtcNow.ToString("O"));
            done.Add($"{ImageOptions.Timer} disabled");
        }
        else if (enabled && File.Exists(TimerMarker))
        {
            var r = await runner.RunAsync("systemctl", ["enable", "--now", ImageOptions.Timer], TimeSpan.FromSeconds(30), ct: ct);
            if (!r.Ok) return (false, "systemctl enable failed: " + r.Output.Trim());
            File.Delete(TimerMarker);
            done.Add($"{ImageOptions.Timer} enabled again");
        }
        return (true, done.Count == 0 ? "nothing to change" : string.Join("; ", done));
    }
}
