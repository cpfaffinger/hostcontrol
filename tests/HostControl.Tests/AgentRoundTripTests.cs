using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using HostControl.Agent;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Builder;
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

    [Fact]
    public async Task Start_runs_as_job()
    {
        var client = Client();
        var r = await client.SendAsync(_server, HttpMethod.Post, "v1/units/dockerweb/stage01/restart", new ActionRequest(null), ProtocolJson.Default.JobInfo, default);
        Assert.True(r.Ok, r.Error);
        JobInfo job = r.Value!;
        for (var i = 0; i < 50 && job.State == JobStates.Running; i++)
        {
            await Task.Delay(50);
            job = (await client.GetAsync(_server, $"v1/jobs/{job.Id}", ProtocolJson.Default.JobInfo, default)).Value!;
        }
        Assert.Equal(JobStates.Succeeded, job.State);
        Assert.Contains("systemctl restart dockerweb@stage01", job.Output);
        Assert.Contains(_runner.Calls, c => c == "systemctl restart dockerweb@stage01.service");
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

    [Fact]
    public async Task Unknown_hub_key_is_rejected()
    {
        using var stranger = Signing.CreateKey();
        var r = await Client(stranger).GetAsync(_server, "v1/units", ProtocolJson.Default.ListUnitSummary, default);
        Assert.False(r.Ok);
        Assert.Equal(401, r.Status);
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
        Assert.Equal(401, r.Status);
    }

    [Fact]
    public async Task Path_traversal_names_are_not_found()
    {
        var r = await Client().GetAsync(_server, "v1/units/dockerweb/..%2F..%2Fetc", ProtocolJson.Default.UnitDetail, default);
        Assert.Equal(404, r.Status);
    }

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private sealed class FixedKey(ECDsa key) : IHubSigningKey
    {
        public Task<(ECDsa Key, string KeyId)> ActiveAsync(CancellationToken ct = default) => Task.FromResult((key, Signing.KeyId(key)));
    }

    private sealed class SimpleHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new() { Timeout = TimeSpan.FromSeconds(10) };
    }

    private sealed class FakeRunner : IProcessRunner
    {
        public string StageDir { get; set; } = "";
        public List<string> Calls { get; } = [];

        public Task<ProcResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, string? workDir = null,
            Action<string>? onLine = null, CancellationToken ct = default)
        {
            var line = file + " " + string.Join(' ', args);
            lock (Calls) Calls.Add(line);
            var output = line switch
            {
                "docker ps -aq --no-trunc" => "c1\nc2\n",
                "docker inspect c1 c2" => """
                    [{"Name":"/web_stage01","State":{"Status":"running","StartedAt":"2026-12-01T10:00:00Z","Health":{"Status":"healthy"}},
                      "Config":{"Image":"dockerweb:php85","Labels":{"com.docker.compose.project.working_dir":"STAGE_DIR"}}},
                     {"Name":"/web_shop","State":{"Status":"running","StartedAt":"2026-12-01T10:00:00Z"},"Config":{"Image":"dockerweb:php85","Labels":{}}}]
                    """.Replace("STAGE_DIR", StageDir),
                _ when line.StartsWith("systemctl show", StringComparison.Ordinal) => string.Join("\n\n",
                    args.Where(a => a.EndsWith(".service", StringComparison.Ordinal))
                        .Select(u => $"Id={u}\nActiveState=active\nUnitFileState=enabled")) + "\n",
                _ => "",
            };
            if (onLine is not null)
                foreach (var l in output.Split('\n', StringSplitOptions.RemoveEmptyEntries)) onLine(l);
            return Task.FromResult(new ProcResult(0, output, false));
        }
    }
}
