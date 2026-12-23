using Microsoft.AspNetCore.Identity;

namespace HostControl.Hub.Data;

public sealed class HubUser : IdentityUser
{
    public string DisplayName { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>One-time code that lets a user register a passkey (new user or lost device). Only the hash is stored.</summary>
public sealed class InviteCode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    public HubUser? User { get; set; }
    public string CodeHash { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
    public string? CreatedBy { get; set; }
}

public sealed class Server
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string AgentUrl { get; set; } = "";
    /// <summary>Pinned at enrollment; every agent response must be signed with this key.</summary>
    public string? AgentPublicKeyPem { get; set; }
    public string? Hostname { get; set; }
    public string? Os { get; set; }
    public string? Arch { get; set; }
    public string? AgentVersion { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EnrolledAt { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public string? LastError { get; set; }

    /// <summary>
    /// Production server: all its units follow the production rules (like dockerweb stages with profile prd),
    /// API tokens need production:control for actions on them, and agent updates reach it only after a delay.
    /// </summary>
    public bool Production { get; set; }

    /// <summary>Id of the newest monitor event of the agent that is in the audit log (see MonitorRefreshService).</summary>
    public long? MonitorEventId { get; set; }

    public bool IsEnrolled => AgentPublicKeyPem is not null;
}

/// <summary>Single-use token for <c>hostcontrol-agent enroll</c>. Only the hash is stored.</summary>
public sealed class EnrollmentToken
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ServerId { get; set; }
    public Server? Server { get; set; }
    public string TokenHash { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
}

/// <summary>
/// Personal access token for the REST API (/api/v1). Only the SHA-256 is stored. It acts for its owner, with at
/// most the chosen scopes and never more than the owner's current role; deleting the user deletes the tokens.
/// </summary>
public sealed class ApiToken
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    public HubUser? User { get; set; }
    public string Name { get; set; } = "";
    public string TokenHash { get; set; } = "";
    /// <summary>Start of the token (e.g. "hct_AbC123xY"), shown to tell tokens apart; not enough to use it.</summary>
    public string Prefix { get; set; } = "";
    /// <summary>Space-separated scopes, see ApiScopes.</summary>
    public string Scopes { get; set; } = "";
    /// <summary>Servers the token is limited to; empty: all servers.</summary>
    public List<Guid> ServerIds { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public string? LastUsedIp { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }

    public bool IsActive(DateTimeOffset now) => RevokedAt is null && (ExpiresAt is null || ExpiresAt > now);
}

public sealed class AuditEntry
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    public string? User { get; set; }
    public string Action { get; set; } = "";
    public string? Server { get; set; }
    public string? Unit { get; set; }
    public string? Detail { get; set; }
    public bool Success { get; set; }
    public string? Ip { get; set; }
}

/// <summary>
/// One image update of a dockerweb stage (by hand or automatic): the history per server, stage and container. The
/// server is kept by id and name, so the history stays readable after the server was removed.
/// </summary>
public sealed class ImageUpdate
{
    public long Id { get; set; }
    public Guid ServerId { get; set; }
    public string Server { get; set; } = "";
    /// <summary>dockerweb (image update of a stage) or compose (update of a compose project).</summary>
    public string Kind { get; set; } = "dockerweb";
    /// <summary>Stage or project name (unit &lt;Kind&gt;/&lt;Unit&gt;).</summary>
    public string Unit { get; set; } = "";
    public string? Container { get; set; }
    public string? Reference { get; set; }
    public string? FromVersion { get; set; }
    public string? FromDigest { get; set; }
    public string? ToVersion { get; set; }
    public string? ToDigest { get; set; }
    /// <summary>
    /// running while the hub follows the job, then updated, current, rolled-back, rollback-failed, failed or skipped (see
    /// ImageUpdateOutcome; skipped also when an update of "Alle aktualisieren" could not be started); compose also
    /// pending, held and partial (see ComposeUpdateOutcome).
    /// </summary>
    public string Result { get; set; } = "";
    /// <summary>auto (nightly by the hub) or manual.</summary>
    public string Trigger { get; set; } = "";
    public string? User { get; set; }
    public string? JobId { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAt { get; set; }
    public string? Detail { get; set; }

    /// <summary>Nothing to explain: the pages show <see cref="Detail"/> for the other results.</summary>
    public bool Success => Result is "updated" or "current" or "pending" or "running";
}

/// <summary>
/// A setting of the hub made on the settings page (key as in <see cref="HostControl.Hub.Services.HubOptions"/>, e.g.
/// Mail:Host). Secrets are encrypted with ASP.NET Core Data Protection.
/// </summary>
public sealed class HubSetting
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? UpdatedBy { get; set; }
}

/// <summary>The hub's signing key. The private key is encrypted with ASP.NET Core Data Protection.</summary>
public sealed class HubKey
{
    public int Id { get; set; }
    public string PublicKeyPem { get; set; } = "";
    public string ProtectedPrivateKey { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool Active { get; set; }
}
