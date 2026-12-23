using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using HostControl.Agent;
using HostControl.Hub.Api;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HostControl.Tests;

/// <summary>The REST API with token authentication, against a real agent (fake docker/systemctl) and an in-memory database.</summary>
public sealed class HubApiTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("hc-api").FullName;
    private readonly ECDsa _hubKey = Signing.CreateKey();
    private readonly ECDsa _agentKey = Signing.CreateKey();
    private readonly AgentRoundTripTests.FakeRunner _runner = new();
    private readonly Guid _web1 = Guid.NewGuid();
    private readonly Guid _web2 = Guid.NewGuid();
    private readonly Guid _down = Guid.NewGuid();
    private WebApplication? _agent;
    private WebApplication? _hub;
    private string _base = "";

    public async Task InitializeAsync()
    {
        var stages = Directory.CreateDirectory(Path.Combine(_root, "stages")).FullName;
        var compose = Directory.CreateDirectory(Path.Combine(_root, "compose")).FullName;
        var stage = Directory.CreateDirectory(Path.Combine(stages, "stage01")).FullName;
        File.WriteAllText(Path.Combine(stage, "docker-compose.yml"), "services: {}");
        File.WriteAllText(Path.Combine(stage, ".env"), "STAGENAME=stage01\nSTAGE=DEV\nDB_PASSWORD=x\n");
        var prd = Directory.CreateDirectory(Path.Combine(stages, "shop")).FullName;
        File.WriteAllText(Path.Combine(prd, "docker-compose.yml"), "services: {}");
        File.WriteAllText(Path.Combine(prd, ".env"), "STAGENAME=shop\nDOCKERWEB_PROFILE=prd\n");
        _runner.StageDir = stage;

        var agentPort = AgentRoundTripTests.FreePort();
        var config = new AgentConfig
        {
            ServerId = _web1.ToString(),
            Name = "web1",
            Listen = $"127.0.0.1:{agentPort}",
            HubPublicKeysPem = [Signing.ExportPublicPem(_hubKey)],
            StagesRoot = stages,
            ComposeRoot = compose,
        };
        _agent = AgentHost.Build(new AgentState(config, _agentKey), _runner, [], monitor: new MonitorOptions(Directory.CreateDirectory(Path.Combine(_root, "monitor")).FullName)
        {
            LegacyConfig = Path.Combine(_root, "pulseservice.conf"),
        });
        await _agent.StartAsync();

        var hubPort = AgentRoundTripTests.FreePort();
        _base = $"http://127.0.0.1:{hubPort}";
        var options = new HubOptions { PublicUrl = _base };
        var builder = WebApplication.CreateBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls(_base);
        var s = builder.Services;
        s.Configure<HubOptions>(o =>
        {
            o.PublicUrl = _base;
            o.MonitorMailTo = "ops@example.com";
            o.MonitorMailFrom = "{host}@example.com";
        });
        s.AddDbContext<HubDbContext>(o => o.UseInMemoryDatabase("api-" + _web1));
        s.AddIdentityCore<HubUser>(o => o.Stores.SchemaVersion = IdentitySchemaVersions.Version3)
            .AddRoles<IdentityRole>().AddEntityFrameworkStores<HubDbContext>();
        s.AddHttpContextAccessor();
        s.AddSingleton<IHttpClientFactory>(new AgentRoundTripTests.SimpleHttpFactory());
        s.AddSingleton<IHubSigningKey>(new AgentRoundTripTests.FixedKey(_hubKey));
        s.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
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
        s.AddHubApi(options);
        _hub = builder.Build();
        HubErrors.Use(_hub);
        _hub.UseRouting();
        _hub.UseRateLimiter();
        _hub.UseAuthentication();
        _hub.UseAuthorization();
        HubApi.Map(_hub);
        await _hub.StartAsync();

        await using var scope = _hub.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var roles = sp.GetRequiredService<RoleManager<IdentityRole>>();
        foreach (var role in Roles.All) await roles.CreateAsync(new IdentityRole(role));
        var users = sp.GetRequiredService<UserManager<HubUser>>();
        foreach (var (name, role) in new[] { ("alice", Roles.Admin), ("olga", Roles.Operator), ("vic", Roles.Viewer) })
        {
            var user = new HubUser { UserName = name };
            await users.CreateAsync(user);
            await users.AddToRoleAsync(user, role);
        }
        var db = sp.GetRequiredService<HubDbContext>();
        db.Servers.Add(new Server { Id = _web1, Name = "web1", AgentUrl = $"http://127.0.0.1:{agentPort}", AgentPublicKeyPem = Signing.ExportPublicPem(_agentKey) });
        db.Servers.Add(new Server { Id = _web2, Name = "web2", AgentUrl = "https://web2-agent.example.com" });
        // Enrolled, but nothing listens on its port: an agent that is down or restarting.
        db.Servers.Add(new Server { Id = _down, Name = "down", AgentUrl = $"http://127.0.0.1:{AgentRoundTripTests.FreePort()}", AgentPublicKeyPem = Signing.ExportPublicPem(_agentKey) });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        if (_hub is not null) await _hub.DisposeAsync();
        if (_agent is not null) await _agent.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private async Task<string> TokenAsync(string user, IEnumerable<string> scopes, Guid[]? servers = null, TimeSpan? lifetime = null)
    {
        await using var scope = _hub!.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var u = await sp.GetRequiredService<UserManager<HubUser>>().FindByNameAsync(user);
        var role = await ApiTokenService.RoleOfAsync(sp.GetRequiredService<HubDbContext>(), u!.Id);
        return (await sp.GetRequiredService<ApiTokenService>().CreateAsync(u, role, "test", scopes, servers ?? [], lifetime)).Secret;
    }

    private HttpClient Client(string? token = null)
    {
        var http = new HttpClient { BaseAddress = new Uri(_base + "/api/v1/") };
        if (token is not null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    private static async Task<string> ErrorOf(HttpResponseMessage r) => (await r.Content.ReadFromJsonAsync<ErrorResult>())!.Error;

    [Fact]
    public async Task Missing_unknown_and_cookie_less_calls_get_401_with_a_reason()
    {
        var none = await Client().GetAsync("me");
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        var error = await ErrorOf(none);
        Assert.Contains("missing Authorization", error);
        Assert.Contains("Bearer", none.Headers.WwwAuthenticate.ToString());
        // An agent that knows nothing but the URL is led to the documentation.
        Assert.Contains($"{_base}/api/v1/guide.md", error);
        Assert.Contains("rel=\"service-desc\"", none.Headers.GetValues("Link").Single());

        var unknown = await Client(ApiTokenService.NewSecret()).GetAsync("servers");
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.StartsWith("token unknown;", await ErrorOf(unknown));
    }

    [Fact]
    public async Task Me_shows_the_owner_and_usable_scopes()
    {
        var token = await TokenAsync("olga", ApiScopes.WritePreset(Roles.Operator));
        var me = await Client(token).GetFromJsonAsync<JsonElement>("me");
        Assert.Equal("olga", me.GetProperty("user").GetString());
        Assert.Equal("operator", me.GetProperty("role").GetString());
        var scopes = me.GetProperty("scopes").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains(ApiScopes.UnitsControl, scopes);
        Assert.DoesNotContain(ApiScopes.ServersWrite, scopes);
        Assert.Equal(JsonValueKind.Null, me.GetProperty("servers").ValueKind);
    }

    [Fact]
    public async Task Scopes_beyond_the_role_cannot_be_granted()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => TokenAsync("vic", [ApiScopes.UnitsControl]));
        await Assert.ThrowsAsync<ArgumentException>(() => TokenAsync("olga", [ApiScopes.UsersRead]));
        await Assert.ThrowsAsync<ArgumentException>(() => TokenAsync("alice", ["root:everything"]));
        await Assert.ThrowsAsync<ArgumentException>(() => TokenAsync("alice", [ApiScopes.UsersRead], [_web1]));
    }

    [Theory]
    [InlineData("bot [admin]")]
    [InlineData("line\nbreak")]
    [InlineData("a|b")]
    [InlineData("<script>")]
    public async Task Token_names_that_could_fake_log_entries_are_refused(string name)
    {
        await using var scope = _hub!.Services.CreateAsyncScope();
        var user = await scope.ServiceProvider.GetRequiredService<UserManager<HubUser>>().FindByNameAsync("vic");
        await Assert.ThrowsAsync<ArgumentException>(() =>
            scope.ServiceProvider.GetRequiredService<ApiTokenService>().CreateAsync(user!, Roles.Viewer, name, [ApiScopes.ServersRead], [], null));
    }

    [Fact]
    public async Task Read_token_lists_units_but_cannot_restart()
    {
        var http = Client(await TokenAsync("alice", ApiScopes.ReadPreset(Roles.Admin)));
        var all = await http.GetFromJsonAsync<JsonElement>("units");
        var web1 = all.EnumerateArray().Single(r => r.GetProperty("server").GetString() == "web1");
        Assert.Equal(JsonValueKind.Null, web1.GetProperty("error").ValueKind);
        Assert.Contains(web1.GetProperty("units").EnumerateArray(), u => u.GetProperty("name").GetString() == "stage01");
        var web2 = all.EnumerateArray().Single(r => r.GetProperty("server").GetString() == "web2");
        Assert.Equal("not enrolled yet", web2.GetProperty("error").GetString());

        var detail = await http.GetFromJsonAsync<UnitDetail>("servers/web1/units/dockerweb/stage01");
        Assert.True(detail!.Env.Single(e => e.Key == "DB_PASSWORD").Masked);

        var restart = await http.PostAsync("servers/web1/units/dockerweb/stage01/restart", null);
        Assert.Equal(HttpStatusCode.Forbidden, restart.StatusCode);
        Assert.Contains("lacks scope units:control", await ErrorOf(restart));
        Assert.DoesNotContain(_runner.Calls, c => c.StartsWith("systemctl restart", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restart_runs_as_job_and_lands_in_the_audit_log_with_the_token_name()
    {
        var http = Client(await TokenAsync("olga", [ApiScopes.UnitsRead, ApiScopes.UnitsControl, ApiScopes.AuditRead]));
        var started = await http.PostAsync($"servers/{_web1}/units/dockerweb/stage01/restart", null);
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var job = (await started.Content.ReadFromJsonAsync<JobInfo>())!;

        var done = await http.GetFromJsonAsync<JobInfo>($"servers/web1/jobs/{job.Id}?wait=10");
        Assert.Equal(JobStates.Succeeded, done!.State);
        Assert.Contains("systemctl restart dockerweb@stage01", done.Output);

        // The hub follows the job by itself; its entry comes a moment later.
        var audit = await HubCoreHarness.EventuallyAsync(() => http.GetFromJsonAsync<List<ApiAuditEntry>>("audit?server=web1"),
            l => l!.Any(e => e.Action == "restart-done"));
        Assert.Contains(audit!, e => e.Action == "restart" && e.User == "olga [test]" && e.Unit == "dockerweb/stage01" && e.Success);
        Assert.Contains(audit!, e => e.Action == "restart-done" && e.User == "olga [test]" && e.Success && e.Detail == $"job {job.Id}, exit 0");
    }

    private int UnitListCalls()
    {
        lock (_runner.Calls) return _runner.Calls.Count(c => c == "docker ps -aq --no-trunc");
    }

    [Fact]
    public async Task Unit_lists_come_from_the_hub_until_they_are_too_old()
    {
        var http = Client(await TokenAsync("vic", [ApiScopes.UnitsRead]));
        var first = await http.GetFromJsonAsync<List<ApiServerUnits>>("units");
        var calls = UnitListCalls();
        Assert.Equal(1, calls);
        Assert.NotNull(first!.Single(r => r.Server == "web1").FetchedAt);

        // Within maxAge the hub answers from its list; maxAge=0 asks the agent again.
        await http.GetFromJsonAsync<List<ApiServerUnits>>("units");
        Assert.Equal(calls, UnitListCalls());
        await http.GetFromJsonAsync<List<ApiServerUnits>>("units?maxAge=0");
        Assert.Equal(calls + 1, UnitListCalls());

        // An action makes the list stale at once.
        _hub!.Services.GetRequiredService<UnitCache>().Invalidate(_web1);
        await http.GetFromJsonAsync<List<ApiServerUnits>>("units");
        Assert.Equal(calls + 2, UnitListCalls());
    }

    [Fact]
    public async Task Readers_at_the_same_moment_share_one_agent_call()
    {
        var cache = _hub!.Services.GetRequiredService<UnitCache>();
        var all = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => cache.GetAsync(_web1, TimeSpan.Zero, default)));
        Assert.All(all, s => Assert.Null(s.Error));
        Assert.Equal(1, UnitListCalls());

        // An agent that does not answer gives an error in the list, the server shows it.
        var down = await cache.GetAsync(_down, TimeSpan.Zero, default);
        Assert.Null(down.Units);
        Assert.NotNull(down.Error);
        await using var scope = _hub.Services.CreateAsyncScope();
        Assert.Equal(down.Error, (await scope.ServiceProvider.GetRequiredService<HubDbContext>().Servers.FindAsync(_down))!.LastError);
    }

    [Fact]
    public async Task Unreachable_agent_answers_503_with_a_json_error()
    {
        // 503, not 502: Cloudflare replaces an origin 502 with its own plain-text page.
        var r = await Client(await TokenAsync("vic", [ApiScopes.ServersRead])).GetAsync("servers/down/agent");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.StartsWith("agent:", await ErrorOf(r));
    }

    [Fact]
    public async Task Production_stop_needs_the_unit_name_as_confirmation()
    {
        // shop is a stage with profile prd: without production:control the hub refuses before the agent is asked.
        var plain = await Client(await TokenAsync("olga", [ApiScopes.UnitsControl])).PostAsJsonAsync("servers/web1/units/dockerweb/shop/stop", new ActionRequest("shop"));
        Assert.Equal(HttpStatusCode.Forbidden, plain.StatusCode);
        Assert.Contains("production:control", await ErrorOf(plain));

        var http = Client(await TokenAsync("olga", [ApiScopes.UnitsControl, ApiScopes.ProductionControl]));
        var refused = await http.PostAsync("servers/web1/units/dockerweb/shop/stop", null);
        Assert.Equal((HttpStatusCode)428, refused.StatusCode);
        Assert.Contains("confirmation", await ErrorOf(refused));

        var confirmed = await http.PostAsJsonAsync("servers/web1/units/dockerweb/shop/stop", new ActionRequest("shop"));
        Assert.Equal(HttpStatusCode.Accepted, confirmed.StatusCode);
    }

    [Fact]
    public async Task Images_are_listed_and_updated_with_the_production_rules()
    {
        var read = Client(await TokenAsync("vic", [ApiScopes.UnitsRead]));
        var images = await read.GetFromJsonAsync<JsonElement>("servers/web1/images");
        var stages = images.GetProperty("stages").EnumerateArray().ToList();
        Assert.Equal(["shop", "stage01"], stages.Select(x => x.GetProperty("name").GetString()).Order());
        // dockerweb:php85 is no ghcr.io image: the hub cannot ask a registry and says so.
        Assert.All(stages, x => Assert.Equal("unknown", x.GetProperty("state").GetString()));
        Assert.Equal(HttpStatusCode.Forbidden, (await read.PostAsync("servers/web1/units/dockerweb/stage01/image-update", null)).StatusCode);

        var plain = Client(await TokenAsync("olga", [ApiScopes.UnitsControl, ApiScopes.UnitsRead]));
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.PostAsync("servers/web1/units/dockerweb/shop/image-update", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await plain.PostAsync("servers/web1/units/compose/wiki/image-update", null)).StatusCode);
        var started = await plain.PostAsync("servers/web1/units/dockerweb/stage01/image-update", null);
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);

        var prd = Client(await TokenAsync("olga", [ApiScopes.UnitsControl, ApiScopes.ProductionControl]));
        Assert.Equal((HttpStatusCode)428, (await prd.PostAsync("servers/web1/units/dockerweb/shop/image-update", null)).StatusCode);

        // The hub follows the job and writes the history (the fake docker has no running image: skipped). The entry can be
        // there from the start, as "running".
        List<ApiImageUpdate>? history = null;
        for (var i = 0; i < 100 && history?.FirstOrDefault() is null or { Result: "running" }; i++)
        {
            await Task.Delay(100);
            history = await plain.GetFromJsonAsync<List<ApiImageUpdate>>("image-updates?server=web1&unit=dockerweb/stage01");
        }
        var entry = Assert.Single(history!);
        Assert.Equal(("stage01", "manual", "skipped"), (entry.Unit, entry.Trigger, entry.Result));
        Assert.StartsWith("olga [", entry.User);
    }

    [Fact]
    public async Task Production_server_guards_all_its_units()
    {
        var admin = Client(await TokenAsync("alice", [ApiScopes.ServersRead, ApiScopes.ServersWrite]));
        var marked = await admin.PutAsJsonAsync("servers/web1/production", new ApiProductionRequest(true));
        Assert.Equal(HttpStatusCode.OK, marked.StatusCode);
        Assert.True((await marked.Content.ReadFromJsonAsync<ApiServer>())!.Production);

        // stage01 is a dev stage, but on a production server.
        var plain = await Client(await TokenAsync("olga", [ApiScopes.UnitsControl, ApiScopes.BackupsWrite])).PostAsync("servers/web1/units/dockerweb/stage01/restart", null);
        Assert.Equal(HttpStatusCode.Forbidden, plain.StatusCode);
        Assert.Contains("marked as production", await ErrorOf(plain));

        var prod = Client(await TokenAsync("olga", [ApiScopes.UnitsControl, ApiScopes.BackupsWrite, ApiScopes.ProductionControl]));
        var unconfirmed = await prod.PostAsync("servers/web1/units/dockerweb/stage01/restart", null);
        Assert.Equal((HttpStatusCode)428, unconfirmed.StatusCode);
        Assert.Contains("production server web1", await ErrorOf(unconfirmed));
        Assert.Equal(HttpStatusCode.Accepted, (await prod.PostAsJsonAsync("servers/web1/units/dockerweb/stage01/restart", new ActionRequest("stage01"))).StatusCode);
        var delete = await prod.DeleteAsync("servers/web1/units/dockerweb/stage01/backups/3");
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);

        // Taking the mark away needs production:control as well.
        var unmark = await admin.PutAsJsonAsync("servers/web1/production", new ApiProductionRequest(false));
        Assert.Equal(HttpStatusCode.Forbidden, unmark.StatusCode);
        var adminProd = Client(await TokenAsync("alice", [ApiScopes.ServersWrite, ApiScopes.ProductionControl]));
        Assert.Equal(HttpStatusCode.OK, (await adminProd.PutAsJsonAsync("servers/web1/production", new ApiProductionRequest(false))).StatusCode);
    }

    [Fact]
    public async Task Agent_url_can_be_moved_and_the_host_gets_a_command_without_secret()
    {
        var admin = Client(await TokenAsync("alice", [ApiScopes.ServersRead, ApiScopes.ServersWrite, ApiScopes.AuditRead]));
        var original = (await admin.GetFromJsonAsync<ApiServer>("servers/web1"))!.AgentUrl;

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("servers/web1/agent-url", new ApiAgentUrlRequest("https://web1-agent.example.com/path"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("servers/web1/agent-url", new ApiAgentUrlRequest("ftp://web1"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("servers/web1/agent-url", new ApiAgentUrlRequest("https://web1-agent.example.com/#x"))).StatusCode);
        var canonical = await admin.PutAsJsonAsync("servers/web1/agent-url", new ApiAgentUrlRequest("HTTPS://Web1-Agent.Example.com:443/"));
        Assert.Equal("https://web1-agent.example.com", (await canonical.Content.ReadFromJsonAsync<ApiAgentUrlChanged>())!.Server.AgentUrl);

        var moved = await admin.PutAsJsonAsync("servers/web1/agent-url", new ApiAgentUrlRequest("http://127.0.0.1:1/"));
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        var changed = (await moved.Content.ReadFromJsonAsync<ApiAgentUrlChanged>())!;
        Assert.Equal("http://127.0.0.1:1", changed.Server.AgentUrl);
        Assert.Contains("--agent-url http://127.0.0.1:1", changed.HostCommand);
        Assert.DoesNotContain("TOKEN", changed.HostCommand);
        // The hub calls the new address at once.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await admin.GetAsync("servers/web1/agent")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("servers/web1/agent-url", new ApiAgentUrlRequest(original))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("servers/web1/agent")).StatusCode);
        var audit = await admin.GetStringAsync("audit?action=server-url");
        Assert.Contains("http://127.0.0.1:1", audit);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await Client(await TokenAsync("alice", [ApiScopes.ServersRead])).PutAsJsonAsync("servers/web1/agent-url", new ApiAgentUrlRequest(original))).StatusCode);
    }

    [Fact]
    public async Task Monitor_settings_go_to_the_agent_and_its_events_into_the_audit_log()
    {
        var admin = Client(await TokenAsync("alice", [ApiScopes.ServersRead, ApiScopes.ServersWrite, ApiScopes.ProductionControl, ApiScopes.AuditRead])); // web1 has a prd stage
        var status = await admin.GetFromJsonAsync<MonitorStatus>("servers/web1/monitor");
        Assert.False(status!.Settings.Enabled);
        Assert.Null(status.Legacy);

        var refused = await admin.PutAsJsonAsync("servers/web1/monitor", new MonitorSettings(Enabled: true, IntervalSeconds: 5));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("intervalSeconds", await ErrorOf(refused));

        var saved = await admin.PutAsJsonAsync("servers/web1/monitor",
            new MonitorSettings(Enabled: true, Checks: [new MonitorCheck("dockerweb/shop", "http://127.0.0.1:1/health", AutoRestart: false)]));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var settings = (await saved.Content.ReadFromJsonAsync<MonitorStatus>())!.Settings;
        Assert.True(settings.Enabled);
        Assert.Equal(["ops@example.com"], settings.MailTo); // the hub's default recipients
        Assert.Equal("{host}@example.com", settings.MailFrom);
        Assert.Equal("http://127.0.0.1:1/health", Assert.Single(settings.Checks!).Url);
        Assert.True((await admin.GetFromJsonAsync<MonitorStatus>("servers/web1/monitor"))!.Settings.Enabled);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await admin.GetAsync("servers/down/monitor")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.GetAsync("servers/web2/monitor")).StatusCode);
        var viewer = Client(await TokenAsync("vic", [ApiScopes.ServersRead]));
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("servers/web1/monitor")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync("servers/web1/monitor", settings)).StatusCode);

        // The monitor's events reach the audit log once each, with the time they happened.
        var at = DateTimeOffset.UtcNow.AddMinutes(-3);
        MonitorEvent[] events = [new(1, at, "dockerweb/shop", "restarted", "HTTP 502 - neu gestartet, läuft wieder"), new(2, at.AddMinutes(1), "dockerweb/shop", "recovered", "läuft wieder")];
        await using (var scope = _hub!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            var audit = scope.ServiceProvider.GetRequiredService<AuditService>();
            var server = await db.Servers.FindAsync(_web1);
            await MonitorRefreshService.ImportEventsAsync(db, audit, server!, events);
            await MonitorRefreshService.ImportEventsAsync(db, audit, server!, events);
            Assert.Equal(2, server!.MonitorEventId);
        }
        var entries = await admin.GetFromJsonAsync<List<ApiAuditEntry>>("audit?action=monitor-");
        Assert.Equal(["monitor-recovered", "monitor-restarted", "monitor-settings", "monitor-settings"], entries!.Select(e => e.Action));
        Assert.Equal("monitor", entries![1].User);
        Assert.Equal("dockerweb/shop", entries[1].Unit);
    }

    [Fact]
    public async Task Unit_monitor_is_read_and_changed_per_unit()
    {
        var admin = Client(await TokenAsync("alice", [ApiScopes.ServersRead, ApiScopes.ServersWrite, ApiScopes.ProductionControl, ApiScopes.UnitsRead]));
        var before = await admin.GetFromJsonAsync<ApiUnitMonitor>("servers/web1/units/dockerweb/shop/monitor");
        Assert.Equal("containers", before!.Mode);
        Assert.False(before.MonitorEnabled);

        var bad = await admin.PutAsJsonAsync("servers/web1/units/dockerweb/shop/monitor", new ApiUnitMonitorRequest("url"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("servers/web1/units/dockerweb/shop/monitor", new ApiUnitMonitorRequest("sometimes"))).StatusCode);

        var put = await admin.PutAsJsonAsync("servers/web1/units/dockerweb/shop/monitor",
            new ApiUnitMonitorRequest("url", ["http://127.0.0.1:1/health", "http://127.0.0.1:2/health"], AutoRestart: false));
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var after = (await put.Content.ReadFromJsonAsync<ApiUnitMonitor>())!;
        Assert.Equal("url", after.Mode);
        Assert.Equal(["http://127.0.0.1:1/health", "http://127.0.0.1:2/health"], after.Urls);
        Assert.False(after.AutoRestart);
        // The server-wide values stay as they were.
        Assert.False((await admin.GetFromJsonAsync<MonitorStatus>("servers/web1/monitor"))!.Settings.Enabled);

        var viewer = Client(await TokenAsync("vic", [ApiScopes.UnitsRead]));
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("servers/web1/units/dockerweb/shop/monitor")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync("servers/web1/units/dockerweb/shop/monitor", new ApiUnitMonitorRequest("off"))).StatusCode);
    }

    [Fact]
    public async Task Hub_replaces_an_old_cron_script_by_itself_only_when_every_entry_is_a_unit()
    {
        const string cron = "*/5 * * * * /usr/local/bin/pulseservice.sh >> /var/log/pulseservice.log 2>&1\n";
        _runner.Crontab = cron;
        var conf = Path.Combine(_root, "pulseservice.conf");
        File.WriteAllText(conf, "[shop]\nurl=http://127.0.0.1:1/health\ncommand=systemctl restart dockerweb@shop.service\n" +
                                "[bridge]\nurl=http://127.0.0.1:2/\ncommand=systemctl restart fiskus-bridge.service\n");
        MonitorRefreshService Service() => new(_hub!.Services.GetRequiredService<IServiceScopeFactory>(),
            _hub.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<HubOptions>>(),
            _hub.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(), NullLogger<MonitorRefreshService>.Instance);
        var admin = Client(await TokenAsync("alice", [ApiScopes.ServersRead, ApiScopes.AuditRead]));

        // fiskus-bridge.service is no unit: switching the script off would leave it unwatched.
        await Service().RunOnceAsync(default);
        Assert.Equal(cron, _runner.Crontab);
        Assert.False((await admin.GetFromJsonAsync<MonitorStatus>("servers/web1/monitor"))!.Settings.Enabled);
        var refused = (await admin.GetFromJsonAsync<List<ApiAuditEntry>>("audit?action=monitor-takeover"))!.Single();
        Assert.False(refused.Success);
        Assert.Contains("fiskus-bridge.service", refused.Detail);

        File.WriteAllText(conf, "[shop]\nurl=http://127.0.0.1:1/health\ncommand=systemctl restart dockerweb@shop.service\n");
        await Service().RunOnceAsync(default);
        Assert.StartsWith("#hostcontrol-off# */5", _runner.Crontab);
        var status = (await admin.GetFromJsonAsync<MonitorStatus>("servers/web1/monitor"))!;
        Assert.True(status.Settings.Enabled);
        Assert.Equal("http://127.0.0.1:1/health", status.Settings.Checks!.Single(c => c.Unit == "dockerweb/shop").Url);
        Assert.Equal(["ops@example.com"], status.Settings.MailTo);
        Assert.False(status.Legacy!.CronActive);
        var done = (await admin.GetFromJsonAsync<List<ApiAuditEntry>>("audit?action=monitor-takeover"))!.First();
        Assert.True(done.Success);
        Assert.Equal("auto", done.User);

        // Nothing more to do in the next round.
        var calls = _runner.Calls.Count(c => c.StartsWith("crontab -u", StringComparison.Ordinal));
        await Service().RunOnceAsync(default);
        Assert.Equal(calls, _runner.Calls.Count(c => c.StartsWith("crontab -u", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Demoted_owner_takes_the_write_scopes_of_the_token_along()
    {
        var token = await TokenAsync("olga", [ApiScopes.UnitsRead, ApiScopes.UnitsControl]);
        await using (var scope = _hub!.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<HubUser>>();
            await Roles.SetAsync(users, (await users.FindByNameAsync("olga"))!, Roles.Viewer);
        }
        var r = await Client(token).PostAsync("servers/web1/units/dockerweb/stage01/restart", null);
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Contains("role (viewer) no longer allows", await ErrorOf(r));
        Assert.Equal(HttpStatusCode.OK, (await Client(token).GetAsync("servers/web1/units")).StatusCode);
    }

    [Fact]
    public async Task Token_limited_to_a_server_sees_only_that_one()
    {
        var http = Client(await TokenAsync("alice", ApiScopes.AllowedFor(Roles.Admin).Where(s => !s.StartsWith("users:", StringComparison.Ordinal)), [_web1]));
        var servers = await http.GetFromJsonAsync<List<ApiServer>>("servers");
        Assert.Equal(["web1"], servers!.Select(s => s.Name));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("servers/web2")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"servers/{_web2}/units")).StatusCode);

        var add = await http.PostAsJsonAsync("servers", new ApiAddServerRequest("web3", "https://web3-agent.example.com"));
        Assert.Equal(HttpStatusCode.Forbidden, add.StatusCode);
        Assert.Contains("limited to certain servers", await ErrorOf(add));
    }

    [Fact]
    public async Task Revoked_and_expired_tokens_stop_working()
    {
        var token = await TokenAsync("vic", [ApiScopes.ServersRead]);
        Assert.Equal(HttpStatusCode.OK, (await Client(token).GetAsync("servers")).StatusCode);
        await using (var scope = _hub!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            var row = await db.ApiTokens.SingleAsync(t => t.TokenHash == Secrets.Hash(token));
            Assert.NotNull(row.LastUsedAt);
            await scope.ServiceProvider.GetRequiredService<ApiTokenService>().RevokeAsync(row.Id, row.UserId);
        }
        var revoked = await Client(token).GetAsync("servers");
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        Assert.StartsWith("token revoked;", await ErrorOf(revoked));

        var expiring = await TokenAsync("vic", [ApiScopes.ServersRead], lifetime: TimeSpan.FromMilliseconds(1));
        await Task.Delay(20);
        Assert.StartsWith("token expired;", await ErrorOf(await Client(expiring).GetAsync("servers")));
    }

    [Fact]
    public async Task Admin_adds_a_server_and_gets_its_install_command()
    {
        var http = Client(await TokenAsync("alice", [ApiScopes.ServersRead, ApiScopes.ServersWrite]));
        var r = await http.PostAsJsonAsync("servers", new ApiAddServerRequest("Web3", "https://web3-agent.example.com/"));
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var created = (await r.Content.ReadFromJsonAsync<ApiServerCreated>())!;
        Assert.Equal("web3", created.Server.Name);
        Assert.False(created.Server.Enrolled);
        // The token travels in the environment, not on the command line of the script.
        Assert.Contains("HOSTCONTROL_ENROLL_TOKEN=", created.InstallCommand);
        Assert.DoesNotContain("--token", created.InstallCommand);
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync("servers", new ApiAddServerRequest("web3", "https://x.example.com"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("servers", new ApiAddServerRequest("web 4", "https://x.example.com"))).StatusCode);

        Assert.Equal((HttpStatusCode)428, (await http.DeleteAsync("servers/web3")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.DeleteAsync("servers/web3?confirm=web3")).StatusCode);
    }

    [Fact]
    public async Task Users_keep_at_least_one_admin_and_owners_cannot_change_themselves()
    {
        var http = Client(await TokenAsync("alice", [ApiScopes.UsersRead, ApiScopes.UsersWrite, ApiScopes.ProductionControl]));
        var self = await http.PutAsJsonAsync("users/alice/role", new ApiRoleRequest(Roles.Viewer));
        Assert.Equal(HttpStatusCode.Forbidden, self.StatusCode);

        var invite = await http.PostAsJsonAsync("users", new ApiInviteRequest("nina", Roles.Operator));
        Assert.Equal(HttpStatusCode.Created, invite.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PutAsJsonAsync("users/olga/role", new ApiRoleRequest(Roles.Admin))).StatusCode);

        var users = await http.GetFromJsonAsync<List<ApiUser>>("users");
        Assert.Equal(Roles.Operator, users!.Single(u => u.Name == "nina").Role);
        Assert.Equal(Roles.Admin, users!.Single(u => u.Name == "olga").Role);
        Assert.Equal(HttpStatusCode.OK, (await http.DeleteAsync("users/nina")).StatusCode);

        // Sign-in names are ASCII: refused with the hub's own text, not with Identity's.
        var umlaut = await http.PostAsJsonAsync("users", new ApiInviteRequest("jörg", Roles.Viewer));
        Assert.Equal(HttpStatusCode.BadRequest, umlaut.StatusCode);
        Assert.StartsWith("Name: 2-64 Zeichen", await ErrorOf(umlaut));
    }

    [Fact]
    public async Task Removed_server_leaves_no_image_state_in_the_hub()
    {
        var http = Client(await TokenAsync("alice", [ApiScopes.ServersWrite, ApiScopes.UnitsRead]));
        await http.GetAsync("servers/web1/images");
        await http.GetAsync("servers/web1/compose");
        var (images, compose) = (_hub!.Services.GetRequiredService<ImageService>(), _hub.Services.GetRequiredService<ComposeService>());
        Assert.NotNull(images.Cached(_web1));
        Assert.NotNull(compose.Cached(_web1));

        Assert.Equal(HttpStatusCode.OK, (await http.DeleteAsync("servers/web1?confirm=web1")).StatusCode);
        Assert.Null(images.Cached(_web1));
        Assert.Null(compose.Cached(_web1));
    }

    [Fact]
    public async Task Cli_takes_server_names_in_any_case()
    {
        Assert.Equal(0, await HostControl.Hub.Cli.AdminAsync(_hub!.Services, ["check", " WEB1 "]));
        Assert.Equal(1, await HostControl.Hub.Cli.AdminAsync(_hub.Services, ["check", "nope"]));
    }

    [Fact]
    public async Task OpenApi_document_and_guide_describe_every_operation_and_its_scope()
    {
        var http = new HttpClient();
        var doc = await http.GetFromJsonAsync<JsonElement>(_base + "/api/v1/openapi.json");
        var operations = doc.GetProperty("paths").EnumerateObject()
            .SelectMany(p => p.Value.EnumerateObject().Select(o => o.Value)).ToList();
        var ids = operations.Select(o => o.GetProperty("operationId").GetString()).ToHashSet();
        foreach (var id in new[] { "getMe", "listServers", "addServer", "listAllUnits", "getUnit", "getUnitLogs", "restartUnit", "saveBackup",
                     "restoreBackup", "deleteBackup", "getJob", "listAudit", "inviteUser", "updateAgent", "listImages", "updateImage", "listImageUpdates", "listCompose", "updateCompose" })
            Assert.Contains(id, ids);
        Assert.All(operations, o => Assert.True(o.TryGetProperty("security", out _)));
        var restart = operations.Single(o => o.GetProperty("operationId").GetString() == "restartUnit");
        Assert.Contains("Required scope: `units:control`", restart.GetProperty("description").GetString());
        Assert.Equal("bearer", doc.GetProperty("components").GetProperty("securitySchemes").GetProperty("token").GetProperty("scheme").GetString());
        Assert.Contains("| `backups:restore` | operator |", doc.GetProperty("info").GetProperty("description").GetString());

        Assert.Equal("units:control", restart.GetProperty("x-required-scope").GetString());
        Assert.Equal("operator", restart.GetProperty("x-minimum-role").GetString());

        // Numbers are plain integers with their range, not "integer or string".
        var getJob = operations.Single(o => o.GetProperty("operationId").GetString() == "getJob");
        var wait = getJob.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "wait").GetProperty("schema");
        Assert.Equal("integer", wait.GetProperty("type").GetString());
        Assert.Equal(60, wait.GetProperty("maximum").GetInt32());
        var save = operations.Single(o => o.GetProperty("operationId").GetString() == "saveBackup");
        var slot = save.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "slot").GetProperty("schema");
        Assert.Equal(0, slot.GetProperty("minimum").GetInt32());
        Assert.Equal(9, slot.GetProperty("maximum").GetInt32());

        // The action body is optional, and so is "confirm" in it.
        var actionRequest = doc.GetProperty("components").GetProperty("schemas").GetProperty("ActionRequest");
        Assert.False(actionRequest.TryGetProperty("required", out var required) && required.EnumerateArray().Any(r => r.GetString() == "confirm"));

        var index = await http.GetFromJsonAsync<JsonElement>(_base + "/api/v1");
        Assert.Equal(_base + "/api/v1/openapi.json", index.GetProperty("openApi").GetString());

        var guide = await http.GetStringAsync(_base + "/api/v1/guide.md");
        Assert.Contains(_base + "/api/v1/openapi.json", guide);
        Assert.DoesNotContain("{{", guide);
    }

    [Fact]
    public void Effective_scopes_are_the_granted_ones_the_role_allows()
    {
        Assert.Equal([ApiScopes.UnitsRead], ApiScopes.Effective([ApiScopes.UnitsRead, ApiScopes.UnitsControl, ApiScopes.UsersWrite], Roles.Viewer));
        Assert.DoesNotContain(ApiScopes.UsersRead, ApiScopes.ReadPreset(Roles.Operator));
        Assert.Contains(ApiScopes.UsersRead, ApiScopes.ReadPreset(Roles.Admin));
        Assert.All(ApiScopes.ReadPreset(Roles.Admin), s => Assert.False(ApiScopes.Find(s)!.Write));
        Assert.Equal(ApiScopes.Names, ApiScopes.AllowedFor(Roles.Admin));
        // Production is never part of a preset.
        Assert.DoesNotContain(ApiScopes.ProductionControl, ApiScopes.WritePreset(Roles.Admin));
        Assert.Contains(ApiScopes.ProductionControl, ApiScopes.AllowedFor(Roles.Operator));
        Assert.DoesNotContain(ApiScopes.ProductionControl, ApiScopes.AllowedFor(Roles.Viewer));
    }
}
