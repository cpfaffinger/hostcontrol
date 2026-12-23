using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HostControl.Protocol;

public static class ProtocolInfo
{
    /// <summary>
    /// API version spoken between hub and agent. 2: the agent can update itself (POST /v1/agent/update).
    /// 3: the agent watches its units itself (/v1/monitor). 4: image state and image updates of dockerweb stages (/v1/images).
    /// 5: image state and updates of compose projects (/v1/compose, compose-update).
    /// </summary>
    public const int ApiVersion = 5;

    /// <summary>First API version with compose updates (/v1/compose, compose-update).</summary>
    public const int ComposeApiVersion = 5;

    /// <summary>First API version with image state and image updates (/v1/images, image-update).</summary>
    public const int ImagesApiVersion = 4;

    /// <summary>First API version with the unit monitor (/v1/monitor).</summary>
    public const int MonitorApiVersion = 3;

    /// <summary>First API version in which the agent accepts a signed update order from the hub.</summary>
    public const int SelfUpdateApiVersion = 2;

    private static string InformationalVersion =>
        typeof(ProtocolInfo).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion ?? "0.0.0";

    public static string ProductVersion => InformationalVersion.Split('+')[0];

    /// <summary>Short commit id of the build (the part after '+' of the informational version), or null for local builds.</summary>
    public static string? Revision =>
        InformationalVersion.Split('+') is [_, { Length: > 0 } rev, ..] ? rev[..Math.Min(rev.Length, 7)] : null;
}

public static class UnitKinds
{
    /// <summary>A dockerweb stage below the stages root (default /home/dockerweb).</summary>
    public const string Dockerweb = "dockerweb";

    /// <summary>A docker compose project below the compose root (default /etc/docker/compose).</summary>
    public const string Compose = "compose";

    public static bool IsValid(string kind) => kind is Dockerweb or Compose;
}

public static class JobStates
{
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
}

[Description("What the agent reports about itself and its host.")]
public sealed record AgentInfo(
    string ServerId,
    string Hostname,
    string Version,
    int ApiVersion,
    string Os,
    string Arch,
    [property: Description("Docker server version; null when docker is not installed or not running.")] string? DockerVersion,
    [property: Description("Size of the root file system in bytes.")] long DiskTotalBytes,
    [property: Description("Free space on the root file system in bytes.")] long DiskFreeBytes,
    [property: Description("Clock of the agent host.")] DateTimeOffset Now,
    // Since API 2. The hub compares the hash with the agent program it ships to decide whether to update.
    string? Revision = null,
    string? BinarySha256 = null);

[Description("A docker container of a unit.")]
public sealed record ContainerInfo(
    string Name,
    [property: Description("Docker state: running, exited, restarting, paused, created or dead.")] string State,
    [property: Description("healthy, unhealthy, starting or null without health check.")] string? Health,
    string Image,
    DateTimeOffset? StartedAt,
    [property: Description("Version label of the container's image (org.opencontainers.image.version), if it has one.")] string? ImageVersion = null);

[Description("A unit: a dockerweb stage or a docker compose project on one server.")]
public sealed record UnitSummary(
    [property: Description("dockerweb (stage with database and backups) or compose (docker compose project).")] string Kind,
    [property: Description("Unit name, unique per kind on the server; used in URLs.")] string Name,
    [property: Description("Public host name of a dockerweb stage (STAGE_HOSTNAME), if set.")] string? Hostname,
    // "dev" or "prd" for dockerweb stages, null for compose projects.
    [property: Description("dev or prd (production, protected) for dockerweb stages; null for compose projects.")] string? Profile,
    [property: Description("systemd unit that runs it, e.g. dockerweb@shop.")] string SystemdUnit,
    [property: Description("systemd enablement: enabled, disabled, ...")] string UnitEnabled,
    [property: Description("systemd state: active, inactive, failed, ...")] string UnitActive,
    // "running", "partial", "stopped" or "missing".
    [property: Description("running (all containers up), partial (some down), stopped or missing (no containers). One-shot containers that exited with 0 (state completed) do not count.")] string State,
    // "healthy", "unhealthy", "starting" or null when no container has a health check.
    [property: Description("healthy, unhealthy, starting, or null when no container has a health check.")] string? Health,
    IReadOnlyList<ContainerInfo> Containers,
    [property: Description("Time of the newest backup, if any.")] DateTimeOffset? LastBackupAt,
    [property: Description("Hint from the agent, e.g. why the state could not be read.")] string? Note);

[Description("A filled backup slot of a dockerweb stage.")]
public sealed record BackupInfo(
    [property: Description("Slot 0-9.")] [property: System.ComponentModel.DataAnnotations.Range(0, 9)] int Slot,
    DateTimeOffset? CreatedAt,
    long DatabaseBytes,
    bool HasDatabase,
    bool HasWebroot);

[Description("A variable of the unit's .env file.")]
public sealed record EnvEntry(
    string Key,
    [property: Description("The value, or a mask when it looks like a secret.")] string Value,
    [property: Description("True when the value was hidden because it looks like a secret.")] bool Masked);

[Description("Everything about one unit.")]
public sealed record UnitDetail(
    UnitSummary Summary,
    [property: Description("Directory of the unit on the host.")] string Path,
    [property: Description("Filled backup slots; slots not listed are free.")] IReadOnlyList<BackupInfo> Backups,
    IReadOnlyList<EnvEntry> Env,
    [property: Description("Actions the agent permits for this unit: start, stop, restart, logs, backup-save, backup-restore, backup-delete, image-update.")] IReadOnlyList<string> AllowedActions);

[Description("An action running or finished on the agent.")]
public sealed record JobInfo(
    [property: Description("Job id; poll it with getJob.")] string Id,
    [property: Description("Unit kind, or 'agent' for an agent update.")] string Kind,
    [property: Description("Unit name.")] string Name,
    [property: Description("start, stop, restart, image-update, \"backup-save N\" or \"backup-restore N\" (N = slot 0-9, separated by a space), or agent-update.")] string Action,
    [property: Description("running, succeeded or failed.")] string State,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    [property: Description("Exit code once finished (0 = success).")] int? ExitCode,
    [property: Description("Command output so far (the end of it for long output).")] string Output);

[Description("Optional body of an action. The request may also have no body (and no Content-Type) at all.")]
public sealed record ActionRequest(
    [property: Description("The unit name, to confirm a destructive action on a production unit (stop, restart) or any restore. Leave it out otherwise.")] string? Confirm = null,
    [property: Description("Only for saving a backup: false refuses (409) when the slot already holds a backup. Left out or true: an existing backup in the slot is replaced.")] bool? Overwrite = null);

/// <summary>
/// Order for the image update of a dockerweb stage. With <see cref="Digest"/> the agent installs exactly that image
/// (the one the hub checked) instead of whatever the tag has by then, and refuses (result skipped) when the stage asks
/// for another reference than <see cref="Reference"/> now. Without them (older hub) it pulls the tag.
/// </summary>
/// <param name="Confirm">The stage name, for production stages.</param>
/// <param name="Reference">The reference the hub decided on, e.g. ghcr.io/cpfaffinger/dockerweb:php85.</param>
/// <param name="Digest">The registry digest (sha256:...) the hub decided on.</param>
/// <param name="KeepTag">
/// After a successful update the tag is pointed back at the image it named before, because other stages of this host
/// share it and must not get the new image yet (a restart of theirs would install whatever the tag names).
/// </param>
public sealed record ImageUpdateRequest(string? Confirm = null, string? Reference = null, string? Digest = null, bool KeepTag = false);

/// <summary>Exit codes of jobs that mean more than "failed".</summary>
public static class JobExitCodes
{
    /// <summary>An agent update that gave way to a job of a unit (nothing is wrong with the build): try again later. EX_TEMPFAIL.</summary>
    public const int Postponed = 75;
}

/// <summary>
/// Order to replace the agent program with the one the hub ships. The hash is part of the signed request, so
/// the download itself needs no further trust: the agent installs only a file with exactly this SHA-256 (hex).
/// </summary>
public sealed record UpdateRequest(string Sha256);

[Description("Container logs of a unit.")]
public sealed record LogResult(string Kind, string Name, [property: Description("Lines per container.")] int Tail, [property: Description("The log lines, newest last.")] string Text);

[Description("Every error answer.")]
public sealed record ErrorResult([property: Description("What went wrong.")] string Error);

public sealed record EnrollRequest(
    string Token,
    string Hostname,
    string Os,
    string Arch,
    string Version,
    string AgentPublicKeyPem);

public sealed record EnrollResponse(
    string ServerId,
    string Name,
    string AgentUrl,
    int ListenPort,
    IReadOnlyList<string> HubPublicKeysPem);

[Description("Health check of one unit, run by the agent on its own host.")]
public sealed record MonitorCheck(
    [property: Description("Unit as kind/name, e.g. dockerweb/shop.")] string Unit,
    [property: Description("http(s) URL the agent calls from its own host, usually 127.0.0.1:<port> of the unit; must answer 2xx (redirects followed, certificate not checked). Null: the unit's containers must run and not be unhealthy.")] string? Url = null,
    [property: Description("Restart the unit when the check keeps failing (default true). False: only report and mail.")] bool AutoRestart = true,
    [property: Description("False: the unit is not watched.")] bool Enabled = true,
    [property: Description("Further local URLs checked like url (e.g. a second service of a compose project); all must answer 2xx.")] IReadOnlyList<string>? MoreUrls = null)
{
    /// <summary>url and moreUrls together, in this order.</summary>
    public static IReadOnlyList<string> AllUrls(MonitorCheck c) =>
        [.. (c.Url is null ? [] : new[] { c.Url }), .. c.MoreUrls ?? []];
}

[Description("How the agent watches the units of its host. Units without an entry in checks are watched by their containers when watchAll is true.")]
public sealed record MonitorSettings(
    [property: Description("Master switch.")] bool Enabled = false,
    [property: Description("Seconds between two rounds (60-3600, default 300).")] int IntervalSeconds = 300,
    [property: Description("Failed attempts in a row before a unit counts as down (1-10, default 3).")] int Attempts = 3,
    [property: Description("Seconds between those attempts (5-120, default 15).")] int RetryDelaySeconds = 15,
    [property: Description("Automatic restarts per unit within restartWindowMinutes (1-20, default 3); then restarts are suspended until the unit is healthy again.")] int MaxRestarts = 3,
    [property: Description("Window for maxRestarts in minutes (10-1440, default 360).")] int RestartWindowMinutes = 360,
    [property: Description("Watch every unit without its own entry by its containers (default true).")] bool WatchAll = true,
    [property: Description("Recipients of alert mails; empty: no mails.")] IReadOnlyList<string>? MailTo = null,
    [property: Description("Sender address; {host} becomes the host name. Default hostcontrol@{host}.")] string? MailFrom = null,
    [property: Description("Units with their own check.")] IReadOnlyList<MonitorCheck>? Checks = null);

[Description("What the agent last found for one unit.")]
public sealed record MonitorUnitState(
    [property: Description("kind/name")] string Unit,
    [property: Description("url, containers or off.")] string Mode,
    string? Url,
    bool AutoRestart,
    [property: Description("ok, failing (down, not restarted), restarted (restarted, not healthy yet), suspended (restart limit reached), stopped (systemd unit not active: stopped on purpose, not watched), busy (a job runs), off, pending (not checked yet).")] string Status,
    [property: Description("Result of the last check, e.g. 'HTTP 502' or 'container web_shop exited'.")] string? Detail,
    DateTimeOffset? CheckedAt,
    [property: Description("Since when the unit has this status.")] DateTimeOffset? Since,
    [property: Description("Automatic restarts within the restart window.")] int Restarts,
    DateTimeOffset? LastRestartAt,
    [property: Description("Further URLs of a url check.")] IReadOnlyList<string>? MoreUrls = null);

[Description("Something the monitor did or found.")]
public sealed record MonitorEvent(
    [property: Description("Increasing per agent.")] long Id,
    DateTimeOffset At,
    [property: Description("kind/name")] string Unit,
    [property: Description("down, restarted, restart-failed, recovered, suspended, mail-failed")] string Type,
    string Text);

[Description("An older monitoring cron script on this host that the monitor replaces, if any.")]
public sealed record LegacyMonitorInfo(
    [property: Description("True while root's crontab still runs the old script.")] bool CronActive,
    [property: Description("Checks of the old script that map to a unit of this host.")] IReadOnlyList<MonitorCheck> Checks,
    [property: Description("Entries that restart something else than a unit (not taken over).")] IReadOnlyList<string> Unmapped);

[Description("Settings and current state of the monitor of one host.")]
public sealed record MonitorStatus(
    MonitorSettings Settings,
    DateTimeOffset? LastRunAt,
    IReadOnlyList<MonitorUnitState> Units,
    [property: Description("Newest last.")] IReadOnlyList<MonitorEvent> Events,
    LegacyMonitorInfo? Legacy);

public sealed record MailTestRequest(string? To = null);

[Description("The image a dockerweb stage runs.")]
public sealed record StageImage(
    [property: Description("Stage name.")] string Name,
    [property: Description("Container of the stage, e.g. web_shop.")] string Container,
    [property: Description("Image reference the container was created from, e.g. ghcr.io/cpfaffinger/dockerweb:php85; null when no container exists.")] string? Reference,
    [property: Description("Local id of the running image.")] string? ImageId,
    [property: Description("Registry digest (sha256:...) of the running image for the reference's repository; null for an image that was never pulled.")] string? Digest,
    [property: Description("Version label of the running image.")] string? Version,
    [property: Description("Build time label of the running image.")] DateTimeOffset? Created,
    [property: Description("False when the stage's .env says DOCKERWEB_AUTOUPDATE=0: no automatic image updates.")] bool AutoUpdate,
    [property: Description("DOCKERWEB_UPDATE_MIN_AGE of the stage's .env (e.g. 24h, 2d, 0): an image must be this old before it is applied automatically.")] string? MinAge,
    [property: Description("State of the container: running, exited, ... or missing.")] string State,
    [property: Description("dev or prd, as for the unit.")] string? Profile = null);

[Description("The host's own updater for dockerweb stages that HostControl replaces, if any.")]
public sealed record LegacyImageUpdaterInfo(
    [property: Description("True while docker-housekeeping runs dockerweb-update every night (its dockerweb phase is on).")] bool HousekeepingActive,
    [property: Description("True while dockerweb-update.timer is enabled.")] bool TimerActive,
    [property: Description("True when HostControl switched the old updater off (and can switch it on again).")] bool SwitchedOffByHostControl);

[Description("Images of the dockerweb stages of one host.")]
public sealed record ImagesStatus(
    IReadOnlyList<StageImage> Stages,
    [property: Description("Null when the host has no old updater installed.")] LegacyImageUpdaterInfo? Legacy);

[Description("Outcome of an image update, the last line of an image-update job.")]
public sealed record ImageUpdateOutcome(
    [property: Description("updated, current (nothing new), rolled-back (new image did not get healthy, old one runs again), " +
                           "rollback-failed (new image did not get healthy and the old one could not be brought back), " +
                           "failed (pull or agent problem, says nothing about the image), skipped (stage not running, or it asks for another image now).")] string Result,
    string? Reference,
    string? FromVersion,
    string? FromDigest,
    string? ToVersion,
    string? ToDigest,
    [property: Description("What went wrong, or a short note.")] string? Detail)
{
    /// <summary>Prefix of the job output line that carries the outcome as JSON.</summary>
    public const string Marker = "[hostcontrol-result] ";
}

[Description("A container of a compose project and the image it runs.")]
public sealed record ComposeServiceImage(
    [property: Description("Service name in the compose file.")] string Service,
    string Container,
    [property: Description("running, exited, ... or completed (a one-shot container that finished fine).")] string State,
    [property: Description("Image reference of the container, e.g. postgres:18-alpine or the name of a locally built image.")] string? Reference,
    [property: Description("Id of the image the container runs.")] string? ImageId,
    [property: Description("Id the reference points at on the host now. Differs from imageId when a newer image was pulled or built but the container was not recreated.")] string? TagImageId,
    [property: Description("True when the container runs an older image than its reference points at.")] bool Outdated,
    [property: Description("True for an image built on the host (it has no registry digest).")] bool Built,
    [property: Description("Version label of the running image, if it has one.")] string? Version);

[Description("A docker compose project and the images of its containers.")]
public sealed record ComposeProjectImages(
    string Name,
    [property: Description("running, partial, stopped or missing, as for the unit.")] string State,
    [property: Description("False when the project's .env says HOSTCONTROL_AUTOUPDATE=0: no automatic updates.")] bool AutoUpdate,
    IReadOnlyList<ComposeServiceImage> Services);

[Description("The compose phase of docker-housekeeping (nightly pull, build and restart of the compose projects) that HostControl replaces.")]
public sealed record LegacyComposeUpdaterInfo(
    [property: Description("True while docker-housekeeping updates the compose projects every night (COMPOSE_ENABLED).")] bool HousekeepingActive,
    [property: Description("True when HostControl switched it off (and can switch it on again).")] bool SwitchedOffByHostControl);

[Description("Images of the compose projects of one host.")]
public sealed record ComposeStatus(
    IReadOnlyList<ComposeProjectImages> Projects,
    [property: Description("Null when the host has no docker-housekeeping.")] LegacyComposeUpdaterInfo? Legacy);

[Description("Order for a compose update.")]
public sealed record ComposeUpdateRequest(
    [property: Description("The project name, for production units.")] string? Confirm = null,
    [property: Description("False: only pull and build (result pending), do not recreate containers.")] bool Apply = true,
    [property: Description("Image ids not to apply (their update failed before); the job applies the others, or ends with result held when none is left.")] IReadOnlyList<string>? Hold = null,
    [property: Description("Image references not to apply in this run, e.g. postgres:18 (databases of production servers); treated like hold.")] IReadOnlyList<string>? HoldReferences = null);

[Description("A service whose container got (or would get) a new image.")]
public sealed record ComposeImageChange(string Service, string? Reference, string? FromImageId, string? ToImageId, string? FromVersion, string? ToVersion);

[Description("Outcome of a compose update, the last line of a compose-update job.")]
public sealed record ComposeUpdateOutcome(
    [property: Description("updated, current (nothing new), pending (new images ready, not applied), held (not applied: failed before), partial (updated, but a pull or build failed), " +
                           "rolled-back (did not get healthy, the old images run again), rollback-failed (did not get healthy and the old images could not be brought back), " +
                           "failed, skipped (project not running).")] string Result,
    IReadOnlyList<ComposeImageChange> Changes,
    [property: Description("Pull and build errors.")] IReadOnlyList<string> Errors,
    [property: Description("What went wrong, or a short note.")] string? Detail,
    [property: Description("New images that were left out of this run (failed before, or a database held back on a production server).")] IReadOnlyList<ComposeImageChange>? Held = null,
    [property: Description("After a rollback: ids of the new images whose own containers did not get healthy. Null: not known, any of changes.")] IReadOnlyList<string>? FailedImages = null)
{
    /// <summary>Prefix of the job output line that carries the outcome as JSON.</summary>
    public const string Marker = "[hostcontrol-compose] ";
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(MonitorSettings))]
[JsonSerializable(typeof(MonitorStatus))]
[JsonSerializable(typeof(MailTestRequest))]
[JsonSerializable(typeof(ImagesStatus))]
[JsonSerializable(typeof(ImageUpdateOutcome))]
[JsonSerializable(typeof(ComposeStatus))]
[JsonSerializable(typeof(ComposeUpdateRequest))]
[JsonSerializable(typeof(ComposeUpdateOutcome))]
[JsonSerializable(typeof(List<MonitorEvent>))]
[JsonSerializable(typeof(AgentInfo))]
[JsonSerializable(typeof(UnitSummary))]
[JsonSerializable(typeof(IReadOnlyList<UnitSummary>))]
[JsonSerializable(typeof(List<UnitSummary>))]
[JsonSerializable(typeof(UnitDetail))]
[JsonSerializable(typeof(JobInfo))]
[JsonSerializable(typeof(ActionRequest))]
[JsonSerializable(typeof(ImageUpdateRequest))]
[JsonSerializable(typeof(UpdateRequest))]
[JsonSerializable(typeof(LogResult))]
[JsonSerializable(typeof(ErrorResult))]
[JsonSerializable(typeof(EnrollRequest))]
[JsonSerializable(typeof(EnrollResponse))]
public sealed partial class ProtocolJson : JsonSerializerContext;
