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

public sealed record AgentInfo(
    string ServerId,
    string Hostname,
    string Version,
    int ApiVersion,
    string Os,
    string Arch,
    string? DockerVersion,
    long DiskTotalBytes,
    long DiskFreeBytes,
    DateTimeOffset Now,
    // Since API 2. The hub compares the hash with the agent program it ships to decide whether to update.
    string? Revision = null,
    string? BinarySha256 = null);

public sealed record ContainerInfo(
    string Name,
    string State,
    string? Health,
    string Image,
    DateTimeOffset? StartedAt);

public sealed record UnitSummary(
    string Kind,
    string Name,
    string? Hostname,
    // "dev" or "prd" for dockerweb stages, null for compose projects.
    string? Profile,
    string SystemdUnit,
    string UnitEnabled,
    string UnitActive,
    // "running", "partial", "stopped" or "missing".
    string State,
    // "healthy", "unhealthy", "starting" or null when no container has a health check.
    string? Health,
    IReadOnlyList<ContainerInfo> Containers,
    DateTimeOffset? LastBackupAt,
    string? Note);

public sealed record BackupInfo(
    int Slot,
    DateTimeOffset? CreatedAt,
    long DatabaseBytes,
    bool HasDatabase,
    bool HasWebroot);

public sealed record EnvEntry(string Key, string Value, bool Masked);

public sealed record UnitDetail(
    UnitSummary Summary,
    string Path,
    IReadOnlyList<BackupInfo> Backups,
    IReadOnlyList<EnvEntry> Env,
    IReadOnlyList<string> AllowedActions);

public sealed record JobInfo(
    string Id,
    string Kind,
    string Name,
    string Action,
    string State,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    int? ExitCode,
    string Output);

public sealed record ActionRequest(string? Confirm);

/// <summary>
/// Order to replace the agent program with the one the hub ships. The hash is part of the signed request, so
/// the download itself needs no further trust: the agent installs only a file with exactly this SHA-256 (hex).
/// </summary>
public sealed record UpdateRequest(string Sha256);

public sealed record LogResult(string Kind, string Name, int Tail, string Text);

public sealed record ErrorResult(string Error);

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
