using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HostControl.Tests;

/// <summary>
/// The hub's real pages (Razor, antiforgery, redirects) in a Kestrel of their own with an in-memory database, against
/// agents that answer signed like the real ones. A request says who sends it in the header X-Test-User ("alice:admin").
/// </summary>
internal sealed class HubUiHost : IAsyncDisposable
{
    public const string Ref = "ghcr.io/cpfaffinger/dockerweb:php85";
    public const string OldDigest = "sha256:aaaa000000000000000000000000000000000000000000000000000000000001";
    public const string NewDigest = "sha256:bbbb000000000000000000000000000000000000000000000000000000000002";

    private readonly string _root = Directory.CreateTempSubdirectory("hc-ui").FullName;
    private readonly ECDsa _hubKey = Signing.CreateKey();
    private readonly ECDsa _agentKey = Signing.CreateKey();
    private readonly Network _net;
    private readonly HttpClient _http;
    private WebApplication _app = null!;

    private HubUiHost()
    {
        _net = new Network(_agentKey);
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer() });
    }

    public IServiceProvider Services => _app.Services;

    public static async Task<HubUiHost> StartAsync()
    {
        var host = new HubUiHost();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = host._root });
        builder.Logging.SetMinimumLevel(LogLevel.Critical);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var s = builder.Services;
        s.Configure<HubOptions>(o =>
        {
            o.PublicUrl = "http://localhost";
            o.DataPath = host._root;
            o.ImageUpdateTimeZone = "UTC";
        });
        var database = "ui-" + Guid.NewGuid();
        s.AddDbContext<HubDbContext>(o => o.UseInMemoryDatabase(database));
        s.AddIdentityCore<HubUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3)
            .AddRoles<IdentityRole>().AddEntityFrameworkStores<HubDbContext>();
        s.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, HeaderAuthentication>("test", null);
        s.AddAuthorization(o => o.AddPolicy(Roles.AdminPolicy, p => p.RequireRole(Roles.Admin)));
        s.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        s.AddHttpContextAccessor();
        s.AddSingleton<IHttpClientFactory>(host._net);
        s.AddSingleton<IHubSigningKey>(new HubKey(host._hubKey));
        // As in the hub's Program, without the background services.
        s.AddSingleton<HubKeyService>();
        s.AddScoped<AgentClient>();
        s.AddScoped<AuditService>();
        s.AddSingleton<JobAuditTracker>();
        s.AddSingleton<JobFollower>();
        s.AddSingleton(new AgentBinaries(Path.Combine(host._root, "shipped")));
        s.AddSingleton<AgentUpdater>();
        s.AddSingleton<UnitCache>();
        s.AddSingleton<MonitorCache>();
        s.AddScoped<MonitorService>();
        s.AddSingleton<RegistryClient>();
        s.AddSingleton<ImageService>();
        s.AddSingleton<ComposeService>();
        s.AddSingleton<SettingsStore>();
        s.AddSingleton<MailService>();
        s.AddSingleton<ImageLagAlerts>();
        s.AddScoped<InviteService>();
        s.AddScoped<ServerService>();
        s.AddScoped<DnsService>();
        s.AddRazorPages(o => o.Conventions.AuthorizeFolder("/")).AddApplicationPart(typeof(HubOptions).Assembly);
        host._app = builder.Build();
        host._app.UseRouting();
        host._app.UseAuthentication();
        host._app.UseAuthorization();
        host._app.MapRazorPages();
        await host._app.StartAsync();
        host._http.BaseAddress = new Uri(host._app.Urls.First());
        host.Services.GetRequiredService<ImageService>().PollInterval = TimeSpan.FromMilliseconds(10);
        host.Services.GetRequiredService<ComposeService>().PollInterval = TimeSpan.FromMilliseconds(10);
        return host;
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        _hubKey.Dispose();
        _agentKey.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>An enrolled server and the agent on it.</summary>
    public async Task<(Server Server, HubUiAgent Agent)> AddServerAsync(string name, bool production = false)
    {
        var server = new Server
        {
            Id = Guid.NewGuid(),
            Name = name,
            AgentUrl = $"http://{name}.test",
            Production = production,
            AgentPublicKeyPem = Signing.ExportPublicPem(_agentKey),
            EnrolledAt = DateTimeOffset.UtcNow,
        };
        await DbAsync(async db =>
        {
            db.Servers.Add(server);
            await db.SaveChangesAsync();
        });
        return (server, _net.Agents[$"{name}.test"] = new HubUiAgent(server.Id.ToString()));
    }

    public async Task DbAsync(Func<HubDbContext, Task> work)
    {
        await using var scope = Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<HubDbContext>());
    }

    public async Task<List<AuditEntry>> AuditAsync()
    {
        List<AuditEntry> all = [];
        await DbAsync(async db => all = await db.Audit.AsNoTracking().OrderBy(e => e.Id).ToListAsync());
        return all;
    }

    /// <summary>The unit list of the server as the background refresh would have it.</summary>
    public Task<UnitSnapshot> LoadUnitsAsync(Server server) => Services.GetRequiredService<UnitCache>().GetAsync(server.Id, TimeSpan.Zero, default);

    /// <summary>The server's monitor state as the background refresh would have it.</summary>
    public async Task LoadMonitorAsync(Server server)
    {
        await using var scope = Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<MonitorService>().GetAsync(server, default);
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? body = null, string user = "alice:admin")
    {
        using var request = new HttpRequestMessage(method, path) { Content = body };
        request.Headers.Add("X-Test-User", user);
        return await _http.SendAsync(request);
    }

    /// <summary>The page as text, entities decoded.</summary>
    public async Task<string> GetAsync(string path, string user = "alice:admin") => await TextAsync(await SendAsync(HttpMethod.Get, path, user: user));

    public static async Task<string> TextAsync(HttpResponseMessage r)
    {
        var text = WebUtility.HtmlDecode(await r.Content.ReadAsStringAsync());
        Assert.True(r.StatusCode == HttpStatusCode.OK, $"{(int)r.StatusCode} {r.Headers.Location} {text[..Math.Min(400, text.Length)]}");
        return text;
    }

    /// <summary>Submits a form of the page (with its antiforgery token); the answer is not followed.</summary>
    public async Task<HttpResponseMessage> PostAsync(string page, string handler, Dictionary<string, string> fields, string user = "alice:admin")
    {
        var token = Regex.Match(await GetAsync(page, user), "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"");
        Assert.True(token.Success, "page without a form");
        var all = new Dictionary<string, string>(fields) { ["__RequestVerificationToken"] = token.Groups[1].Value };
        return await SendAsync(HttpMethod.Post, page.Split('?')[0] + (handler.Length > 0 ? "?handler=" + handler : ""), new FormUrlEncodedContent(all), user);
    }

    /// <summary>Submits a form and returns the page it leads to (after the redirect, if it answers with one).</summary>
    public async Task<string> SubmitAsync(string page, string handler, Dictionary<string, string> fields, string user = "alice:admin")
    {
        var r = await PostAsync(page, handler, fields, user);
        return r.StatusCode is HttpStatusCode.Found or HttpStatusCode.SeeOther ? await GetAsync(r.Headers.Location!.ToString(), user) : await TextAsync(r);
    }

    private sealed class HubKey(ECDsa key) : IHubSigningKey
    {
        public Task<(ECDsa Key, string KeyId)> ActiveAsync(CancellationToken ct = default) => Task.FromResult((key, Signing.KeyId(key)));
    }

    private sealed class HeaderAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory log, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, log, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers["X-Test-User"].ToString().Split(':') is not [var name, var role]) return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.Role, role)], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    /// <summary>The agents by host name (answers signed like the real one's) and ghcr.io, whose tags point at <see cref="NewDigest"/>.</summary>
    private sealed class Network(ECDsa agentKey) : HttpMessageHandler, IHttpClientFactory
    {
        public Dictionary<string, HubUiAgent> Agents { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "ghcr.io") return Registry(uri.AbsolutePath);
            var agent = Agents[uri.Host];
            if (agent.Down) throw new HttpRequestException("connection refused");
            var (status, body) = agent.Answer(request.Method.Method, uri.AbsolutePath, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(body) };
            var ts = Signing.Now();
            var nonce = request.Headers.GetValues(Signing.HeaderNonce).Single();
            response.Headers.Add(Signing.HeaderTimestamp, ts.ToString(System.Globalization.CultureInfo.InvariantCulture));
            lock (agentKey) response.Headers.Add(Signing.HeaderSignature, Signing.Sign(agentKey, Signing.CanonicalResponse(status, nonce, ts, agent.ServerId, body)));
            return response;
        }

        private static HttpResponseMessage Registry(string path)
        {
            var json = path switch
            {
                "/token" => """{"token":"anon"}""",
                _ when path.Contains("/manifests/", StringComparison.Ordinal) => """{"config":{"digest":"sha256:cfg"}}""",
                _ => """{"config":{"Labels":{"org.opencontainers.image.version":"8.5.14-1","org.opencontainers.image.created":"2026-12-10T10:00:00Z"}}}""",
            };
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            response.Headers.Add("Docker-Content-Digest", NewDigest);
            return response;
        }
    }
}

/// <summary>An agent with the units, images, monitor and jobs the test gives it; keeps the agent's own rules for backups and confirmations.</summary>
internal sealed class HubUiAgent(string serverId)
{
    public string ServerId => serverId;

    /// <summary>Nothing answers under the agent's address.</summary>
    public bool Down { get; set; }

    /// <summary>Paths (without the leading slash) that answer with an error instead.</summary>
    public Dictionary<string, (int Status, string Error)> Broken { get; } = [];

    public List<UnitDetail> Units { get; } = [];
    public List<StageImage> Stages { get; } = [];
    public List<ComposeProjectImages> Projects { get; } = [];
    public MonitorStatus Monitor { get; set; } = new(new MonitorSettings(Enabled: true), DateTimeOffset.UtcNow, [], [], null);
    public Dictionary<string, JobInfo> Jobs { get; } = [];

    /// <summary>What the hub ordered: method, path and body.</summary>
    public List<(string Method, string Path, string Body)> Orders { get; } = [];

    public UnitDetail Stage(string name, string profile = "dev", string state = "running", string active = "active", params int[] backups) =>
        Add(UnitKinds.Dockerweb, name, profile, state, active, backups);

    public UnitDetail Project(string name, string state = "running", string active = "active") => Add(UnitKinds.Compose, name, null, state, active, []);

    private UnitDetail Add(string kind, string name, string? profile, string state, string active, int[] backups)
    {
        var at = DateTimeOffset.UtcNow.AddDays(-1);
        var service = (kind == UnitKinds.Dockerweb ? "dockerweb@" : "docker-compose@") + name;
        var unit = new UnitDetail(new UnitSummary(kind, name, null, profile, service, "enabled", active, state, null, [], null, null), "/srv/" + name,
            [.. backups.Select(b => new BackupInfo(b, at, 1000, true, true))], [],
            kind == UnitKinds.Dockerweb ? ["start", "stop", "restart", "logs", "backup-save", "backup-restore", "image-update", .. profile == "prd" ? Array.Empty<string>() : ["backup-delete"]]
                : ["start", "stop", "restart", "logs", "compose-update"]);
        Units.Add(unit);
        return unit;
    }

    public JobInfo Job(string kind, string name, string action, string state = JobStates.Running, int? exit = null, string output = "")
    {
        var at = DateTimeOffset.UtcNow;
        var job = new JobInfo(Guid.NewGuid().ToString("N"), kind, name, action, state, at, state == JobStates.Running ? null : at, exit, output);
        lock (Jobs) return Jobs[job.Id] = job;
    }

    public (int Status, byte[] Body) Answer(string method, string path, string body)
    {
        path = path.Trim('/');
        if (Broken.TryGetValue(path, out var broken)) return Error(broken.Status, broken.Error);
        if (method != "GET") lock (Orders) Orders.Add((method, path, body));
        switch (method, path.Split('/'))
        {
            case ("GET", ["v1", "info"]):
                return Json(new AgentInfo(serverId, "host", "1.0", ProtocolInfo.ApiVersion, "Debian", "x64", "29.1.2", 100L << 30, 40L << 30, DateTimeOffset.UtcNow), ProtocolJson.Default.AgentInfo);
            case ("GET", ["v1", "units"]):
                return Json(Units.Select(u => u.Summary).ToList(), ProtocolJson.Default.ListUnitSummary);
            case ("GET", ["v1", "images"]):
                return Json(new ImagesStatus([.. Stages], null), ProtocolJson.Default.ImagesStatus);
            case ("GET", ["v1", "compose"]):
                return Json(new ComposeStatus([.. Projects], null), ProtocolJson.Default.ComposeStatus);
            case ("GET", ["v1", "monitor"]):
                return Json(Monitor, ProtocolJson.Default.MonitorStatus);
            case ("PUT", ["v1", "monitor"]):
                Monitor = Monitor with { Settings = JsonSerializer.Deserialize(body, ProtocolJson.Default.MonitorSettings)! };
                return Json(Monitor, ProtocolJson.Default.MonitorStatus);
            case ("GET", ["v1", "jobs", var id]):
                lock (Jobs) return Jobs.TryGetValue(id, out var job) ? Json(job, ProtocolJson.Default.JobInfo) : Error(404, "job not found");
            case ("GET", ["v1", "units", var kind, var name]):
                return Find(kind, name) is { } found ? Json(found, ProtocolJson.Default.UnitDetail) : Error(404, "unit not found");
            case ("POST", ["v1", "units", var kind, var name, "backups", var slot, var op]):
                if (Find(kind, name) is not { } unit) return Error(404, "unit not found");
                if (op == "save" && Order(body)?.Overwrite == false && unit.Backups.Any(b => b.Slot.ToString() == slot))
                    return Error(409, $"backup slot {slot} of {kind}/{name} already holds a backup - nothing was saved");
                if (op == "restore" && Order(body)?.Confirm != name) return Unconfirmed("backup-restore", kind, name);
                return Json(Job(kind, name, $"backup-{op} {slot}"), ProtocolJson.Default.JobInfo);
            case ("POST", ["v1", "units", var kind, var name, var action]):
                if (Find(kind, name) is not { } target) return Error(404, "unit not found");
                if (target.Summary.Profile == "prd" && action is "stop" or "restart" or "image-update" && Order(body)?.Confirm != name) return Unconfirmed(action, kind, name);
                return Json(Job(kind, name, action), ProtocolJson.Default.JobInfo);
            default:
                return Error(404, "not found");
        }
    }

    private UnitDetail? Find(string kind, string name) => Units.FirstOrDefault(u => u.Summary.Kind == kind && u.Summary.Name == name);

    private static ActionRequest? Order(string body) => body.Length == 0 ? null : JsonSerializer.Deserialize(body, ProtocolJson.Default.ActionRequest);

    private static (int, byte[]) Unconfirmed(string action, string kind, string name) => Error(428, $"'{action}' on {kind}/{name} needs the unit name as confirmation");

    private static (int, byte[]) Json<T>(T value, JsonTypeInfo<T> type) => (200, JsonSerializer.SerializeToUtf8Bytes(value, type));

    private static (int, byte[]) Error(int status, string text) => (status, JsonSerializer.SerializeToUtf8Bytes(new ErrorResult(text), ProtocolJson.Default.ErrorResult));
}
