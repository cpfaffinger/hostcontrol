using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HostControl.Hub;
using HostControl.Hub.Api;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HostControl.Tests;

/// <summary>
/// The hub's API and pages on a real web server with an in-memory database, and an agent whose answers a test
/// scripts: signed like the real ones, or unsigned like those of a proxy.
/// </summary>
internal sealed class HubCoreHarness : IAsyncDisposable
{
    public sealed record AgentCall(string Method, string Path, string Body);

    /// <param name="Signed">False: an answer that does not come from the agent (proxy, vhost).</param>
    public sealed record Answer(int Status, string Body, bool Signed = true);

    private readonly string _root = Directory.CreateTempSubdirectory("hc-core").FullName;
    private readonly ECDsa _hubKey = Signing.CreateKey();
    private readonly string _database = "core-" + Guid.NewGuid();

    public ECDsa AgentKey { get; } = Signing.CreateKey();
    public Guid Web1 { get; } = Guid.NewGuid();
    public WebApplication Hub { get; private set; } = null!;
    public string Base { get; private set; } = "";
    public ConcurrentQueue<AgentCall> Calls { get; } = new();

    /// <summary>The scripted agent; default: a small host with the stages dev1 (dev), shop (prd) and the project wiki.</summary>
    public Func<AgentCall, CancellationToken, Task<Answer>> Agent { get; set; }

    /// <summary>Called before every save; throws to play a database that refuses it.</summary>
    public Action<DbContext>? OnSaving { get; set; }

    // ---- state of the default agent ----
    public MonitorSettings Monitor { get; set; } = new();
    public List<MonitorEvent> Events { get; } = [];
    public ConcurrentDictionary<string, JobInfo> Jobs { get; } = new();
    public int[] FilledSlots { get; set; } = [3];

    private HubCoreHarness() => Agent = (call, _) => Task.FromResult(DefaultAgent(call));

    public static async Task<HubCoreHarness> StartAsync(Action<IServiceCollection>? services = null, Action<WebApplication>? map = null)
    {
        var h = new HubCoreHarness();
        await h.BuildAsync(services, map);
        return h;
    }

    private async Task BuildAsync(Action<IServiceCollection>? configure, Action<WebApplication>? map)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(HubDbContext).Assembly.GetName().Name, EnvironmentName = "Production",
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var s = builder.Services;
        var options = new HubOptions { PublicUrl = "http://hub.test", DataPath = _root };
        s.Configure<HubOptions>(o => { o.PublicUrl = options.PublicUrl; o.DataPath = _root; });
        s.AddDbContext<HubDbContext>(o => o.UseInMemoryDatabase(_database).AddInterceptors(new Saving(this)));
        s.AddIdentity<HubUser, IdentityRole>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3)
            .AddEntityFrameworkStores<HubDbContext>().AddDefaultTokenProviders();
        // As in Program.cs: a changed security stamp ends a session with its next request.
        s.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.Zero);
        s.ConfigureApplicationCookie(o => { o.Cookie.Name = "hc_session"; o.LoginPath = "/Login"; o.AccessDeniedPath = "/Denied"; });
        s.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        s.AddHttpContextAccessor();
        s.AddSingleton<IHttpClientFactory>(new Net(this));
        s.AddSingleton<IHubSigningKey>(new AgentRoundTripTests.FixedKey(_hubKey));
        s.AddSingleton<HubKeyService>();
        s.AddScoped<AgentClient>();
        s.AddScoped<AuditService>();
        s.AddScoped<InviteService>();
        s.AddScoped<ServerService>();
        s.AddScoped<DnsService>();
        s.AddSingleton<JobAuditTracker>();
        s.AddSingleton<JobFollower>();
        s.AddSingleton(new AgentBinaries(Path.Combine(_root, "shipped")));
        s.AddSingleton<AgentUpdater>();
        s.AddSingleton<UnitCache>();
        s.AddSingleton<MonitorCache>();
        s.AddScoped<MonitorService>();
        s.AddSingleton<RegistryClient>();
        s.AddSingleton<ImageService>();
        s.AddSingleton<ComposeService>();
        s.AddRateLimiter(o => o.AddPolicy("auth", _ => System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("")));
        s.AddAuthorization(o => o.AddPolicy(Roles.AdminPolicy, p => p.RequireRole(Roles.Admin)));
        s.AddHubApi(options);
        s.AddRazorPages(o =>
        {
            o.Conventions.AuthorizeFolder("/");
            o.Conventions.AuthorizePage("/Users", Roles.AdminPolicy);
            o.Conventions.AllowAnonymousToPage("/Login");
            o.Conventions.AllowAnonymousToPage("/Enroll");
        }).AddApplicationPart(typeof(HubDbContext).Assembly);
        configure?.Invoke(s);
        Hub = builder.Build();
        HubErrors.Use(Hub);
        // Requests from other addresses than this machine's.
        Hub.Use((ctx, next) =>
        {
            if (ctx.Request.Headers["X-Test-Ip"].ToString() is { Length: > 0 } ip) ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            return next(ctx);
        });
        Hub.UseRouting();
        Hub.UseRateLimiter();
        Hub.UseAuthentication();
        Hub.UseAuthorization();
        InstallEndpoints.Map(Hub);
        HubApi.Map(Hub);
        Hub.MapRazorPages();
        // Stands in for the passkey: a browser signs in with a cookie of the same kind.
        Hub.MapGet("/test/sign-in/{name}", async (string name, SignInManager<HubUser> signIn) =>
        {
            await signIn.SignInAsync((await signIn.UserManager.FindByNameAsync(name))!, isPersistent: false);
            return Results.Ok();
        });
        map?.Invoke(Hub);
        await using (var scope = Hub.Services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider;
            var roles = sp.GetRequiredService<RoleManager<IdentityRole>>();
            foreach (var role in Roles.All) await roles.CreateAsync(new IdentityRole(role));
            var users = sp.GetRequiredService<UserManager<HubUser>>();
            foreach (var (name, role) in new[] { ("alice", Roles.Admin), ("bob", Roles.Admin), ("olga", Roles.Operator), ("vic", Roles.Viewer) })
            {
                var user = new HubUser { UserName = name };
                await users.CreateAsync(user);
                await users.AddToRoleAsync(user, role);
            }
            var db = sp.GetRequiredService<HubDbContext>();
            db.Servers.Add(new Server { Id = Web1, Name = "web1", AgentUrl = "http://web1.agent.test", AgentPublicKeyPem = Signing.ExportPublicPem(AgentKey) });
            await db.SaveChangesAsync();
        }
        await Hub.StartAsync();
        Base = Hub.Urls.First();
    }

    public async ValueTask DisposeAsync()
    {
        await Hub.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    // ---- shortcuts ----

    public async Task<HttpClient> ApiAsync(string user, params string[] scopes)
    {
        await using var scope = Hub.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var u = await sp.GetRequiredService<UserManager<HubUser>>().FindByNameAsync(user);
        var role = await ApiTokenService.RoleOfAsync(sp.GetRequiredService<HubDbContext>(), u!.Id);
        var token = (await sp.GetRequiredService<ApiTokenService>().CreateAsync(u, role, "bot", scopes, [], null)).Secret;
        var http = new HttpClient { BaseAddress = new Uri(Base + "/api/v1/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    /// <summary>A browser signed in as this user (null: not signed in).</summary>
    public async Task<HttpClient> BrowserAsync(string? user)
    {
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = true }) { BaseAddress = new Uri(Base) };
        if (user is not null) (await http.GetAsync("/test/sign-in/" + user)).EnsureSuccessStatusCode();
        return http;
    }

    /// <summary>Posts a form or JSON of a page, with the anti-forgery token taken from <paramref name="from"/>.</summary>
    public static async Task<HttpResponseMessage> PostAsync(HttpClient browser, string from, string url, HttpContent? content = null)
    {
        var page = await browser.GetStringAsync(from);
        var token = System.Text.RegularExpressions.Regex.Match(page, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        request.Headers.Add("RequestVerificationToken", token);
        return await browser.SendAsync(request);
    }

    public async Task<T> DbAsync<T>(Func<HubDbContext, Task<T>> read)
    {
        await using var scope = Hub.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<HubDbContext>());
    }

    public Task<List<AuditEntry>> AuditAsync(string action) =>
        DbAsync(db => db.Audit.AsNoTracking().Where(a => a.Action == action).OrderBy(a => a.Id).ToListAsync());

    /// <summary>Waits for something the hub does in the background.</summary>
    public static async Task<T> EventuallyAsync<T>(Func<Task<T>> read, Func<T, bool> done)
    {
        for (var i = 0; ; i++)
        {
            var value = await read();
            if (done(value) || i >= 200) return value;
            await Task.Delay(50);
        }
    }

    public static async Task<string> ErrorOf(HttpResponseMessage r) => (await r.Content.ReadFromJsonAsync<ErrorResult>())!.Error;

    // ---- the agent ----

    public static Answer Ok<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, int status = 200) => new(status, JsonSerializer.Serialize(value, type));

    public static Answer Refuse(int status, string error) => Ok(new ErrorResult(error), ProtocolJson.Default.ErrorResult, status);

    private static UnitSummary Unit(string kind, string name, string? profile) =>
        new(kind, name, null, profile, $"{kind}@{name}", "enabled", "active", "running", "healthy", [], null, null);

    private static readonly UnitSummary[] Units =
        [Unit("dockerweb", "dev1", "dev"), Unit("dockerweb", "shop", "prd"), Unit("compose", "wiki", null)];

    public Answer DefaultAgent(AgentCall call)
    {
        var path = call.Path.Split('?')[0];
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (path == "/v1/units") return Ok(Units.ToList(), ProtocolJson.Default.ListUnitSummary);
        if (path == "/v1/monitor")
        {
            if (call.Method == "PUT")
            {
                var (settings, error) = HostControl.Agent.UnitMonitor.Normalize(JsonSerializer.Deserialize(call.Body, ProtocolJson.Default.MonitorSettings));
                if (settings is null) return Refuse(400, error!);
                Monitor = settings;
            }
            return Ok(new MonitorStatus(Monitor, null, [], [.. Events], null), ProtocolJson.Default.MonitorStatus);
        }
        if (parts is ["v1", "jobs", var id])
            return Jobs.TryGetValue(id, out var job) ? Ok(job, ProtocolJson.Default.JobInfo) : Refuse(404, "job not found");
        if (parts is ["v1", "units", var kind, var name, ..])
        {
            if (Units.FirstOrDefault(u => u.Kind == kind && u.Name == name) is not { } unit) return Refuse(404, "unit not found");
            if (parts.Length == 4 && call.Method == "GET")
                return Ok(new UnitDetail(unit, "/srv/" + name, FilledSlots.Select(s => new BackupInfo(s, DateTimeOffset.UtcNow, 1, true, true)).ToList(), [], []), ProtocolJson.Default.UnitDetail);
            if (call.Method == "POST")
            {
                var action = parts is [.., "backups", var slot, var op] ? $"backup-{op} {slot}" : parts[^1];
                var started = new JobInfo(Guid.NewGuid().ToString("n"), kind, name, action, JobStates.Running, DateTimeOffset.UtcNow, null, null, "");
                Jobs[started.Id] = started;
                return Ok(started, ProtocolJson.Default.JobInfo, 202);
            }
        }
        return Refuse(404, "not found");
    }

    public void Finish(string jobId, int exitCode = 0) => Jobs[jobId] = Jobs[jobId] with
    {
        State = exitCode == 0 ? JobStates.Succeeded : JobStates.Failed, ExitCode = exitCode, FinishedAt = DateTimeOffset.UtcNow,
    };

    private sealed class Saving(HubCoreHarness h) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            h.OnSaving?.Invoke(data.Context!);
            return base.SavingChangesAsync(data, result, ct);
        }
    }

    private sealed class Net(HubCoreHarness h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(h)) { Timeout = TimeSpan.FromSeconds(10) };
    }

    private sealed class Handler(HubCoreHarness h) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host == "nowhere.test") throw new HttpRequestException("connection refused");
            var call = new AgentCall(request.Method.Method, request.RequestUri.PathAndQuery, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            h.Calls.Enqueue(call);
            var answer = await h.Agent(call, ct);
            var body = Encoding.UTF8.GetBytes(answer.Body);
            var response = new HttpResponseMessage((HttpStatusCode)answer.Status) { Content = new ByteArrayContent(body) };
            if (answer.Signed)
            {
                var ts = Signing.Now();
                response.Headers.Add(Signing.HeaderTimestamp, ts.ToString(System.Globalization.CultureInfo.InvariantCulture));
                response.Headers.Add(Signing.HeaderSignature, Signing.Sign(h.AgentKey,
                    Signing.CanonicalResponse(answer.Status, request.Headers.GetValues(Signing.HeaderNonce).Single(), ts, h.Web1.ToString(), body)));
            }
            return response;
        }
    }
}
