using System.Text.Json;
using HostControl.Protocol;

namespace HostControl.Agent;

/// <summary>Timing and paths of the image updates; tests shorten the waits and point the paths elsewhere.</summary>
public sealed record ImageOptions(string Dir)
{
    /// <summary>How long a recreated container may take to become healthy before the old image is put back.</summary>
    public TimeSpan HealthTimeout { get; init; } = TimeSpan.FromSeconds(180);

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(3);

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
}

/// <summary>
/// The images of the dockerweb stages: what each one runs, and the image update (pull the stage's tag, recreate the
/// container when the image changed, wait for healthy, otherwise put the old image back). This replaces
/// dockerweb-update on the host, which docker-housekeeping runs every night (<see cref="LegacyImageUpdater"/>).
/// </summary>
public sealed class ImageOperations(HostInventory inventory, IProcessRunner runner, JobManager jobs, ImageOptions options)
{
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ComposeTimeout = TimeSpan.FromMinutes(10);

    /// <summary>One small JSON object per image and line (see <see cref="HostInventory.InspectFormat"/> for why).</summary>
    internal const string ImageFormat =
        "{\"Id\":{{json .Id}},\"RepoDigests\":{{json .RepoDigests}}," +
        "\"Version\":{{json (index .Config.Labels \"org.opencontainers.image.version\")}}," +
        "\"Created\":{{json (index .Config.Labels \"org.opencontainers.image.created\")}}}";

    public sealed record ImageInfo(string Id, IReadOnlyList<string> RepoDigests, string? Version, DateTimeOffset? Created);

    public async Task<IReadOnlyList<StageImage>> StagesAsync(CancellationToken ct)
    {
        var stages = inventory.Discover().Where(d => d.Kind == UnitKinds.Dockerweb).ToList();
        if (stages.Count == 0) return [];
        var containers = await inventory.ContainersAsync(ct);
        var mine = stages.ToDictionary(s => s.Name, s => containers.FirstOrDefault(c => c.Name == s.ContainerName));
        var ids = mine.Values.Select(c => c?.ImageId).Where(id => !string.IsNullOrEmpty(id)).Distinct().Cast<string>().ToList();
        var images = await InspectImagesAsync(ids, ct);
        return stages.Select(s =>
        {
            var c = mine[s.Name];
            var image = c?.ImageId is { } id ? images.GetValueOrDefault(id) : null;
            return new StageImage(s.Name, s.ContainerName!, c?.Image, c?.ImageId, ImageRef.DigestFor(c?.Image, image?.RepoDigests),
                image?.Version ?? c?.ImageVersion, image?.Created, AutoUpdate(s), MinAge(s), c?.State ?? "missing", s.Profile);
        }).ToList();
    }

    public static bool AutoUpdate(UnitDef stage) =>
        stage.Env.GetValueOrDefault("DOCKERWEB_AUTOUPDATE")?.Trim().ToLowerInvariant() is not ("0" or "off" or "no" or "false");

    public static string? MinAge(UnitDef stage) =>
        stage.Env.GetValueOrDefault("DOCKERWEB_UPDATE_MIN_AGE") is { Length: > 0 } v ? v.Trim() : null;

    public async Task<Dictionary<string, ImageInfo>> InspectImagesAsync(IReadOnlyList<string> refs, CancellationToken ct)
    {
        var result = new Dictionary<string, ImageInfo>(StringComparer.Ordinal);
        if (refs.Count == 0) return result;
        var r = await runner.RunAsync("docker", ["image", "inspect", "--format", ImageFormat, .. refs], QueryTimeout, ct: ct);
        var parsed = ParseImages(r.Output);
        // Asked by id or by reference: map both to the answer, in the order asked.
        for (var i = 0; i < refs.Count && i < parsed.Count; i++) result[refs[i]] = parsed[i];
        foreach (var image in parsed) result.TryAdd(image.Id, image);
        return result;
    }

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
                DateTimeOffset? created = DateTimeOffset.TryParse(Text(e, "Created"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var c) ? c : null;
                list.Add(new ImageInfo(id, digests, Text(e, "Version") is { Length: > 0 } v ? v : null, created));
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

    /// <summary>Starts the image update of a stage as a job; null when a job of the stage is running.</summary>
    public JobInfo? Update(UnitDef stage, ImageUpdateRequest? order = null) =>
        jobs.Start(stage, "image-update", async (append, ct) =>
        {
            ImageUpdateOutcome outcome;
            try
            {
                outcome = await RunUpdateAsync(stage, append, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                outcome = new ImageUpdateOutcome("failed", null, null, null, null, null, ex.Message);
            }
            append(ImageUpdateOutcome.Marker + JsonSerializer.Serialize(outcome, ProtocolJson.Default.ImageUpdateOutcome));
            return outcome.Result is "updated" or "current" ? 0 : 1;
        });

    private async Task<ImageUpdateOutcome> RunUpdateAsync(UnitDef stage, Action<string> append, CancellationToken ct)
    {
        var container = stage.ContainerName!;
        var inspect = await runner.RunAsync("docker", ["inspect", "-f",
            "{{.Image}}|{{.State.Status}}|{{index .Config.Labels \"com.docker.compose.service\"}}|{{.Config.Image}}", container], QueryTimeout, ct: ct);
        var parts = inspect.Output.Trim().Split('|');
        if (!inspect.Ok || parts.Length < 4)
            return Skipped(null, $"container {container} does not exist - start the stage first");
        var (oldId, state, service, created) = (parts[0], parts[1], parts[2].Length > 0 ? parts[2] : "web", parts[3]);
        if (state != "running") return Skipped(created, $"container {container} is {state} - start the stage first");

        // The tag the stage asks for now (DOCKERWEB_TAG in its .env may have changed since the container was created).
        // Not "config --images <service>": that also lists the images of the services it depends on, in random order.
        var config = await runner.RunAsync("docker", ["compose", "config", "--format", "json"], QueryTimeout, workDir: stage.Path, ct: ct);
        var reference = (config.Ok ? ComposeOperations.ServiceImage(config.Output, service) : null) ?? created;

        var old = (await InspectImagesAsync([oldId], ct)).GetValueOrDefault(oldId);
        var (fromVersion, fromDigest) = (old?.Version, ImageRef.DigestFor(reference, old?.RepoDigests));
        append($"[hostcontrol] {stage.Key} runs {fromVersion ?? oldId[..Math.Min(19, oldId.Length)]}");

        append($"$ docker pull {reference}");
        var pull = await runner.RunAsync("docker", ["pull", reference], options.PullTimeout, onLine: append, ct: ct);
        if (!pull.Ok) return Outcome("failed", null, null, pull.TimedOut ? "docker pull timed out" : "docker pull failed");

        var fresh = (await InspectImagesAsync([reference], ct)).GetValueOrDefault(reference);
        if (fresh is null) return Outcome("failed", null, null, $"image {reference} not found after the pull");
        var (toVersion, toDigest) = (fresh.Version, ImageRef.DigestFor(reference, fresh.RepoDigests));
        if (fresh.Id == oldId)
        {
            append($"[hostcontrol] {reference} is unchanged - nothing to do");
            return Outcome("current", toVersion, toDigest, null);
        }

        append($"[hostcontrol] {fromVersion ?? "?"} → {toVersion ?? "?"}: recreating {container}");
        var problem = await RecreateAsync(stage, service, container, append, ct);
        if (problem is null)
        {
            append($"[hostcontrol] {container} is healthy with {toVersion ?? reference}");
            return Outcome("updated", toVersion, toDigest, null);
        }

        // Back to the image that ran before: the tag points at it again, so a later restart keeps it as well.
        append($"[hostcontrol] {problem} - rolling back to {fromVersion ?? oldId}");
        append($"$ docker tag {oldId} {reference}");
        await runner.RunAsync("docker", ["tag", oldId, reference], QueryTimeout, onLine: append, ct: ct);
        var after = await RecreateAsync(stage, service, container, append, ct);
        append(after is null ? $"[hostcontrol] {container} runs the old image again" : $"[hostcontrol] after the rollback: {after}");
        return Outcome("rolled-back", toVersion, toDigest, problem + (after is null ? "" : $"; after the rollback: {after}"));

        ImageUpdateOutcome Outcome(string result, string? version, string? digest, string? detail) =>
            new(result, reference, fromVersion, fromDigest, version, digest, detail);
    }

    private static ImageUpdateOutcome Skipped(string? reference, string why) => new("skipped", reference, null, null, null, null, why);

    /// <summary>Recreates the stage's container with the image its tag points at; null when it got healthy, else what is wrong.</summary>
    private async Task<string?> RecreateAsync(UnitDef stage, string service, string container, Action<string> append, CancellationToken ct)
    {
        append($"$ docker compose up -d --no-deps {service}  (in {stage.Path})");
        var up = await runner.RunAsync("docker", ["compose", "up", "-d", "--no-deps", service], ComposeTimeout, workDir: stage.Path, onLine: append, ct: ct);
        if (!up.Ok) return $"docker compose up failed (exit {up.ExitCode})";
        var deadline = DateTimeOffset.UtcNow + options.HealthTimeout;
        var last = "missing";
        while (true)
        {
            var r = await runner.RunAsync("docker", ["inspect", "-f", "{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}", container],
                QueryTimeout, ct: ct);
            last = r.Ok && r.Output.Trim() is { Length: > 0 } s ? s : "missing";
            if (last is "healthy" or "running") return null;
            if (last is "exited" or "dead") return $"container {container} {last}";
            if (DateTimeOffset.UtcNow >= deadline) return $"container {container} not healthy after {options.HealthTimeout.TotalSeconds:0} s ({last})";
            await Task.Delay(options.PollInterval, ct);
        }
    }
}

/// <summary>
/// Switches one phase of docker-housekeeping (/etc/docker-housekeeping.conf, run nightly by cron) off or on again
/// by its variable (DOCKERWEB_ENABLED, COMPOSE_ENABLED). Off: the existing lines of the variable stay, commented
/// with a marker, and a line of HostControl sets it to "false". On: exactly that is undone.
/// </summary>
public static class HousekeepingSwitch
{
    public const string OffMarker = "#hostcontrol-off# ";
    public const string OwnMarker = "#hostcontrol#";

    /// <summary>The effective value of the variable (the last assignment wins, as in bash), default auto.</summary>
    public static string Value(string conf, string variable)
    {
        var value = "auto";
        foreach (var raw in conf.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(variable + "=", StringComparison.Ordinal)) continue;
            var v = line[(variable.Length + 1)..];
            var hash = v.IndexOf(" #", StringComparison.Ordinal);
            if (hash >= 0) v = v[..hash];
            value = v.Trim().Trim('"', '\'').ToLowerInvariant();
        }
        return value;
    }

    /// <summary>True when HostControl switched the variable off in this config.</summary>
    public static bool IsOurs(string conf, string variable) =>
        conf.Replace("\r", "").Split('\n').Any(l => IsOwnLine(l, variable));

    private static bool IsOwnLine(string line, string variable) =>
        line.TrimStart().StartsWith(variable + "=", StringComparison.Ordinal) && line.Contains(OwnMarker, StringComparison.Ordinal);

    /// <summary>The config with the phase switched off (or on again); null when nothing changes.</summary>
    public static string? Rewrite(string conf, string variable, string reason, bool enabled)
    {
        var lines = conf.Replace("\r", "").TrimEnd('\n').Split('\n').ToList();
        var changed = false;
        if (!enabled)
        {
            if (lines.Any(l => IsOwnLine(l, variable))) return null;
            for (var i = 0; i < lines.Count; i++)
            {
                if (!lines[i].TrimStart().StartsWith(variable + "=", StringComparison.Ordinal)) continue;
                lines[i] = OffMarker + lines[i];
            }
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
                    || !lines[i][OffMarker.Length..].TrimStart().StartsWith(variable + "=", StringComparison.Ordinal)) continue;
                lines[i] = lines[i][OffMarker.Length..];
                changed = true;
            }
        }
        return changed ? string.Join('\n', lines) + "\n" : null;
    }

    /// <summary>Rewrites the config file in place (it keeps owner and mode; it can hold an SMTP password). Null when nothing changed.</summary>
    public static async Task<(bool Ok, bool Changed, string? Error)> SetAsync(string path, string variable, string reason, bool enabled, CancellationToken ct)
    {
        if (!File.Exists(path)) return (true, false, null);
        try
        {
            var conf = await File.ReadAllTextAsync(path, ct);
            if (Rewrite(conf, variable, reason, enabled) is not { } updated) return (true, false, null);
            await File.WriteAllTextAsync(path, updated, ct);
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
        var value = conf is null ? null : Enabled(conf);
        var active = value is "true" or "yes" or "1" || value is "auto" && updater;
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
        var (ok, changed, error) = await HousekeepingSwitch.SetAsync(options.HousekeepingConfig, Variable, Reason, enabled, ct);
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
