using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;

namespace HostControl.Tests;

/// <summary>
/// The hub's update services against scripted agents and registry answers: dev1 (no production) and web1 (production)
/// exist from the start, <see cref="Add"/> makes more. <see cref="HubAsync"/> starts a hub process.
/// </summary>
public abstract class HubUpdatesWorld : IDisposable
{
    protected const string Ref = "ghcr.io/cpfaffinger/dockerweb:php85";
    protected const string OldDigest = "sha256:aaaa000000000000000000000000000000000000000000000000000000000001";
    protected const string BetweenDigest = "sha256:5555000000000000000000000000000000000000000000000000000000000003";
    protected const string NewDigest = "sha256:bbbb000000000000000000000000000000000000000000000000000000000002";
    protected const string NewestDigest = "sha256:dddd000000000000000000000000000000000000000000000000000000000005";
    protected const string NewImage = "sha256:cccc000000000000000000000000000000000000000000000000000000000004";

    private protected readonly string _root = Directory.CreateTempSubdirectory("hc-hub-update").FullName;
    private readonly InMemoryDatabaseRoot _database = new();
    private readonly ECDsa _hubKey = Signing.CreateKey();
    private readonly ECDsa _agentKey = Signing.CreateKey();
    private readonly List<ServiceProvider> _hubs = [];
    private protected readonly FakeNetwork _net;
    private protected readonly Server _dev;
    private protected readonly Server _prd;

    /// <summary>Changes the options of the hubs started after it was set.</summary>
    private protected Action<HubOptions> Configure { get; set; } = _ => { };

    /// <summary>The database of the hubs started after it was set; by default one in memory that they all share.</summary>
    private protected Action<DbContextOptionsBuilder>? Database { get; set; }

    /// <summary>True: the database does not answer.</summary>
    private protected bool DatabaseDown { get; set; }

    protected HubUpdatesWorld()
    {
        _net = new FakeNetwork(_agentKey);
        _dev = Add("dev1", production: false);
        _prd = Add("web1", production: true);
    }

    public virtual void Dispose()
    {
        foreach (var hub in _hubs) hub.Dispose();
        _hubKey.Dispose();
        _agentKey.Dispose();
        Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    private protected Server Add(string name, bool production)
    {
        var server = new Server { Id = Guid.NewGuid(), Name = name, AgentUrl = $"http://{name}.test", AgentPublicKeyPem = Signing.ExportPublicPem(_agentKey), Production = production };
        _net.Agents[name + ".test"] = new FakeAgent(server.Id.ToString());
        return server;
    }

    private protected FakeAgent Agent(Server s) => _net.Agents[new Uri(s.AgentUrl).Host];

    /// <summary>A hub process; a second one on the same database and data directory is the hub after a restart.</summary>
    private protected async Task<ServiceProvider> HubAsync(string window, params Server[] servers)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.Configure<HubOptions>(o =>
        {
            o.DataPath = _root;
            o.ImageUpdateWindow = window;
            o.ImageUpdateTimeZone = "UTC";
            o.ImageProductionDelayHours = 24;
            o.ImageLagWarnHours = 0;
            Configure(o);
        });
        services.AddDbContext<HubDbContext>(Database ?? (o => o.UseInMemoryDatabase("hub", _database)));
        services.AddScoped(sp => DatabaseDown ? throw new InvalidOperationException("database is down") : new HubDbContext(sp.GetRequiredService<DbContextOptions<HubDbContext>>()));
        services.Configure<Microsoft.AspNetCore.Identity.IdentityOptions>(o => o.Stores.SchemaVersion = Microsoft.AspNetCore.Identity.IdentitySchemaVersions.Version3);
        services.AddSingleton<IHttpClientFactory>(_net);
        services.AddSingleton<IHubSigningKey>(new AgentRoundTripTests.FixedKey(_hubKey));
        services.AddSingleton<IHostApplicationLifetime>(new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance));
        services.AddScoped<AgentClient>();
        services.AddScoped<AuditService>();
        services.AddSingleton<JobAuditTracker>();
        services.AddSingleton<UnitCache>();
        services.AddSingleton<RegistryClient>();
        services.AddSingleton<ImageService>();
        services.AddSingleton<ComposeService>();
        services.AddSingleton<MailService>();
        services.AddSingleton<ImageLagAlerts>();
        services.AddSingleton<ImageAutoUpdateService>();
        services.AddSingleton(new AgentBinaries(Path.Combine(_root, "shipped")));
        services.AddSingleton<AgentUpdater>();
        services.AddSingleton<AgentAutoUpdateService>();
        var hub = services.BuildServiceProvider();
        _hubs.Add(hub);
        hub.GetRequiredService<ImageService>().PollInterval = TimeSpan.FromMilliseconds(5);
        hub.GetRequiredService<ComposeService>().PollInterval = TimeSpan.FromMilliseconds(5);
        await DbAsync(hub, async db =>
        {
            foreach (var s in servers)
                if (!await db.Servers.AnyAsync(x => x.Id == s.Id)) db.Servers.Add(s);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        });
        return hub;
    }

    private protected static async Task DbAsync(ServiceProvider hub, Func<HubDbContext, Task> use)
    {
        await using var scope = hub.CreateAsyncScope();
        await use(scope.ServiceProvider.GetRequiredService<HubDbContext>());
    }

    private protected static async Task<List<ImageUpdate>> HistoryAsync(ServiceProvider hub)
    {
        await using var scope = hub.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<HubDbContext>().ImageUpdates.AsNoTracking().OrderBy(h => h.Id).ToListAsync();
    }

    private protected static async Task<List<AuditEntry>> AuditAsync(ServiceProvider hub, string action)
    {
        await using var scope = hub.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<HubDbContext>().Audit.AsNoTracking().Where(a => a.Action == action).OrderBy(a => a.Id).ToListAsync();
    }

    private protected static StageImage Stage(string name, string profile) =>
        new(name, "web_" + name, Ref, "sha256:1", OldDigest, "8.5.13-1", DateTimeOffset.UtcNow.AddDays(-14), true, null, "running", profile);

    private protected static ComposeProjectImages Project(string name, params string[] references) =>
        new(name, "running", true, (references.Length > 0 ? references : ["postgres:18"])
            .Select((r, i) => new ComposeServiceImage("s" + i, $"{name}-s{i}-1", "running", r, "sha256:1", "sha256:1", false, false, null)).ToList());

    private protected static ImageUpdateOutcome Outcome(string result, string? toDigest, string? detail = null) =>
        new(result, Ref, "8.5.13-1", OldDigest, toDigest is null ? null : "8.5.14-1", toDigest, detail);

    /// <summary>An update on dev1 that went well, long enough ago for production to follow.</summary>
    private protected ImageUpdate RanOnDev(string digest, double hoursAgo = 48) => new()
    {
        ServerId = _dev.Id, Server = "dev1", Unit = "a", Reference = Ref, ToDigest = digest, Result = "updated", Trigger = "auto",
        StartedAt = DateTimeOffset.UtcNow.AddHours(-hoursAgo), FinishedAt = DateTimeOffset.UtcNow.AddHours(-hoursAgo),
    };

    /// <summary>A window around now, whatever the time of day.</summary>
    private protected static string OpenWindow()
    {
        var now = DateTimeOffset.UtcNow;
        return $"{now.AddHours(-2):HH:mm}-{now.AddHours(2):HH:mm}";
    }

    /// <summary>A window that is closed now.</summary>
    private protected static string ClosedWindow()
    {
        var now = DateTimeOffset.UtcNow;
        return $"{now.AddHours(-4):HH:mm}-{now.AddHours(-2):HH:mm}";
    }

    private protected static Task RoundAsync(ServiceProvider hub, Func<DateTimeOffset>? clock = null) =>
        hub.GetRequiredService<ImageAutoUpdateService>().RunOnceAsync(clock ?? (() => DateTimeOffset.UtcNow), default);

    private protected static async Task UntilAsync(Func<Task<bool>> done, string what)
    {
        for (var i = 0; i < 500; i++)
        {
            if (await done()) return;
            await Task.Delay(20);
        }
        Assert.Fail("timed out: " + what);
    }

    private protected static Task UntilAsync(Func<bool> done, string what) => UntilAsync(() => Task.FromResult(done()), what);

    // ---- the other side ----

    private protected sealed class FakeAgent(string serverId)
    {
        public string ServerId => serverId;
        public List<StageImage> Stages { get; } = [];
        public List<ComposeProjectImages> Projects { get; } = [];
        /// <summary>The updates the hub ordered: kind/name/action.</summary>
        public List<string> Orders { get; } = [];
        /// <summary>What the orders asked for, in the same sequence.</summary>
        public List<ImageUpdateRequest> ImageOrders { get; } = [];
        public List<ComposeUpdateRequest> ComposeOrders { get; } = [];
        public Func<string, ImageUpdateOutcome> OnUpdate { get; set; } = _ => Outcome("updated", NewDigest);
        public Func<string, ComposeUpdateOutcome> OnCompose { get; set; } = _ => new ComposeUpdateOutcome("current", [], [], null);
        /// <summary>Null: the agent does not answer.</summary>
        public Func<List<UnitSummary>>? Units { get; set; }
        /// <summary>The agent does not answer at all.</summary>
        public bool Down { get; set; }
        /// <summary>Jobs stay running while this is set.</summary>
        public bool Busy { get; set; }
        /// <summary>Runs when the hub reads the result of a finished job.</summary>
        public Action OnResult { get; set; } = () => { };
        /// <summary>The agent refuses every order with this answer.</summary>
        public (int Status, string Error)? Refuses { get; set; }
        /// <summary>SHA-256 of the program the agent runs (v1/info), and what an ordered program update does.</summary>
        public string Build { get; set; } = new('0', 64);
        public Func<FakeAgent, string, (int ExitCode, string Output)> OnProgram { get; set; } = (agent, sha) =>
        {
            agent.Build = sha;
            return (0, "[hostcontrol] installed\n");
        };
        private readonly Dictionary<string, JobInfo> _jobs = [];

        /// <summary>The agent restarted: it knows none of its jobs any more.</summary>
        public void ForgetJobs()
        {
            lock (_jobs) _jobs.Clear();
        }

        public (int Status, byte[] Body)? Answer(string path, byte[] request)
        {
            lock (_jobs)
            {
                if (Down) return null;
                var parts = path.Trim('/').Split('/');
                return parts switch
                {
                    ["v1", "info"] => Json(new AgentInfo(serverId, "host", "1.0", ProtocolInfo.SelfUpdateApiVersion, "Debian", "x64", "29", 1, 1, DateTimeOffset.UtcNow, "rev", Build), ProtocolJson.Default.AgentInfo),
                    ["v1", "images"] => Json(new ImagesStatus([.. Stages], null), ProtocolJson.Default.ImagesStatus),
                    ["v1", "compose"] => Json(new ComposeStatus([.. Projects], null), ProtocolJson.Default.ComposeStatus),
                    ["v1", "units"] => Units is null ? null : Json(Units(), ProtocolJson.Default.ListUnitSummary),
                    ["v1", "jobs", var id] => !_jobs.TryGetValue(id, out var job) ? Error(404, "unknown job") : Json(Busy ? Running(job) : Result(job), ProtocolJson.Default.JobInfo),
                    ["v1", "agent", "update"] or ["v1", "units", _, _, _] when Refuses is var (status, error) => Error(status, error),
                    ["v1", "agent", "update"] => Program(JsonSerializer.Deserialize(request, ProtocolJson.Default.UpdateRequest)!.Sha256),
                    ["v1", "units", var kind, var name, var action] => Start(kind, name, action, request),
                    _ => Error(404, "not found"),
                };
            }
        }

        private (int, byte[]) Program(string sha)
        {
            Orders.Add("agent/" + sha[..4]);
            var (exit, output) = OnProgram(this, sha);
            return Job("agent", "agent", "update", exit, output);
        }

        private (int, byte[]) Start(string kind, string name, string action, byte[] request)
        {
            Orders.Add($"{kind}/{name}/{action}");
            string line;
            if (action == "image-update")
            {
                ImageOrders.Add(JsonSerializer.Deserialize(request, ProtocolJson.Default.ImageUpdateRequest)!);
                line = ImageUpdateOutcome.Marker + JsonSerializer.Serialize(OnUpdate(name), ProtocolJson.Default.ImageUpdateOutcome);
            }
            else
            {
                ComposeOrders.Add(JsonSerializer.Deserialize(request, ProtocolJson.Default.ComposeUpdateRequest)!);
                line = ComposeUpdateOutcome.Marker + JsonSerializer.Serialize(OnCompose(name), ProtocolJson.Default.ComposeUpdateOutcome);
            }
            return Job(kind, name, action, 0, line + "\n");
        }

        private (int, byte[]) Job(string kind, string name, string action, int exit, string output)
        {
            var id = Guid.NewGuid().ToString("N");
            var at = DateTimeOffset.UtcNow;
            _jobs[id] = new JobInfo(id, kind, name, action, exit == 0 ? JobStates.Succeeded : JobStates.Failed, at, at, exit, output);
            return Json(Running(_jobs[id]), ProtocolJson.Default.JobInfo);
        }

        private JobInfo Result(JobInfo job)
        {
            OnResult();
            return job;
        }

        private static JobInfo Running(JobInfo job) => job with { State = JobStates.Running, FinishedAt = null, ExitCode = null, Output = "" };

        private static (int, byte[]) Json<T>(T value, JsonTypeInfo<T> type) => (200, JsonSerializer.SerializeToUtf8Bytes(value, type));

        private static (int, byte[]) Error(int status, string error) => (status, JsonSerializer.SerializeToUtf8Bytes(new ErrorResult(error), ProtocolJson.Default.ErrorResult));
    }

    /// <summary>The agents by host name (answers signed like the real one) and ghcr.io, whose tag points at <see cref="Digest"/>.</summary>
    private protected sealed class FakeNetwork(ECDsa agentKey) : HttpMessageHandler, IHttpClientFactory
    {
        public Dictionary<string, FakeAgent> Agents { get; } = [];

        /// <summary>What the registry's tag names; <see cref="OnRegistry"/> runs before each answer.</summary>
        public string Digest { get; set; } = NewDigest;
        public string Version { get; set; } = "8.5.14-1";
        public DateTimeOffset Built { get; set; } = new(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
        public Action OnRegistry { get; set; } = () => { };

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "ghcr.io") return Registry(uri.AbsolutePath);
            var agent = Agents[uri.Host];
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            if (agent.Answer(uri.AbsolutePath, body) is not var (status, answer)) throw new HttpRequestException("connection refused");
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(answer) };
            var ts = Signing.Now();
            var nonce = request.Headers.GetValues(Signing.HeaderNonce).Single();
            response.Headers.Add(Signing.HeaderTimestamp, ts.ToString(System.Globalization.CultureInfo.InvariantCulture));
            lock (agentKey) response.Headers.Add(Signing.HeaderSignature, Signing.Sign(agentKey, Signing.CanonicalResponse(status, nonce, ts, agent.ServerId, answer)));
            return response;
        }

        private HttpResponseMessage Registry(string path)
        {
            if (path.Contains("/manifests/", StringComparison.Ordinal)) OnRegistry();
            var json = path switch
            {
                "/token" => """{"token":"anon"}""",
                _ when path.Contains("/manifests/", StringComparison.Ordinal) => """{"config":{"digest":"sha256:cfg"}}""",
                _ => "{\"config\":" + JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["Labels"] = new Dictionary<string, string>
                    {
                        ["org.opencontainers.image.version"] = Version, ["org.opencontainers.image.created"] = $"{Built:yyyy-MM-ddTHH:mm:ssZ}",
                    },
                }) + "}",
            };
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            response.Headers.Add("Docker-Content-Digest", Digest);
            return response;
        }
    }
}
