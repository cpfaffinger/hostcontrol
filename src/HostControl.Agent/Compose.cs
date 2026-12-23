using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using HostControl.Protocol;

namespace HostControl.Agent;

/// <summary>
/// Updates of the compose projects below the compose root: pull the images of the project, build the services that
/// have a build: section (with fresh base images), recreate the containers whose image changed, wait until they are
/// healthy and otherwise put the old images back. This replaces the compose phase of docker-housekeeping
/// (<see cref="LegacyComposeUpdater"/>), which restarted the whole project and never rolled back. The tags follow the
/// rules of <see cref="ImageOperations"/>: what is not applied does not stay under its tag.
/// </summary>
public sealed partial class ComposeOperations(HostInventory inventory, ImageOperations images, IProcessRunner runner, JobManager jobs, ImageOptions options)
{
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan UpTimeout = TimeSpan.FromMinutes(15);

    /// <summary>
    /// One small JSON object per container and line (see <see cref="HostInventory.InspectFormat"/> for why). Without the
    /// container's id: its name in docker's typed answer is .ID, and .Id makes docker read the raw JSON instead, where a
    /// container without a health check has no key "Health" (an error). The creation time tells a recreated one as well.
    /// </summary>
    internal const string ContainerFormat =
        "{\"Name\":{{json .Name}},\"Service\":{{json (index .Config.Labels \"com.docker.compose.service\")}}," +
        "\"OneOff\":{{json (index .Config.Labels \"com.docker.compose.oneoff\")}}," +
        "\"WorkingDir\":{{json (index .Config.Labels \"com.docker.compose.project.working_dir\")}}," +
        "\"State\":{{json .State.Status}},\"Health\":{{if .State.Health}}{{json .State.Health.Status}}{{else}}null{{end}}," +
        "\"ExitCode\":{{json .State.ExitCode}},\"Restart\":{{json .HostConfig.RestartPolicy.Name}}," +
        "\"Created\":{{json .Created}},\"StartedAt\":{{json .State.StartedAt}},\"RestartCount\":{{json .RestartCount}}," +
        "\"Image\":{{json .Config.Image}},\"ImageId\":{{json .Image}}," +
        "\"Version\":{{json (index .Config.Labels \"org.opencontainers.image.version\")}}}";

    /// <summary>A container of a compose project (not one of "docker compose run").</summary>
    public sealed record ProjectContainer(string Name, string Service, string? WorkingDir, string State, string? Health, int? ExitCode, string? Restart,
        string Image, string ImageId, string? Version, string? Created = null, string? StartedAt = null, int RestartCount = 0)
    {
        /// <summary>A one-shot container that did its job (see <see cref="HostInventory.DockerContainer.Completed"/>).</summary>
        public bool Completed => State == "exited" && ExitCode == 0 && Restart is null or "" or "no" or "on-failure";

        /// <summary>Started, or being started again and again by docker: that is not stopped, a new image may be what repairs it.</summary>
        public bool Up => State is "running" or "restarting";

        /// <summary>As far as one look can tell: nothing says that something is wrong with it.</summary>
        public bool Fine => Completed || State == "running" && Health != "unhealthy";
    }

    public static bool AutoUpdate(UnitDef project) =>
        project.Env.GetValueOrDefault("HOSTCONTROL_AUTOUPDATE")?.Trim().ToLowerInvariant() is not ("0" or "off" or "no" or "false");

    public static List<ProjectContainer> ParseContainers(string output)
    {
        var list = new List<ProjectContainer>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line[0] != '{') continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var c = doc.RootElement;
                var name = Text(c, "Name")?.TrimStart('/');
                if (string.IsNullOrEmpty(name) || string.Equals(Text(c, "OneOff"), "true", StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(new ProjectContainer(name, Text(c, "Service") is { Length: > 0 } svc ? svc : name, Text(c, "WorkingDir"), Text(c, "State") ?? "unknown",
                    Text(c, "Health"), Number(c, "ExitCode"), Text(c, "Restart"), Text(c, "Image") ?? "", Text(c, "ImageId") ?? "",
                    Text(c, "Version") is { Length: > 0 } v ? v : null, Text(c, "Created"), Text(c, "StartedAt"), Number(c, "RestartCount") ?? 0));
            }
            catch (JsonException)
            {
                // not one of our lines (stderr)
            }
        }
        return list;

        static string? Text(JsonElement e, string property) =>
            e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        static int? Number(JsonElement e, string property) =>
            e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
    }

    /// <summary>All containers of compose projects on this host; throws when docker does not (completely) answer.</summary>
    private async Task<List<ProjectContainer>> AllContainersAsync(CancellationToken ct)
    {
        var ids = await runner.RunAsync("docker", ["ps", "-aq", "--no-trunc", "--filter", "label=com.docker.compose.project"], QueryTimeout, ct: ct);
        if (ids.ExitCode == ProcessRunner.CannotStart) return [];
        if (!ids.Ok) throw new InvalidOperationException("docker ps failed: " + ids.Output.Trim());
        var idList = ids.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(id => id.Length is >= 12 and <= 64 && id.All(char.IsAsciiHexDigitLower)).ToArray();
        if (idList.Length == 0) return [];
        var inspect = await runner.RunAsync("docker", ["inspect", "--format", ContainerFormat, .. idList], QueryTimeout, ct: ct);
        // A container removed since "docker ps" is named as unknown, and the others are still printed. After any other error
        // some may be missing that do exist: an update would be judged without them.
        var answered = inspect.Output.Split('\n').Count(l => l.StartsWith('{') || l.Contains("no such object", StringComparison.OrdinalIgnoreCase)
            || l.Contains("no such container", StringComparison.OrdinalIgnoreCase));
        if (!inspect.Ok && answered < idList.Length)
            throw new InvalidOperationException("docker inspect failed: " + (inspect.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault(l => l[0] != '{') ?? $"exit {inspect.ExitCode}"));
        return ParseContainers(inspect.Output);
    }

    private async Task<List<ProjectContainer>> ContainersOfAsync(UnitDef project, CancellationToken ct) =>
        (await AllContainersAsync(ct)).Where(c => SamePath(c.WorkingDir, project.Path)).OrderBy(c => c.Service, StringComparer.Ordinal).ToList();

    internal static bool SamePath(string? a, string b) => a is not null && string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.Ordinal);

    /// <summary>The state of all compose projects: what each container runs and whether its reference points at a newer image.</summary>
    public async Task<IReadOnlyList<ComposeProjectImages>> ProjectsAsync(CancellationToken ct)
    {
        var projects = inventory.Discover().Where(d => d.Kind == UnitKinds.Compose).ToList();
        if (projects.Count == 0) return [];
        var all = await AllContainersAsync(ct);
        // What the references point at on this host now; pinned ones (@sha256) cannot move.
        var tags = new Dictionary<string, ImageOperations.ImageInfo>(StringComparer.Ordinal);
        foreach (var r in all.Select(c => c.Image).Where(r => r.Length > 0 && !ImageRef.IsPinned(r)).Distinct(StringComparer.Ordinal))
            if ((await images.InspectAsync(r, ct)).Image is { } image) tags[r] = image;
        var result = new List<ComposeProjectImages>();
        foreach (var p in projects)
        {
            var mine = all.Where(c => SamePath(c.WorkingDir, p.Path)).OrderBy(c => c.Service, StringComparer.Ordinal).ToList();
            var services = new List<ComposeServiceImage>();
            foreach (var c in mine)
            {
                var tag = tags.GetValueOrDefault(c.Image);
                var outdated = tag is not null && tag.Id != c.ImageId && await images.DiffersAsync(c.Name, c.ImageId, c.Image, tag.Id, ct);
                services.Add(new ComposeServiceImage(c.Service, c.Name, c.Completed ? "completed" : c.State, c.Image.Length > 0 ? c.Image : null,
                    c.ImageId, tag?.Id, outdated, tag is not null && tag.RepoDigests.Count == 0, c.Version ?? tag?.Version));
            }
            result.Add(new ComposeProjectImages(p.Name, StateOf(mine), AutoUpdate(p), services));
        }
        return result;
    }

    /// <summary>running, partial, stopped or missing. A project in a restart loop is partial: it is not running, but not stopped either.</summary>
    public static string StateOf(IReadOnlyList<ProjectContainer> containers)
    {
        if (containers.Count == 0) return "missing";
        var services = containers.Where(c => !c.Completed).ToList();
        return services.Count == 0 || !services.Any(c => c.Up) ? "stopped" : services.All(c => c.State == "running") ? "running" : "partial";
    }

    // ---- the update ----

    /// <summary>Starts the update of a project as a job; null when a job of the project is running.</summary>
    public JobInfo? Update(UnitDef project, bool apply, IReadOnlyCollection<string>? hold, IReadOnlyCollection<string>? holdReferences = null) =>
        jobs.Start(project, apply ? "compose-update" : "compose-check", async (append, ct) =>
        {
            ComposeUpdateOutcome outcome;
            try
            {
                outcome = await RunAsync(project, apply, hold ?? [], (holdReferences ?? []).Select(ImageRef.Normalize).ToHashSet(StringComparer.Ordinal), append, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                outcome = new ComposeUpdateOutcome("failed", [], [], ex.Message);
            }
            append(ComposeUpdateOutcome.Marker + JsonSerializer.Serialize(outcome, ProtocolJson.Default.ComposeUpdateOutcome));
            return outcome.Result is "updated" or "current" or "pending" or "held" ? 0 : 1;
        });

    /// <summary>A container whose service has another image under the reference it asks for now (<paramref name="Asks"/> as the compose file writes it).</summary>
    private sealed record Change(ProjectContainer Container, string Reference, string Asks, ImageOperations.ImageInfo Image)
    {
        public string Service => Container.Service;
    }

    private static List<ComposeImageChange> Report(IEnumerable<Change> changes) =>
        // Once per service, not per container of a scaled one.
        changes.Select(x => new ComposeImageChange(x.Service, x.Asks, x.Container.ImageId, x.Image.Id, x.Container.Version, x.Image.Version)).Distinct().ToList();

    private static string Names(IEnumerable<Change> changes) => string.Join(", ", changes.Select(x => x.Service).Distinct());

    private async Task<ComposeUpdateOutcome> RunAsync(UnitDef project, bool apply, IReadOnlyCollection<string> hold, IReadOnlySet<string> holdReferences,
        Action<string> append, CancellationToken ct)
    {
        var settling = new Settling(options.StablePeriod);
        var before = await ContainersOfAsync(project, ct);
        var lookedAt = DateTimeOffset.UtcNow;
        var state = StateOf(before);
        if (state is "missing" or "stopped")
            return new ComposeUpdateOutcome("skipped", [], [], $"{project.Name} is not running - start it first");
        foreach (var c in before) settling.Done(c.Name, c.StartedAt, c.RestartCount);

        var config = await runner.RunAsync("docker", ["compose", "config", "--format", "json"], QueryTimeout, workDir: project.Path, ct: ct);
        if (!config.Ok) return new ComposeUpdateOutcome("failed", [], [], "docker compose config failed: " + Tail(config.Output, 3));
        var services = Services(config.Output, project.Path);
        if (services.Count == 0) return new ComposeUpdateOutcome("failed", [], [], "docker compose config names no services: " + Tail(config.Output, 3));

        // By the reference each service asks for now: the compose file or .env may have changed since the container was
        // created. Containers of services that are not in the config (profile, orphan) are left alone.
        var asks = services.ToDictionary(s => s.Name, s => ImageRef.Normalize(s.Reference), StringComparer.Ordinal);
        var mine = before.Where(c => asks.ContainsKey(c.Service)).ToList();
        var references = asks.Values.Where(r => !ImageRef.IsPinned(r)).Distinct(StringComparer.Ordinal).ToList();

        using var exclusive = await images.LockAsync(references, append, ct);
        var kept = new List<string>();
        try
        {
            var run = new Run(project, state, before, mine, services, asks, references, settling, append, kept) { LookedAt = lookedAt };
            await run.RememberAsync(images, ct);
            return await UpdateAsync(run, apply, hold, holdReferences, ct);
        }
        finally
        {
            await images.ForgetAsync(kept, ct);
        }
    }

    /// <summary>What an update of a project knows about it, as it was before the pull.</summary>
    private sealed record Run(UnitDef Project, string State, List<ProjectContainer> Before, List<ProjectContainer> Mine, IReadOnlyList<ServiceDef> Services,
        Dictionary<string, string> Asks, List<string> References, Settling Settling, Action<string> Append, List<string> Kept)
    {
        /// <summary>What each reference named before the pull.</summary>
        private readonly Dictionary<string, string> _named = new(StringComparer.Ordinal);

        /// <summary>The image each container can go back to; null when docker does not have it any more.</summary>
        private readonly Dictionary<string, string?> _rollback = new(StringComparer.Ordinal);

        public string? Rollback(ProjectContainer c) => _rollback.GetValueOrDefault(c.ImageId);

        public string? Named(string reference) => _named.GetValueOrDefault(reference);

        /// <summary>When <see cref="Before"/> was read.</summary>
        public DateTimeOffset LookedAt { get; init; }

        /// <summary>Containers that were in trouble at the second look, before anything was changed, and whether they had stopped.</summary>
        public Dictionary<string, bool> InTrouble { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Containers docker restarted again and again before anything was changed, although they ran at every look: they
        /// need not settle, but a stop or a failing health check still counts.
        /// </summary>
        public HashSet<string> Looping { get; } = new(StringComparer.Ordinal);

        /// <summary>Whether nothing was wrong with the container (as it was at the first look) before anything was changed.</summary>
        public bool Fine(ProjectContainer c) => c.Fine && !InTrouble.ContainsKey(c.Name);

        /// <summary>
        /// Whether the state of a container without a new image says something about the update. One that was in trouble
        /// only at the second look (a health check that timed out while the host was busy building) may still be, but if it
        /// has stopped since, that counts.
        /// </summary>
        public bool Counts(ProjectContainer was, ProjectContainer now) =>
            Fine(was) || was.Fine && Stopped(now) && !InTrouble[now.Name];

        public static bool Stopped(ProjectContainer c) => c.State is "exited" or "dead" && !c.Completed;

        public async Task RememberAsync(ImageOperations images, CancellationToken ct)
        {
            // Not for stopped services of a partly stopped project: they are not replaced.
            foreach (var c in Mine.Where(c => c.Up || State == "running"))
            {
                if (_rollback.ContainsKey(c.ImageId)) continue;
                var keep = ImageOperations.KeepName(Project, c.Service) + ":latest";
                // A second image of the same service (containers of a scaled one differ): the first is the one kept.
                if (Kept.Contains(keep)) keep = ImageOperations.KeepName(Project, c.Name) + ":latest";
                _rollback[c.ImageId] = await images.RollbackImageAsync(c.Name, c.ImageId, c.Image, keep, ct);
                if (_rollback[c.ImageId] is not null) Kept.Add(keep);
            }
            foreach (var r in References)
            {
                if ((await images.InspectAsync(r, ct)).Image is not { } image) continue;
                _named[r] = image.Id;
                if (_rollback.ContainsValue(image.Id)) continue;
                var keep = ImageOperations.KeepName(Project, Asks.First(a => a.Value == r).Key) + ":before";
                if (await images.TagAsync(image.Id, keep, null, ct) is null) Kept.Add(keep);
            }
        }

        /// <summary>Puts the tag of an image that is not applied back (see <see cref="ImageOperations.PutBackAsync"/>); null when that worked.</summary>
        public Task<string?> PutBackAsync(string reference, ImageOperations images, CancellationToken ct) =>
            images.PutBackAsync(reference, Named(reference),
                Mine.Where(c => Asks[c.Service] == reference).Select(c => new ImageOperations.UnitImage(c.Name, c.Image, Rollback(c) ?? c.ImageId)).ToList(), Append, ct);
    }

    private async Task<ComposeUpdateOutcome> UpdateAsync(Run run, bool apply, IReadOnlyCollection<string> hold, IReadOnlySet<string> holdReferences, CancellationToken ct)
    {
        var (project, append) = (run.Project, run.Append);
        var errors = new List<string>();
        var now = new Dictionary<string, ImageOperations.ImageInfo>(StringComparer.Ordinal);
        var changes = new List<Change>();
        var same = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var notes = new List<string>();

        void Failed(string error)
        {
            append("[hostcontrol] " + error);
            errors.Add(error);
        }

        // The hub knows the references of the containers, not what the compose file asks for by now: "postgres:18" on its
        // list has to hold back the postgres:19 somebody has written there as well.
        bool HeldReference(string r) =>
            holdReferences.Contains(r) || run.Mine.Any(c => run.Asks[c.Service] == r && holdReferences.Contains(ImageRef.Normalize(c.Image)));

        // What the containers would get from these references now.
        async Task CompareAsync(IEnumerable<string> references)
        {
            foreach (var r in references)
            {
                var (image, error) = await images.InspectAsync(r, ct);
                if (error is not null) Failed($"image {r} cannot be read, its services are not updated: {error}");
                if (image is null) continue;
                now[r] = image;
                foreach (var c in run.Mine.Where(c => run.Asks[c.Service] == r && c.ImageId != image.Id))
                {
                    if (await images.DiffersAsync(c.Name, c.ImageId, r, image.Id, ct)) changes.Add(new Change(c, r, run.Services.First(s => s.Name == c.Service).Reference, image));
                    else same.TryAdd(r, [run.Rollback(c) ?? c.ImageId, image.Id]);
                }
            }
        }

        async Task SettleTagsAsync(IEnumerable<string> references)
        {
            foreach (var r in references)
            {
                // The same content under another id: the tag belongs to the id in use. Otherwise cleanup removes the image
                // nobody uses together with the tag, and the next "compose up" recreates the container for nothing.
                if (!changes.Any(x => x.Reference == r) && same.TryGetValue(r, out var ids) && await images.PointAsync(r, ids, append, ct) is null) continue;
                var moved = now.GetValueOrDefault(r)?.Id != run.Named(r);
                if (!moved && now.ContainsKey(r) && run.Mine.All(c => run.Asks[c.Service] != r || c.ImageId == now[r].Id)) continue;
                if (await run.PutBackAsync(r, images, ct) is { } error) Failed(error);
                // Another project has the new image already, so the tag stays where it was: pointed back, it would start that
                // project's data with an older database. Whoever restarts this one has to know.
                else if (changes.Any(x => x.Reference == r) && (await images.InspectAsync(r, ct)).Image?.Id == now[r].Id)
                {
                    var note = $"{r} still names the new image, as before (the units of this host run different ones): a restart of {project.Name} starts it, too";
                    if (notes.Contains(note)) continue;
                    notes.Add(note);
                    append("[hostcontrol] " + note);
                }
            }
        }

        // A changed reference that is not applied can have become a name of the old image (see ImageOperations.PutBackAsync).
        // Whoever restarts the project to change over has to know that this does not work then.
        async Task NoteOldImagesAsync(IEnumerable<Change> left)
        {
            foreach (var x in left.Where(x => !ImageRef.IsPinned(x.Reference) && !ImageRef.Same(x.Container.Image, x.Reference)).DistinctBy(x => x.Service))
            {
                if ((await images.InspectAsync(x.Reference, ct)).Image?.Id != (run.Rollback(x.Container) ?? x.Container.ImageId)) continue;
                notes.Add($"{x.Asks} names the image {x.Service} runs now until the update is applied, a restart does not change over");
                append("[hostcontrol] " + notes[^1]);
            }
        }

        await PullAsync(run, Failed, ct);
        // The build can take long, and a restart meanwhile must not start what is held back: those tags first.
        // (One that is built here gets its new image only now, so it is looked at afterwards like the others.)
        var built = run.Services.Where(s => s.Build).Select(s => run.Asks[s.Name]).ToHashSet(StringComparer.Ordinal);
        var heldBack = run.References.Where(r => HeldReference(r) && !built.Contains(r)).ToList();
        await CompareAsync(heldBack);
        await SettleTagsAsync(heldBack);
        await BuildAsync(run, Failed, ct);
        await CompareAsync(run.Asks.Values.Distinct(StringComparer.Ordinal).Except(heldBack)
            // A pinned reference is something new only when the compose file has changed.
            .Where(r => !ImageRef.IsPinned(r) || !run.Mine.Any(c => run.Asks[c.Service] == r) || run.Mine.Any(c => run.Asks[c.Service] == r && !ImageRef.Same(c.Image, r))).ToList());

        if (changes.Count > 0)
            append($"[hostcontrol] new images: {string.Join(", ", changes.Select(x => $"{x.Service} ({x.Asks})").Distinct())}");
        if (changes.Count == 0 || !apply)
        {
            await SettleTagsAsync(run.References.Except(heldBack));
            await NoteOldImagesAsync(changes);
            if (changes.Count > 0) return new ComposeUpdateOutcome("pending", Report(changes), errors, string.Join("; ", ["not applied (check only)", .. notes]));
            if (errors.Count > 0) return new ComposeUpdateOutcome("failed", [], errors, string.Join("; ", errors));
            append($"[hostcontrol] {project.Name}: all containers run the newest images");
            return new ComposeUpdateOutcome("current", [], [], null);
        }

        // Pull and build take a while. What somebody has stopped meanwhile stays stopped, and a container that docker keeps
        // restarting looks fine most of the time: only a second look shows it.
        if (await LookAgainAsync(run, ct) is "missing" or "stopped")
        {
            await SettleTagsAsync(run.References.Except(heldBack));
            return new ComposeUpdateOutcome("skipped", [], errors, $"{project.Name} was stopped meanwhile");
        }

        // All containers with the same reference get the same image, so a reference is applied or left out as a whole.
        var held = changes.Where(x => HeldReference(x.Reference) || hold.Contains(x.Image.Id)).ToList();
        if (held.Count > 0) append($"[hostcontrol] held back: {Names(held)}");
        var rest = changes.Except(held).ToList();
        // Without a way back a service that runs is not risked; one that does not run properly anyway has nothing to lose.
        foreach (var g in rest.GroupBy(x => x.Reference).ToList())
        {
            if (NoWayBack(g.Key, g.Where(x => x.Container.Up && x.Container.Fine).ToList()) is not { } why) continue;
            Failed($"no rollback image for {Names(g)} ({g.Key}), not updated: {why} - restart the project to get the image the compose file asks for");
            rest = rest.Except(g).ToList();
        }

        string? NoWayBack(string reference, List<Change> atRisk) =>
            atRisk.Count == 0 ? null
            : ImageRef.IsPinned(reference) ? "a pinned reference cannot be pointed back"
            : atRisk.Any(x => run.Rollback(x.Container) is null) ? "docker does not have the image it runs any more"
            // The same repository in two versions is the usual case of a scaled service; there one of them does.
            : atRisk.DistinctBy(x => run.Rollback(x.Container)).Count() > 1 && atRisk.DistinctBy(x => ImageRef.Repository(ImageRef.Normalize(x.Container.Image))).Count() > 1
                ? "these services run different images, and one reference cannot name both again"
            : null;

        // Of a partly stopped project only what runs is recreated, so nothing stopped gets started.
        var idle = run.State == "running" ? [] : rest.Where(x => !x.Container.Up).ToList();
        rest = rest.Except(idle).ToList();
        if (idle.Where(x => rest.All(r => r.Service != x.Service)).ToList() is { Count: > 0 } off)
        {
            notes.Add($"not running and therefore not updated: {Names(off)}");
            append("[hostcontrol] " + notes[^1]);
        }

        var named = rest.Select(x => x.Service).ToHashSet(StringComparer.Ordinal);
        var leftOut = changes.Select(x => x.Service).Except(named).ToHashSet(StringComparer.Ordinal);
        // A project that runs completely is brought up as its systemd service would (only changed containers are
        // recreated). The changed services are named instead
        // - when something is left out: compose also recreates a container when only its reference has changed,
        // - when the image of any service is not here or cannot be read: compose would fail altogether,
        // - when another container is in trouble already: compose would wait for it to get healthy if a changed service
        //   depends on it, give up, and leave the changed one created but not started - after a rollback as well.
        var whole = run.State == "running" && leftOut.Count == 0 && run.Mine.All(c => run.Fine(c) || named.Contains(c.Service))
            && run.Asks.All(a => now.ContainsKey(a.Value) || ImageRef.IsPinned(a.Value) && run.Mine.Any(c => c.Service == a.Key && ImageRef.Same(c.Image, a.Value)));
        // Compose lets other services follow a recreated one only when they are named as well, and those can have followers, too.
        while (!whole && run.Services.Where(s => s.Follows.Any(named.Contains) && !named.Contains(s.Name) && !leftOut.Contains(s.Name)
            && run.Mine.Any(c => c.Service == s.Name && c.Up)).Select(s => s.Name).ToList() is { Count: > 0 } followers)
            named.UnionWith(followers);
        string[] Up(IEnumerable<string> services) => whole ? ["compose", "up", "-d", "--remove-orphans"] : ["compose", "up", "-d", "--no-deps", .. services.Order(StringComparer.Ordinal)];

        var applied = rest.Select(x => x.Reference).ToHashSet(StringComparer.Ordinal);
        // "up" also creates the containers of services that are new in the compose file.
        if (whole) applied.UnionWith(run.References.Where(r => run.Mine.All(c => run.Asks[c.Service] != r)));
        // The next night finds nothing new and does not create them either, so somebody has to know.
        else if (run.State == "running" && rest.Count > 0
            && run.Mine.Where(c => run.InTrouble.ContainsKey(c.Name)).Select(c => c.Name).Order(StringComparer.Ordinal).ToList() is { Count: > 0 } troubled
            && run.Asks.Keys.Where(s => run.Mine.All(c => c.Service != s)).Order(StringComparer.Ordinal).ToList() is { Count: > 0 } created)
        {
            notes.Add($"new in the compose file, but not created: {string.Join(", ", created)} ({string.Join(", ", troubled)} in trouble): start {project.Name} once");
            append("[hostcontrol] " + notes[^1]);
        }
        await SettleTagsAsync(run.References.Except(heldBack).Where(r => !applied.Contains(r)));
        await NoteOldImagesAsync(changes.Where(x => leftOut.Contains(x.Service)));
        if (rest.Count == 0)
        {
            if (errors.Count > 0) return new ComposeUpdateOutcome("failed", [], errors, string.Join("; ", errors), Report(held));
            if (held.Count > 0) return new ComposeUpdateOutcome("held", Report(held), [], string.Join("; ", ["failed before, or left to a person - not applied automatically", .. notes]), Report(held));
            return new ComposeUpdateOutcome("pending", Report(idle), [], "only stopped services changed - not started");
        }

        var trouble = await UpAndWaitAsync(run, Up(named), rest, ct);
        if (trouble is null)
        {
            append($"[hostcontrol] {project.Name} is up with the new images");
            return new ComposeUpdateOutcome(errors.Count > 0 ? "partial" : "updated", Report(rest), errors,
                notes.Count > 0 ? string.Join("; ", notes) : errors.Count > 0 ? string.Join("; ", errors) : null, held.Count > 0 ? Report(held) : null);
        }

        append($"[hostcontrol] {trouble.Text} - rolling back");
        // The old image has to be under the reference the service asks for now, which may be another one than before.
        string? lost = null;
        foreach (var g in rest.GroupBy(x => x.Reference))
        {
            var old = g.OrderByDescending(x => x.Container.Fine).Select(x => run.Rollback(x.Container)).FirstOrDefault(id => id is not null);
            var error = old is null ? "docker does not have the old image any more" : ImageRef.IsPinned(g.Key) ? "a pinned reference cannot be pointed back"
                : await images.TagAsync(old, g.Key, append, ct);
            if (error is not null) lost = (lost is null ? "" : lost + "; ") + $"{Names(g)}: {error}";
        }
        // Services without a new image that went down with the update have to come back as well (compose knows only those of the config).
        var after = await UpAndWaitAsync(run, Up(named.Union(trouble.Services ?? named).Where(run.Asks.ContainsKey).Except(leftOut)), rest, ct);
        var wrong = lost ?? after?.Text;
        append(wrong is null ? $"[hostcontrol] {project.Name} runs the old images again" : $"[hostcontrol] after the rollback: {wrong}");
        await SettleTagsAsync(applied.Where(r => rest.Any(x => x.Reference == r)));
        foreach (var x in rest.Where(x => !ImageRef.Same(x.Container.Image, x.Reference)).DistinctBy(x => x.Service))
        {
            notes.Add($"the compose file still asks for {x.Asks} for {x.Service}, which ran {x.Container.Image} before");
            append("[hostcontrol] " + notes[^1]);
        }
        // Whose image it was: null when only containers without a new image got into trouble.
        var failed = rest.Where(x => trouble.Services is null || trouble.Services.Contains(x.Service)).Select(x => x.Image.Id).Distinct().ToList();
        return new ComposeUpdateOutcome(wrong is null ? "rolled-back" : "rollback-failed", Report(rest), errors,
            string.Join("; ", [trouble.Text, .. wrong is null ? [] : new[] { $"after the rollback: {wrong}" }, .. notes]),
            held.Count > 0 ? Report(held) : null, failed.Count > 0 ? failed : null);
    }

    /// <summary>The state of the project now; notes which containers have a problem of their own (<see cref="Run.InTrouble"/>, <see cref="Run.Looping"/>). Null when docker does not tell.</summary>
    private async Task<string?> LookAgainAsync(Run run, CancellationToken ct)
    {
        List<ProjectContainer> now;
        try
        {
            now = await ContainersOfAsync(run.Project, ct);
        }
        catch (InvalidOperationException ex)
        {
            run.Append("[hostcontrol] " + ex.Message);
            return null;
        }
        var lookedAt = DateTimeOffset.UtcNow;
        var old = run.Before.ToDictionary(c => c.Name, StringComparer.Ordinal);
        foreach (var c in now)
        {
            if (!c.Fine) run.InTrouble[c.Name] = Run.Stopped(c);
            // One restart alone is no loop, and docker counts those of weeks: only when it had just been restarted at both looks.
            if (old.TryGetValue(c.Name, out var was) && was.Created == c.Created && was.RestartCount > 0
                && JustStarted(was, run.LookedAt) && JustStarted(c, lookedAt)) run.Looping.Add(c.Name);
        }
        return StateOf(now);

        bool JustStarted(ProjectContainer c, DateTimeOffset at) =>
            DateTimeOffset.TryParse(c.StartedAt, CultureInfo.InvariantCulture, out var started) && at - started < options.StablePeriod;
    }

    private async Task PullAsync(Run run, Action<string> failed, CancellationToken ct)
    {
        var append = run.Append;
        append($"$ docker compose pull --quiet --ignore-buildable  (in {run.Project.Path})");
        var pull = await runner.RunAsync("docker", ["compose", "pull", "--quiet", "--ignore-buildable"], options.PullTimeout, workDir: run.Project.Path, onLine: append, ct: ct);
        if (!pull.Ok && pull.Output.Contains("unknown flag", StringComparison.OrdinalIgnoreCase))
        {
            append("$ docker compose pull --quiet  (this compose has no --ignore-buildable)");
            pull = await runner.RunAsync("docker", ["compose", "pull", "--quiet"], options.PullTimeout, workDir: run.Project.Path, onLine: append, ct: ct);
        }
        if (!pull.Ok) failed("pull: " + (pull.TimedOut ? "timed out" : Tail(pull.Output, 3)));

        // A published image whose compose file still has the build: section of the repository, without the sources here.
        var published = run.Services.Where(s => s.MissingDockerfile is not null).ToList();
        if (published.Count == 0) return;
        foreach (var s in published) append($"[hostcontrol] {s.Name}: no {s.MissingDockerfile} on this host - pulling {s.Reference} instead of building it");
        append($"$ docker compose pull --quiet {string.Join(' ', published.Select(s => s.Name))}");
        pull = await runner.RunAsync("docker", ["compose", "pull", "--quiet", .. published.Select(s => s.Name)], options.PullTimeout, workDir: run.Project.Path, onLine: append, ct: ct);
        if (!pull.Ok) failed("pull: " + (pull.TimedOut ? "timed out" : Tail(pull.Output, 3)));
    }

    private async Task BuildAsync(Run run, Action<string> failed, CancellationToken ct)
    {
        var names = run.Services.Where(s => s.Build).Select(s => s.Name).ToList();
        if (names.Count == 0) return;
        // BuildKit's default attestations change the image id of every build even when nothing changed
        // (containerd image store), which would look like a new image every night.
        // Not --quiet: compose then says only that a step failed, not why. The job output gets the steps, a failure its end.
        run.Append($"$ docker compose build --pull {string.Join(' ', names)}");
        var build = await runner.RunAsync("env", ["BUILDX_NO_DEFAULT_ATTESTATIONS=1", "docker", "compose", "build", "--pull", .. names], options.BuildTimeout,
            workDir: run.Project.Path, onLine: l => { if (BuildStep().IsMatch(l)) run.Append(l); }, ct: ct);
        if (build.Ok) return;
        foreach (var l in build.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(BuildTailLines)) run.Append(l);
        failed("build: " + (build.TimedOut ? "timed out" : BuildError(build.Output)));
    }

    private const int BuildTailLines = 60;

    /// <summary>"#17 [build 5/9] RUN ...": a step of the build (not one of BuildKit's own).</summary>
    [GeneratedRegex(@"^#\d+ \[(?!internal\])")]
    private static partial Regex BuildStep();

    /// <summary>"#17 34.88 " (plain progress) or "34.88 " (the log of the failed step repeated at the end) before a line of a build's output.</summary>
    [GeneratedRegex(@"^(?:#\d+ )?(?:\d+\.\d+ )?")]
    private static partial Regex BuildPrefix();

    /// <summary>"error NU1903: ...", "ERROR: ...", "fatal: ...", "npm ERR! ...", "E: ..." and the like. The group is the message without the file it is about.</summary>
    [GeneratedRegex(@"(?:^|[\s:(])(?<m>(?:error|fatal(?: error)?)(?: [A-Z]+\d+|\[[A-Z]+\d+\])?\s?:.*)|^(?<m>npm (?:ERR!|error) .*|E: .*)", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorLine();

    [GeneratedRegex(@"\s*\[[^\]]*\]$")]
    private static partial Regex ProjectSuffix();

    [GeneratedRegex(@"failed to solve|did not complete successfully", RegexOptions.IgnoreCase)]
    private static partial Regex BuildEnd();

    /// <summary>
    /// Why a build failed, from its output: the first distinct error lines (the same message for another project of the
    /// solution counts once) and docker's own last word. The end of the output alone shows only which step it was.
    /// </summary>
    internal static string BuildError(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var causes = new List<string>();
        foreach (var raw in lines)
        {
            if (BuildStep().IsMatch(raw) || BuildEnd().IsMatch(raw)) continue;
            var line = BuildPrefix().Replace(raw, "").Trim();
            // MSBuild adds the project it was building in brackets.
            if (ErrorLine().Match(line) is not { Success: true } m || !seen.Add(ProjectSuffix().Replace(m.Groups["m"].Value, ""))) continue;
            causes.Add(Short(line));
            if (causes.Count == 3) break;
        }
        if (causes.Count == 0) return Tail(output, 5);
        return string.Join(" | ", [.. causes, Short(BuildPrefix().Replace(lines.LastOrDefault(l => BuildEnd().IsMatch(l)) ?? lines[^1], ""))]);

        // Commands can be very long; what counts stands at the beginning and at the end.
        static string Short(string line) => line.Length <= 320 ? line : line[..220] + " … " + line[^90..];
    }

    /// <summary>What went wrong after "compose up"; <see cref="Services"/> are the ones in trouble, null when up itself failed.</summary>
    private sealed record Trouble(string Text, IReadOnlySet<string>? Services);

    /// <summary>
    /// Runs docker compose up and waits until the containers are fine; null when they are. Judged are the containers of
    /// the changed services, new ones, and those that were fine before: one that was in trouble already and got no new
    /// image says nothing about the update.
    /// </summary>
    private async Task<Trouble?> UpAndWaitAsync(Run run, string[] up, IReadOnlyList<Change> changes, CancellationToken ct)
    {
        run.Append($"$ docker {string.Join(' ', up)}  (in {run.Project.Path})");
        var r = await runner.RunAsync("docker", up, UpTimeout, workDir: run.Project.Path, onLine: run.Append, ct: ct);
        if (!r.Ok) return new Trouble($"docker compose up failed (exit {r.ExitCode}): {Tail(r.Output, 2)}", null);
        var deadline = DateTimeOffset.UtcNow + options.ComposeHealthTimeout;
        var changed = changes.Select(x => x.Service).ToHashSet(StringComparer.Ordinal);
        var old = run.Before.ToDictionary(c => c.Name, StringComparer.Ordinal);
        while (true)
        {
            List<ProjectContainer> now = [];
            var none = "no containers are left";
            try
            {
                now = (await ContainersOfAsync(run.Project, ct)).Where(c => changed.Contains(c.Service) || !old.TryGetValue(c.Name, out var was) || run.Counts(was, c)).ToList();
            }
            catch (InvalidOperationException ex)
            {
                // docker is busy or restarts: the next look tells more, and until then the update is not done.
                none = ex.Message;
            }
            var bad = now.Where(c => !Settled(c)).ToList();
            if (bad.Count == 0 && now.Count > 0) return null;
            if (bad.Select(c => (Container: c, Text: Broken(c))).Where(x => x.Text is not null).ToList() is { Count: > 0 } broken)
                return new Trouble(string.Join(", ", broken.Select(x => $"container {x.Container.Name} {x.Text}")), broken.Select(x => x.Container.Service).ToHashSet());
            if (DateTimeOffset.UtcNow >= deadline)
            {
                if (now.Count == 0) return new Trouble($"not up after {options.ComposeHealthTimeout.TotalSeconds:0} s: {none}", null);
                // Everything runs, only health checks with a long interval have not reported yet.
                if (bad.All(c => c is { State: "running", Health: "starting" }))
                {
                    run.Append($"[hostcontrol] health check still starting after {options.ComposeHealthTimeout.TotalSeconds:0} s: {string.Join(", ", bad.Select(c => c.Name))}");
                    return null;
                }
                return new Trouble($"not healthy after {options.ComposeHealthTimeout.TotalSeconds:0} s: " +
                    string.Join(", ", bad.Select(c => $"{c.Name} {c.State}{(c.Health is null ? "" : "/" + c.Health)}")), bad.Select(c => c.Service).ToHashSet());
            }
            await Task.Delay(options.PollInterval, ct);
        }

        bool Settled(ProjectContainer c)
        {
            // Asked for every container at every look: the period counts from the first look that saw it running like this.
            var settled = run.Settling.Done(c.Name, c.StartedAt, c.RestartCount);
            return c.Completed || Broken(c) is null && c.State == "running" && (c.Health == "healthy" || c.Health is null && (settled || !changed.Contains(c.Service) && run.Looping.Contains(c.Name)));
        }

        // Nothing to wait for any more. A container without a new image may be restarted by docker while the others
        // change (lost connections); it only has to run again in the end.
        string? Broken(ProjectContainer c)
        {
            if (Run.Stopped(c)) return $"{c.State} (exit {c.ExitCode})";
            if (!changed.Contains(c.Service)) return null;
            var restarts = old.TryGetValue(c.Name, out var was) && was.Created == c.Created ? was.RestartCount : 0;
            return c.State == "restarting" || c.RestartCount > restarts ? $"crashed and was restarted by docker (exit {c.ExitCode})" : null;
        }
    }

    // ---- the compose config ----

    /// <summary>
    /// A service of the compose file: the image it asks for now, and whether it is built on this host. One with a build:
    /// section but without its Dockerfile here (<see cref="MissingDockerfile"/>) cannot be built, only pulled.
    /// When one of <see cref="Follows"/> is recreated, it has to be recreated or restarted, too: it uses the network, pid
    /// or ipc namespace of that container, or its depends_on says "restart: true".
    /// </summary>
    public sealed record ServiceDef(string Name, string Reference, bool Build, string? MissingDockerfile, IReadOnlyList<string> Follows);

    /// <summary>The services in the output of "docker compose config --format json", by name.</summary>
    public static IReadOnlyList<ServiceDef> Services(string configJson, string projectDir)
    {
        var (project, services) = ReadConfig(configJson);
        return services.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s =>
        {
            var missing = s.Value.TryGetProperty("build", out var build) ? MissingDockerfile(build, projectDir) : null;
            // Compose names the image of a service without "image" itself.
            var image = s.Value.TryGetProperty("image", out var i) && i.ValueKind == JsonValueKind.String && i.GetString() is { Length: > 0 } named
                ? named : $"{project ?? Path.GetFileName(projectDir)}-{s.Key}";
            var follows = new[] { "network_mode", "pid", "ipc" }
                .Select(p => s.Value.TryGetProperty(p, out var mode) && mode.ValueKind == JsonValueKind.String ? mode.GetString()! : "")
                .Where(mode => mode.StartsWith("service:", StringComparison.Ordinal)).Select(mode => mode["service:".Length..]).ToList();
            if (s.Value.TryGetProperty("depends_on", out var needs) && needs.ValueKind == JsonValueKind.Object)
                follows.AddRange(needs.EnumerateObject().Where(d => d.Value.ValueKind == JsonValueKind.Object && d.Value.TryGetProperty("restart", out var restart)
                    && restart.ValueKind == JsonValueKind.True).Select(d => d.Name));
            return new ServiceDef(s.Key, image, build.ValueKind != JsonValueKind.Undefined && missing is null, missing, follows);
        }).ToList();
    }

    /// <summary>The Dockerfile a build: section needs and the host does not have; null when it can be built.</summary>
    private static string? MissingDockerfile(JsonElement build, string projectDir)
    {
        var context = build.ValueKind == JsonValueKind.String ? build.GetString() : Text(build, "context");
        // A git repository or archive; Text of dockerfile_inline: the Dockerfile stands in the compose file.
        if (context is null || context.Contains("://", StringComparison.Ordinal) || context.StartsWith("git@", StringComparison.Ordinal)
            || context.StartsWith("github.com/", StringComparison.Ordinal) || Text(build, "dockerfile_inline") is not null) return null;
        var name = Text(build, "dockerfile") is { Length: > 0 } d ? d : "Dockerfile";
        var path = Path.Combine(projectDir, context, name);
        // BuildKit takes "dockerfile" for the default name as well.
        return File.Exists(path) || name == "Dockerfile" && File.Exists(Path.Combine(projectDir, context, "dockerfile")) ? null : path;

        static string? Text(JsonElement e, string property) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>The image of one service in the output of "docker compose config --format json"; null when it names none.</summary>
    public static string? ServiceImage(string configJson, string service) =>
        ReadConfig(configJson).Services.GetValueOrDefault(service) is { ValueKind: JsonValueKind.Object } s
        && s.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.String ? image.GetString() : null;

    /// <summary>
    /// The project name and the services of the document. docker's warnings (stderr, merged into the output) are left
    /// out: they can stand before, behind or between the lines of the document.
    /// </summary>
    private static (string? Project, Dictionary<string, JsonElement> Services) ReadConfig(string configJson)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        string? project = null;
        var json = string.Join('\n', configJson.Split('\n').Where(l => !l.StartsWith("time=", StringComparison.Ordinal) && !l.StartsWith("WARN", StringComparison.Ordinal)));
        json = json[Math.Max(0, json.IndexOf('{'))..];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("services", out var services)
                || services.ValueKind != JsonValueKind.Object) return (null, result);
            if (doc.RootElement.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String) project = name.GetString();
            foreach (var s in services.EnumerateObject())
                if (s.Value.ValueKind == JsonValueKind.Object) result[s.Name] = s.Value.Clone();
        }
        catch (JsonException)
        {
            // not the document we asked for
        }
        return (project, result);
    }

    private static string Tail(string output, int lines) =>
        string.Join(" | ", output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.Contains("obsolete", StringComparison.Ordinal)).TakeLast(lines));
}

/// <summary>
/// The compose phase of docker-housekeeping that HostControl replaces: it pulled and built every project in
/// /etc/docker/compose at night and restarted it on a new image. Switching off sets COMPOSE_ENABLED="false" (see
/// <see cref="HousekeepingSwitch"/>); switching on undoes exactly that. The other phases keep running.
/// </summary>
public sealed class LegacyComposeUpdater(AgentState state, IProcessRunner runner, ImageOptions options)
{
    private const string Variable = "COMPOSE_ENABLED";
    private const string Reason = "compose updates are done by HostControl";

    public async Task<LegacyComposeUpdaterInfo?> ReadAsync(CancellationToken ct)
    {
        if (!File.Exists(options.HousekeepingScript)) return null;
        // Without a config docker-housekeeping runs with its defaults.
        var conf = File.Exists(options.HousekeepingConfig) ? await File.ReadAllTextAsync(options.HousekeepingConfig, ct) : "";
        var value = HousekeepingSwitch.Value(conf, Variable);
        var active = value is "true" or "yes" or "1" or "on" || value is "auto" && Directory.Exists(state.Config.ComposeRoot);
        return new LegacyComposeUpdaterInfo(active, HousekeepingSwitch.IsOurs(conf, Variable));
    }

    public async Task<(bool Ok, string Text)> SetAsync(bool enabled, CancellationToken ct)
    {
        var (ok, changed, error) = await HousekeepingSwitch.SetAsync(options, runner, Variable, Reason, enabled, ct);
        if (!ok) return (false, error!);
        return (true, !changed ? "nothing to change"
            : enabled ? "docker-housekeeping updates the compose projects again" : "compose phase of docker-housekeeping switched off");
    }
}
