using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HostControl.Protocol;

public static class ProtocolInfo
{
    /// <summary>API version spoken between hub and agent. 2: the agent can update itself (POST /v1/agent/update).</summary>
    public const int ApiVersion = 2;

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
    DateTimeOffset? StartedAt);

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
    [property: Description("running (all containers up), partial (some down), stopped or missing (no containers).")] string State,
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
    [property: Description("Actions the agent permits for this unit: start, stop, restart, logs, backup-save, backup-restore, backup-delete.")] IReadOnlyList<string> AllowedActions);

[Description("An action running or finished on the agent.")]
public sealed record JobInfo(
    [property: Description("Job id; poll it with getJob.")] string Id,
    [property: Description("Unit kind, or 'agent' for an agent update.")] string Kind,
    [property: Description("Unit name.")] string Name,
    [property: Description("start, stop, restart, \"backup-save N\" or \"backup-restore N\" (N = slot 0-9, separated by a space), or agent-update.")] string Action,
    [property: Description("running, succeeded or failed.")] string State,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    [property: Description("Exit code once finished (0 = success).")] int? ExitCode,
    [property: Description("Command output so far (the end of it for long output).")] string Output);

[Description("Optional body of an action. The request may also have no body (and no Content-Type) at all.")]
public sealed record ActionRequest(
    [property: Description("The unit name, to confirm a destructive action on a production unit (stop, restart) or any restore. Leave it out otherwise.")] string? Confirm = null);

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

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(AgentInfo))]
[JsonSerializable(typeof(UnitSummary))]
[JsonSerializable(typeof(IReadOnlyList<UnitSummary>))]
[JsonSerializable(typeof(List<UnitSummary>))]
[JsonSerializable(typeof(UnitDetail))]
[JsonSerializable(typeof(JobInfo))]
[JsonSerializable(typeof(ActionRequest))]
[JsonSerializable(typeof(UpdateRequest))]
[JsonSerializable(typeof(LogResult))]
[JsonSerializable(typeof(ErrorResult))]
[JsonSerializable(typeof(EnrollRequest))]
[JsonSerializable(typeof(EnrollResponse))]
public sealed partial class ProtocolJson : JsonSerializerContext;
