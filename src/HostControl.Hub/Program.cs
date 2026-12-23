using System.Threading.RateLimiting;
using HostControl.Hub;
using HostControl.Hub.Api;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

if (args.FirstOrDefault() == "healthcheck") return await Cli.HealthcheckAsync();

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddEnvironmentVariables();

builder.Services.Configure<HubOptions>(builder.Configuration.GetSection("Hub"));
var hubOptions = builder.Configuration.GetSection("Hub").Get<HubOptions>() ?? new HubOptions();

builder.Services.AddDbContext<HubDbContext>(o =>
    o.UseNpgsql(builder.Configuration.GetConnectionString("Default")
                ?? throw new InvalidOperationException("ConnectionStrings__Default is not set")));

builder.Services.AddDataProtection()
    .SetApplicationName("hostcontrol")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(hubOptions.DataPath, "keys")));

builder.Services.AddIdentity<HubUser, IdentityRole>(o =>
    {
        o.Stores.SchemaVersion = IdentitySchemaVersions.Version3; // passkey table
        o.User.RequireUniqueEmail = false;
        o.SignIn.RequireConfirmedAccount = false;
        o.Lockout.MaxFailedAccessAttempts = 10;
    })
    .AddEntityFrameworkStores<HubDbContext>()
    .AddDefaultTokenProviders();

builder.Services.Configure<IdentityPasskeyOptions>(o =>
{
    o.ServerDomain = hubOptions.PublicUri.Host;
    o.UserVerificationRequirement = "required";
    o.ResidentKeyRequirement = "required";
});

// A user whose role was changed or who was deleted must lose the session with the next request, not after
// Identity's default of 30 minutes (the role is part of the cookie).
builder.Services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.Zero);

var secureCookies = hubOptions.PublicUri.Scheme == "https";
builder.Services.ConfigureApplicationCookie(o =>
{
    o.Cookie.Name = "hc_session";
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.SecurePolicy = secureCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
    o.ExpireTimeSpan = TimeSpan.FromHours(8);
    o.SlidingExpiration = true;
    o.LoginPath = "/Login";
    o.LogoutPath = "/Logout";
    o.AccessDeniedPath = "/Denied";
});
builder.Services.AddAntiforgery(o =>
{
    o.Cookie.Name = "hc_csrf";
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.SecurePolicy = secureCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
});

builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    // The hub listens on 127.0.0.1 only; the reverse proxy in front of it is trusted.
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("auth", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ClientNetwork.Of(ctx.Connection.RemoteIpAddress),
        // One sign-in or device enrollment takes about five requests; several people behind one office address
        // must still get through. Codes and tokens are far too long to guess at this rate.
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) }));
});

builder.Services.AddHttpContextAccessor();
builder.Services.AddHttpClient(AgentClient.HttpClientName, c =>
{
    c.Timeout = TimeSpan.FromSeconds(30);
    c.DefaultRequestHeaders.UserAgent.ParseAdd($"hostcontrol-hub/{ProtocolInfo.ProductVersion}");
});
builder.Services.AddHttpClient(RegistryClient.HttpClientName, c =>
{
    c.Timeout = TimeSpan.FromSeconds(20);
    c.DefaultRequestHeaders.UserAgent.ParseAdd($"hostcontrol-hub/{ProtocolInfo.ProductVersion}");
});
builder.Services.AddSingleton<HubKeyService>();
builder.Services.AddSingleton<IHubSigningKey>(sp => sp.GetRequiredService<HubKeyService>());
builder.Services.AddScoped<AgentClient>();
builder.Services.AddScoped<AuditService>();
builder.Services.AddSingleton<JobAuditTracker>();
builder.Services.AddSingleton<JobFollower>();
builder.Services.AddSingleton(new AgentBinaries());
builder.Services.AddSingleton<AgentUpdater>();
builder.Services.AddHostedService<AgentAutoUpdateService>();
builder.Services.AddSingleton<UnitCache>();
builder.Services.AddHostedService<UnitRefreshService>();
builder.Services.AddSingleton<MonitorCache>();
builder.Services.AddScoped<MonitorService>();
builder.Services.AddHostedService<MonitorRefreshService>();
builder.Services.AddSingleton<RegistryClient>();
builder.Services.AddSingleton<ImageService>();
builder.Services.AddSingleton<ComposeService>();
builder.Services.AddSingleton<SettingsStore>();
builder.Services.AddSingleton<MailService>();
builder.Services.AddSingleton<ImageLagAlerts>();
builder.Services.AddSingleton<ImageAutoUpdateService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ImageAutoUpdateService>());
builder.Services.AddScoped<InviteService>();
builder.Services.AddScoped<ServerService>();
builder.Services.AddScoped<DnsService>();
builder.Services.AddAuthorization(o => o.AddPolicy(Roles.AdminPolicy, p => p.RequireRole(Roles.Admin)));
builder.Services.AddHubApi(hubOptions);

builder.Services.AddRazorPages(o =>
{
    o.Conventions.AuthorizeFolder("/");
    o.Conventions.AuthorizePage("/Users", Roles.AdminPolicy);
    o.Conventions.AuthorizePage("/Settings", Roles.AdminPolicy);
    o.Conventions.AllowAnonymousToPage("/Login");
    o.Conventions.AllowAnonymousToPage("/Enroll");
    o.Conventions.AllowAnonymousToPage("/Denied");
});

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            await db.Database.MigrateAsync();
            await Roles.EnsureAsync(scope.ServiceProvider);
            // Settings of the settings page, before the background services (and the CLI) read them.
            await app.Services.GetRequiredService<SettingsStore>().LoadAsync();
            break;
        }
        catch (Exception ex) when (attempt < 15 && ex is Npgsql.NpgsqlException or System.Net.Sockets.SocketException or TimeoutException)
        {
            app.Logger.LogWarning("database not reachable yet ({Message}), retrying", ex.Message);
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
    }
}

if (args.FirstOrDefault() == "admin") return await Cli.AdminAsync(app.Services, args.Skip(1).ToArray());

app.UseForwardedHeaders();
HubErrors.Use(app);
app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; " +
                                   "connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
    h["X-Content-Type-Options"] = "nosniff";
    h["Referrer-Policy"] = "same-origin";
    h["X-Frame-Options"] = "DENY";
    h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    // RFC 8631: a client that starts at any URL of the hub (even the redirect of "/") finds the API description.
    // The API's 401 answer replaces it with absolute URLs.
    h["Link"] = $"<{HubApi.Prefix}/openapi.json>; rel=\"service-desc\", <{HubApi.Prefix}/guide.md>; rel=\"service-doc\"";
    await next();
});
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/healthz", async (HubDbContext db, CancellationToken ct) =>
    await db.Database.CanConnectAsync(ct) ? Results.Text("ok") : Results.Text("database unreachable", statusCode: 503));

InstallEndpoints.Map(app);
HubApi.Map(app);
app.MapRazorPages();

// Jobs that were running when the hub stopped: their end belongs into the audit log too.
app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
{
    try
    {
        await app.Services.GetRequiredService<JobFollower>().ResumeAsync(app.Lifetime.ApplicationStopping);
    }
    catch (Exception ex) when (!app.Lifetime.ApplicationStopping.IsCancellationRequested)
    {
        app.Logger.LogWarning(ex, "jobs from before the restart are not followed");
    }
}));

await app.RunAsync();
return 0;
