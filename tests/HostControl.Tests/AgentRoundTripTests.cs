using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using HostControl.Agent;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace HostControl.Tests;

/// <summary>Runs a real agent (fake docker/systemctl) and talks to it with the hub's AgentClient.</summary>
public sealed class AgentRoundTripTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("hc-test").FullName;
    private readonly ECDsa _hubKey = Signing.CreateKey();
    private readonly ECDsa _agentKey = Signing.CreateKey();
    private readonly FakeRunner _runner = new();
    private WebApplication? _agent;
    private Server _server = null!;

    public async Task InitializeAsync()
    {
        var stages = Directory.CreateDirectory(Path.Combine(_root, "stages")).FullName;
        var compose = Directory.CreateDirectory(Path.Combine(_root, "compose")).FullName;
        var stage = Directory.CreateDirectory(Path.Combine(stages, "stage01")).FullName;
        File.WriteAllText(Path.Combine(stage, "docker-compose.yml"), "services: {}");
        File.WriteAllText(Path.Combine(stage, ".env"), "STAGENAME=stage01\nSTAGE=DEV\nDB_PASSWORD=x\nSTAGE_HOSTNAME=s1.example.com\n");
        Directory.CreateDirectory(Path.Combine(stage, "backups"));
        File.WriteAllText(Path.Combine(stage, "backups", "backup3.sql"), "-- dump");
        var prd = Directory.CreateDirectory(Path.Combine(stages, "shop")).FullName;
        File.WriteAllText(Path.Combine(prd, "docker-compose.yml"), "services: {}");
        File.WriteAllText(Path.Combine(prd, ".env"), "STAGENAME=shop\nDOCKERWEB_PROFILE=prd\n");
        var wiki = Directory.CreateDirectory(Path.Combine(compose, "wiki")).FullName;
        File.WriteAllText(Path.Combine(wiki, "compose.yaml"), "services: {}");
        _runner.StageDir = stage;

        var port = FreePort();
        var serverId = Guid.NewGuid();
        var config = new AgentConfig
        {
            ServerId = serverId.ToString(),
            Name = "test",
            Listen = $"127.0.0.1:{port}",
            HubPublicKeysPem = [Signing.ExportPublicPem(_hubKey)],
            StagesRoot = stages,
            ComposeRoot = compose,
        };
        _agent = AgentHost.Build(new AgentState(config, _agentKey), _runner, []);
        await _agent.StartAsync();
        _server = new Server
        {
            Id = serverId,
            Name = "test",
            AgentUrl = $"http://127.0.0.1:{port}",
            AgentPublicKeyPem = Signing.ExportPublicPem(_agentKey),
        };
    }

    public async Task DisposeAsync()
    {
        if (_agent is not null) await _agent.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private AgentClient Client(ECDsa? hubKey = null) =>
        new(new SimpleHttpFactory(), new FixedKey(hubKey ?? _hubKey), NullLogger<AgentClient>.Instance);

    [Fact]
    public async Task Reports_the_images_of_the_stages()
    {
        var r = await Client().GetAsync(_server, "v1/images", ProtocolJson.Default.ImagesStatus, default);
        Assert.True(r.Ok, r.Error);
        Assert.Equal(["shop", "stage01"], r.Value!.Stages.Select(s => s.Name).Order());
        var shop = r.Value.Stages.Single(s => s.Name == "shop");
        Assert.Equal(("web_shop", "dockerweb:php85", "running", "prd"), (shop.Container, shop.Reference, shop.State, shop.Profile));
        Assert.True(shop.AutoUpdate);
        // A test agent has no docker-housekeeping and no dockerweb-update.
        Assert.Null(r.Value.Legacy);
    }

    [Fact]
    public async Task Image_update_of_a_production_stage_needs_confirmation()
    {
        var refused = await Client().SendAsync(_server, HttpMethod.Post, "v1/units/dockerweb/shop/image-update", null, ProtocolJson.Default.JobInfo, default);
        Assert.Equal(428, refused.Status);
        var compose = await Client().SendAsync(_server, HttpMethod.Post, "v1/units/compose/wiki/image-update", null, ProtocolJson.Default.JobInfo, default);
        Assert.Equal(403, compose.Status);
        var started = await Client().SendAsync(_server, HttpMethod.Post, "v1/units/dockerweb/shop/image-update", new ActionRequest("shop"), ProtocolJson.Default.JobInfo, default);
        Assert.True(started.Ok, started.Error);
        Assert.Equal("image-update", started.Value!.Action);
    }

    [Fact]
    public async Task Hub_follows_an_image_update_and_writes_the_history()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.AddDbContext<HubDbContext>(o => Microsoft.EntityFrameworkCore.InMemoryDbContextOptionsExtensions.UseInMemoryDatabase(o, "images-" + _server.Id));
        services.Configure<Microsoft.AspNetCore.Identity.IdentityOptions>(o => o.Stores.SchemaVersion = Microsoft.AspNetCore.Identity.IdentitySchemaVersions.Version3);
        services.AddSingleton<IHttpClientFactory>(new SimpleHttpFactory());
        services.AddSingleton<IHubSigningKey>(new FixedKey(_hubKey));
        services.AddScoped<AgentClient>();
        services.AddScoped<AuditService>();
        await using var hub = services.BuildServiceProvider();
        var images = new ImageService(hub.GetRequiredService<IServiceScopeFactory>(), null!, new JobAuditTracker(),
            new UnitCache(null!, null!, NullLogger<UnitCache>.Instance), Microsoft.Extensions.Options.Options.Create(new HubOptions()),
            NullLogger<ImageService>.Instance) { PollInterval = TimeSpan.FromMilliseconds(50) };
        await using (var scope = hub.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<HubDbContext>().Servers.Add(_server);
            await scope.ServiceProvider.GetRequiredService<HubDbContext>().SaveChangesAsync();
        }

        // The fake docker knows no image details: the job finds no running container to update and skips the stage.
        var (started, error, _) = await images.StartAsync(_server, "stage01", "manual", "alice", null, Client(), default);
        Assert.True(started is not null, error);
        Assert.True(images.IsRunning(_server.Id, "stage01"));
        var (again, busy, status) = await images.StartAsync(_server, "stage01", "manual", "alice", null, Client(), default);
        Assert.Null(again);
        Assert.Equal(409, status);
        var outcome = await started.Done.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("skipped", outcome.Result);
        Assert.False(images.IsRunning(_server.Id, "stage01"));

        await using (var scope = hub.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            var entry = Assert.Single(db.ImageUpdates);
            Assert.Equal(("test", "stage01", "skipped", "manual", "alice", started.Job.Id), (entry.Server, entry.Unit, entry.Result, entry.Trigger, entry.User, entry.JobId));
            Assert.NotNull(entry.FinishedAt);
            Assert.Equal(["image-update", "image-update-done"], db.Audit.OrderBy(a => a.Id).Select(a => a.Action).ToList());
        }
    }

    [Fact]
    public async Task Lists_units_with_state_profile_and_backups()
    {
        var r = await Client().GetAsync(_server, "v1/units", ProtocolJson.Default.ListUnitSummary, default);
        Assert.True(r.Ok, r.Error);
        var units = r.Value!;
        Assert.Equal(["shop", "stage01", "wiki"], units.Select(u => u.Name).Order());
        var stage = units.Single(u => u.Name == "stage01");
        Assert.Equal("running", stage.State);
        Assert.Equal("healthy", stage.Health);
        Assert.Equal("dev", stage.Profile);
        Assert.Equal("active", stage.UnitActive);
        Assert.NotNull(stage.LastBackupAt);
        Assert.Equal("prd", units.Single(u => u.Name == "shop").Profile);
        Assert.Equal("missing", units.Single(u => u.Name == "wiki").State);
    }

    [Fact]
    public async Task Detail_masks_secrets()
    {
        var r = await Client().GetAsync(_server, "v1/units/dockerweb/stage01", ProtocolJson.Default.UnitDetail, default);
        Assert.True(r.Ok, r.Error);
        var env = r.Value!.Env.Single(e => e.Key == "DB_PASSWORD");
        Assert.True(env.Masked);
        Assert.DoesNotContain("x", env.Value);
        Assert.Contains(r.Value.Backups, b => b.Slot == 3 && b.HasDatabase);
    }

    private async Task<JobInfo> RunJobAsync(string path)
    {
        var client = Client();
        var r = await client.SendAsync(_server, HttpMethod.Post, path, new ActionRequest(null), ProtocolJson.Default.JobInfo, default);
        Assert.True(r.Ok, r.Error);
        JobInfo job = r.Value!;
        for (var i = 0; i < 100 && job.State == JobStates.Running; i++)
        {
            await Task.Delay(50);
            job = (await client.GetAsync(_server, $"v1/jobs/{job.Id}", ProtocolJson.Default.JobInfo, default)).Value!;
        }
        Assert.Equal(JobStates.Succeeded, job.State);
        return job;
    }

    private string[] Actions()
    {
        lock (_runner.Calls)
            return _runner.Calls.Where(c => c.StartsWith("docker compose", StringComparison.Ordinal)
                                            || c.StartsWith("systemctl", StringComparison.Ordinal)
                                            && !c.StartsWith("systemctl show", StringComparison.Ordinal)
                                            && !c.StartsWith("systemctl is-active", StringComparison.Ordinal)).ToArray();
    }

    [Fact]
    public async Task Restart_runs_as_job_through_systemd()
    {
        var job = await RunJobAsync("v1/units/dockerweb/stage01/restart");
        Assert.Contains("systemctl restart dockerweb@stage01", job.Output);
        Assert.Equal(["systemctl restart dockerweb@stage01.service"], Actions());
    }

    [Fact]
    public async Task Start_of_an_active_unit_brings_the_containers_up_itself()
    {
        // systemd would do nothing: the oneshot unit is still "active" although the containers are gone.
        var job = await RunJobAsync("v1/units/dockerweb/stage01/start");
        Assert.Contains("docker compose up -d", job.Output);
        Assert.Equal(["docker compose up -d --remove-orphans @stage01"], Actions());
    }

    [Fact]
    public async Task Stop_of_an_inactive_unit_removes_containers_started_by_hand()
    {
        _runner.Inactive.Add("dockerweb@stage01.service");
        await RunJobAsync("v1/units/dockerweb/stage01/stop");
        Assert.Equal(["docker compose down @stage01"], Actions());
    }

    [Fact]
    public async Task Start_and_stop_use_systemd_when_it_agrees_with_the_request()
    {
        await RunJobAsync("v1/units/dockerweb/stage01/stop");
        _runner.Inactive.Add("dockerweb@stage01.service");
        await RunJobAsync("v1/units/dockerweb/stage01/start");
        Assert.Equal(["systemctl stop dockerweb@stage01.service", "systemctl start dockerweb@stage01.service"], Actions());
    }

    [Fact]
    public async Task Restart_of_an_inactive_unit_takes_running_containers_down_first()
    {
        _runner.Inactive.Add("docker-compose@wiki.service");
        await RunJobAsync("v1/units/compose/wiki/restart");
        Assert.Equal(["docker compose down @wiki", "systemctl restart docker-compose@wiki.service"], Actions());
    }

    [Fact]
    public async Task Failure_inside_the_agent_arrives_signed_with_its_message()
    {
        _runner.DockerBroken = true;
        var r = await Client().GetAsync(_server, "v1/units", ProtocolJson.Default.ListUnitSummary, default);
        Assert.False(r.Ok);
        Assert.Equal(500, r.Status);
        Assert.Contains("docker ps failed", r.Error);
        Assert.Contains("Cannot connect to the Docker daemon", r.Error);
    }

    [Fact]
    public async Task Host_without_docker_lists_its_units_without_containers()
    {
        _runner.NoDocker = true;
        var r = await Client().GetAsync(_server, "v1/units", ProtocolJson.Default.ListUnitSummary, default);
        Assert.True(r.Ok, r.Error);
        Assert.All(r.Value!, u => Assert.Equal("missing", u.State));
    }

    [Fact]
    public void Request_signed_before_the_agent_started_is_refused()
    {
        // Nonces of the previous process are gone after a restart; an old recording must not get through.
        var nonces = _agent!.Services.GetRequiredService<NonceCache>();
        Assert.True(nonces.IsBeforeStart(nonces.StartedAt - 1));
        // Timestamps have whole seconds: one from the start second may come from the previous process.
        Assert.True(nonces.IsBeforeStart(nonces.StartedAt));
        // The agent took no request before that second was over, so every request now is signed after it.
        Assert.False(nonces.IsBeforeStart(Signing.Now()));
    }

    [Fact]
    public void Identity_stores_a_new_agent_url_and_keeps_the_registration()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "agent-conf")).FullName;
        var id = Guid.NewGuid().ToString();
        new AgentConfig { ServerId = id, Name = "web9", AgentUrl = "https://web9-agent.old.example", Listen = "127.0.0.1:33041" }.Save(dir);
        AgentConfig.SaveKey(dir, _agentKey);
        var key = File.ReadAllText(AgentConfig.KeyPath(dir));

        Assert.Equal(2, Enroll.PrintIdentity(["--dir", dir, "--agent-url", "https://web9-agent.example.com/x"]));
        Assert.Equal(2, Enroll.PrintIdentity(["--dir", dir, "--agent-url", "https://web9-agent.example.com/#top"]));
        Assert.Equal(0, Enroll.PrintIdentity(["--dir", dir, "--agent-url", "HTTPS://Web9-Agent.Example.com/"]));
        var config = AgentConfig.Load(dir)!;
        Assert.Equal("https://web9-agent.example.com", config.AgentUrl);
        Assert.Equal(id, config.ServerId);
        Assert.Equal(key, File.ReadAllText(AgentConfig.KeyPath(dir)));
    }

    [Fact]
    public async Task Agent_watches_no_files()
    {
        // A config file watch in the working directory "/" costs one inotify watch per directory of the host.
        var config = new AgentConfig
        {
            ServerId = Guid.NewGuid().ToString(),
            Name = "watch",
            Listen = $"127.0.0.1:{FreePort()}",
            HubPublicKeysPem = [Signing.ExportPublicPem(_hubKey)],
            StagesRoot = _root,
            ComposeRoot = _root,
        };
        await using var agent = AgentHost.Build(new AgentState(config, _agentKey), _runner, []);
        var sources = ((IConfigurationBuilder)agent.Configuration).Sources.OfType<FileConfigurationSource>().ToList();
        Assert.NotEmpty(sources);
        Assert.All(sources, s => Assert.False(s.ReloadOnChange, s.Path));
        Assert.Equal(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
            Path.TrimEndingDirectorySeparator(agent.Environment.ContentRootPath));
    }

    [Fact]
    public async Task Agent_accepts_connections_only_after_its_start_second()
    {
        // StartAsync returns after all hosted services, so the other tests cannot tell whether the server listened
        // during the start second already. Watch the port while the agent starts.
        var port = FreePort();
        var config = new AgentConfig
        {
            ServerId = Guid.NewGuid().ToString(),
            Name = "gate",
            Listen = $"127.0.0.1:{port}",
            HubPublicKeysPem = [Signing.ExportPublicPem(_hubKey)],
            StagesRoot = _root,
            ComposeRoot = _root,
        };
        await using var agent = AgentHost.Build(new AgentState(config, _agentKey), _runner, []);
        var gate = agent.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<StartSecondGate>().Single();
        var starting = agent.StartAsync();
        // A start that fails or never listens must fail the test, not stall the suite.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
                break;
            }
            catch (SocketException)
            {
                Assert.False(starting.IsFaulted, starting.Exception?.ToString());
                Assert.False(starting.IsCompleted && !starting.IsCompletedSuccessfully, "the agent start was canceled");
                await Task.Delay(2, deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                Assert.Fail("the agent did not listen within 30 s");
            }
        }
        Assert.True(gate.Passed.IsCompleted, "the agent accepted connections during its start second");
        await starting;
    }

    [Fact]
    public async Task Stage_without_a_profile_gets_the_production_rules()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "stages", "legacy")).FullName;
        File.WriteAllText(Path.Combine(dir, "docker-compose.yml"), "services: {}");
        File.WriteAllText(Path.Combine(dir, ".env"), "STAGENAME=legacy\n");
        var client = Client();
        var detail = await client.GetAsync(_server, "v1/units/dockerweb/legacy", ProtocolJson.Default.UnitDetail, default);
        Assert.True(detail.Ok, detail.Error);
        Assert.Equal("prd", detail.Value!.Summary.Profile);
        Assert.DoesNotContain("backup-delete", detail.Value.AllowedActions);
        var stop = await client.SendAsync(_server, HttpMethod.Post, "v1/units/dockerweb/legacy/stop", new ActionRequest(null), ProtocolJson.Default.JobInfo, default);
        Assert.Equal(428, stop.Status);
    }

    [Fact]
    public async Task Backup_cannot_be_deleted_while_a_job_of_the_stage_runs()
    {
        var jobs = _agent!.Services.GetRequiredService<JobManager>();
        var inventory = _agent.Services.GetRequiredService<HostInventory>();
        var release = new TaskCompletionSource<int>();
        Assert.NotNull(jobs.Start(inventory.Find("dockerweb", "stage01")!, "backup-save 3", (_, _) => release.Task));

        var client = Client();
        var busy = await client.SendAsync(_server, HttpMethod.Delete, "v1/units/dockerweb/stage01/backups/3", null, ProtocolJson.Default.ErrorResult, default);
        Assert.Equal(409, busy.Status);
        Assert.True(File.Exists(Path.Combine(_root, "stages", "stage01", "backups", "backup3.sql")));

        release.SetResult(0);
        for (var i = 0; i < 100 && jobs.IsBusy(inventory.Find("dockerweb", "stage01")!); i++) await Task.Delay(20);
        var done = await client.SendAsync(_server, HttpMethod.Delete, "v1/units/dockerweb/stage01/backups/3", null, ProtocolJson.Default.ErrorResult, default);
        Assert.True(done.Ok, done.Error);
        Assert.False(File.Exists(Path.Combine(_root, "stages", "stage01", "backups", "backup3.sql")));
    }

    [Fact]
    public async Task Production_stop_needs_confirmation_and_backup_delete_is_refused()
    {
        var client = Client();
        var noConfirm = await client.SendAsync(_server, HttpMethod.Post, "v1/units/dockerweb/shop/stop", new ActionRequest(null), ProtocolJson.Default.JobInfo, default);
        Assert.Equal(428, noConfirm.Status);
        var delete = await client.SendAsync(_server, HttpMethod.Delete, "v1/units/dockerweb/shop/backups/1", null, ProtocolJson.Default.ErrorResult, default);
        Assert.Equal(403, delete.Status);
        var confirmed = await client.SendAsync(_server, HttpMethod.Post, "v1/units/dockerweb/shop/stop", new ActionRequest("shop"), ProtocolJson.Default.JobInfo, default);
        Assert.True(confirmed.Ok, confirmed.Error);
    }

    /// <summary>The agent rejects with 401 and without its signature, which the hub's client may report as 502 (not from the agent).</summary>
    private static readonly int[] Rejected = [401, 502];

    [Fact]
    public async Task Unknown_hub_key_is_rejected()
    {
        using var stranger = Signing.CreateKey();
        var r = await Client(stranger).GetAsync(_server, "v1/units", ProtocolJson.Default.ListUnitSummary, default);
        Assert.False(r.Ok);
        Assert.Contains(r.Status, Rejected);
        Assert.Contains("unknown hub key", r.Error);
    }

    [Fact]
    public async Task Response_from_another_agent_key_is_not_trusted()
    {
        using var other = Signing.CreateKey();
        var pinnedWrong = new Server { Id = _server.Id, Name = "test", AgentUrl = _server.AgentUrl, AgentPublicKeyPem = Signing.ExportPublicPem(other) };
        var r = await Client().GetAsync(pinnedWrong, "v1/units", ProtocolJson.Default.ListUnitSummary, default);
        Assert.False(r.Ok);
        Assert.Contains("signature", r.Error);
    }

    [Fact]
    public async Task Request_for_another_server_id_is_rejected()
    {
        var wrongAudience = new Server { Id = Guid.NewGuid(), Name = "x", AgentUrl = _server.AgentUrl, AgentPublicKeyPem = _server.AgentPublicKeyPem };
        var r = await Client().GetAsync(wrongAudience, "v1/units", ProtocolJson.Default.ListUnitSummary, default);
        Assert.False(r.Ok);
        Assert.Contains(r.Status, Rejected);
        Assert.Contains("invalid signature", r.Error);
    }

    [Fact]
    public async Task Path_traversal_names_are_not_found()
    {
        var r = await Client().GetAsync(_server, "v1/units/dockerweb/..%2F..%2Fetc", ProtocolJson.Default.UnitDetail, default);
        Assert.Equal(404, r.Status);
    }

    internal static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    internal sealed class FixedKey(ECDsa key) : IHubSigningKey
    {
        public Task<(ECDsa Key, string KeyId)> ActiveAsync(CancellationToken ct = default) => Task.FromResult((key, Signing.KeyId(key)));
    }

    internal sealed class SimpleHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = TimeSpan.FromSeconds(10) };
    }

    internal sealed class FakeRunner : IProcessRunner
    {
        public string StageDir { get; set; } = "";
        public List<string> Calls { get; } = [];

        /// <summary>Units systemd reports as not active (default: all active).</summary>
        public HashSet<string> Inactive { get; } = [];

        public bool DockerBroken { get; set; }

        /// <summary>docker is not installed: the runner cannot start it.</summary>
        public bool NoDocker { get; set; }

        /// <summary>root's crontab ("crontab -l -u root" / "crontab -u root -").</summary>
        public string Crontab { get; set; } = "";

        public const string Id1 = "1f0c3b9a2d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8";
        public const string Id2 = "2a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f9";

        public Task<ProcResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, string? workDir = null,
            Action<string>? onLine = null, CancellationToken ct = default, string? input = null)
        {
            var line = file + " " + string.Join(' ', args);
            if (file == "crontab")
            {
                lock (Calls) Calls.Add(line);
                if (args is ["-u", "root", "-"]) Crontab = input ?? "";
                return Task.FromResult(new ProcResult(0, args[0] == "-l" ? Crontab : "", false));
            }
            if (workDir is not null && file == "docker" && args[0] == "compose") line += " @" + Path.GetFileName(workDir);
            lock (Calls) Calls.Add(line);
            if (NoDocker && file == "docker")
                return Task.FromResult(new ProcResult(ProcessRunner.CannotStart, "cannot start docker: No such file or directory\n", false));
            if (DockerBroken && file == "docker")
                return Task.FromResult(new ProcResult(1, "Cannot connect to the Docker daemon at unix:///var/run/docker.sock.\n", false));

            // The stage directory goes through the JSON encoder: on Windows it contains backslashes.
            var stageDir = System.Text.Json.JsonSerializer.Serialize(StageDir);
            var output = line switch
            {
                // stderr is merged into the output; the warning must not be taken for a container id.
                "docker ps -aq --no-trunc" => $"WARNING: Error loading config file: /root/.docker/config.json: permission denied\n{Id1}\n{Id2}\n",
                _ when line == $"docker inspect --format {HostInventory.InspectFormat} {Id1} {Id2}" =>
                    $$"""
                    {"Name":"/web_stage01","State":"running","Health":"healthy","Image":"dockerweb:php85","StartedAt":"2026-12-01T10:00:00Z","WorkingDir":{{stageDir}}}
                    {"Name":"/web_shop","State":"running","Health":null,"Image":"dockerweb:php85","StartedAt":"2026-12-01T10:00:00Z","WorkingDir":""}
                    """,
                _ when line.StartsWith("systemctl show", StringComparison.Ordinal) => string.Join("\n\n",
                    args.Where(a => a.EndsWith(".service", StringComparison.Ordinal))
                        .Select(u => $"Id={u}\nActiveState={(Inactive.Contains(u) ? "inactive" : "active")}\nUnitFileState=enabled")) + "\n",
                _ when line.StartsWith("systemctl is-active", StringComparison.Ordinal) => Inactive.Contains(args[^1]) ? "inactive\n" : "active\n",
                _ => "",
            };
            if (onLine is not null)
                foreach (var l in output.Split('\n', StringSplitOptions.RemoveEmptyEntries)) onLine(l);
            return Task.FromResult(new ProcResult(0, output, false));
        }
    }
}
