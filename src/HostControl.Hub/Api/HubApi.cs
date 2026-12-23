using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading.RateLimiting;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Api;

/// <summary>Marks an API endpoint with the scope it needs; read by the scope filter and the OpenAPI document.</summary>
/// <param name="Unrestricted">The call is not about one server, so a token limited to servers cannot make it.</param>
/// <param name="Production">On production units the call also needs production:control (checked by the endpoint).</param>
public sealed record RequiredScope(string Scope, bool Unrestricted = false, bool Production = false);

/// <summary>
/// REST API for scripts and AI agents: everything the web UI can read and do, authorized by personal access
/// tokens (see ApiTokenAuthenticationHandler, ApiScopes). Described by /api/v1/openapi.json and /api/v1/guide.md.
/// </summary>
public static class HubApi
{
    public const string Policy = "api";
    public const string RateLimit = "api";
    public const string Prefix = "/api/v1";

    private const string TagMeta = "Token";
    private const string TagServers = "Servers";
    private const string TagUnits = "Units";
    private const string TagBackups = "Backups";
    private const string TagImages = "Images";
    private const string TagJobs = "Jobs";
    private const string TagAudit = "Audit";
    private const string TagUsers = "Users";

    internal static IResult Error(int status, string message) => Results.Json(new ErrorResult(message), statusCode: status);

    private static ApiUnitMonitor ToApiUnitMonitor(MonitorStatus status, string unit)
    {
        var check = MonitorService.CheckOf(status.Settings, unit);
        return new ApiUnitMonitor(check.Mode, check.Urls, check.AutoRestart, status.Settings.Enabled,
            status.Units.FirstOrDefault(u => u.Unit == unit), status.Events.Where(e => e.Unit == unit).TakeLast(20).ToList());
    }

    private static ApiCaller Caller(HttpContext ctx) =>
        ApiTokenAuthenticationHandler.CallerOf(ctx) ?? throw new InvalidOperationException("API call without token");

    /// <summary>The caller as the audit log names them: "alice [deploy-bot]".</summary>
    private static string UserAndToken(HttpContext ctx) => $"{ctx.User.Identity?.Name} [{Caller(ctx).TokenName}]";

    private static RouteHandlerBuilder Scope(this RouteHandlerBuilder b, string scope, bool unrestricted = false, bool production = false) =>
        b.WithMetadata(new RequiredScope(scope, unrestricted, production)).AddEndpointFilter(async (ctx, next) =>
        {
            var caller = Caller(ctx.HttpContext);
            if (!caller.Scopes.Contains(scope))
                return caller.GrantedScopes.Contains(scope)
                    ? Error(403, $"the token has scope {scope}, but its owner's role ({caller.Role}) no longer allows it")
                    : Error(403, $"the token lacks scope {scope}");
            if (unrestricted && caller.ServerIds.Count > 0)
                return Error(403, "the token is limited to certain servers; this call needs a token for all servers");
            return await next(ctx);
        });

    private static RouteHandlerBuilder Errors(this RouteHandlerBuilder b, params int[] statuses)
    {
        foreach (var status in statuses) b.Produces<ErrorResult>(status);
        return b;
    }

    private static RouteHandlerBuilder Doc(this RouteHandlerBuilder b, string operationId, string tag, string summary, string description) =>
        b.WithName(operationId).WithTags(tag).WithSummary(summary).WithDescription(description);

    /// <summary>Server by name or id; null when unknown or outside the token's servers (both answer 404).</summary>
    private static async Task<Server?> FindServerAsync(HubDbContext db, HttpContext ctx, string key)
    {
        var caller = Caller(ctx);
        var server = Guid.TryParse(key, out var id)
            ? await db.Servers.FirstOrDefaultAsync(s => s.Id == id, ctx.RequestAborted)
            : await db.Servers.FirstOrDefaultAsync(s => s.Name == key.ToLowerInvariant(), ctx.RequestAborted);
        return server is not null && (caller.ServerIds.Count == 0 || caller.ServerIds.Contains(server.Id)) ? server : null;
    }

    /// <summary>
    /// Production protection before a unit action: production units need production:control, and on a production
    /// server the hub enforces confirmation and refuses backup deletion (prd stages are guarded by the agent too).
    /// </summary>
    private static async Task<IResult?> ProductionGuardAsync(HttpContext ctx, AgentClient agents, Server s, string kind, string name, string action, string? confirm)
    {
        var allowed = Caller(ctx).Scopes.Contains(ApiScopes.ProductionControl);
        var production = s.Production;
        if (!production && !allowed)
        {
            // Only the agent knows the stage's profile.
            var unit = await agents.GetAsync(s, UnitPath(kind, name), ProtocolJson.Default.UnitDetail, ctx.RequestAborted);
            if (!unit.Ok || unit.Value is not { } detail) return AgentError(unit);
            production = ProductionRules.IsProduction(s, detail.Summary.Profile);
        }
        if (production && !allowed)
            return Error(403, $"{kind}/{name} is a production unit ({(s.Production ? $"server {s.Name} is marked as production" : "profile prd")}); " +
                              $"the token additionally needs scope {ApiScopes.ProductionControl}");
        return ProductionRules.Check(s, name, action, confirm) switch
        {
            ProductionRules.Refusal.DeleteForbidden => Error(403, $"backups are not deleted on production server {s.Name}"),
            ProductionRules.Refusal.NeedsConfirmation => Error(428, $"'{action}' on production server {s.Name} needs the unit name as confirmation: {{\"confirm\": \"{name}\"}}"),
            _ => null,
        };
    }

    /// <summary>
    /// The server-wide monitor settings apply to every unit: with a production unit among them, changing them needs
    /// production:control - else a token without it could switch its monitoring off.
    /// </summary>
    private static async Task<IResult?> MonitorGuardAsync(HttpContext ctx, UnitCache cache, Server s)
    {
        if (Caller(ctx).Scopes.Contains(ApiScopes.ProductionControl)) return null;
        if (s.Production) return Error(403, $"server {s.Name} is marked as production; changing its monitoring needs scope {ApiScopes.ProductionControl} as well");
        var snapshot = await cache.GetAsync(s.Id, TimeSpan.FromMinutes(1), ctx.RequestAborted);
        if (snapshot.Units is not { } units) return Error(AgentUnavailable, "agent: " + snapshot.Error);
        return units.FirstOrDefault(u => ProductionRules.IsProduction(s, u.Profile)) is { } unit
            ? Error(403, $"the settings also apply to production unit {unit.Kind}/{unit.Name}; changing them needs scope {ApiScopes.ProductionControl} as well")
            : null;
    }

    private static ApiImageUpdate ToApi(ImageUpdate h) =>
        new(h.Id, h.Server, h.Unit, h.Container, h.Reference, h.FromVersion, h.FromDigest, h.ToVersion, h.ToDigest,
            h.Result, h.Trigger, h.User, h.JobId, h.StartedAt, h.FinishedAt, h.Detail, h.Kind);

    private static IResult ServerNotFound(string key) => Error(404, $"server '{key}' not found");

    private static IResult NotEnrolled(Server s) => Error(409, $"server {s.Name} is not enrolled yet (run its install command)");

    /// <summary>
    /// Errors the agent itself answered with (400, 403, 404, 409, 428) keep their status; transport and signature
    /// problems (0 and 502, see <see cref="AgentResult{T}"/>) become 503. Not 502:
    /// Cloudflare replaces a 502 from the origin with its own plain-text page, and the caller loses the JSON error.
    /// </summary>
    private static IResult AgentError<T>(AgentResult<T> r) => r.Status is 400 or 403 or 404 or 409 or 428
        ? Error(r.Status, r.Error ?? $"agent answered {r.Status}")
        : Error(AgentUnavailable, "agent: " + (r.Error ?? $"HTTP {r.Status}"));

    /// <summary>The agent (or Cloudflare for DNS) could not be reached or failed; retry after a few seconds.</summary>
    private const int AgentUnavailable = StatusCodes.Status503ServiceUnavailable;

    private static bool ValidUnit(string kind, string name) => UnitKinds.IsValid(kind) && name.Length is > 0 and <= 128;

    private static string UnitPath(string kind, string name) => $"v1/units/{Uri.EscapeDataString(kind)}/{Uri.EscapeDataString(name)}";

    private static ApiBuild? Build(AgentBuildStatus? s) => s is null ? null : new ApiBuild(s.State, BuildText(s.State), s.Text, s.Revision, s.At);

    private static string BuildText(AgentBuildState state) => state switch
    {
        AgentBuildState.Current => "up to date",
        AgentBuildState.Outdated => "update available",
        AgentBuildState.Updating => "update in progress",
        AgentBuildState.Failed => "last update failed (see detail); order it again with updateAgent",
        AgentBuildState.Unsupported => "agent too old for remote updates: run the install command once on the host (without a token)",
        AgentBuildState.Unreachable => "agent not reachable (see detail)",
        _ => "not checked yet, or the hub ships no agent program for this architecture",
    };

    private static ApiServer ToApi(Server s, AgentUpdater updater) => new(s.Id, s.Name, s.AgentUrl, s.IsEnrolled, s.Production, s.Hostname, s.Os, s.Arch,
        s.AgentVersion, s.CreatedAt, s.EnrolledAt, s.LastSeenAt, s.LastError, Build(updater.StatusOf(s.Id)));

    /// <summary>Services of the API: token authentication, its policy and rate limit, JSON options and the OpenAPI document.</summary>
    public static IServiceCollection AddHubApi(this IServiceCollection services, HubOptions hub)
    {
        services.AddScoped<UserAdminService>();
        services.AddScoped<ApiTokenService>();
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, ApiTokenAuthenticationHandler>(ApiTokenAuthenticationHandler.SchemeName, null);
        // The API accepts tokens only, never the UI session cookie.
        services.AddAuthorization(o => o.AddPolicy(Policy, p => p.AddAuthenticationSchemes(ApiTokenAuthenticationHandler.SchemeName).RequireAuthenticatedUser()));
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // Per client address, not per token: the limiter runs before the token is checked, and random tokens
            // must not open a partition each.
            o.AddPolicy(RateLimit, ctx => RateLimitPartition.GetFixedWindowLimiter(
                ClientNetwork.Of(ctx.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 600, Window = TimeSpan.FromMinutes(1) }));
            o.OnRejected = async (ctx, ct) =>
            {
                if (ctx.HttpContext.Request.Path.StartsWithSegments(Prefix))
                    await ctx.HttpContext.Response.WriteAsJsonAsync(new ErrorResult("rate limit exceeded, retry in a minute"), ProtocolJson.Default.ErrorResult, cancellationToken: ct);
            };
        });
        services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            // Numbers are numbers: the web default also accepts "5", which makes every integer "integer or string" in the schema.
            o.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
            // A field without a default must be there ({} would otherwise mean production: false), and none may be unknown.
            o.SerializerOptions.RespectRequiredConstructorParameters = true;
            o.SerializerOptions.TypeInfoResolver = (o.SerializerOptions.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()).WithAddedModifier(HubErrors.StrictRequests);
        });
        // Input that cannot be read ends in HubErrors, which tells the caller what is wrong; the default is a 400 without a body.
        services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        services.AddOpenApi(ApiOpenApi.DocumentName, o => ApiOpenApi.Configure(o, hub));
        return services;
    }

    /// <summary>Maps the API, its guide and the OpenAPI document.</summary>
    public static void Map(WebApplication app)
    {
        app.MapOpenApi(Prefix + "/openapi.json").AllowAnonymous();
        // Entry points an agent may guess; all lead to the documentation.
        foreach (var path in new[] { "/api", Prefix })
            app.MapGet(path, (IOptions<HubOptions> o) => Results.Ok(ApiDocs.Index(o.Value.PublicBase))).AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/openapi.json", () => Results.Redirect(Prefix + "/openapi.json")).AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/.well-known/openapi.json", () => Results.Redirect(Prefix + "/openapi.json")).AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/docs", () => Results.Redirect(Prefix + "/guide.md")).AllowAnonymous().ExcludeFromDescription();
        app.MapGet(Prefix + "/guide.md", (IOptions<HubOptions> o) => Results.Text(ApiDocs.Guide(o.Value.PublicBase), "text/markdown; charset=utf-8"))
            .AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/llms.txt", (IOptions<HubOptions> o) => Results.Text(ApiDocs.LlmsTxt(o.Value.PublicBase), "text/plain; charset=utf-8"))
            .AllowAnonymous().ExcludeFromDescription();

        var api = app.MapGroup(Prefix).RequireAuthorization(Policy).RequireRateLimiting(RateLimit);
        MapMeta(api);
        MapServers(api);
        MapUnits(api);
        MapBackupsAndJobs(api);
        MapImages(api);
        MapAudit(api);
        MapUsers(api);
    }

    private static void MapMeta(RouteGroupBuilder api)
    {
        api.MapGet("/me", async (HttpContext ctx, HubDbContext db) =>
            {
                var c = Caller(ctx);
                List<string>? servers = null;
                if (c.ServerIds.Count > 0)
                {
                    var ids = c.ServerIds.ToList();
                    servers = await db.Servers.Where(s => ids.Contains(s.Id)).OrderBy(s => s.Name).Select(s => s.Name).ToListAsync();
                }
                return Results.Ok(new ApiMe(c.UserName, c.Role, c.TokenName, c.Prefix, c.Scopes, c.GrantedScopes, servers, c.ExpiresAt));
            })
            .Doc("getMe", TagMeta, "Who am I", "Returns the token's owner, role, usable scopes and server limit. Needs no scope; call it first to learn what the token may do.")
            .Produces<ApiMe>();
    }

    private static void MapServers(RouteGroupBuilder api)
    {
        api.MapGet("/servers", async (HttpContext ctx, HubDbContext db, AgentUpdater updater) =>
            {
                var c = Caller(ctx);
                var ids = c.ServerIds.ToList();
                var list = await db.Servers.AsNoTracking().Where(s => ids.Count == 0 || ids.Contains(s.Id)).OrderBy(s => s.Name).ToListAsync();
                return Results.Ok(list.Select(s => ToApi(s, updater)).ToList());
            })
            .Scope(ApiScopes.ServersRead)
            .Doc("listServers", TagServers, "List servers", "All servers the token may see, with enrollment state, last contact and agent build. Does not contact the agents.")
            .Produces<List<ApiServer>>();

        api.MapPost("/servers", async (ApiAddServerRequest body, HttpContext ctx, ServerService servers, DnsService dns, AuditService audit, AgentUpdater updater) =>
            {
                var (server, refusal) = await servers.AddAsync(body.Name, body.AgentUrl, body.Production == true);
                if (server is null)
                    return refusal switch
                    {
                        ServerService.AddRefusal.InvalidName => Error(400, "name: lower-case letters, digits and '-', at most 63 characters"),
                        ServerService.AddRefusal.InvalidUrl => Error(400, "agentUrl must be an http(s) URL without path, at most 255 characters"),
                        _ => Error(409, $"server {ServerService.NormalizeName(body.Name)} already exists"),
                    };
                await audit.WriteAsync("server-add", true, server: server.Name, detail: server.AgentUrl + (server.Production ? ", production" : ""));
                string? dnsResult = null;
                if (dns.TargetFor(server.Name) is { } target)
                {
                    var host = DnsService.HostOf(server.AgentUrl);
                    var error = await dns.CreateCnameAsync(host, target, ctx.RequestAborted);
                    await audit.WriteAsync("dns-create", error is null, server: server.Name, detail: error ?? $"{host} → {target}");
                    dnsResult = error ?? $"created {host} → {target}";
                }
                var (token, expires) = await servers.NewEnrollmentTokenAsync(server);
                await audit.WriteAsync("server-token", true, server: server.Name);
                return Results.Created($"{Prefix}/servers/{server.Name}", new ApiServerCreated(ToApi(server, updater), servers.InstallCommand(token), expires, dnsResult));
            })
            .Scope(ApiScopes.ServersWrite, unrestricted: true)
            .Doc("addServer", TagServers, "Add a server",
                "Registers a server and returns the install command that installs and enrolls its agent (run it as root on the host within the validity). " +
                "With DNS automation configured, the agent's CNAME record is created too. The server is not enrolled until the command ran.")
            .Produces<ApiServerCreated>(201).Errors(400, 409);

        api.MapGet("/servers/{server}", async ([Description("Server name or id.")] string server, HttpContext ctx, HubDbContext db, AgentUpdater updater) =>
                await FindServerAsync(db, ctx, server) is { } s ? Results.Ok(ToApi(s, updater)) : ServerNotFound(server))
            .Scope(ApiScopes.ServersRead)
            .Doc("getServer", TagServers, "Get a server",
                "Stored data of one server. Does not contact the agent: build is what the hub last learned (see build.checkedAt; the hub checks " +
                "every agent at its start and every 30 minutes, and after updates). getAgentStatus asks the agent live.")
            .Produces<ApiServer>().Errors(404);

        api.MapDelete("/servers/{server}", async ([Description("Server name or id.")] string server,
                [Description("Must be the server's name, as confirmation.")] string? confirm, HttpContext ctx, HubDbContext db, AuditService audit, UnitCache cache) =>
            {
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (s.Production && !Caller(ctx).Scopes.Contains(ApiScopes.ProductionControl))
                    return Error(403, $"removing production server {s.Name} needs scope {ApiScopes.ProductionControl} as well");
                if (confirm?.Trim() != s.Name) return Error(428, $"removing a server needs ?confirm={s.Name}");
                db.Servers.Remove(s);
                await db.SaveChangesAsync();
                cache.Forget(s.Id);
                ctx.RequestServices.GetRequiredService<MonitorService>().Forget(s.Id);
                ctx.RequestServices.GetRequiredService<ImageService>().Forget(s.Id);
                ctx.RequestServices.GetRequiredService<ComposeService>().Forget(s.Id);
                await audit.WriteAsync("server-delete", true, server: s.Name);
                return Results.Ok(new ApiMessage($"server {s.Name} removed from the hub (the agent on the host keeps running until uninstalled)"));
            })
            .Scope(ApiScopes.ServersWrite)
            .Doc("deleteServer", TagServers, "Remove a server",
                "Removes the server from the hub. The agent on the host is not uninstalled and no longer accepted. Needs ?confirm=<server name>, " +
                "and for a production server also scope production:control.")
            .Produces<ApiMessage>().Errors(403, 404, 428);

        api.MapPut("/servers/{server}/production", async ([Description("Server name or id.")] string server, ApiProductionRequest body, HttpContext ctx,
                HubDbContext db, AuditService audit, AgentUpdater updater) =>
            {
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (s.Production && !body.Production && !Caller(ctx).Scopes.Contains(ApiScopes.ProductionControl))
                    return Error(403, $"removing the production mark needs scope {ApiScopes.ProductionControl} as well");
                if (s.Production != body.Production)
                {
                    s.Production = body.Production;
                    await db.SaveChangesAsync();
                    await audit.WriteAsync("server-production", true, server: s.Name, detail: body.Production ? "marked" : "unmarked");
                }
                return Results.Ok(ToApi(s, updater));
            })
            .Scope(ApiScopes.ServersWrite)
            .Doc("setServerProduction", TagServers, "Mark or unmark a production server",
                "On a production server all units follow the production rules (confirmation for stop, restart and restore; no backup deletion), " +
                "API actions on its units need scope production:control, and automatic agent updates reach it only after the other servers. " +
                "Removing the mark also needs production:control.")
            .Produces<ApiServer>().Errors(403, 404);

        api.MapGet("/servers/{server}/monitor", async ([Description("Server name or id.")] string server, HttpContext ctx, HubDbContext db, MonitorService monitors) =>
            {
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (!s.IsEnrolled) return NotEnrolled(s);
                var (status, error) = await monitors.GetAsync(s, ctx.RequestAborted);
                return status is not null ? Results.Ok(status) : Error(503, error!);
            })
            .Scope(ApiScopes.ServersRead)
            .Doc("getMonitor", TagServers, "Monitor settings and state",
                "The agent watches the units of its host itself (also while the hub is down): settings, per unit its check and status " +
                "(ok, failing, restarted, suspended, stopped, busy, off, pending), the latest events, and an older monitoring cron script if one is still installed. " +
                "How a single unit is checked is easier to read and change with getUnitMonitor and setUnitMonitor.")
            .Produces<MonitorStatus>().Errors(404, 409, 503);

        api.MapPut("/servers/{server}/monitor", async ([Description("Server name or id.")] string server, MonitorSettings body, HttpContext ctx, HubDbContext db,
                MonitorService monitors, UnitCache cache) =>
            {
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (!s.IsEnrolled) return NotEnrolled(s);
                if (await MonitorGuardAsync(ctx, cache, s) is { } forbidden) return forbidden;
                if (body.Checks?.Any(c => c is null) == true) return Error(400, "checks must not contain null");
                var (status, error, refused) = await monitors.SaveAsync(s, body, $"{(body.Enabled ? "on" : "off")}, {body.Checks?.Count ?? 0} checks", ctx.RequestAborted);
                return status is not null ? Results.Ok(status) : Error(refused ? 400 : 503, error!);
            })
            .Scope(ApiScopes.ServersWrite)
            .Doc("setMonitor", TagServers, "Change the monitor settings",
                "Replaces all settings (read them with getMonitor first and send them back changed). A unit without its own entry in checks is watched " +
                "by its containers when watchAll is true. When enabled without mailTo, the hub's default recipients are filled in. " +
                "On a server with production units (marked as production, or a stage with profile prd) it also needs scope production:control.")
            .Produces<MonitorStatus>().Errors(400, 403, 404, 409, 503);

        api.MapPost("/servers/{server}/monitor/test-mail", async ([Description("Server name or id.")] string server,
                [Description("Recipient; default: the monitor's mailTo.")] string? to, HttpContext ctx, HubDbContext db, MonitorService monitors) =>
            {
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (!s.IsEnrolled) return NotEnrolled(s);
                var mail = await monitors.TestMailAsync(s, to, ctx.RequestAborted);
                return mail.Ok ? Results.Ok(new ApiMessage(mail.Text)) : Error(mail.Refused ? 400 : AgentUnavailable, mail.Text);
            })
            .Scope(ApiScopes.ServersWrite)
            .Doc("testMonitorMail", TagServers, "Send a test mail from the agent",
                "The agent sends it through the host's sendmail, the same way as its alert mails.")
            .Produces<ApiMessage>().Errors(400, 404, 409, 503);

        api.MapPut("/servers/{server}/agent-url", async ([Description("Server name or id.")] string server, ApiAgentUrlRequest body, HttpContext ctx,
                HubDbContext db, ServerService servers, AuditService audit, UnitCache cache, AgentUpdater updater) =>
            {
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                var old = s.AgentUrl;
                if (!await servers.SetAgentUrlAsync(s, body.AgentUrl))
                    return Error(400, "agentUrl must be an http(s) URL without path, at most 255 characters, e.g. https://web1-agent.example.com");
                if (s.AgentUrl != old)
                {
                    cache.Invalidate(s.Id);
                    await audit.WriteAsync("server-url", true, server: s.Name, detail: $"{old} → {s.AgentUrl}");
                }
                return Results.Ok(new ApiAgentUrlChanged(ToApi(s, updater), s.IsEnrolled ? servers.AgentUrlCommand(s) : null));
            })
            .Scope(ApiScopes.ServersWrite)
            .Doc("setAgentUrl", TagServers, "Change the agent URL",
                "Changes the URL under which the hub calls the agent. The host must serve the new name too: run hostCommand there as root " +
                "(the agent keeps its key), and point the DNS name at the host. Until both are done the agent is unreachable.")
            .Produces<ApiAgentUrlChanged>().Errors(400, 404);

        api.MapGet("/servers/{server}/agent", async ([Description("Server name or id.")] string server, HttpContext ctx, HubDbContext db, AgentClient agents, AgentUpdater updater) =>
            {
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (!s.IsEnrolled) return NotEnrolled(s);
                var r = await agents.GetAsync(s, "v1/info", ProtocolJson.Default.AgentInfo, ctx.RequestAborted);
                if (!r.Ok || r.Value is not { } info)
                {
                    s.LastError = r.Error;
                    await db.SaveChangesAsync();
                    return AgentError(r);
                }
                s.LastSeenAt = DateTimeOffset.UtcNow;
                s.LastError = null;
                s.AgentVersion = info.Version;
                s.Arch = info.Arch;
                s.Hostname = info.Hostname;
                await db.SaveChangesAsync();
                var build = updater.Observe(s, info);
                // + 0.0 turns a rounded -0 into 0.
                return Results.Ok(new ApiAgentStatus(info, Build(build)!, Math.Round((info.Now - DateTimeOffset.UtcNow).TotalSeconds, 1) + 0.0));
            })
            .Scope(ApiScopes.ServersRead)
            .Doc("getAgentStatus", TagServers, "Check the agent live",
                "Calls the agent: host name, versions, docker, disk space, clock skew and whether its build is current.")
            .Produces<ApiAgentStatus>().Errors(404, 409, 503);

        api.MapPost("/servers/{server}/agent/update", async ([Description("Server name or id.")] string server,
                [Description("Seconds to wait for the update to finish (0-60, default 0)."), Range(0, 60)] int? wait, HttpContext ctx, HubDbContext db, AgentUpdater updater) =>
            {
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (!s.IsEnrolled) return NotEnrolled(s);
                var run = updater.StartUpdate(s.Id, UserAndToken(ctx));
                // Below the 90 s after which the proxy in front of the hub gives up (like getJob).
                var seconds = Math.Clamp(wait ?? 0, 0, 60);
                if (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(seconds), ctx.RequestAborted)) == run)
                    return Results.Ok(Build(await run));
                return Results.Json(Build(updater.StatusOf(s.Id)), statusCode: 202);
            })
            .Scope(ApiScopes.ServersWrite)
            .Doc("updateAgent", TagServers, "Update the agent",
                "Brings the agent to the build this hub ships (no-op when current). Answers 200 with the final build state when it finished within " +
                "'wait' seconds, else 202 while it goes on; then poll getServer and read build.state (updating → current or failed).")
            .Produces<ApiBuild>().Produces<ApiBuild>(202).Errors(404, 409);

        api.MapPost("/servers/{server}/install-command", async ([Description("Server name or id.")] string server, HttpContext ctx, HubDbContext db,
                ServerService servers, AuditService audit) =>
            {
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                var (token, expires) = await servers.NewEnrollmentTokenAsync(s);
                await audit.WriteAsync("server-token", true, server: s.Name);
                return Results.Ok(new ApiInstallCommand(servers.InstallCommand(token), expires));
            })
            .Scope(ApiScopes.ServersWrite)
            .Doc("createInstallCommand", TagServers, "New install command",
                "Creates a new single-use enrollment token and returns the install command (older unused ones stop working). " +
                "Running it on an enrolled host replaces the agent key. To only update an enrolled agent, use updateAgent.")
            .Produces<ApiInstallCommand>().Errors(404);

        api.MapPost("/servers/{server}/dns", async ([Description("Server name or id.")] string server, HttpContext ctx, HubDbContext db, DnsService dns, AuditService audit) =>
            {
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (dns.TargetFor(s.Name) is not { } target) return Error(409, "DNS automation is not configured on this hub");
                var host = DnsService.HostOf(s.AgentUrl);
                var error = await dns.CreateCnameAsync(host, target, ctx.RequestAborted);
                await audit.WriteAsync("dns-create", error is null, server: s.Name, detail: error ?? $"{host} → {target}");
                return error is null ? Results.Ok(new ApiMessage($"created {host} → {target}")) : Error(AgentUnavailable, "DNS: " + error);
            })
            .Scope(ApiScopes.ServersWrite)
            .Doc("createDnsRecord", TagServers, "Create the agent DNS record", "Creates the proxied CNAME of the agent host name at Cloudflare.")
            .Produces<ApiMessage>().Errors(404, 409, 503);
    }

    private static void MapUnits(RouteGroupBuilder api)
    {
        api.MapGet("/units", async ([Description("Oldest list to accept, in seconds (0-300, default 15). The hub keeps the lists of all servers and refreshes them every minute; 0 asks every agent now."), Range(0, 300)] int? maxAge,
                HttpContext ctx, HubDbContext db, UnitCache cache) =>
            {
                var c = Caller(ctx);
                var ids = c.ServerIds.ToList();
                var servers = await db.Servers.AsNoTracking().Where(s => ids.Count == 0 || ids.Contains(s.Id)).OrderBy(s => s.Name).ToListAsync();
                var age = TimeSpan.FromSeconds(Math.Clamp(maxAge ?? 15, 0, 300));
                var rows = await Task.WhenAll(servers.Select(async s =>
                {
                    if (!s.IsEnrolled) return new ApiServerUnits(s.Name, s.Id, null, "not enrolled yet", null);
                    var snapshot = await cache.GetAsync(s.Id, age, ctx.RequestAborted);
                    return new ApiServerUnits(s.Name, s.Id, snapshot.Units, snapshot.Error, snapshot.FetchedAt);
                }));
                return Results.Ok(rows);
            })
            .Scope(ApiScopes.UnitsRead)
            .Doc("listAllUnits", TagUnits, "List units of all servers",
                "The units of every server in one call, from the hub's lists (at most maxAge seconds old, see fetchedAt); older lists are fetched from " +
                "all agents at once (at most 8 s each). A server whose agent did not answer has units = null and an error. Best first call to get an overview; " +
                "for the exact current state of one unit use getUnit.")
            .Produces<ApiServerUnits[]>();

        api.MapGet("/servers/{server}/units", async ([Description("Server name or id.")] string server, HttpContext ctx, HubDbContext db, UnitCache cache) =>
            {
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (!s.IsEnrolled) return NotEnrolled(s);
                // Live: a list fetched after this request arrived (the hub keeps it for the overview too).
                var snapshot = await cache.GetAsync(s.Id, TimeSpan.Zero, ctx.RequestAborted);
                return snapshot.Units is { } units ? Results.Ok(units) : Error(AgentUnavailable, "agent: " + snapshot.Error);
            })
            .Scope(ApiScopes.UnitsRead)
            .Doc("listUnits", TagUnits, "List units of a server", "Dockerweb stages and compose projects on the server with state, health and containers.")
            .Produces<List<UnitSummary>>().Errors(404, 409, 503);

        api.MapGet("/servers/{server}/units/{kind}/{name}", async ([Description("Server name or id.")] string server,
                [Description("dockerweb or compose.")] string kind, [Description("Unit name.")] string name, HttpContext ctx, HubDbContext db, AgentClient agents) =>
            {
                if (!ValidUnit(kind, name)) return Error(404, "unknown unit kind (dockerweb or compose)");
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (!s.IsEnrolled) return NotEnrolled(s);
                var r = await agents.GetAsync(s, UnitPath(kind, name), ProtocolJson.Default.UnitDetail, ctx.RequestAborted);
                return r.Ok ? Results.Ok(r.Value) : AgentError(r);
            })
            .Scope(ApiScopes.UnitsRead)
            .Doc("getUnit", TagUnits, "Get a unit",
                "State, containers, backups (slots 0-9), environment (secrets masked) and allowedActions: the actions the agent permits for this unit. " +
                "Production units (profile prd) refuse backup deletion and need confirmation for stop, restart and restore.")
            .Produces<UnitDetail>().Errors(404, 409, 503);

        api.MapGet("/servers/{server}/units/{kind}/{name}/logs", async ([Description("Server name or id.")] string server,
                [Description("dockerweb or compose.")] string kind, [Description("Unit name.")] string name,
                [Description("Number of last lines per container (10-5000, default 200)."), Range(10, 5000)] int? tail, HttpContext ctx, HubDbContext db, AgentClient agents) =>
            {
                if (!ValidUnit(kind, name)) return Error(404, "unknown unit kind (dockerweb or compose)");
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (!s.IsEnrolled) return NotEnrolled(s);
                var t = Math.Clamp(tail ?? 200, 10, 5000);
                var r = await agents.GetAsync(s, $"{UnitPath(kind, name)}/logs?tail={t}", ProtocolJson.Default.LogResult, ctx.RequestAborted);
                return r.Ok ? Results.Ok(r.Value) : AgentError(r);
            })
            .Scope(ApiScopes.LogsRead)
            .Doc("getUnitLogs", TagUnits, "Read container logs", "The last lines of the unit's container logs (docker compose logs), as one text.")
            .Produces<LogResult>().Errors(404, 409, 503);

        api.MapGet("/servers/{server}/units/{kind}/{name}/monitor", async ([Description("Server name or id.")] string server,
                [Description("dockerweb or compose.")] string kind, [Description("Unit name.")] string name, HttpContext ctx, HubDbContext db, MonitorService monitors,
                AgentClient agents) =>
            {
                if (!ValidUnit(kind, name)) return Error(404, "unknown unit kind (dockerweb or compose)");
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (!s.IsEnrolled) return NotEnrolled(s);
                var (status, error) = await monitors.GetAsync(s, ctx.RequestAborted);
                if (status is null) return Error(503, error!);
                // A unit the monitor has not seen yet, or a typo: only the agent knows.
                if (status.Units.All(u => u.Unit != $"{kind}/{name}")
                    && await agents.GetAsync(s, UnitPath(kind, name), ProtocolJson.Default.UnitDetail, ctx.RequestAborted) is { Ok: false } unknown) return AgentError(unknown);
                return Results.Ok(ToApiUnitMonitor(status, $"{kind}/{name}"));
            })
            .Scope(ApiScopes.UnitsRead)
            .Doc("getUnitMonitor", TagUnits, "How a unit is watched",
                "The unit's check (containers, url or off), automatic restart, what the agent last found and the unit's latest events. " +
                "Interval, restart limit and mail recipients apply to all units of the server (getMonitor).")
            .Produces<ApiUnitMonitor>().Errors(404, 409, 503);

        api.MapPut("/servers/{server}/units/{kind}/{name}/monitor", async ([Description("Server name or id.")] string server,
                [Description("dockerweb or compose.")] string kind, [Description("Unit name.")] string name, ApiUnitMonitorRequest body,
                HttpContext ctx, HubDbContext db, MonitorService monitors, AgentClient agents) =>
            {
                if (!ValidUnit(kind, name)) return Error(404, "unknown unit kind (dockerweb or compose)");
                if (body.Mode is not ("containers" or "url" or "off")) return Error(400, "mode must be containers, url or off");
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (!s.IsEnrolled) return NotEnrolled(s);
                var unit = $"{kind}/{name}";
                // The agent would store a check for any name, and a misspelled unit would look watched.
                var found = await agents.GetAsync(s, UnitPath(kind, name), ProtocolJson.Default.UnitDetail, ctx.RequestAborted);
                var gone = found.Status == StatusCodes.Status404NotFound;
                if (!found.Ok && !(gone && body.Mode == "off")) return AgentError(found);
                if (ProductionRules.IsProduction(s, found.Value?.Summary.Profile) && !Caller(ctx).Scopes.Contains(ApiScopes.ProductionControl))
                    return Error(403, $"{unit} is a production unit; changing its monitoring needs scope {ApiScopes.ProductionControl} as well");
                var saved = gone
                    ? await monitors.RemoveCheckAsync(s, unit, ctx.RequestAborted)
                    : await monitors.SaveUnitAsync(s, unit, new MonitorService.UnitCheck(body.Mode, body.Urls ?? [], body.AutoRestart), ctx.RequestAborted);
                if (saved.Status is { } status) return Results.Ok(ToApiUnitMonitor(status, unit));
                return Error(!saved.Refused ? AgentUnavailable : gone ? 404 : 400, saved.Error ?? "agent not reachable");
            })
            .Scope(ApiScopes.ServersWrite, production: true)
            .Doc("setUnitMonitor", TagUnits, "Change how a unit is watched",
                "Sets the unit's check; the other units and the server-wide values stay. Mode url needs at least one URL. " +
                "404 for a unit the server does not have; mode off still removes the check that such a unit left behind.")
            .Produces<ApiUnitMonitor>().Errors(400, 403, 404, 409, 503);

        foreach (var action in new[] { "start", "stop", "restart" })
        {
            api.MapPost($"/servers/{{server}}/units/{{kind}}/{{name}}/{action}", async ([Description("Server name or id.")] string server,
                    [Description("dockerweb or compose.")] string kind, [Description("Unit name.")] string name, [FromBody] ActionRequest? body,
                    HttpContext ctx, HubDbContext db, AgentClient agents, AuditService audit, UnitCache cache, JobFollower jobs) =>
                {
                    if (!ValidUnit(kind, name)) return Error(404, "unknown unit kind (dockerweb or compose)");
                    if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                    if (!s.IsEnrolled) return NotEnrolled(s);
                    if (await ProductionGuardAsync(ctx, agents, s, kind, name, action, body?.Confirm) is { } refused) return refused;
                    var r = await agents.SendAsync(s, HttpMethod.Post, $"{UnitPath(kind, name)}/{action}", new ActionRequest(body?.Confirm?.Trim()),
                        ProtocolJson.Default.JobInfo, ctx.RequestAborted);
                    return await JobStartedAsync(ctx, audit, cache, jobs, s, kind, name, action, r);
                })
                .Scope(ApiScopes.UnitsControl, production: true)
                .Doc(action + "Unit", TagUnits, $"{char.ToUpperInvariant(action[0])}{action[1..]} a unit",
                    $"Starts a '{action}' job on the agent and answers 202 with it at once; follow it with getJob (use ?wait=). " +
                    "On production units (server marked as production, or profile prd) stop and restart need {\"confirm\": \"<unit name>\"} in the body, otherwise 428. " +
                    "409: another job of the unit is still running.")
                .Accepts<ActionRequest>(isOptional: true, "application/json")
                .Produces<JobInfo>(202).Errors(403, 404, 409, 428, 503);
        }
    }

    private static void MapBackupsAndJobs(RouteGroupBuilder api)
    {
        foreach (var (op, scope, doc) in new[]
                 {
                     ("save", ApiScopes.BackupsWrite,
                         "Saves the unit's database and webroot into the slot. A backup in it is replaced, unless the body has {\"overwrite\": false}: then 409."),
                     ("restore", ApiScopes.BackupsRestore,
                         "Restores the slot into the unit: overwrites its database and files. Always needs {\"confirm\": \"<unit name>\"} in the body, otherwise 428."),
                 })
        {
            api.MapPost($"/servers/{{server}}/units/{{kind}}/{{name}}/backups/{{slot:int}}/{op}", async ([Description("Server name or id.")] string server,
                    [Description("dockerweb or compose.")] string kind, [Description("Unit name.")] string name, [Description("Backup slot 0-9."), Range(0, 9)] int slot,
                    [FromBody] ActionRequest? body, HttpContext ctx, HubDbContext db, AgentClient agents, AuditService audit, UnitCache cache, JobFollower jobs) =>
                {
                    if (!ValidUnit(kind, name)) return Error(404, "unknown unit kind (dockerweb or compose)");
                    if (slot is < 0 or > 9) return Error(400, "backup slot must be 0-9");
                    if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                    if (!s.IsEnrolled) return NotEnrolled(s);
                    if (await ProductionGuardAsync(ctx, agents, s, kind, name, $"backup-{op}", body?.Confirm) is { } refused) return refused;
                    var overwrite = op == "save" ? body?.Overwrite : null;
                    if (overwrite == false)
                    {
                        // The agent refuses too, also when the slot is filled this very moment - but an older agent does not know the field and would overwrite.
                        var unit = await agents.GetAsync(s, UnitPath(kind, name), ProtocolJson.Default.UnitDetail, ctx.RequestAborted);
                        if (!unit.Ok || unit.Value is not { } detail) return AgentError(unit);
                        if (detail.Backups.Any(b => b.Slot == slot)) return Error(409, $"slot {slot} already holds a backup (\"overwrite\": false)");
                    }
                    var r = await agents.SendAsync(s, HttpMethod.Post, $"{UnitPath(kind, name)}/backups/{slot}/{op}", new ActionRequest(body?.Confirm?.Trim(), overwrite),
                        ProtocolJson.Default.JobInfo, ctx.RequestAborted);
                    return await JobStartedAsync(ctx, audit, cache, jobs, s, kind, name, $"backup-{op} {slot}", r);
                })
                .Scope(scope, production: true)
                .Doc(op == "save" ? "saveBackup" : "restoreBackup", TagBackups, op == "save" ? "Save a backup" : "Restore a backup",
                    doc + " Dockerweb stages only. Answers 202 with the job; follow it with getJob. 409: another job of the unit is still running.")
                .Accepts<ActionRequest>(isOptional: true, "application/json")
                .Produces<JobInfo>(202).Errors(400, 403, 404, 409, 428, 503);
        }

        api.MapDelete("/servers/{server}/units/{kind}/{name}/backups/{slot:int}", async ([Description("Server name or id.")] string server,
                [Description("dockerweb or compose.")] string kind, [Description("Unit name.")] string name, [Description("Backup slot 0-9."), Range(0, 9)] int slot,
                HttpContext ctx, HubDbContext db, AgentClient agents, AuditService audit, UnitCache cache) =>
            {
                if (!ValidUnit(kind, name)) return Error(404, "unknown unit kind (dockerweb or compose)");
                if (slot is < 0 or > 9) return Error(400, "backup slot must be 0-9");
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (!s.IsEnrolled) return NotEnrolled(s);
                if (await ProductionGuardAsync(ctx, agents, s, kind, name, "backup-delete", null) is { } refused) return refused;
                var r = await agents.SendAsync(s, HttpMethod.Delete, $"{UnitPath(kind, name)}/backups/{slot}", null, ProtocolJson.Default.ErrorResult, ctx.RequestAborted);
                await audit.WriteAsync($"backup-delete {slot}", r.Ok, server: s.Name, unit: $"{kind}/{name}", detail: r.Ok ? r.Value?.Error : r.Error);
                cache.Invalidate(s.Id);
                return r.Ok ? Results.Ok(new ApiMessage(r.Value?.Error ?? "deleted")) : AgentError(r);
            })
            .Scope(ApiScopes.BackupsWrite, production: true)
            .Doc("deleteBackup", TagBackups, "Delete a backup",
                "Deletes the files of the slot. Refused (403) on production units and (409) while a job of the unit runs.")
            .Produces<ApiMessage>().Errors(400, 403, 404, 409, 503);

        api.MapGet("/servers/{server}/jobs/{jobId}", async ([Description("Server name or id.")] string server,
                [Description("Job id from the 202 answer of an action.")] string jobId,
                [Description("Seconds to wait while the job is running (0-60, default 0): answers as soon as it has finished."), Range(0, 60)] int? wait,
                HttpContext ctx, HubDbContext db, AgentClient agents, UnitCache cache) =>
            {
                if (jobId is not { Length: 32 } || !jobId.All(char.IsAsciiHexDigit)) return Error(400, "job id must be 32 hex characters");
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (!s.IsEnrolled) return NotEnrolled(s);
                var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(wait ?? 0, 0, 60));
                while (true)
                {
                    var r = await agents.GetAsync(s, $"v1/jobs/{jobId}", ProtocolJson.Default.JobInfo, ctx.RequestAborted);
                    if (!r.Ok || r.Value is not { } job) return AgentError(r);
                    if (job.State != JobStates.Running)
                    {
                        // The caller looks at the units next. (The log entry is written by JobFollower, with the user who started the job.)
                        cache.Invalidate(s.Id);
                        return Results.Ok(job);
                    }
                    if (DateTimeOffset.UtcNow >= deadline) return Results.Ok(job);
                    await Task.Delay(TimeSpan.FromSeconds(1), ctx.RequestAborted);
                }
            })
            .Scope(ApiScopes.UnitsRead)
            .Doc("getJob", TagJobs, "Get a job",
                "State (running, succeeded, failed), exit code and output of a job. Finished jobs are kept for 24 h; a job is gone (404) after an agent restart.")
            .Produces<JobInfo>().Errors(400, 404, 409, 503);
    }

    private static async Task<IResult> JobStartedAsync(HttpContext ctx, AuditService audit, UnitCache cache, JobFollower jobs, Server s, string kind, string name,
        string action, AgentResult<JobInfo> r)
    {
        cache.Invalidate(s.Id);
        if (!r.Ok || r.Value is not { } job)
        {
            await audit.WriteAsync(action, false, server: s.Name, unit: $"{kind}/{name}", detail: r.Error);
            return AgentError(r);
        }
        // The agent works on it already: it is followed, and the caller gets its id, also when the database does not take the entry.
        jobs.Follow(s, job, UserAndToken(ctx));
        await audit.TryWriteAsync(action, true, server: s.Name, unit: $"{kind}/{name}", detail: $"job {job.Id}");
        return Results.Json(job, statusCode: 202);
    }

    private static void MapImages(RouteGroupBuilder api)
    {
        api.MapGet("/servers/{server}/images", async ([Description("Server name or id.")] string server,
                [Description("Seconds the hub may answer from its last look (0-3600, default 60; 0 asks agent and registry now)."), Range(0, 3600)] int? maxAge,
                HttpContext ctx, HubDbContext db, AgentClient agents, ImageService images) =>
            {
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (!s.IsEnrolled) return NotEnrolled(s);
                var state = await images.GetAsync(s, agents, TimeSpan.FromSeconds(Math.Clamp(maxAge ?? 60, 0, 3600)), ctx.RequestAborted);
                if (state.Stages is null) return Error(AgentUnavailable, "agent: " + state.Error);
                var now = DateTimeOffset.UtcNow;
                return Results.Ok(new ApiServerImages(s.Name, state.Stages.Select(x => new ApiStageImage(x.Stage.Name, x.Stage.Container, x.Stage.Reference, x.State,
                    x.Stage.Version, x.Stage.Digest, x.Stage.Created, x.Latest?.Version, x.Latest?.Digest, x.Latest?.Created, x.Stage.Profile, x.Stage.AutoUpdate,
                    images.IsRunning(s.Id, x.Stage.Name), images.AutoHold(s, x, now), x.State is "unknown" or "missing" ? x.Text : null)).ToList(),
                    state.Legacy, state.FetchedAt, state.Error));
            })
            .Scope(ApiScopes.UnitsRead)
            .Doc("listImages", TagImages, "Image state of the dockerweb stages",
                "For every dockerweb stage: the image it runs (version, digest, build time) and the newest build of its tag in the registry. " +
                "state update means a newer build exists; autoHold says why the nightly run does not apply it yet (production delay, failed before, DOCKERWEB_AUTOUPDATE=0).")
            .Produces<ApiServerImages>().Errors(404, 409, 503);

        api.MapPost("/servers/{server}/units/{kind}/{name}/image-update", async ([Description("Server name or id.")] string server,
                [Description("dockerweb (compose projects have no image updates).")] string kind, [Description("Stage name.")] string name, [FromBody] ActionRequest? body,
                HttpContext ctx, HubDbContext db, AgentClient agents, ImageService images) =>
            {
                if (!ValidUnit(kind, name)) return Error(404, "unknown unit kind (dockerweb or compose)");
                if (kind != UnitKinds.Dockerweb) return Error(400, "image updates are for dockerweb stages only");
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (!s.IsEnrolled) return NotEnrolled(s);
                if (await ProductionGuardAsync(ctx, agents, s, kind, name, "image-update", body?.Confirm) is { } refused) return refused;
                var (started, error, status) = await images.StartAsync(s, name, "manual", UserAndToken(ctx),
                    body?.Confirm, agents, ctx.RequestAborted);
                if (started is null)
                    return status is 400 or 403 or 404 or 409 or 428 ? Error(status, error ?? "refused") : Error(AgentUnavailable, "agent: " + error);
                return Results.Json(started.Job, statusCode: 202);
            })
            .Scope(ApiScopes.UnitsControl, production: true)
            .Doc("updateImage", TagImages, "Update the image of a stage",
                "Starts an image-update job and answers 202 with it: the agent pulls the stage's tag, recreates the container if the image changed and waits " +
                "until it is healthy; otherwise it puts the old image back (result rolled-back, or rollback-failed when that did not work either). The last output line of the job is " +
                "\"[hostcontrol-result] {json}\" with the outcome; the hub also writes it to the history (listImageUpdates). " +
                "Production units need {\"confirm\": \"<unit name>\"}, otherwise 428. 409: a job of the stage is running.")
            .Accepts<ActionRequest>(isOptional: true, "application/json")
            .Produces<JobInfo>(202).Errors(400, 403, 404, 409, 428, 503);

        api.MapGet("/servers/{server}/compose", async ([Description("Server name or id.")] string server,
                [Description("Seconds the hub may answer from its last look (0-3600, default 60; 0 asks the agent now)."), Range(0, 3600)] int? maxAge,
                HttpContext ctx, HubDbContext db, AgentClient agents, ComposeService compose) =>
            {
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (!s.IsEnrolled) return NotEnrolled(s);
                var state = await compose.GetAsync(s, agents, TimeSpan.FromSeconds(Math.Clamp(maxAge ?? 60, 0, 3600)), ctx.RequestAborted);
                if (state.Projects is null) return Error(AgentUnavailable, "agent: " + state.Error);
                var recent = await db.ImageUpdates.AsNoTracking().Where(h => h.ServerId == s.Id && h.Kind == UnitKinds.Compose && h.Result != "running")
                    .OrderByDescending(h => h.StartedAt).Take(500).ToListAsync(ctx.RequestAborted);
                var last = new Dictionary<string, ImageUpdate>(StringComparer.Ordinal);
                foreach (var h in recent) last.TryAdd(h.Unit, h);
                return Results.Ok(new ApiServerCompose(s.Name, state.Projects.Select(p => new ApiComposeProject(p.Name, p.State, p.AutoUpdate,
                    compose.IsRunning(s.Id, p.Name), p.Services, last.GetValueOrDefault(p.Name) is { } h ? ToApi(h) : null)).ToList(),
                    state.Legacy, state.FetchedAt, state.Error));
            })
            .Scope(ApiScopes.UnitsRead)
            .Doc("listCompose", TagImages, "Image state of the compose projects",
                "For every compose project: what each container runs, whether its image reference points at a newer image on the host (outdated: pulled or built " +
                "but not applied) and the last update or check. Whether the registry or a build has something new is only known after a check (updateCompose with check=true).")
            .Produces<ApiServerCompose>().Errors(404, 409, 503);

        api.MapPost("/servers/{server}/units/{kind}/{name}/compose-update", async ([Description("Server name or id.")] string server,
                [Description("compose.")] string kind, [Description("Project name.")] string name,
                [Description("true: only pull and build (result pending when something is new), recreate nothing.")] bool? check, [FromBody] ActionRequest? body,
                HttpContext ctx, HubDbContext db, AgentClient agents, ComposeService compose) =>
            {
                if (!ValidUnit(kind, name)) return Error(404, "unknown unit kind (dockerweb or compose)");
                if (kind != UnitKinds.Compose) return Error(400, "compose updates are for compose projects; dockerweb stages use image-update");
                if (await FindServerAsync(db, ctx, server) is not { } s) return ServerNotFound(server);
                if (!s.IsEnrolled) return NotEnrolled(s);
                // A check too: it pulls and builds on the production host.
                if (await ProductionGuardAsync(ctx, agents, s, kind, name, "compose-update", body?.Confirm) is { } refused) return refused;
                var (started, error, status) = await compose.StartAsync(s, name, check != true, "manual", UserAndToken(ctx),
                    body?.Confirm, agents, ctx.RequestAborted);
                if (started is null)
                    return status is 400 or 403 or 404 or 409 or 428 ? Error(status, error ?? "refused") : Error(AgentUnavailable, "agent: " + error);
                return Results.Json(started.Job, statusCode: 202);
            })
            .Scope(ApiScopes.UnitsControl, production: true)
            .Doc("updateCompose", TagImages, "Update a compose project",
                "Starts a compose-update job and answers 202 with it: the agent pulls the project's images, builds services with a build: section " +
                "(with fresh base images), recreates only the containers whose image changed and waits until they are healthy; otherwise it puts the old " +
                "images back (result rolled-back, or rollback-failed when that did not work either). With check=true it only pulls and builds. The last output line of the job is " +
                "\"[hostcontrol-compose] {json}\" with the outcome; the hub also writes it to the history (listImageUpdates, kind compose). " +
                "Production servers need {\"confirm\": \"<project name>\"} for an update and for a check, otherwise 428. 409: a job of the project is running.")
            .Accepts<ActionRequest>(isOptional: true, "application/json")
            .Produces<JobInfo>(202).Errors(400, 403, 404, 409, 428, 503);

        api.MapGet("/image-updates", async ([Description("Only this server (name).")] string? server,
                [Description("Only this unit: name, or kind/name.")] string? unit,
                [Description("Only dockerweb or compose.")] string? kind,
                [Description("Number of entries (1-500, default 50)."), Range(1, 500)] int? limit,
                [Description("Only entries with a smaller id (paging).")] long? before, HttpContext ctx, HubDbContext db) =>
            {
                var c = Caller(ctx);
                var q = db.ImageUpdates.AsNoTracking();
                if (c.ServerIds.Count > 0)
                {
                    var ids = c.ServerIds.ToList();
                    q = q.Where(h => ids.Contains(h.ServerId));
                }
                if (!string.IsNullOrWhiteSpace(server)) q = q.Where(h => h.Server == server.Trim().ToLowerInvariant());
                var k = kind?.Trim();
                if (!string.IsNullOrWhiteSpace(unit))
                {
                    var u = unit.Trim();
                    var slash = u.IndexOf('/');
                    if (slash > 0 && UnitKinds.IsValid(u[..slash])) (k, u) = (u[..slash], u[(slash + 1)..]);
                    q = q.Where(h => h.Unit == u);
                }
                if (!string.IsNullOrEmpty(k)) q = q.Where(h => h.Kind == k);
                if (before is { } b) q = q.Where(h => h.Id < b);
                var list = await q.OrderByDescending(h => h.Id).Take(Math.Clamp(limit ?? 50, 1, 500)).ToListAsync(ctx.RequestAborted);
                return Results.Ok(list.Select(ToApi).ToList());
            })
            .Scope(ApiScopes.UnitsRead)
            .Doc("listImageUpdates", TagImages, "History of image and compose updates",
                "Newest first: every image update of a stage and every update or check of a compose project, by hand or automatic (trigger auto), " +
                "with versions or image ids before and after, result and detail.")
            .Produces<List<ApiImageUpdate>>();
    }

    private static void MapAudit(RouteGroupBuilder api)
    {
        api.MapGet("/audit", async ([Description("Number of entries (1-500, default 100)."), Range(1, 500)] int? limit,
                [Description("Only entries with a smaller id (paging: the smallest id of the previous page).")] long? before,
                [Description("Only this server (name).")] string? server, [Description("Only this unit, as kind/name.")] string? unit,
                [Description("Only actions starting with this text, e.g. backup-restore.")] string? action,
                HttpContext ctx, HubDbContext db) =>
            {
                var c = Caller(ctx);
                var q = db.Audit.AsNoTracking();
                if (c.ServerIds.Count > 0)
                {
                    var ids = c.ServerIds.ToList();
                    var names = await db.Servers.Where(s => ids.Contains(s.Id)).Select(s => s.Name).ToListAsync();
                    q = q.Where(e => e.Server != null && names.Contains(e.Server));
                }
                if (before is { } b) q = q.Where(e => e.Id < b);
                if (!string.IsNullOrWhiteSpace(server)) q = q.Where(e => e.Server == server.Trim().ToLowerInvariant());
                if (!string.IsNullOrWhiteSpace(unit)) q = q.Where(e => e.Unit == unit.Trim());
                if (!string.IsNullOrWhiteSpace(action)) q = q.Where(e => e.Action.StartsWith(action.Trim()));
                var list = await q.OrderByDescending(e => e.Id).Take(Math.Clamp(limit ?? 100, 1, 500))
                    .Select(e => new ApiAuditEntry(e.Id, e.At, e.User, e.Action, e.Server, e.Unit, e.Detail, e.Success)).ToListAsync();
                return Results.Ok(list);
            })
            .Scope(ApiScopes.AuditRead)
            .Doc("listAudit", TagAudit, "Read the audit log",
                "Newest first. Every change made through the UI or the API is logged; API calls appear with the user and \"[token name]\". " +
                "A token limited to servers sees only entries of those servers.")
            .Produces<List<ApiAuditEntry>>();
    }

    /// <summary>Detail in the audit log, as on the users page.</summary>
    internal const string ChangedMeanwhile = "nicht gespeichert, gleichzeitig von jemand anderem geändert";

    private static void MapUsers(RouteGroupBuilder api)
    {
        api.MapGet("/users", async (UserAdminService admin) =>
                Results.Ok((await admin.ListAsync()).Select(u => new ApiUser(u.Id, u.Name, u.Role, u.Passkeys, u.CreatedAt, u.OpenCodeUntil)).ToList()))
            .Scope(ApiScopes.UsersRead, unrestricted: true)
            .Doc("listUsers", TagUsers, "List users", "All users with role, number of passkeys and open one-time code.")
            .Produces<List<ApiUser>>();

        api.MapPost("/users", async (ApiInviteRequest body, HttpContext ctx, InviteService invites, UserAdminService admin, UserManager<HubUser> users,
                AuditService audit, IOptions<HubOptions> options) =>
            {
                if (body.Role is not null && !Roles.IsValid(body.Role)) return Error(400, "role must be admin, operator or viewer");
                var name = body.Name?.Trim() ?? "";
                var role = body.Role ?? Roles.Viewer;
                if (await users.FindByNameAsync(name) is { } existing)
                {
                    role = await admin.RoleOfAsync(existing);
                    if (body.Role is not null && body.Role != role)
                        return Error(409, $"{existing.UserName} exists already with role {role}; leave role out for a new code, or change it with setUserRole");
                }
                // Whoever holds the code becomes that user. For more than a viewer that must be meant, not a side effect of users:write.
                if (role != Roles.Viewer && !Caller(ctx).Scopes.Contains(ApiScopes.ProductionControl))
                    return Error(403, $"a one-time code for an {role} needs scope {ApiScopes.ProductionControl} as well");
                try
                {
                    var created = await invites.CreateAsync(name, ctx.User.Identity?.Name, role);
                    await audit.WriteAsync("user-invite", true, detail: created.Describe());
                    return Results.Created($"{Prefix}/users/{created.User.UserName}",
                        new ApiInvite(created.User.UserName!, Secrets.FormatCode(created.Code), created.ExpiresAt, options.Value.PublicBase + "/Enroll"));
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    return Error(400, ex.Message);
                }
            })
            .Scope(ApiScopes.UsersWrite, unrestricted: true)
            .Doc("inviteUser", TagUsers, "Invite a user",
                "Creates the user if needed and returns a one-time code (valid 24 h) with which they register a passkey at enrollUrl. " +
                "For an existing user this replaces their open code (lost device) and changes nothing else; 409 when another role is asked for. " +
                "For an operator or admin, new or existing, it also needs scope production:control.")
            .Produces<ApiInvite>(201).Errors(400, 403, 409);

        api.MapPut("/users/{user}/role", async ([Description("User name or id.")] string user, ApiRoleRequest body, HttpContext ctx,
                UserAdminService admin, UserManager<HubUser> users, AuditService audit) =>
            {
                if (await admin.FindAsync(user) is not { } u) return Error(404, $"user '{user}' not found");
                switch (await admin.SetRoleAsync(users.GetUserId(ctx.User)!, u, body.Role, mayRaise: Caller(ctx).Scopes.Contains(ApiScopes.ProductionControl)))
                {
                    case UserAdminService.Refusal.RaiseForbidden: return Error(403, $"giving {u.UserName} role {body.Role} needs scope {ApiScopes.ProductionControl} as well");
                    case UserAdminService.Refusal.Changed:
                        await audit.WriteAsync("user-role", false, detail: $"{u.UserName} → {body.Role}: {ChangedMeanwhile}");
                        return Error(409, $"{u.UserName} was changed by somebody else at the same moment; look again (listUsers) and retry");
                    case UserAdminService.Refusal.InvalidRole: return Error(400, "role must be admin, operator or viewer");
                    case UserAdminService.Refusal.Self: return Error(403, "the token's owner cannot change their own role");
                    case UserAdminService.Refusal.LastAdmin: return Error(409, "there must be at least one admin");
                }
                await audit.WriteAsync("user-role", true, detail: $"{u.UserName} → {body.Role}");
                return Results.Ok(new ApiMessage($"{u.UserName} is now {body.Role}; their web sessions end, their tokens follow the new role at once"));
            })
            .Scope(ApiScopes.UsersWrite, unrestricted: true)
            .Doc("setUserRole", TagUsers, "Change a user's role", "Sets admin, operator or viewer. Not for the token's own owner; the last admin stays admin. " +
                "A higher role than before also needs scope production:control.")
            .Produces<ApiMessage>().Errors(400, 403, 404, 409);

        api.MapDelete("/users/{user}", async ([Description("User name or id.")] string user, HttpContext ctx, UserAdminService admin,
                UserManager<HubUser> users, AuditService audit) =>
            {
                if (await admin.FindAsync(user) is not { } u) return Error(404, $"user '{user}' not found");
                switch (await admin.DeleteAsync(users.GetUserId(ctx.User)!, u))
                {
                    case UserAdminService.Refusal.Changed:
                        await audit.WriteAsync("user-delete", false, detail: $"{u.UserName}: {ChangedMeanwhile}");
                        return Error(409, $"{u.UserName} was changed by somebody else at the same moment; look again (listUsers) and retry");
                    case UserAdminService.Refusal.Self: return Error(403, "the token's owner cannot delete themselves");
                    case UserAdminService.Refusal.LastAdmin: return Error(409, "the last admin cannot be deleted");
                }
                await audit.WriteAsync("user-delete", true, detail: u.UserName);
                return Results.Ok(new ApiMessage($"user {u.UserName} deleted with their passkeys and API tokens"));
            })
            .Scope(ApiScopes.UsersWrite, unrestricted: true)
            .Doc("deleteUser", TagUsers, "Delete a user", "Deletes the user with passkeys, codes and API tokens. Not the token's own owner, not the last admin.")
            .Produces<ApiMessage>().Errors(403, 404, 409);
    }
}
