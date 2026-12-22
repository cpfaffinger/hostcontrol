using HostControl.Hub.Data;
using HostControl.Protocol;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Services;

public sealed class AuditService(HubDbContext db, IHttpContextAccessor http)
{
    public async Task WriteAsync(string action, bool success, string? server = null, string? unit = null, string? detail = null, string? user = null,
        DateTimeOffset? at = null)
    {
        var ctx = http.HttpContext;
        // API calls carry the token name, so a person can tell their own clicks from what a script or agent did.
        user ??= ctx?.User.Identity?.Name is { } name && ctx.User.FindFirst(HostControl.Hub.Api.ApiTokenAuthenticationHandler.TokenNameClaim)?.Value is { } token
            ? $"{name} [{token}]"
            : null;
        db.Audit.Add(new AuditEntry
        {
            At = at ?? DateTimeOffset.UtcNow,
            Action = action,
            Success = success,
            Server = server,
            Unit = unit,
            Detail = detail is { Length: > 2000 } ? detail[..2000] : detail,
            User = user ?? ctx?.User.Identity?.Name,
            Ip = ctx?.Connection.RemoteIpAddress?.ToString(),
        });
        await db.SaveChangesAsync();
    }
}

/// <summary>
/// Remembers which finished agent jobs already have their audit entry. Every browser that watches a job polls
/// it, so this must be shared by all of them (it used to be a per-browser cookie value that also grew forever).
/// </summary>
public sealed class JobAuditTracker
{
    private const int Limit = 2000;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _audited = new();

    /// <summary>True for the first caller that reports this job as finished.</summary>
    public bool TryMarkAudited(Guid serverId, string jobId)
    {
        if (_audited.Count >= Limit)
            foreach (var old in _audited.OrderBy(e => e.Value).Take(Limit / 2).ToList())
                _audited.TryRemove(old.Key, out _);
        return _audited.TryAdd($"{serverId:n}/{jobId}", DateTimeOffset.UtcNow);
    }
}

public sealed class InviteService(HubDbContext db, UserManager<HubUser> users, IOptions<HubOptions> options)
{
    public sealed record Created(HubUser User, string Code, DateTimeOffset ExpiresAt);

    /// <summary>
    /// Creates the user if needed (with <paramref name="roleForNewUser"/>) and a fresh one-time code valid for the invite lifetime;
    /// older unused codes of that user stop working.
    /// </summary>
    public async Task<Created> CreateAsync(string userName, string? createdBy, string roleForNewUser = Roles.Viewer)
    {
        userName = userName.Trim();
        if (userName.Length is < 2 or > 64 || !userName.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '@'))
            throw new ArgumentException("Name: 2-64 Zeichen, Buchstaben (ohne Umlaute), Ziffern, . - _ @");
        if (!Roles.IsValid(roleForNewUser)) throw new ArgumentException("unbekannte Rolle");

        var user = await users.FindByNameAsync(userName);
        if (user is null)
        {
            user = new HubUser { UserName = userName, DisplayName = userName };
            var result = await users.CreateAsync(user);
            if (!result.Succeeded) throw new InvalidOperationException(string.Join("; ", result.Errors.Select(e => e.Description)));
            await users.AddToRoleAsync(user, roleForNewUser);
        }
        return await NewCodeAsync(user, createdBy, TimeSpan.FromHours(options.Value.InviteHours));
    }

    /// <summary>A short-lived code with which the user signs in a new device and registers a passkey there.</summary>
    public Task<Created> CreateDeviceCodeAsync(HubUser user) =>
        NewCodeAsync(user, user.UserName, TimeSpan.FromMinutes(options.Value.DeviceCodeMinutes));

    private async Task<Created> NewCodeAsync(HubUser user, string? createdBy, TimeSpan lifetime)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var open in await db.InviteCodes.Where(i => i.UserId == user.Id && i.UsedAt == null && i.ExpiresAt > now).ToListAsync())
            open.ExpiresAt = now;

        var code = Secrets.NewCode();
        var expires = now.Add(lifetime);
        db.InviteCodes.Add(new InviteCode { UserId = user.Id, CodeHash = Secrets.Hash(code), ExpiresAt = expires, CreatedBy = createdBy });
        await db.SaveChangesAsync();
        return new Created(user, code, expires);
    }

    public async Task<InviteCode?> FindValidAsync(string code)
    {
        var normalized = Secrets.NormalizeCode(code);
        if (normalized.Length != 10) return null;
        var hash = Secrets.Hash(normalized);
        var now = DateTimeOffset.UtcNow;
        return await db.InviteCodes.Include(i => i.User)
            .FirstOrDefaultAsync(i => i.CodeHash == hash && i.UsedAt == null && i.ExpiresAt > now);
    }

    public async Task<InviteCode?> FindValidByIdAsync(Guid id)
    {
        var now = DateTimeOffset.UtcNow;
        return await db.InviteCodes.Include(i => i.User).FirstOrDefaultAsync(i => i.Id == id && i.UsedAt == null && i.ExpiresAt > now);
    }

    /// <summary>Uses up the code; false when another request was faster (one code, one passkey).</summary>
    public async Task<bool> TryMarkUsedAsync(InviteCode invite)
    {
        var now = DateTimeOffset.UtcNow;
        return await db.InviteCodes.Where(i => i.Id == invite.Id && i.UsedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.UsedAt, now)) == 1;
    }
}

public sealed class ServerService(HubDbContext db, HubKeyService keys, IOptions<HubOptions> options)
{
    public static bool IsValidName(string name) =>
        name.Length is >= 1 and <= 63 && char.IsAsciiLetterOrDigit(name[0]) && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    public static bool IsValidAgentUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" && u.PathAndQuery == "/" && string.IsNullOrEmpty(u.UserInfo)
        && string.IsNullOrEmpty(u.Fragment);

    public enum AddRefusal { None, InvalidName, InvalidUrl, Exists }

    public static string NormalizeName(string? name) => (name ?? "").Trim().ToLowerInvariant();

    /// <summary>Trimmed; a valid URL in canonical form (lower-case scheme and host, no default port), as the install script expects it.</summary>
    public static string NormalizeAgentUrl(string? url)
    {
        var s = (url ?? "").Trim().TrimEnd('/');
        return IsValidAgentUrl(s + "/") && Uri.TryCreate(s, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Authority) : s;
    }

    /// <summary>Registers a server (not enrolled yet). Used by the add page, the CLI and the API.</summary>
    public async Task<(Server? Server, AddRefusal Refusal)> AddAsync(string? name, string? agentUrl, bool production = false)
    {
        name = NormalizeName(name);
        agentUrl = NormalizeAgentUrl(agentUrl);
        if (!IsValidName(name)) return (null, AddRefusal.InvalidName);
        if (!IsValidAgentUrl(agentUrl + "/")) return (null, AddRefusal.InvalidUrl);
        if (await db.Servers.AnyAsync(s => s.Name == name)) return (null, AddRefusal.Exists);
        var server = new Server { Name = name, AgentUrl = agentUrl, Production = production };
        db.Servers.Add(server);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Unique name: another request added it in between.
            db.Servers.Remove(server);
            return (null, AddRefusal.Exists);
        }
        return (server, AddRefusal.None);
    }

    /// <summary>
    /// Changes the address the hub calls the agent at (false: not an http(s) URL without path). The host must serve
    /// the same name: <see cref="AgentUrlCommand"/> rewrites its nginx vhost.
    /// </summary>
    public async Task<bool> SetAgentUrlAsync(Server server, string? agentUrl)
    {
        agentUrl = NormalizeAgentUrl(agentUrl);
        if (!IsValidAgentUrl(agentUrl + "/")) return false;
        if (server.AgentUrl == agentUrl) return true;
        server.AgentUrl = agentUrl;
        await db.SaveChangesAsync();
        return true;
    }

    /// <summary>Creates a new single-use enrollment token for the server (older unused tokens stop working).</summary>
    public async Task<(string Token, DateTimeOffset ExpiresAt)> NewEnrollmentTokenAsync(Server server)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var open in await db.EnrollmentTokens.Where(t => t.ServerId == server.Id && t.UsedAt == null && t.ExpiresAt > now).ToListAsync())
            open.ExpiresAt = now;
        var token = Secrets.NewToken();
        var expires = now.AddHours(options.Value.EnrollmentTokenHours);
        db.EnrollmentTokens.Add(new EnrollmentToken { ServerId = server.Id, TokenHash = Secrets.Hash(token), ExpiresAt = expires });
        await db.SaveChangesAsync();
        return (token, expires);
    }

    public string InstallCommand(string token)
    {
        var o = options.Value;
        // The token goes to the script through its environment, not its arguments: "ps" shows every user the
        // command line of the running bash, but the environment only to root.
        return $"curl -fsSL {o.PublicBase}/install/agent.sh | HOSTCONTROL_ENROLL_TOKEN={token} bash -s -- --hub {o.PublicBase}" + TlsOptions();
    }

    /// <summary>
    /// Run as root on an enrolled host after its agent URL changed: stores the new address in the agent's config and
    /// rewrites the nginx vhost for it. Contains no secret; the registration (key) stays.
    /// </summary>
    public string AgentUrlCommand(Server server)
    {
        var o = options.Value;
        return $"curl -fsSL {o.PublicBase}/install/agent.sh | bash -s -- --hub {o.PublicBase} --agent-url {server.AgentUrl}" + TlsOptions();
    }

    private string TlsOptions()
    {
        var o = options.Value;
        return !string.IsNullOrWhiteSpace(o.AgentTlsCert) && !string.IsNullOrWhiteSpace(o.AgentTlsKey)
            ? $" --tls-cert {o.AgentTlsCert} --tls-key {o.AgentTlsKey}"
            : "";
    }

    /// <summary>Handles POST /api/agent/enroll. Returns null when the token is unknown, used or expired.</summary>
    public async Task<(Server Server, EnrollResponse Response)?> EnrollAsync(EnrollRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Token) || request.Token.Length > 128) return null;
        var hash = Secrets.Hash(request.Token.Trim());
        var now = DateTimeOffset.UtcNow;
        var token = await db.EnrollmentTokens.Include(t => t.Server)
            .FirstOrDefaultAsync(t => t.TokenHash == hash && t.UsedAt == null && t.ExpiresAt > now);
        if (token?.Server is not { } server) return null;

        // Validate the key before accepting it.
        using (var key = Signing.ImportPem(request.AgentPublicKeyPem)) _ = Signing.KeyId(key);

        // Claim the token in one statement: of two hosts running the same command at once, only one gets it
        // (otherwise both would believe they are this server and the later key would lock out the other).
        if (await db.EnrollmentTokens.Where(t => t.Id == token.Id && t.UsedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.UsedAt, now)) != 1)
            return null;
        server.AgentPublicKeyPem = request.AgentPublicKeyPem;
        server.Hostname = Trim(request.Hostname, 255);
        server.Os = Trim(request.Os, 255);
        server.Arch = Trim(request.Arch, 32);
        server.AgentVersion = Trim(request.Version, 64);
        server.EnrolledAt = now;
        server.LastError = null;
        await db.SaveChangesAsync();

        var response = new EnrollResponse(server.Id.ToString(), server.Name, server.AgentUrl, options.Value.AgentPort, await keys.PublicKeysAsync());
        return (server, response);
    }

    private static string? Trim(string? value, int max) => value is null ? null : value.Length > max ? value[..max] : value;
}
