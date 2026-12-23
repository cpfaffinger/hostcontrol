using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using HostControl.Hub.Data;
using HostControl.Protocol;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Services;

/// <summary>Who counts as "the same caller" where only the address is known: limits and the log of failed anonymous attempts.</summary>
public static class ClientNetwork
{
    /// <summary>The IPv4 address, or the /64 of an IPv6 address: every host has a whole /64 to choose its addresses from.</summary>
    public static string Of(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    public static string Of(string? address) => Of(IPAddress.TryParse(address, out var ip) ? ip : null);
}

public sealed partial class AuditService(HubDbContext db, IHttpContextAccessor http)
{
    /// <summary>Writes the entry at once.</summary>
    public async Task WriteAsync(string action, bool success, string? server = null, string? unit = null, string? detail = null, string? user = null,
        DateTimeOffset? at = null)
    {
        Add(action, success, server, unit, detail, user, at);
        await db.SaveChangesAsync();
    }

    /// <summary>For what has happened already, where a database error must not become the answer of the request: it is only logged.</summary>
    public async Task TryWriteAsync(string action, bool success, string? server = null, string? unit = null, string? detail = null)
    {
        try
        {
            await WriteAsync(action, success, server, unit, detail);
        }
        catch (Exception ex)
        {
            foreach (var lost in db.ChangeTracker.Entries<AuditEntry>().Where(e => e.State == EntityState.Added).ToList()) lost.State = EntityState.Detached;
            http.HttpContext?.RequestServices.GetService<ILogger<AuditService>>()?
                .LogError(ex, "{Action} of {Server} {Unit} ({Detail}): not written to the audit log", action, server, unit, detail);
        }
    }

    /// <summary>Adds the entry to the context; it is written with the caller's next SaveChanges, together with what it belongs to.</summary>
    public void Add(string action, bool success, string? server = null, string? unit = null, string? detail = null, string? user = null,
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
    }

    // ---- failed attempts of callers who are not signed in ----
    // Anyone on the internet can cause these, at the rate limit's 60 per minute and address. One row each would fill
    // the table and push the real entries out of sight, so they are counted: one row per address, action and hour.

    /// <summary>Actions that <see cref="WriteAnonymousFailureAsync"/> writes.</summary>
    private static readonly List<string> AnonymousActions = ["login", "invite-redeem", "agent-enroll"];
    private static readonly List<string?> AnonymousUsers = ["-", "agent"];
    private static readonly TimeSpan AnonymousKeep = TimeSpan.FromDays(90);
    // With many addresses, one row each would still be too many: the ones above this number share a row.
    private const int AnonymousAddresses = 100;
    private const string OtherAddresses = "weitere Adressen";
    private static readonly SemaphoreSlim AnonymousGate = new(1, 1);

    [GeneratedRegex(@" \((\d+) Versuche in dieser Stunde\)$")]
    private static partial Regex AttemptCount();

    /// <summary>Logs a failed sign-in, code or enrollment (user "-" or "agent"); repeated ones of the hour only raise the number in the first one's detail.</summary>
    public async Task WriteAnonymousFailureAsync(string action, string detail, string user = "-")
    {
        await AnonymousGate.WaitAsync();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var since = now.AddHours(-1);
            var ip = http.HttpContext?.Connection.RemoteIpAddress?.ToString();
            var recent = await db.Audit.Where(a => a.At > since && a.Action == action && a.User == user && !a.Success).OrderBy(a => a.Id).ToListAsync();
            var row = recent.LastOrDefault(a => a.Ip != OtherAddresses && ClientNetwork.Of(a.Ip) == ClientNetwork.Of(ip));
            if (row is null && recent.Count >= AnonymousAddresses) (row, ip) = (recent.LastOrDefault(a => a.Ip == OtherAddresses), OtherAddresses);
            if (row is null)
            {
                db.Audit.Add(new AuditEntry { At = now, Action = action, User = user, Detail = Cut(detail), Ip = ip });
                await RemoveOldAnonymousAsync(now);
            }
            else
            {
                var count = AttemptCount().Match(row.Detail ?? "") is { Success: true } m ? int.Parse(m.Groups[1].Value) : 1;
                row.Detail = $"{Cut(detail)} ({count + 1} Versuche in dieser Stunde)";
            }
            await db.SaveChangesAsync();
        }
        finally
        {
            AnonymousGate.Release();
        }

        static string Cut(string text) => text.Length > 500 ? text[..500] : text;
    }

    /// <summary>Marks failed anonymous attempts older than 90 days for removal. All other entries stay for good.</summary>
    private async Task RemoveOldAnonymousAsync(DateTimeOffset now)
    {
        var before = now - AnonymousKeep;
        // In portions: an old log can hold very many of them.
        db.Audit.RemoveRange(await db.Audit.Where(a => a.At < before && !a.Success && AnonymousActions.Contains(a.Action) && AnonymousUsers.Contains(a.User))
            .OrderBy(a => a.Id).Take(1000).ToListAsync());
    }

    /// <summary>What a caller says its host name is, for the log: letters, digits, dot, hyphen and underscore, at most 255.</summary>
    public static string CleanHostName(string? name) =>
        new string((name ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_').Take(255).ToArray()) is { Length: > 0 } clean ? clean : "?";
}

/// <summary>
/// Remembers which agent jobs have, or will get, their "...-done" audit entry from whoever follows them in the hub
/// (<see cref="JobFollower"/>, ImageService, ComposeService), so that no second one is written.
/// </summary>
public sealed class JobAuditTracker
{
    private const int Limit = 2000;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _audited = new();

    /// <summary>True for the first caller, who then writes the job's entry.</summary>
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
    /// <param name="Role">The role the user really has; not the requested one for a user that existed.</param>
    /// <param name="Existing">The user was there before; only the code is new.</param>
    public sealed record Created(HubUser User, string Code, DateTimeOffset ExpiresAt, string Role, bool Existing)
    {
        /// <summary>For the audit log: a code for an existing admin must not read like a new viewer.</summary>
        public string Describe() => $"{User.UserName} ({(Existing ? "bestehend, " : "")}{Role})";
    }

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
        var existing = user is not null;
        if (user is null)
        {
            user = new HubUser { UserName = userName, DisplayName = userName };
            var result = await users.CreateAsync(user);
            if (!result.Succeeded) throw new InvalidOperationException(string.Join("; ", result.Errors.Select(e => e.Description)));
            await users.AddToRoleAsync(user, roleForNewUser);
        }
        return await NewCodeAsync(user, createdBy, TimeSpan.FromHours(options.Value.InviteHours), existing);
    }

    /// <summary>A short-lived code with which the user signs in a new device and registers a passkey there.</summary>
    public Task<Created> CreateDeviceCodeAsync(HubUser user) =>
        NewCodeAsync(user, user.UserName, TimeSpan.FromMinutes(options.Value.DeviceCodeMinutes), existing: true);

    private async Task<Created> NewCodeAsync(HubUser user, string? createdBy, TimeSpan lifetime, bool existing)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var open in await db.InviteCodes.Where(i => i.UserId == user.Id && i.UsedAt == null && i.ExpiresAt > now).ToListAsync())
            open.ExpiresAt = now;

        var code = Secrets.NewCode();
        var expires = now.Add(lifetime);
        db.InviteCodes.Add(new InviteCode { UserId = user.Id, CodeHash = Secrets.Hash(code), ExpiresAt = expires, CreatedBy = createdBy });
        await db.SaveChangesAsync();
        return new Created(user, code, expires, Roles.Highest(await users.GetRolesAsync(user)), existing);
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

    /// <summary>Length of the database column.</summary>
    public const int MaxAgentUrlLength = 255;

    /// <param name="url">With the "/" at its end.</param>
    public static bool IsValidAgentUrl(string url) =>
        url.Length <= MaxAgentUrlLength + 1 && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" && u.PathAndQuery == "/" && string.IsNullOrEmpty(u.UserInfo)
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
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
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

    /// <summary>How long an agent may repeat its enrollment with the same token and the same key.</summary>
    private static readonly TimeSpan RepeatEnrollment = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Handles POST /api/agent/enroll. Returns null when the token is unknown, used or expired. The agent that used it
    /// may ask again for a few minutes: when the hub's answer got lost on the way, the hub knows the agent's key
    /// already, but the agent knows nothing of the hub.
    /// </summary>
    public async Task<(Server Server, EnrollResponse Response)?> EnrollAsync(EnrollRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Token) || request.Token.Length > 128) return null;
        var hash = Secrets.Hash(request.Token.Trim());
        var now = DateTimeOffset.UtcNow;
        var repeatSince = now - RepeatEnrollment;
        var token = await db.EnrollmentTokens.Include(t => t.Server)
            .FirstOrDefaultAsync(t => t.TokenHash == hash && (t.UsedAt == null && t.ExpiresAt > now || t.UsedAt > repeatSince));
        if (token?.Server is not { } server) return null;

        // Validate the key before accepting it.
        using (var key = Signing.ImportPem(request.AgentPublicKeyPem)) _ = Signing.KeyId(key);

        // Nothing changes: the hub only repeats its answer, and only to whoever has the key it trusts since then.
        if (token.UsedAt is not null)
            return server.AgentPublicKeyPem is { } pinned && Signing.KeyId(pinned) == Signing.KeyId(request.AgentPublicKeyPem) ? (server, await ResponseAsync()) : null;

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
        // A new installation counts its monitor events from 1 again (what is in the log already is not written twice).
        server.MonitorEventId = null;
        await db.SaveChangesAsync();
        return (server, await ResponseAsync());

        async Task<EnrollResponse> ResponseAsync() =>
            new(server.Id.ToString(), server.Name, server.AgentUrl, options.Value.AgentPort, await keys.PublicKeysAsync());
    }

    private static string? Trim(string? value, int max) => value is null ? null : value.Length > max ? value[..max] : value;
}
