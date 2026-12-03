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

/// <summary>The hub's signing key. The private key is encrypted with ASP.NET Core Data Protection.</summary>
public sealed class HubKey
{
    public int Id { get; set; }
    public string PublicKeyPem { get; set; } = "";
    public string ProtectedPrivateKey { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool Active { get; set; }
}
