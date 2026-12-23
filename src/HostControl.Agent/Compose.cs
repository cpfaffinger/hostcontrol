using System.Text.Json;
using HostControl.Protocol;

namespace HostControl.Agent;

/// <summary>
/// Updates of the compose projects below the compose root: pull the images of the project, build the services that
/// have a build: section (with fresh base images), recreate the containers whose image changed, wait until they are
/// healthy and otherwise put the old images back. This replaces the compose phase of docker-housekeeping
/// (<see cref="LegacyComposeUpdater"/>), which restarted the whole project and never rolled back.
/// </summary>
public sealed class ComposeOperations(HostInventory inventory, ImageOperations images, IProcessRunner runner, JobManager jobs, ImageOptions options)
{
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan UpTimeout = TimeSpan.FromMinutes(15);

    /// <summary>One small JSON object per container and line (see <see cref="HostInventory.InspectFormat"/> for why).</summary>
    internal const string ContainerFormat =
        "{\"Name\":{{json .Name}},\"Service\":{{json (index .Config.Labels \"com.docker.compose.service\")}}," +
        "\"OneOff\":{{json (index .Config.Labels \"com.docker.compose.oneoff\")}}," +
        "\"WorkingDir\":{{json (index .Config.Labels \"com.docker.compose.project.working_dir\")}}," +
        "\"State\":{{json .State.Status}},\"Health\":{{if .State.Health}}{{json .State.Health.Status}}{{else}}null{{end}}," +
        "\"ExitCode\":{{json .State.ExitCode}},\"Restart\":{{json .HostConfig.RestartPolicy.Name}}," +
        "\"Image\":{{json .Config.Image}},\"ImageId\":{{json .Image}}," +
        "\"Version\":{{json (index .Config.Labels \"org.opencontainers.image.version\")}}}";

    /// <summary>A container of a compose project (not one of "docker compose run").</summary>
    public sealed record ProjectContainer(string Name, string Service, string? WorkingDir, string State, string? Health, int? ExitCode, string? Restart,
        string Image, string ImageId, string? Version)
    {
        /// <summary>A one-shot container that did its job (see <see cref="HostInventory.DockerContainer.Completed"/>).</summary>
        public bool Completed => State == "exited" && ExitCode == 0 && Restart is null or "" or "no" or "on-failure";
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
                int? exit = c.TryGetProperty("ExitCode", out var e) && e.ValueKind == JsonValueKind.Number ? e.GetInt32() : null;
                list.Add(new ProjectContainer(name, Text(c, "Service") is { Length: > 0 } svc ? svc : name, Text(c, "WorkingDir"), Text(c, "State") ?? "unknown",
                    Text(c, "Health"), exit, Text(c, "Restart"), Text(c, "Image") ?? "", Text(c, "ImageId") ?? "", Text(c, "Version") is { Length: > 0 } v ? v : null));
            }
            catch (JsonException)
            {
                // not one of our lines (stderr)
            }
        }
        return list;

        static string? Text(JsonElement e, string property) =>
            e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>All containers of compose projects on this host, by project directory.</summary>
    private async Task<List<ProjectContainer>> AllContainersAsync(CancellationToken ct)
    {
        var ids = await runner.RunAsync("docker", ["ps", "-aq", "--no-trunc", "--filter", "label=com.docker.compose.project"], QueryTimeout, ct: ct);
        if (ids.ExitCode == ProcessRunner.CannotStart) return [];
        if (!ids.Ok) throw new InvalidOperationException("docker ps failed: " + ids.Output.Trim());
        var idList = ids.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(id => id.Length is >= 12 and <= 64 && id.All(char.IsAsciiHexDigitLower)).ToArray();
        if (idList.Length == 0) return [];
        var inspect = await runner.RunAsync("docker", ["inspect", "--format", ContainerFormat, .. idList], QueryTimeout, ct: ct);
        return ParseContainers(inspect.Output);
    }

    private async Task<List<ProjectContainer>> ContainersOfAsync(UnitDef project, CancellationToken ct) =>
        (await AllContainersAsync(ct)).Where(c => SamePath(c.WorkingDir, project.Path)).OrderBy(c => c.Service, StringComparer.Ordinal).ToList();

    private static bool SamePath(string? a, string b) => a is not null && string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.Ordinal);

    /// <summary>The state of all compose projects: what each container runs and whether its reference points at a newer image.</summary>
    public async Task<IReadOnlyList<ComposeProjectImages>> ProjectsAsync(CancellationToken ct)
    {
        var projects = inventory.Discover().Where(d => d.Kind == UnitKinds.Compose).ToList();
        if (projects.Count == 0) return [];
        var all = await AllContainersAsync(ct);
        var refs = all.Select(c => c.Image).Where(r => r.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var tags = await TagsAsync(refs, ct);
        var result = new List<ComposeProjectImages>();
        foreach (var p in projects)
        {
            var mine = all.Where(c => SamePath(c.WorkingDir, p.Path)).OrderBy(c => c.Service, StringComparer.Ordinal).ToList();
            var services = new List<ComposeServiceImage>();
            foreach (var c in mine)
            {
                var tag = tags.GetValueOrDefault(c.Image);
                var outdated = tag is not null && tag.Id != c.ImageId && await DiffersAsync(c, tag.Id, ct);
                services.Add(new ComposeServiceImage(c.Service, c.Name, c.Completed ? "completed" : c.State, c.Image.Length > 0 ? c.Image : null,
                    c.ImageId, tag?.Id, outdated, tag is not null && tag.RepoDigests.Count == 0, c.Version ?? tag?.Version));
            }
            result.Add(new ComposeProjectImages(p.Name, StateOf(mine), AutoUpdate(p), services));
        }
        return result;
    }

    public static string StateOf(IReadOnlyList<ProjectContainer> containers)
    {
        if (containers.Count == 0) return "missing";
        var services = containers.Where(c => !c.Completed).ToList();
        var running = services.Count(c => c.State == "running");
        return services.Count == 0 ? "stopped" : running == services.Count ? "running" : running == 0 ? "stopped" : "partial";
    }

    /// <summary>What the references point at on this host now (pinned @sha256 references and unknown ones are left out).</summary>
    private async Task<Dictionary<string, ImageOperations.ImageInfo>> TagsAsync(IReadOnlyList<string> refs, CancellationToken ct)
    {
        var result = new Dictionary<string, ImageOperations.ImageInfo>(StringComparer.Ordinal);
        // One reference per call: with several, a missing one shifts the answers of the others.
        foreach (var r in refs.Where(r => !r.Contains('@')))
        {
            if ((await images.InspectImagesAsync([r], ct)).GetValueOrDefault(r) is { } info) result[r] = info;
        }
        return result;
    }

    private string? _platform;

    /// <summary>
    /// Whether a container whose image id differs from its tag's really runs other content. With the containerd image
    /// store an id is the digest of the manifest or of the index around it, so the same build can have two ids (one
    /// with provenance attestations, one without). Then the platform manifests are the same, or at least layers and
    /// config: that is not an update and must not recreate the container every night.
    /// </summary>
    private async Task<bool> DiffersAsync(ProjectContainer c, string tagId, CancellationToken ct)
    {
        var running = await runner.RunAsync("docker", ["inspect", "-f", "{{with .ImageManifestDescriptor}}{{index . \"digest\"}}{{end}}", c.Name], QueryTimeout, ct: ct);
        var runningDigest = running.Ok ? running.Output.Trim() : "";
        if (runningDigest.StartsWith("sha256:", StringComparison.Ordinal))
        {
            _platform ??= (await runner.RunAsync("docker", ["version", "-f", "{{.Server.Os}}/{{.Server.Arch}}"], QueryTimeout, ct: ct)) is { Ok: true } v ? v.Output.Trim() : "";
            if (_platform.Length > 0)
            {
                var tag = await runner.RunAsync("docker", ["image", "inspect", "--platform", _platform, "-f", "{{.Id}}", c.Image], QueryTimeout, ct: ct);
                if (tag.Ok && tag.Output.Trim() == runningDigest) return false;
            }
        }
        const string fingerprint = "{{.RootFS.Layers}}|{{.Config.Entrypoint}}|{{.Config.Cmd}}|{{.Config.Env}}|{{.Config.WorkingDir}}|{{.Config.User}}|" +
                                   "{{.Config.ExposedPorts}}|{{.Config.Volumes}}|{{.Config.Healthcheck}}|{{.Config.Labels}}";
        var a = await runner.RunAsync("docker", ["image", "inspect", "-f", fingerprint, c.ImageId], QueryTimeout, ct: ct);
        var b = await runner.RunAsync("docker", ["image", "inspect", "-f", fingerprint, tagId], QueryTimeout, ct: ct);
        return !(a.Ok && b.Ok && a.Output.Trim().Length > 0 && a.Output.Trim() == b.Output.Trim());
    }

    /// <summary>Starts the update of a project as a job; null when a job of the project is running.</summary>
    public JobInfo? Update(UnitDef project, bool apply, IReadOnlyCollection<string>? hold, IReadOnlyCollection<string>? holdReferences = null) =>
        jobs.Start(project, apply ? "compose-update" : "compose-check", async (append, ct) =>
        {
            ComposeUpdateOutcome outcome;
            try
            {
                outcome = await RunAsync(project, apply, hold ?? [], append, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                outcome = new ComposeUpdateOutcome("failed", [], [], ex.Message);
            }
            append(ComposeUpdateOutcome.Marker + JsonSerializer.Serialize(outcome, ProtocolJson.Default.ComposeUpdateOutcome));
            return outcome.Result is "updated" or "current" or "pending" or "held" ? 0 : 1;
        });

    private async Task<ComposeUpdateOutcome> RunAsync(UnitDef project, bool apply, IReadOnlyCollection<string> hold, Action<string> append, CancellationToken ct)
    {
        var before = await ContainersOfAsync(project, ct);
        var state = StateOf(before);
        if (state is "missing" or "stopped")
            return new ComposeUpdateOutcome("skipped", [], [], $"{project.Name} is not running - start it first");

        var errors = new List<string>();
        var config = await runner.RunAsync("docker", ["compose", "config", "--format", "json"], QueryTimeout, workDir: project.Path, ct: ct);
        if (!config.Ok) return new ComposeUpdateOutcome("failed", [], [], "docker compose config failed: " + Tail(config.Output, 3));
        var buildable = BuildServices(config.Output);

        append($"$ docker compose pull --quiet --ignore-buildable  (in {project.Path})");
        var pull = await runner.RunAsync("docker", ["compose", "pull", "--quiet", "--ignore-buildable"], options.PullTimeout, workDir: project.Path, onLine: append, ct: ct);
        if (!pull.Ok && pull.Output.Contains("unknown flag", StringComparison.OrdinalIgnoreCase))
        {
            append("$ docker compose pull --quiet  (this compose has no --ignore-buildable)");
            pull = await runner.RunAsync("docker", ["compose", "pull", "--quiet"], options.PullTimeout, workDir: project.Path, onLine: append, ct: ct);
        }
        if (!pull.Ok) errors.Add("pull: " + (pull.TimedOut ? "timed out" : Tail(pull.Output, 3)));

        if (buildable.Count > 0)
        {
            // BuildKit's default attestations change the image id of every build even when nothing changed
            // (containerd image store), which would look like a new image every night.
            append($"$ docker compose build --pull --quiet  ({string.Join(", ", buildable)})");
            var build = await runner.RunAsync("env", ["BUILDX_NO_DEFAULT_ATTESTATIONS=1", "docker", "compose", "build", "--pull", "--quiet"], options.BuildTimeout,
                workDir: project.Path, onLine: append, ct: ct);
            if (!build.Ok) errors.Add("build: " + (build.TimedOut ? "timed out" : Tail(build.Output, 5)));
        }

        var tags = await TagsAsync(before.Select(c => c.Image).Where(r => r.Length > 0).Distinct(StringComparer.Ordinal).ToList(), ct);
        var changes = new List<(ProjectContainer Container, ImageOperations.ImageInfo Tag)>();
        foreach (var c in before)
        {
            if (tags.GetValueOrDefault(c.Image) is not { } tag || tag.Id == c.ImageId) continue;
            if (await DiffersAsync(c, tag.Id, ct)) changes.Add((c, tag));
        }
        var changeList = changes.Select(x => new ComposeImageChange(x.Container.Service, x.Container.Image, x.Container.ImageId, x.Tag.Id,
            x.Container.Version, x.Tag.Version)).ToList();
        if (changes.Count == 0)
        {
            append($"[hostcontrol] {project.Name}: all containers run the newest images");
            return new ComposeUpdateOutcome(errors.Count > 0 ? "failed" : "current", [], errors, errors.Count > 0 ? string.Join("; ", errors) : null);
        }
        append($"[hostcontrol] new images: {string.Join(", ", changes.Select(x => $"{x.Container.Service} ({x.Container.Image})").Distinct())}");
        if (!apply) return new ComposeUpdateOutcome("pending", changeList, errors, "not applied (check only)");
        if (changes.All(x => hold.Contains(x.Tag.Id)))
        {
            await RetagAsync(changes, append, ct);
            return new ComposeUpdateOutcome("held", changeList, errors, "these images failed before - not applied automatically");
        }

        // A project that runs completely is brought up as its systemd service would (only changed containers are
        // recreated); of a partly stopped one only the running services that changed, so nothing stopped gets started.
        string[] up = state == "running"
            ? ["compose", "up", "-d", "--remove-orphans"]
            : ["compose", "up", "-d", "--no-deps", .. changes.Where(x => x.Container.State == "running").Select(x => x.Container.Service).Distinct()];
        if (up.Length == 4 && state != "running")
        {
            await RetagAsync(changes, append, ct);
            return new ComposeUpdateOutcome("pending", changeList, errors, "only stopped services changed - not started");
        }

        var problem = await UpAndWaitAsync(project, up, append, ct);
        if (problem is null)
        {
            append($"[hostcontrol] {project.Name} is up with the new images");
            return new ComposeUpdateOutcome(errors.Count > 0 ? "partial" : "updated", changeList, errors, errors.Count > 0 ? string.Join("; ", errors) : null);
        }

        append($"[hostcontrol] {problem} - rolling back");
        await RetagAsync(changes, append, ct);
        var after = await UpAndWaitAsync(project, up, append, ct);
        append(after is null ? $"[hostcontrol] {project.Name} runs the old images again" : $"[hostcontrol] after the rollback: {after}");
        return new ComposeUpdateOutcome("rolled-back", changeList, errors, problem + (after is null ? "" : $"; after the rollback: {after}"));
    }

    /// <summary>Points the references at the images the containers ran before.</summary>
    private async Task RetagAsync(IEnumerable<(ProjectContainer Container, ImageOperations.ImageInfo Tag)> changes, Action<string> append, CancellationToken ct)
    {
        foreach (var (c, _) in changes.DistinctBy(x => x.Container.Image))
        {
            append($"$ docker tag {c.ImageId} {c.Image}");
            await runner.RunAsync("docker", ["tag", c.ImageId, c.Image], QueryTimeout, onLine: append, ct: ct);
        }
    }

    /// <summary>Runs docker compose up and waits until the project's containers are running and healthy; null when they are, else what is wrong.</summary>
    private async Task<string?> UpAndWaitAsync(UnitDef project, string[] up, Action<string> append, CancellationToken ct)
    {
        append($"$ docker {string.Join(' ', up)}  (in {project.Path})");
        var r = await runner.RunAsync("docker", up, UpTimeout, workDir: project.Path, onLine: append, ct: ct);
        if (!r.Ok) return $"docker compose up failed (exit {r.ExitCode}): {Tail(r.Output, 2)}";
        var deadline = DateTimeOffset.UtcNow + options.ComposeHealthTimeout;
        var services = up.Contains("--no-deps") ? up.SkipWhile(a => a != "--no-deps").Skip(1).ToHashSet(StringComparer.Ordinal) : null;
        while (true)
        {
            var now = (await ContainersOfAsync(project, ct)).Where(c => services is null || services.Contains(c.Service)).ToList();
            var bad = now.Where(c => !c.Completed && !(c.State == "running" && c.Health is null or "healthy")).ToList();
            if (bad.Count == 0 && now.Count > 0) return null;
            if (bad.FirstOrDefault(c => c.State is "exited" or "dead") is { } down)
                return $"container {down.Name} {down.State} (exit {down.ExitCode})";
            if (DateTimeOffset.UtcNow >= deadline)
            {
                // Everything runs, only health checks with a long interval have not reported yet.
                if (bad.All(c => c is { State: "running", Health: "starting" }))
                {
                    append($"[hostcontrol] health check still starting after {options.ComposeHealthTimeout.TotalSeconds:0} s: {string.Join(", ", bad.Select(c => c.Name))}");
                    return null;
                }
                return $"not healthy after {options.ComposeHealthTimeout.TotalSeconds:0} s: " +
                       string.Join(", ", bad.Select(c => $"{c.Name} {c.State}{(c.Health is null ? "" : "/" + c.Health)}"));
            }
            await Task.Delay(options.PollInterval, ct);
        }
    }

    /// <summary>Services with a build: section in the output of "docker compose config --format json".</summary>
    public static IReadOnlyList<string> BuildServices(string configJson) =>
        ConfigServices(configJson).Where(s => s.Value.TryGetProperty("build", out _)).Select(s => s.Key).Order(StringComparer.Ordinal).ToList();

    /// <summary>The image of one service in the output of "docker compose config --format json"; null when it names none.</summary>
    public static string? ServiceImage(string configJson, string service) =>
        ConfigServices(configJson).GetValueOrDefault(service) is { ValueKind: JsonValueKind.Object } s
        && s.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.String ? image.GetString() : null;

    /// <summary>
    /// The services of the document by name. docker's warnings (stderr, merged into the output) are left out: they
    /// can stand before, behind or between the lines of the document.
    /// </summary>
    private static Dictionary<string, JsonElement> ConfigServices(string configJson)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var json = string.Join('\n', configJson.Split('\n').Where(l => !l.StartsWith("time=", StringComparison.Ordinal) && !l.StartsWith("WARN", StringComparison.Ordinal)));
        json = json[Math.Max(0, json.IndexOf('{'))..];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("services", out var services)
                || services.ValueKind != JsonValueKind.Object) return result;
            foreach (var s in services.EnumerateObject())
                if (s.Value.ValueKind == JsonValueKind.Object) result[s.Name] = s.Value.Clone();
        }
        catch (JsonException)
        {
            // not the document we asked for
        }
        return result;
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
public sealed class LegacyComposeUpdater(AgentState state, ImageOptions options)
{
    private const string Variable = "COMPOSE_ENABLED";
    private const string Reason = "compose updates are done by HostControl";

    public async Task<LegacyComposeUpdaterInfo?> ReadAsync(CancellationToken ct)
    {
        if (!File.Exists(options.HousekeepingConfig) || !File.Exists(options.HousekeepingScript)) return null;
        var conf = await File.ReadAllTextAsync(options.HousekeepingConfig, ct);
        var value = HousekeepingSwitch.Value(conf, Variable);
        var active = value is "true" or "yes" or "1" or "on" || value is "auto" && Directory.Exists(state.Config.ComposeRoot);
        return new LegacyComposeUpdaterInfo(active, HousekeepingSwitch.IsOurs(conf, Variable));
    }

    public async Task<(bool Ok, string Text)> SetAsync(bool enabled, CancellationToken ct)
    {
        var (ok, changed, error) = await HousekeepingSwitch.SetAsync(options.HousekeepingConfig, Variable, Reason, enabled, ct);
        if (!ok) return (false, error!);
        return (true, !changed ? "nothing to change"
            : enabled ? "docker-housekeeping updates the compose projects again" : "compose phase of docker-housekeeping switched off");
    }
}
