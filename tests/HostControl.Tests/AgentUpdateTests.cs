using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using HostControl.Agent;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HostControl.Tests;

/// <summary>
/// The hub's updater against a real agent. The agent's program is a file in a temp directory, the "hub download"
/// a stub, and the restart builds a new agent on the same port - like systemd starting the replaced program.
/// </summary>
public sealed class AgentUpdateTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("hc-update").FullName;
    private readonly ECDsa _hubKey = Signing.CreateKey();
    private readonly ECDsa _agentKey = Signing.CreateKey();
    private readonly byte[] _oldProgram = RandomNumberGenerator.GetBytes(2048);
    private readonly byte[] _newProgram = RandomNumberGenerator.GetBytes(4096);
    private readonly Guid _serverId = Guid.NewGuid();
    private readonly int _port = FreePort();
    private string _programPath = "";
    private byte[] _served = [];
    private bool _supervised = true;
    private bool _allowed = true;
    private int _downloads;
    private int _restarts;
    private WebApplication? _agent;
    private ServiceProvider _hub = null!;

    public async Task InitializeAsync()
    {
        _programPath = Path.Combine(_root, "hostcontrol-agent");
        File.WriteAllBytes(_programPath, _oldProgram);
        _served = _newProgram;

        // What the hub ships: the new program, for whatever architecture the test machine reports.
        var shipped = Path.Combine(_root, "shipped");
        foreach (var runtime in AgentBinaries.Runtimes)
        {
            Directory.CreateDirectory(Path.Combine(shipped, runtime));
            File.WriteAllBytes(Path.Combine(shipped, runtime, "hostcontrol-agent"), _newProgram);
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.AddDbContext<HubDbContext>(o => o.UseInMemoryDatabase("hub-" + _serverId));
        // As in the hub: EF builds the model once per process, other tests need the passkey table in it.
        services.Configure<Microsoft.AspNetCore.Identity.IdentityOptions>(o => o.Stores.SchemaVersion = Microsoft.AspNetCore.Identity.IdentitySchemaVersions.Version3);
        services.AddSingleton<IHttpClientFactory>(new SimpleHttpFactory());
        services.AddSingleton<IHubSigningKey>(new FixedKey(_hubKey));
        services.AddScoped<AgentClient>();
        services.AddScoped<AuditService>();
        services.AddSingleton(new AgentBinaries(shipped));
        services.AddSingleton<AgentUpdater>();
        _hub = services.BuildServiceProvider();
        _hub.GetRequiredService<AgentUpdater>().PollInterval = TimeSpan.FromMilliseconds(100);
        _hub.GetRequiredService<AgentUpdater>().UpdateTimeout = TimeSpan.FromSeconds(20);

        await using (var scope = _hub.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            db.Servers.Add(new Server
            {
                Id = _serverId,
                Name = "web1",
                AgentUrl = $"http://127.0.0.1:{_port}",
                AgentPublicKeyPem = Signing.ExportPublicPem(_agentKey),
            });
            await db.SaveChangesAsync();
        }
        await StartAgentAsync();
    }

    public async Task DisposeAsync()
    {
        if (_agent is not null) await _agent.DisposeAsync();
        await _hub.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private async Task StartAgentAsync()
    {
        var config = new AgentConfig
        {
            ServerId = _serverId.ToString(),
            Name = "web1",
            HubUrl = "https://hub.test",
            Listen = $"127.0.0.1:{_port}",
            HubPublicKeysPem = [Signing.ExportPublicPem(_hubKey)],
            StagesRoot = Path.Combine(_root, "stages"),
            ComposeRoot = Path.Combine(_root, "compose"),
            SelfUpdate = _allowed,
        };
        var agent = AgentHost.Build(new AgentState(config, _agentKey), new VersionRunner(), [], selfUpdate: new SelfUpdateOptions
        {
            BinaryPath = _programPath,
            Supervised = _supervised,
            RuntimeId = "linux-x64",
            HttpHandler = () => new HubDownload(this),
            RestartDelay = TimeSpan.FromMilliseconds(50),
            Restart = () =>
            {
                Interlocked.Increment(ref _restarts);
                _ = RestartAgentAsync();
            },
        });
        await agent.StartAsync();
        _agent = agent;
    }

    private async Task RestartAgentAsync()
    {
        await _agent!.DisposeAsync();
        await StartAgentAsync();
    }

    private AgentUpdater Updater => _hub.GetRequiredService<AgentUpdater>();

    private async Task<List<AuditEntry>> AuditAsync()
    {
        await using var scope = _hub.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<HubDbContext>().Audit.OrderBy(a => a.Id).ToListAsync();
    }

    [Fact]
    public async Task Hub_updates_an_agent_that_runs_another_build_and_waits_for_it()
    {
        var status = await Updater.CheckAsync(_serverId, update: true, retryFailed: false, actor: "auto", default);

        Assert.Equal(AgentBuildState.Current, status.State);
        Assert.Equal(_newProgram, File.ReadAllBytes(_programPath));
        Assert.Equal(1, _restarts);
        Assert.False(File.Exists(_programPath + ".update"));
        var entry = Assert.Single(await AuditAsync());
        Assert.Equal(("agent-update", true, "web1", "auto"), (entry.Action, entry.Success, entry.Server, entry.User));

        // The agent now runs what the hub ships: nothing more to do.
        var again = await Updater.CheckAsync(_serverId, update: true, retryFailed: false, actor: "auto", default);
        Assert.Equal(AgentBuildState.Current, again.State);
        Assert.Equal(1, _downloads);
        Assert.Equal(1, _restarts);
    }

    [Fact]
    public async Task Automatic_run_updates_a_production_server_only_after_the_delay()
    {
        await using (var scope = _hub.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            (await db.Servers.SingleAsync()).Production = true;
            await db.SaveChangesAsync();
        }
        var auto = new AgentAutoUpdateService(Updater, _hub.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Options.Options.Create(new HubOptions { AgentProductionUpdateDelayMinutes = 60 }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentAutoUpdateService>.Instance);

        // The hub (with its new agent build) has just started: production waits.
        await auto.RunOnceAsync(update: true, default);
        var held = Updater.StatusOf(_serverId)!;
        Assert.Equal(AgentBuildState.Outdated, held.State);
        Assert.Contains("für Produktion automatisch ab", held.Text);
        Assert.Equal(0, _downloads);
        Assert.Equal(_oldProgram, File.ReadAllBytes(_programPath));

        // An hour later the build has proven itself elsewhere.
        auto.Started = DateTimeOffset.UtcNow.AddHours(-2);
        await auto.RunOnceAsync(update: true, default);
        Assert.Equal(AgentBuildState.Current, Updater.StatusOf(_serverId)!.State);
        Assert.Equal(_newProgram, File.ReadAllBytes(_programPath));
    }

    [Fact]
    public async Task Check_alone_reports_the_outdated_build_and_changes_nothing()
    {
        var status = await Updater.CheckAsync(_serverId, update: false, retryFailed: false, actor: "auto", default);
        Assert.True(status.State == AgentBuildState.Outdated, status.Text);
        Assert.Equal(AgentBuildState.Outdated, Updater.StatusOf(_serverId)!.State);
        Assert.Equal(0, _downloads);
        Assert.Equal(_oldProgram, File.ReadAllBytes(_programPath));
    }

    [Fact]
    public async Task Download_that_is_not_the_ordered_program_is_not_installed()
    {
        _served = RandomNumberGenerator.GetBytes(4096); // somebody between agent and hub swaps the file

        var status = await Updater.CheckAsync(_serverId, update: true, retryFailed: false, actor: "auto", default);

        Assert.Equal(AgentBuildState.Failed, status.State);
        Assert.Contains("checksum mismatch", status.Text);
        Assert.Equal(_oldProgram, File.ReadAllBytes(_programPath));
        Assert.Equal(0, _restarts);
        Assert.False(File.Exists(_programPath + ".update"));
        var entry = Assert.Single(await AuditAsync());
        Assert.False(entry.Success);

        // The automatic run does not hammer the host with the same build; a person may try again.
        var auto = await Updater.CheckAsync(_serverId, update: true, retryFailed: false, actor: "auto", default);
        Assert.Equal(AgentBuildState.Failed, auto.State);
        Assert.Equal(1, _downloads);
        _served = _newProgram;
        var byHand = await Updater.CheckAsync(_serverId, update: true, retryFailed: true, actor: "cp", default);
        Assert.Equal(AgentBuildState.Current, byHand.State);
        Assert.Equal(_newProgram, File.ReadAllBytes(_programPath));
    }

    [Fact]
    public async Task Agent_with_a_running_job_is_not_restarted()
    {
        var jobs = _agent!.Services.GetRequiredService<JobManager>();
        var stage = new UnitDef(UnitKinds.Dockerweb, "shop", "/x", "dockerweb@shop", "web_shop", new Dictionary<string, string>(), "prd", null);
        var release = new TaskCompletionSource<int>();
        Assert.NotNull(jobs.Start(stage, "backup-save 0", (_, _) => release.Task));

        var status = await Updater.CheckAsync(_serverId, update: true, retryFailed: false, actor: "auto", default);

        Assert.Equal(AgentBuildState.Outdated, status.State);
        Assert.Contains("dockerweb/shop", status.Text);
        Assert.Equal(0, _downloads);
        Assert.Empty(await AuditAsync());

        release.SetResult(0);
        for (var i = 0; i < 100 && jobs.IsBusy(stage); i++) await Task.Delay(20);
        var later = await Updater.CheckAsync(_serverId, update: true, retryFailed: false, actor: "auto", default);
        Assert.Equal(AgentBuildState.Current, later.State);
    }

    [Fact]
    public async Task Agent_that_nobody_would_restart_keeps_its_program()
    {
        _supervised = false;
        await RestartAgentAsync();

        var status = await Updater.CheckAsync(_serverId, update: true, retryFailed: true, actor: "cp", default);

        Assert.Equal(AgentBuildState.Outdated, status.State);
        Assert.Contains("service manager", status.Text);
        Assert.Equal(0, _downloads);
        Assert.Equal(_oldProgram, File.ReadAllBytes(_programPath));
    }

    [Fact]
    public async Task Host_that_switched_updates_off_keeps_its_program()
    {
        _allowed = false;
        await RestartAgentAsync();

        var status = await Updater.CheckAsync(_serverId, update: true, retryFailed: true, actor: "cp", default);

        Assert.Equal(AgentBuildState.Outdated, status.State);
        Assert.Contains("switched off on this host", status.Text);
        Assert.Equal(0, _downloads);
        Assert.Equal(_oldProgram, File.ReadAllBytes(_programPath));
    }

    [Fact]
    public async Task Agent_from_before_the_self_update_is_reported_as_too_old()
    {
        await using var scope = _hub.CreateAsyncScope();
        var server = await scope.ServiceProvider.GetRequiredService<HubDbContext>().Servers.SingleAsync();
        var old = new AgentInfo(server.Id.ToString(), "web1", "0.1.0", 1, "Debian", "x64", "29.0", 1, 1, DateTimeOffset.UtcNow);
        Assert.Equal(AgentBuildState.Unsupported, Updater.Observe(server, old).State);
    }

    [Fact]
    public async Task Order_with_a_malformed_hash_is_refused()
    {
        await using var scope = _hub.CreateAsyncScope();
        var server = await scope.ServiceProvider.GetRequiredService<HubDbContext>().Servers.SingleAsync();
        var r = await scope.ServiceProvider.GetRequiredService<AgentClient>().OrderUpdateAsync(server, "../../etc/passwd", default);
        Assert.Equal(400, r.Status);
        Assert.Equal(0, _downloads);
    }

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    /// <summary>Stands in for GET {hub}/install/agent/{runtime}.</summary>
    private sealed class HubDownload(AgentUpdateTests test) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref test._downloads);
            Assert.Equal("https://hub.test/install/agent/linux-x64", request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(test._served) });
        }
    }

    /// <summary>"docker version" and "&lt;new program&gt; version" both succeed; nothing else is run here.</summary>
    private sealed class VersionRunner : IProcessRunner
    {
        public Task<ProcResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, string? workDir = null,
            Action<string>? onLine = null, CancellationToken ct = default, string? input = null) =>
            Task.FromResult(new ProcResult(0, args is ["version", ..] ? "hostcontrol-agent 9.9.9 (api 2, linux-x64)\n" : "", false));
    }

    private sealed class FixedKey(ECDsa key) : IHubSigningKey
    {
        public Task<(ECDsa Key, string KeyId)> ActiveAsync(CancellationToken ct = default) => Task.FromResult((key, Signing.KeyId(key)));
    }

    private sealed class SimpleHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = TimeSpan.FromSeconds(10) };
    }
}
