using System.Security.Cryptography;
using HostControl.Hub.Data;
using Microsoft.EntityFrameworkCore;

namespace HostControl.Hub.Services;

/// <summary>Who is calling the API: a valid token, its owner and what it may do right now.</summary>
public sealed record ApiCaller(
    Guid TokenId,
    string TokenName,
    string Prefix,
    string UserId,
    string UserName,
    string Role,
    IReadOnlyList<string> GrantedScopes,
    IReadOnlyList<string> Scopes,
    IReadOnlyList<Guid> ServerIds,
    DateTimeOffset? ExpiresAt);

/// <summary>Creates, checks and revokes personal access tokens. Tokens are only managed in the web UI (passkey session), never through the API.</summary>
public sealed class ApiTokenService(HubDbContext db)
{
    public const string TokenPrefix = "hct_";
    private const int PrefixLength = 12;

    /// <summary>The token's last use is written at most this often.</summary>
    private static readonly TimeSpan UsageWriteInterval = TimeSpan.FromMinutes(1);

    public sealed record Created(ApiToken Token, string Secret);

    public enum Failure { None, Unknown, Expired, Revoked }

    public static string NewSecret() =>
        TokenPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// Creates a token for <paramref name="user"/> whose role is <paramref name="role"/>. Throws ArgumentException
    /// with a German message when the input is not acceptable.
    /// </summary>
    public async Task<Created> CreateAsync(HubUser user, string role, string? name, IEnumerable<string> scopes, IEnumerable<Guid> serverIds, TimeSpan? lifetime)
    {
        name = (name ?? "").Trim();
        if (name.Length is < 1 or > 60) throw new ArgumentException("Name: 1-60 Zeichen.");
        // The name appears in the audit log as "user [name]" and on pages: no control characters or brackets.
        if (name.Any(c => char.IsControl(c) || c is '[' or ']' or '|' or '<' or '>'))
            throw new ArgumentException("Name: keine Steuerzeichen und keines von [ ] | < >.");
        var list = scopes.Distinct().ToList();
        if (list.Count == 0) throw new ArgumentException("Mindestens eine Berechtigung auswählen.");
        if (list.FirstOrDefault(s => ApiScopes.Find(s) is null) is { } unknown) throw new ArgumentException($"Unbekannte Berechtigung {unknown}.");
        if (list.FirstOrDefault(s => !ApiScopes.Allows(role, s)) is { } denied)
            throw new ArgumentException($"Die Berechtigung {denied} steht deiner Rolle nicht zu.");
        var servers = serverIds.Distinct().ToList();
        if (servers.Count > 0 && await db.Servers.CountAsync(s => servers.Contains(s.Id)) != servers.Count)
            throw new ArgumentException("Unbekannter Server ausgewählt.");
        // Users and new servers are not tied to a server; a token limited to servers cannot have these scopes.
        if (servers.Count > 0 && list.Any(s => s is ApiScopes.UsersRead or ApiScopes.UsersWrite))
            throw new ArgumentException("Ein auf Server beschränkter Token kann keine Benutzer verwalten.");
        if (lifetime is { } l && (l <= TimeSpan.Zero || l > TimeSpan.FromDays(3660))) throw new ArgumentException("Ungültige Laufzeit.");

        var secret = NewSecret();
        var token = new ApiToken
        {
            UserId = user.Id,
            Name = name,
            TokenHash = Secrets.Hash(secret),
            Prefix = secret[..PrefixLength],
            Scopes = ApiScopes.Join(list),
            ServerIds = servers,
            ExpiresAt = lifetime is { } life ? DateTimeOffset.UtcNow.Add(life) : null,
        };
        db.ApiTokens.Add(token);
        await db.SaveChangesAsync();
        return new Created(token, secret);
    }

    /// <summary>Checks a presented token. On success the caller carries the owner's current role and the effective scopes.</summary>
    public async Task<(ApiCaller? Caller, Failure Failure)> ValidateAsync(string secret, string? ip, CancellationToken ct = default)
    {
        if (!secret.StartsWith(TokenPrefix, StringComparison.Ordinal) || secret.Length is < 20 or > 100) return (null, Failure.Unknown);
        var hash = Secrets.Hash(secret);
        var token = await db.ApiTokens.Include(t => t.User).FirstOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (token?.User is not { } user) return (null, Failure.Unknown);
        var now = DateTimeOffset.UtcNow;
        if (token.RevokedAt is not null) return (null, Failure.Revoked);
        if (token.ExpiresAt is { } exp && exp <= now) return (null, Failure.Expired);

        var role = await RoleOfAsync(db, user.Id, ct);
        var granted = ApiScopes.Parse(token.Scopes);
        if (token.LastUsedAt is null || now - token.LastUsedAt > UsageWriteInterval || token.LastUsedIp != ip)
        {
            token.LastUsedAt = now;
            token.LastUsedIp = ip;
            await db.SaveChangesAsync(ct);
        }
        return (new ApiCaller(token.Id, token.Name, token.Prefix, user.Id, user.UserName ?? "", role, granted,
            ApiScopes.Effective(granted, role), token.ServerIds, token.ExpiresAt), Failure.None);
    }

    /// <summary>Revokes a token of <paramref name="ownerId"/>, or of anyone when it is null (admins).</summary>
    public async Task<ApiToken?> RevokeAsync(Guid id, string? ownerId)
    {
        var token = await db.ApiTokens.Include(t => t.User).FirstOrDefaultAsync(t => t.Id == id && (ownerId == null || t.UserId == ownerId));
        if (token is null || token.RevokedAt is not null) return token;
        token.RevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        return token;
    }

    /// <summary>Tokens of one user, or of all users when <paramref name="ownerId"/> is null; newest first.</summary>
    public Task<List<ApiToken>> ListAsync(string? ownerId) =>
        db.ApiTokens.AsNoTracking().Include(t => t.User)
            .Where(t => ownerId == null || t.UserId == ownerId)
            .OrderByDescending(t => t.CreatedAt).ToListAsync();

    /// <summary>The user's role as stored (highest of several).</summary>
    public static async Task<string> RoleOfAsync(HubDbContext db, string userId, CancellationToken ct = default)
    {
        var names = await (from ur in db.UserRoles join r in db.Roles on ur.RoleId equals r.Id where ur.UserId == userId select r.Name).ToListAsync(ct);
        return names.Contains(Roles.Admin) ? Roles.Admin : names.Contains(Roles.Operator) ? Roles.Operator : Roles.Viewer;
    }
}
