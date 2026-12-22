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

/// <summary>The hub's nightly update round and its unit lists, against scripted agents and registry answers.</summary>
public sealed class HubUpdateTests : IDisposable
{
    private const string Ref = "ghcr.io/cpfaffinger/dockerweb:php85";
    private const string OldDigest = "sha256:aaaa000000000000000000000000000000000000000000000000000000000001";
    private const string BetweenDigest = "sha256:5555000000000000000000000000000000000000000000000000000000000003";
    private const string NewDigest = "sha256:bbbb000000000000000000000000000000000000000000000000000000000002";
    private const string NewImage = "sha256:cccc000000000000000000000000000000000000000000000000000000000004";

    private readonly string _root = Directory.CreateTempSubdirectory("hc-hub-update").FullName;
    private readonly InMemoryDatabaseRoot _database = new();
    private readonly ECDsa _hubKey = Signing.CreateKey();
    private readonly ECDsa _agentKey = Signing.CreateKey();
    private readonly FakeNetwork _net;
    private readonly Server _dev;
    private readonly Server _prd;
    private readonly List<ServiceProvider> _hubs = [];

    public HubUpdateTests()
    {
        _net = new FakeNetwork(_agentKey);
        var pem = Signing.ExportPublicPem(_agentKey);
        _dev = new Server { Id = Guid.NewGuid(), Name = "dev1", AgentUrl = "http://dev1.test", AgentPublicKeyPem = pem };
        _prd = new Server { Id = Guid.NewGuid(), Name = "web1", AgentUrl = "http://web1.test", AgentPublicKeyPem = pem, Production = true };
        foreach (var s in new[] { _dev, _prd }) _net.Agents[new Uri(s.AgentUrl).Host] = new FakeAgent(s.Id.ToString());
    }

    public void Dispose()
    {
        foreach (var hub in _hubs) hub.Dispose();
        _hubKey.Dispose();
        _agentKey.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private FakeAgent Agent(Server s) => _net.Agents[new Uri(s.AgentUrl).Host];

    /// <summary>A hub process; a second one on the same database and data directory is the hub after a restart.</summary>
    private async Task<ServiceProvider> HubAsync(string window, params Server[] servers)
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
        });
        services.AddDbContext<HubDbContext>(o => o.UseInMemoryDatabase("hub", _database));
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
        var hub = services.BuildServiceProvider();
        _hubs.Add(hub);
        hub.GetRequiredService<ImageService>().PollInterval = TimeSpan.FromMilliseconds(5);
        hub.GetRequiredService<ComposeService>().PollInterval = TimeSpan.FromMilliseconds(5);
        await using var scope = hub.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
        foreach (var s in servers)
            if (!await db.Servers.AnyAsync(x => x.Id == s.Id)) db.Servers.Add(s);
        await db.SaveChangesAsync();
        return hub;
    }

    private static StageImage Stage(string name, string profile) =>
        new(name, "web_" + name, Ref, "sha256:1", OldDigest, "8.5.13-1", DateTimeOffset.UtcNow.AddDays(-14), true, null, "running", profile);

    private static ComposeProjectImages Project(string name) =>
        new(name, "running", true, [new ComposeServiceImage("app", name + "-app-1", "running", "postgres:18", "sha256:1", "sha256:1", false, false, null)]);

    private static ImageUpdateOutcome Outcome(string result, string? toDigest, string? detail = null) =>
        new(result, Ref, "8.5.13-1", OldDigest, toDigest is null ? null : "8.5.14-1", toDigest, detail);

    /// <summary>A window around now, whatever the time of day.</summary>
    private static string OpenWindow()
    {
        var now = DateTimeOffset.UtcNow;
        return $"{now.AddHours(-2):HH:mm}-{now.AddHours(2):HH:mm}";
    }

    private static Task RoundAsync(ServiceProvider hub, Func<DateTimeOffset>? clock = null) =>
        hub.GetRequiredService<ImageAutoUpdateService>().RunOnceAsync(clock ?? (() => DateTimeOffset.UtcNow), default);

    [Fact]
    public async Task No_update_starts_after_the_window_has_closed()
    {
        var hub = await HubAsync("03:00-05:00", _dev);
        var now = new DateTimeOffset(2026, 12, 18, 4, 58, 0, TimeSpan.Zero);
        var agent = Agent(_dev);
        agent.Stages.AddRange([Stage("a", "dev"), Stage("b", "dev")]);
        agent.Projects.Add(Project("wiki"));
        agent.OnUpdate = _ =>
        {
            now = now.AddMinutes(5); // the first update takes until after the window
            return Outcome("updated", NewDigest);
        };

        await RoundAsync(hub, () => now);
        Assert.Equal(["dockerweb/a/image-update"], agent.Orders);

        // The next night goes on with the rest.
        now = now.AddDays(1).AddMinutes(-30);
        agent.Stages.RemoveAt(0);
        await RoundAsync(hub, () => now);
        Assert.Equal(["dockerweb/a/image-update", "dockerweb/b/image-update", "compose/wiki/compose-update"], agent.Orders);
    }

    [Fact]
    public async Task Production_takes_the_image_that_ran_elsewhere_in_the_same_round()
    {
        var hub = await HubAsync(OpenWindow(), _dev, _prd);
        await using (var scope = hub.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            var at = DateTimeOffset.UtcNow.AddHours(-48);
            db.ImageUpdates.Add(new ImageUpdate { ServerId = _dev.Id, Server = "dev1", Unit = "a", Reference = Ref, ToDigest = BetweenDigest, Result = "updated", Trigger = "auto", StartedAt = at, FinishedAt = at });
            await db.SaveChangesAsync();
        }
        Agent(_dev).Stages.Add(Stage("a", "dev"));
        Agent(_prd).Stages.Add(Stage("shop", "prd"));

        await RoundAsync(hub);
        Assert.Equal(["dockerweb/a/image-update"], Agent(_dev).Orders);
        Assert.Equal(["dockerweb/shop/image-update"], Agent(_prd).Orders);
    }

    [Theory]
    [InlineData("rolled-back", true)]
    [InlineData("failed", false)] // the agent could not name the image
    public async Task Failed_image_is_not_tried_again_after_a_restart_of_the_hub(string result, bool named)
    {
        Agent(_dev).Stages.Add(Stage("a", "dev"));
        Agent(_prd).Stages.Add(Stage("shop", "prd"));
        Agent(_dev).OnUpdate = _ => Outcome(result, named ? NewDigest : null, "not healthy");
        await RoundAsync(await HubAsync(OpenWindow(), _dev, _prd));
        Assert.Single(Agent(_dev).Orders);

        var again = await HubAsync(OpenWindow(), _dev, _prd);
        await RoundAsync(again);
        Assert.Single(Agent(_dev).Orders);
        Assert.Empty(Agent(_prd).Orders); // held back: the update failed elsewhere
        var images = again.GetRequiredService<ImageService>();
        Assert.Equal(NewDigest, images.FailedDigest(_dev.Id, "a"));
        Assert.Contains("anderswo fehlgeschlagen", images.AutoHold(_prd, images.Cached(_prd.Id)!.Stage("shop")!, DateTimeOffset.UtcNow));

        // A removed server no longer holds production back.
        images.Forget(_dev.Id);
        Assert.DoesNotContain("anderswo fehlgeschlagen", images.AutoHold(_prd, images.Cached(_prd.Id)!.Stage("shop")!, DateTimeOffset.UtcNow) ?? "");
    }

    [Fact]
    public async Task Failure_that_was_settled_later_or_on_a_removed_server_is_not_restored()
    {
        var hub = await HubAsync("03:00-05:00", _dev);
        await using (var scope = hub.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            var gone = Guid.NewGuid();
            db.ImageUpdates.AddRange(
                new ImageUpdate { ServerId = _dev.Id, Unit = "a", Result = "rolled-back", ToDigest = NewDigest },
                new ImageUpdate { ServerId = _dev.Id, Unit = "a", Result = "updated", ToDigest = NewDigest },
                new ImageUpdate { ServerId = _dev.Id, Unit = "b", Result = "rolled-back", ToDigest = NewDigest },
                new ImageUpdate { ServerId = _dev.Id, Unit = "b", Result = "skipped" },
                new ImageUpdate { ServerId = gone, Unit = "c", Result = "rolled-back", ToDigest = NewDigest });
            await db.SaveChangesAsync();
        }
        await RoundAsync(hub, () => new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        var images = hub.GetRequiredService<ImageService>();
        Assert.Null(images.FailedDigest(_dev.Id, "a"));
        Assert.Equal(NewDigest, images.FailedDigest(_dev.Id, "b"));
        await using (var scope = hub.CreateAsyncScope())
            Assert.All(scope.ServiceProvider.GetRequiredService<HubDbContext>().ImageUpdates.Where(h => h.Unit == "c").ToList(), h => Assert.Null(images.FailedDigest(h.ServerId, "c")));
    }

    [Fact]
    public async Task Compose_images_that_were_rolled_back_are_held_back_after_a_restart_of_the_hub()
    {
        var agent = Agent(_dev);
        agent.Projects.Add(Project("wiki"));
        var changes = new[] { new ComposeImageChange("app", "wiki-app", "sha256:1", NewImage, null, null), new ComposeImageChange("db", "postgres:18", "sha256:2", NewDigest, null, null) };
        agent.OnCompose = _ => new ComposeUpdateOutcome("rolled-back", changes, [], "app exited");
        await RoundAsync(await HubAsync(OpenWindow(), _dev));
        Assert.Single(agent.Orders);

        var again = await HubAsync(OpenWindow(), _dev);
        Assert.Equal([NewImage, NewDigest], again.GetRequiredService<ComposeService>().FailedImages(_dev.Id, "wiki"));

        again.GetRequiredService<ComposeService>().Forget(_dev.Id);
        Assert.Empty(again.GetRequiredService<ComposeService>().FailedImages(_dev.Id, "wiki"));
        Assert.Empty((await HubAsync(OpenWindow(), _dev)).GetRequiredService<ComposeService>().FailedImages(_dev.Id, "wiki"));
    }

    // ---- unit lists ----

    private static UnitSummary Unit(string state) => new(UnitKinds.Dockerweb, "a", null, "dev", "dockerweb@a", "enabled", "active", state, null, [], null, null);

    [Fact]
    public async Task Last_known_units_keep_the_time_they_were_read()
    {
        var cache = (await HubAsync("03:00-05:00", _dev)).GetRequiredService<UnitCache>();
        var agent = Agent(_dev);
        agent.Units = () => [Unit("running")];
        var first = await cache.GetAsync(_dev.Id, TimeSpan.Zero, default);

        // An action invalidated the list, then the agent did not answer.
        cache.Invalidate(_dev.Id);
        Assert.Equal(first.FetchedAt, cache.Get(_dev.Id)!.FetchedAt);
        agent.Units = null;
        var failed = await cache.GetAsync(_dev.Id, TimeSpan.FromMinutes(1), default);
        Assert.NotNull(failed.Error);
        Assert.Equal(first.FetchedAt, failed.LastKnownAt);
        Assert.Equal("running", Assert.Single(failed.LastKnownUnits!).State);
    }

    [Fact]
    public async Task List_read_while_an_action_started_is_read_again()
    {
        var cache = (await HubAsync("03:00-05:00", _dev)).GetRequiredService<UnitCache>();
        var agent = Agent(_dev);
        agent.Units = () =>
        {
            cache.Invalidate(_dev.Id); // the action starts while the agent's answer is on its way
            return [Unit("running")];
        };
        await cache.GetAsync(_dev.Id, TimeSpan.Zero, default);
        agent.Units = () => [Unit("stopped")];
        var next = await cache.GetAsync(_dev.Id, TimeSpan.FromMinutes(1), default);
        Assert.Equal("stopped", Assert.Single(next.Units!).State);
    }

    // ---- the other side ----

    private sealed class FakeAgent(string serverId)
    {
        public string ServerId => serverId;
        public List<StageImage> Stages { get; } = [];
        public List<ComposeProjectImages> Projects { get; } = [];
        /// <summary>The updates the hub ordered: kind/name/action.</summary>
        public List<string> Orders { get; } = [];
        public Func<string, ImageUpdateOutcome> OnUpdate { get; set; } = _ => Outcome("updated", NewDigest);
        public Func<string, ComposeUpdateOutcome> OnCompose { get; set; } = _ => new ComposeUpdateOutcome("current", [], [], null);
        /// <summary>Null: the agent does not answer.</summary>
        public Func<List<UnitSummary>>? Units { get; set; }
        private readonly Dictionary<string, JobInfo> _jobs = [];

        public (int Status, byte[] Body)? Answer(string path)
        {
            lock (_jobs)
            {
                var parts = path.Trim('/').Split('/');
                return parts switch
                {
                    ["v1", "images"] => Json(new ImagesStatus([.. Stages], null), ProtocolJson.Default.ImagesStatus),
                    ["v1", "compose"] => Json(new ComposeStatus([.. Projects], null), ProtocolJson.Default.ComposeStatus),
                    ["v1", "units"] => Units is null ? null : Json(Units(), ProtocolJson.Default.ListUnitSummary),
                    ["v1", "jobs", var id] => Json(_jobs[id], ProtocolJson.Default.JobInfo),
                    ["v1", "units", var kind, var name, var action] => Json(Start(kind, name, action), ProtocolJson.Default.JobInfo),
                    _ => (404, Encoding.UTF8.GetBytes("{\"error\":\"not found\"}")),
                };
            }
        }

        private JobInfo Start(string kind, string name, string action)
        {
            Orders.Add($"{kind}/{name}/{action}");
            var line = action == "image-update"
                ? ImageUpdateOutcome.Marker + JsonSerializer.Serialize(OnUpdate(name), ProtocolJson.Default.ImageUpdateOutcome)
                : ComposeUpdateOutcome.Marker + JsonSerializer.Serialize(OnCompose(name), ProtocolJson.Default.ComposeUpdateOutcome);
            var id = Guid.NewGuid().ToString("N");
            var at = DateTimeOffset.UtcNow;
            _jobs[id] = new JobInfo(id, kind, name, action, JobStates.Succeeded, at, at, 0, line + "\n");
            return _jobs[id] with { State = JobStates.Running, FinishedAt = null, ExitCode = null, Output = "" };
        }

        private static (int, byte[]) Json<T>(T value, JsonTypeInfo<T> type) => (200, JsonSerializer.SerializeToUtf8Bytes(value, type));
    }

    /// <summary>The agents by host name (answers signed like the real one) and ghcr.io, whose tag points at <see cref="NewDigest"/>.</summary>
    private sealed class FakeNetwork(ECDsa agentKey) : HttpMessageHandler, IHttpClientFactory
    {
        public Dictionary<string, FakeAgent> Agents { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "ghcr.io") return Task.FromResult(Registry(uri.AbsolutePath));
            var agent = Agents[uri.Host];
            if (agent.Answer(uri.AbsolutePath) is not var (status, body)) throw new HttpRequestException("connection refused");
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(body) };
            var ts = Signing.Now();
            var nonce = request.Headers.GetValues(Signing.HeaderNonce).Single();
            response.Headers.Add(Signing.HeaderTimestamp, ts.ToString(System.Globalization.CultureInfo.InvariantCulture));
            lock (agentKey) response.Headers.Add(Signing.HeaderSignature, Signing.Sign(agentKey, Signing.CanonicalResponse(status, nonce, ts, agent.ServerId, body)));
            return Task.FromResult(response);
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
