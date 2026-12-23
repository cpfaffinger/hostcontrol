using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HostControl.Agent;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HostControl.Tests;

/// <summary>A real agent on a pretend host (docker, systemctl), called with signed requests as the hub does.</summary>
public sealed class AgentCoreTests : IAsyncLifetime
{
    private readonly string _root = Directory.CreateTempSubdirectory("hc-core").FullName;
    private readonly ECDsa _hubKey = Signing.CreateKey();
    private readonly ECDsa _agentKey = Signing.CreateKey();
    private readonly PretendHost _host = new();
    private readonly LogLines _log = new();
    private string _stages = "";
    private WebApplication _agent = null!;
    private Server _server = null!;

    /// <summary>The server picks the port itself: one that was free a moment ago may be taken when the agent gets to listen.</summary>
    internal const string AnyPort = "http://127.0.0.1:0";

    public async Task InitializeAsync()
    {
        _stages = Directory.CreateDirectory(Path.Combine(_root, "stages")).FullName;
        var id = Guid.NewGuid();
        var config = new AgentConfig
        {
            ServerId = id.ToString(),
            Name = "web1",
            HubPublicKeysPem = [Signing.ExportPublicPem(_hubKey)],
            StagesRoot = _stages,
            ComposeRoot = Directory.CreateDirectory(Path.Combine(_root, "compose")).FullName,
        };
        _agent = AgentHost.Build(new AgentState(config, _agentKey), _host, [], AnyPort);
        await _agent.StartAsync();
        _agent.Services.GetRequiredService<ILoggerFactory>().AddProvider(_log);
        _server = new Server { Id = id, Name = "web1", AgentUrl = _agent.Urls.Single(), AgentPublicKeyPem = Signing.ExportPublicPem(_agentKey) };
    }

    public async Task DisposeAsync()
    {
        await _agent.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private AgentClient Client => new(new AgentRoundTripTests.SimpleHttpFactory(), new AgentRoundTripTests.FixedKey(_hubKey), NullLogger<AgentClient>.Instance);

    /// <summary>A stage directory; its container runs when <paramref name="started"/>.</summary>
    private string AddStage(string name, string stageName, string profile, bool started = true)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_stages, name)).FullName;
        File.WriteAllText(Path.Combine(dir, "docker-compose.yml"), "services: {}");
        File.WriteAllText(Path.Combine(dir, ".env"), $"STAGENAME={stageName}\nDOCKERWEB_PROFILE={profile}\n");
        if (started) _host.Containers[$"web_{stageName}"] = ("running", dir);
        return dir;
    }

    private Task<AgentResult<JobInfo>> PostAsync(string path, ActionRequest? body = null) =>
        Client.SendAsync(_server, HttpMethod.Post, path, body, ProtocolJson.Default.JobInfo, default);

    private async Task<JobInfo> FinishAsync(AgentResult<JobInfo> started)
    {
        Assert.True(started.Ok, started.Error);
        var jobs = _agent.Services.GetRequiredService<JobManager>();
        for (var i = 0; i < 400 && jobs.Get(started.Value!.Id)!.State == JobStates.Running; i++) await Task.Delay(25);
        return jobs.Get(started.Value!.Id)!;
    }

    private HttpRequestMessage Signed(HttpMethod method, string path, byte[]? body = null)
    {
        var (nonce, ts) = (Signing.NewNonce(), Signing.Now());
        var request = new HttpRequestMessage(method, _server.AgentUrl + path);
        if (body is not null) request.Content = new ByteArrayContent(body);
        request.Headers.Add(Signing.HeaderKeyId, Signing.KeyId(_hubKey));
        request.Headers.Add(Signing.HeaderTimestamp, ts.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add(Signing.HeaderNonce, nonce);
        request.Headers.Add(Signing.HeaderSignature, Signing.Sign(_hubKey, Signing.CanonicalRequest(method.Method, path, ts, nonce, _server.Id.ToString(), body ?? [])));
        return request;
    }

    [Fact]
    public async Task Copied_stage_with_the_same_STAGENAME_does_not_reach_the_container_of_the_original()
    {
        var original = AddStage("shop", "shop", "prd");
        AddStage("shop_test", "shop", "dev", started: false);

        var units = (await Client.GetAsync(_server, "v1/units", ProtocolJson.Default.ListUnitSummary, default)).Value!;
        Assert.Equal(["shop running", "shop_test missing"], units.Select(u => $"{u.Name} {u.State}"));
        Assert.All(units, u => Assert.Contains("STAGENAME", u.Note));

        foreach (var action in new[] { "backups/1/save", "image-update", "start", "restart" })
        {
            var refused = await PostAsync($"v1/units/dockerweb/shop_test/{action}");
            Assert.Equal(409, refused.Status);
            Assert.Contains(original, refused.Error);
        }
        var restore = await PostAsync("v1/units/dockerweb/shop_test/backups/1/restore", new ActionRequest("shop_test"));
        Assert.Equal(409, restore.Status);
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("docker exec", StringComparison.Ordinal));

        // The original keeps working, and the copy may start once the original is gone.
        Assert.Equal(JobStates.Succeeded, (await FinishAsync(await PostAsync("v1/units/dockerweb/shop/backups/1/save"))).State);
        _host.Containers.Clear();
        Assert.True((await PostAsync("v1/units/dockerweb/shop_test/start")).Ok);
    }

    [Fact]
    public async Task New_backup_does_not_replace_one_that_was_made_meanwhile()
    {
        var dir = AddStage("shop", "shop", "prd");
        const string slot3 = "v1/units/dockerweb/shop/backups/3/save";
        var first = await FinishAsync(await PostAsync(slot3, new ActionRequest(Overwrite: false)));
        Assert.Equal(JobStates.Succeeded, first.State);
        var saved = File.ReadAllText(Path.Combine(dir, "backups", "backup3.sql"));

        var second = await PostAsync(slot3, new ActionRequest(Overwrite: false));
        Assert.Equal(409, second.Status);
        Assert.Contains("already holds a backup", second.Error);
        Assert.Equal(saved, File.ReadAllText(Path.Combine(dir, "backups", "backup3.sql")));

        // Without the field (older hub, API) and with true it is replaced, as before.
        await FinishAsync(await PostAsync(slot3));
        await FinishAsync(await PostAsync(slot3, new ActionRequest(Overwrite: true)));
        Assert.Equal(3, _host.Calls.Count(c => c == "docker exec web_shop dockerweb save 3"));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"overwrite":"maybe"}""")]
    public async Task Save_with_an_unreadable_body_is_refused(string body)
    {
        AddStage("shop", "shop", "prd");
        using var http = new HttpClient();
        using var response = await http.SendAsync(Signed(HttpMethod.Post, "/v1/units/dockerweb/shop/backups/3/save", Encoding.UTF8.GetBytes(body)));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(_host.Calls, c => c.StartsWith("docker exec", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Deletion_that_takes_longer_than_the_hub_waits_goes_on_and_keeps_the_stage_busy()
    {
        var dir = AddStage("shop", "shop", "dev");
        var webroot = Directory.CreateDirectory(Path.Combine(dir, "backups", "webroot.backup3")).FullName;
        for (var i = 0; i < 300; i++) File.WriteAllText(Path.Combine(webroot, $"{i}.txt"), "x");
        await using var agent = AgentHost.Build(new AgentState(_agent.Services.GetRequiredService<AgentState>().Config, _agentKey) { QueryBudget = TimeSpan.Zero }, _host, [], AnyPort);
        await agent.StartAsync();
        var server = new Server { Id = _server.Id, Name = "web1", AgentUrl = agent.Urls.Single(), AgentPublicKeyPem = _server.AgentPublicKeyPem };

        var r = await Client.SendAsync(server, HttpMethod.Delete, "v1/units/dockerweb/shop/backups/3", null, ProtocolJson.Default.ErrorResult, default);

        Assert.True(r.Ok, r.Error);
        Assert.Contains("still being deleted", r.Value!.Error);
        var jobs = agent.Services.GetRequiredService<JobManager>();
        for (var i = 0; i < 400 && jobs.RunningUnits(SelfUpdater.Self).Count > 0; i++) await Task.Delay(25);
        Assert.False(Directory.Exists(webroot));
        Assert.Empty(jobs.RunningUnits(SelfUpdater.Self));
    }

    [Fact]
    public async Task Units_are_listed_when_systemd_does_not_answer_and_say_so()
    {
        AddStage("shop", "shop", "prd");
        _host.SystemctlDown = true;
        var r = await Client.GetAsync(_server, "v1/units", ProtocolJson.Default.ListUnitSummary, default);
        Assert.True(r.Ok, r.Error);
        var shop = Assert.Single(r.Value!);
        Assert.Equal(("running", "unknown"), (shop.State, shop.UnitActive));
        Assert.Contains("systemctl show failed", shop.Note);
    }

    [Theory]
    [InlineData("error: no such object: 0123456789ab\n", true)]
    [InlineData("Error response from daemon: No such container: 0123456789ab\n", true)]
    [InlineData("Cannot connect to the Docker daemon at unix:///var/run/docker.sock. Is the docker daemon running?\n", false)]
    [InlineData("", false)]
    public async Task Incomplete_answer_of_docker_inspect_is_an_error_unless_the_container_is_gone(string error, bool complete)
    {
        AddStage("shop", "shop", "prd");
        AddStage("blog", "blog", "prd");
        _host.InspectOnly = ("web_shop", error);
        var ask = _agent.Services.GetRequiredService<HostInventory>().ContainersAsync(default);
        if (complete) Assert.Equal("web_shop", Assert.Single(await ask).Name);
        else Assert.Contains("docker inspect failed", (await Assert.ThrowsAsync<InvalidOperationException>(() => ask)).Message);
    }

    [Fact]
    public async Task Request_the_hub_gave_up_on_is_one_line_in_the_journal()
    {
        AddStage("shop", "shop", "prd");
        _host.PsHangs = true;
        using var http = new HttpClient();
        using var patience = new CancellationTokenSource();
        var request = http.SendAsync(Signed(HttpMethod.Get, "/v1/units"), patience.Token);
        await _host.PsStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
        patience.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        for (var i = 0; i < 200 && _log.Lines.IsEmpty; i++) await Task.Delay(25);
        await Task.Delay(200); // whatever else would be written
        var line = Assert.Single(_log.Lines);
        Assert.StartsWith("HostControl.Agent.SignatureMiddleware: GET /v1/units", line);
        Assert.DoesNotContain("Exception", line);
    }

    [Theory]
    [InlineData("/v1/units")]
    [InlineData("/v1/images")]
    public async Task Hanging_docker_is_answered_with_the_reason_while_the_hub_still_waits(string path)
    {
        AddStage("shop", "shop", "prd");
        await using var agent = AgentHost.Build(new AgentState(_agent.Services.GetRequiredService<AgentState>().Config, _agentKey) { QueryBudget = TimeSpan.FromSeconds(1) },
            _host, [], AnyPort);
        await agent.StartAsync();
        _host.PsHangs = true;
        var server = new Server { Id = _server.Id, Name = "web1", AgentUrl = agent.Urls.Single(), AgentPublicKeyPem = _server.AgentPublicKeyPem };
        var r = await Client.GetAsync(server, path[1..], ProtocolJson.Default.ListUnitSummary, default);
        // Signed by the agent: the client in this test waits for 10 s.
        Assert.True(r is { Status: 500 } && r.Error!.Contains("did not answer within 1 s (docker ps failed", StringComparison.Ordinal), $"{r.Status} {r.Error}");
    }

    [Fact]
    public void Reserved_unit_is_busy_but_holds_up_no_other_unit()
    {
        var jobs = new JobManager(NullLogger<JobManager>.Instance);
        UnitDef Stage(string name) => new(UnitKinds.Dockerweb, name, "/x", $"dockerweb@{name}", $"web_{name}", new Dictionary<string, string>(), "dev", null);
        var deleting = jobs.Reserve(Stage("shop"), "backup-delete 3");
        Assert.NotNull(deleting);
        Assert.Null(jobs.Start(Stage("shop"), "backup-save 3", (_, _) => Task.FromResult(0)));
        Assert.Null(jobs.Reserve(Stage("shop"), "backup-delete 4"));
        Assert.False(jobs.TryClose(SelfUpdater.Self)); // the restart would leave half of the files
        Assert.NotNull(jobs.Start(Stage("blog"), "backup-save 3", (_, _) => Task.FromResult(0)));
        deleting.Dispose();
        Assert.NotNull(jobs.Start(Stage("shop"), "backup-save 3", (_, _) => Task.FromResult(0)));
    }

    [Fact]
    public async Task Running_jobs_are_listed_for_the_install_script()
    {
        var list = JobManager.RunningPath(_root);
        File.WriteAllText(list, "dockerweb/old backup-save 1\n"); // of an agent that was killed
        var jobs = new JobManager(NullLogger<JobManager>.Instance, list);
        Assert.False(File.Exists(list));
        var stage = new UnitDef(UnitKinds.Dockerweb, "shop", "/x", "dockerweb@shop", "web_shop", new Dictionary<string, string>(), "dev", null);
        var release = new TaskCompletionSource<int>();
        jobs.Start(stage, "backup-save 3", (_, _) => release.Task);
        Assert.Equal("dockerweb/shop backup-save 3\n", File.ReadAllText(list));
        release.SetResult(0);
        for (var i = 0; i < 400 && File.Exists(list); i++) await Task.Delay(25);
        Assert.False(File.Exists(list));
    }

    [Fact]
    public async Task Log_lines_of_both_streams_come_in_the_order_of_their_time()
    {
        // stdout and stderr are read by two readers: the second half here is what the slower one delivered.
        var stage = new UnitDef(UnitKinds.Dockerweb, "shop", "/x", "dockerweb@shop", "web_shop", new Dictionary<string, string>(), "prd", null);
        _host.Logs = """
            2026-12-01T10:00:01.000000000Z GET /a
            2026-12-01T10:00:03.500000000Z GET /c
            2026-12-01T10:00:02.000000000Z PHP Fatal error
            2026-12-01T10:00:02.000000000Z second line of it
              without a time
            2026-12-01T10:00:03.250000000Z PHP Notice

            """;
        var ops = new UnitOperations(_host, _agent.Services.GetRequiredService<JobManager>());
        Assert.Equal(["GET /a", "PHP Fatal error", "second line of it", "without a time", "PHP Notice", "GET /c"],
            (await ops.LogsAsync(stage, 100, default)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split("Z ")[^1].Trim()));

        _host.Logs = """
            web-1  | 2026-12-01T10:00:01.000000000Z a
            web-1  | 2026-12-01T10:00:04.000000000Z d
            worker-12  | 2026-12-01T10:00:02.000000000Z b
            worker-12  | 2026-12-01T10:00:03Z c

            """;
        var project = new UnitDef(UnitKinds.Compose, "wiki", _root, "docker-compose@wiki", null, new Dictionary<string, string>(), null, null);
        Assert.Equal(["a", "b", "c", "d"], (await ops.LogsAsync(project, 100, default)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l[^1..]));
    }

    [Fact]
    public async Task Update_that_gives_way_to_a_job_says_postponed_not_failed()
    {
        var program = Path.Combine(_root, "hostcontrol-agent");
        File.WriteAllText(program, "old");
        var fresh = Encoding.UTF8.GetBytes("new");
        var jobs = new JobManager(NullLogger<JobManager>.Instance);
        var stage = new UnitDef(UnitKinds.Dockerweb, "shop", "/x", "dockerweb@shop", "web_shop", new Dictionary<string, string>(), "prd", null);
        var release = new TaskCompletionSource<int>();
        var updater = new SelfUpdater(new AgentState(new AgentConfig { HubUrl = "https://hub.test" }, _agentKey), jobs, _host, _agent.Lifetime, new SelfUpdateOptions
        {
            BinaryPath = program,
            Supervised = true,
            RuntimeId = "linux-x64",
            // The backup starts while the program is being downloaded.
            HttpHandler = () => new Download(() => { jobs.Start(stage, "backup-save 0", (_, _) => release.Task); return new ByteArrayContent(fresh); }),
        }, NullLogger<SelfUpdater>.Instance);

        var (job, _, error) = updater.Start(new UpdateRequest(Convert.ToHexString(SHA256.HashData(fresh))));
        Assert.True(job is not null, error);
        for (var i = 0; i < 400 && jobs.Get(job.Id)!.State == JobStates.Running; i++) await Task.Delay(25);

        var done = jobs.Get(job.Id)!;
        Assert.Equal((JobStates.Failed, JobExitCodes.Postponed), (done.State, done.ExitCode));
        Assert.Contains("the hub will try again", done.Output);
        Assert.Equal("old", File.ReadAllText(program));
        Assert.Equal([Path.Combine(_root, "hostcontrol-agent")], Directory.GetFiles(_root));
        release.SetResult(0);
    }

    [Theory]
    [InlineData(false, "stalled: no data for")]
    [InlineData(true, "took longer than")]
    public async Task Download_that_does_not_end_is_given_up(bool drips, string reason)
    {
        var program = Path.Combine(_root, "hostcontrol-agent");
        File.WriteAllText(program, "old");
        var jobs = new JobManager(NullLogger<JobManager>.Instance);
        var updater = new SelfUpdater(new AgentState(new AgentConfig { HubUrl = "https://hub.test" }, _agentKey), jobs, _host, _agent.Lifetime, new SelfUpdateOptions
        {
            BinaryPath = program,
            Supervised = true,
            RuntimeId = "linux-x64",
            DownloadTimeout = drips ? TimeSpan.FromMilliseconds(600) : TimeSpan.FromMinutes(5),
            DownloadIdleTimeout = drips ? TimeSpan.FromMinutes(5) : TimeSpan.FromMilliseconds(300),
            HttpHandler = () => new Download(() => new StreamContent(new EndlessStream(drips))),
        }, NullLogger<SelfUpdater>.Instance);

        var (job, _, error) = updater.Start(new UpdateRequest(new string('a', 64)));
        Assert.True(job is not null, error);
        for (var i = 0; i < 400 && jobs.Get(job.Id)!.State == JobStates.Running; i++) await Task.Delay(25);

        var done = jobs.Get(job.Id)!;
        Assert.Equal((JobStates.Failed, 1), (done.State, done.ExitCode));
        Assert.Contains(reason, done.Output);
        Assert.Equal("old", File.ReadAllText(program));
        Assert.False(File.Exists(program + ".update"));
        // The next order is not refused as "already running".
        Assert.NotNull(updater.Start(new UpdateRequest(new string('b', 64))).Job);
        for (var i = 0; i < 400 && jobs.IsBusy(SelfUpdater.Self); i++) await Task.Delay(25);
    }

    /// <summary>A connection that sends a little and then nothing (or a byte now and then), but is never closed.</summary>
    private sealed class EndlessStream(bool drips) : Stream
    {
        private bool _started;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_started) await Task.Delay(drips ? TimeSpan.FromMilliseconds(20) : Timeout.InfiniteTimeSpan, cancellationToken);
            _started = true;
            buffer.Span[0] = 1;
            return 1;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal sealed class Download(Func<HttpContent> content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content() });
    }

    /// <summary>What the agent writes to the journal.</summary>
    private sealed class LogLines : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, Lines);

        public void Dispose()
        {
        }

        private sealed class Logger(string category, ConcurrentQueue<string> lines) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel)) lines.Enqueue($"{category}: {formatter(state, exception)}{(exception is null ? "" : " " + exception)}");
            }
        }
    }

    /// <summary>docker and systemctl of a pretend host.</summary>
    internal sealed class PretendHost : IProcessRunner
    {
        public ConcurrentDictionary<string, (string State, string Dir)> Containers { get; } = new(StringComparer.Ordinal);
        public ConcurrentQueue<string> Calls { get; } = new();
        public bool SystemctlDown { get; set; }
        public string Logs { get; set; } = "";

        /// <summary>docker inspect prints only this container, then the error, and exits with 1.</summary>
        public (string Name, string Error)? InspectOnly { get; set; }

        /// <summary>"docker ps" does not come back until it is stopped.</summary>
        public bool PsHangs { get; set; }
        public TaskCompletionSource PsStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ProcResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, string? workDir = null,
            Action<string>? onLine = null, CancellationToken ct = default, string? input = null)
        {
            Calls.Enqueue(file + " " + string.Join(' ', args));
            if (file == "systemctl" && SystemctlDown) return new ProcResult(124, $"[hostcontrol] stopped after {timeout.TotalSeconds:0} s\n", true);
            if (args[0] == "ps" && PsHangs)
            {
                // As ProcessRunner does: the program is stopped, the result says so.
                PsStarted.TrySetResult();
                try { await Task.Delay(timeout, ct); }
                catch (OperationCanceledException) { return new ProcResult(-1, "[hostcontrol] cancelled\n", false); }
                return new ProcResult(124, $"[hostcontrol] stopped after {timeout.TotalSeconds:0} s\n", true);
            }
            var names = Containers.Keys.Order(StringComparer.Ordinal).ToList();
            switch (args)
            {
                case ["ps", ..]:
                    return Ok(string.Concat(names.Select(n => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(n))) + "\n")));
                case ["inspect", "--format", ..]:
                    var lines = string.Concat(names.Where(n => InspectOnly is null || n == InspectOnly.Value.Name).Select(n => JsonSerializer.Serialize(new
                    {
                        Name = "/" + n, State = Containers[n].State, Health = (string?)null, Image = "img", StartedAt = "2026-12-01T10:00:00Z", WorkingDir = Containers[n].Dir,
                    }) + "\n"));
                    return InspectOnly is { } only ? new ProcResult(1, lines + only.Error, false) : Ok(lines);
                case ["inspect", "-f", "{{.State.Running}}", var name]:
                    return Containers.ContainsKey(name) ? Ok("true\n") : new ProcResult(1, "error: no such object: " + name + "\n", false);
                case ["exec", var name, "dockerweb", "save", var slot]:
                    var backups = Directory.CreateDirectory(Path.Combine(Containers[name].Dir, "backups")).FullName;
                    File.WriteAllText(Path.Combine(backups, $"backup{slot}.sql"), "-- dump " + Calls.Count);
                    return Ok("saved\n");
                case ["logs", ..] or ["compose", "logs", ..]:
                    return Ok(Logs.Replace("\r", ""));
                case ["show", ..]:
                    return Ok(string.Join("\n\n", args.Where(a => a.EndsWith(".service", StringComparison.Ordinal)).Select(u => $"Id={u}\nActiveState=active\nUnitFileState=enabled")) + "\n");
                case ["is-active", ..]:
                    return Ok("active\n");
                case ["version"]:
                    return Ok("hostcontrol-agent 9.9.9 (api 5, linux-x64)\n");
                default:
                    return Ok("");
            }

            static ProcResult Ok(string output) => new(0, output, false);
        }
    }
}

/// <summary><c>hostcontrol-agent enroll</c> against a small hub.</summary>
public sealed class AgentCoreEnrollTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hc-enroll").FullName;
    private readonly ECDsa _oldKey = Signing.CreateKey();
    private readonly List<string> _pinned = [];
    private readonly WebApplication _hub = WebApplication.CreateSlimBuilder().Build();
    private string _url = "";
    private int _status = 200;
    private bool _keyOnDisk;

    public async Task InitializeAsync()
    {
        AgentConfig.SaveKey(_dir, _oldKey);
        new AgentConfig { ServerId = "old", Name = "web1", StagesRoot = "/srv/stages" }.Save(_dir);
        _hub.MapPost("/api/agent/enroll", async (HttpContext ctx) =>
        {
            var request = (await JsonSerializer.DeserializeAsync(ctx.Request.Body, ProtocolJson.Default.EnrollRequest))!;
            _pinned.Add(request.AgentPublicKeyPem);
            _keyOnDisk = Directory.GetFiles(_dir).Any(f => PublicKeyIn(f) == request.AgentPublicKeyPem);
            return _status != 200 ? Results.StatusCode(_status)
                : Results.Json(new EnrollResponse("new", "web1", "https://web1-agent.example.com", 33041, [Signing.ExportPublicPem(_oldKey)]), ProtocolJson.Default.EnrollResponse);
        });
        _url = $"http://127.0.0.1:{AgentRoundTripTests.FreePort()}";
        _hub.Urls.Add(_url);
        await _hub.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _hub.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    private static string? PublicKeyIn(string file)
    {
        try
        {
            using var key = Signing.ImportPem(File.ReadAllText(file));
            return Signing.ExportPublicPem(key);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException or IOException)
        {
            return null;
        }
    }

    private Task<int> EnrollAsync() => Enroll.RunAsync(["--hub", _url, "--token", "T1", "--dir", _dir]);

    private string? StoredKey => PublicKeyIn(AgentConfig.KeyPath(_dir));

    [Fact]
    public async Task Key_is_stored_before_the_hub_pins_it()
    {
        Assert.Equal(0, await EnrollAsync());
        Assert.True(_keyOnDisk, "the hub pinned a key that existed only in memory");
        Assert.Equal(_pinned.Single(), StoredKey);
        Assert.Equal(("new", "/srv/stages"), (AgentConfig.Load(_dir)!.ServerId, AgentConfig.Load(_dir)!.StagesRoot));
        Assert.Equal(["agent.json", "agent.key"], Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task Registration_that_cannot_be_stored_leaves_the_old_one_and_is_repeated_with_the_same_key()
    {
        // The config cannot be written (as on a full disk): its temporary file is in the way.
        var obstacle = Directory.CreateDirectory(AgentConfig.ConfigPath(_dir) + ".new").FullName;
        Assert.Equal(1, await EnrollAsync());
        Assert.Equal(Signing.ExportPublicPem(_oldKey), StoredKey);
        Assert.Equal("old", AgentConfig.Load(_dir)!.ServerId);

        Directory.Delete(obstacle);
        Assert.Equal(0, await EnrollAsync());
        Assert.Equal(2, _pinned.Count);
        Assert.Equal(_pinned[0], _pinned[1]); // the hub accepts token and key once more only when both are the same
        Assert.Equal(_pinned[1], StoredKey);
        Assert.Equal(["agent.json", "agent.key"], Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task Refused_token_leaves_a_working_agent_untouched()
    {
        _status = 403;
        Assert.Equal(1, await EnrollAsync());
        Assert.Equal(Signing.ExportPublicPem(_oldKey), StoredKey);
        Assert.Equal(["agent.json", "agent.key"], Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName).Order());
        _status = 200;
        Assert.Equal(0, await EnrollAsync());
        Assert.NotEqual(_pinned[0], _pinned[1]);
    }
}

/// <summary>The trial of a program the agent installed itself: systemd starts whatever file is in place, again and again.</summary>
public sealed class AgentCoreTrialTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hc-trial").FullName;
    private readonly ECDsa _hubKey = Signing.CreateKey();
    private readonly ECDsa _agentKey = Signing.CreateKey();
    private readonly List<string> _journal = [];
    private string Program => Path.Combine(_dir, "hostcontrol-agent");
    private string Running => File.ReadAllText(Program);

    public Task InitializeAsync()
    {
        File.WriteAllText(Program, "old");
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        Directory.Delete(_dir, recursive: true);
        return Task.CompletedTask;
    }

    /// <summary>What systemd does: starts the program that is there; it says whether it goes on to serve.</summary>
    private bool Start() => new UpdateTrial(Program).Begin(_journal.Add);

    private WebApplication Agent(TimeSpan trialTime, Action? restart = null)
    {
        var config = new AgentConfig
        {
            ServerId = Guid.Empty.ToString(), Name = "web1", HubUrl = "https://hub.test", HubPublicKeysPem = [Signing.ExportPublicPem(_hubKey)],
            StagesRoot = _dir, ComposeRoot = _dir,
        };
        return AgentHost.Build(new AgentState(config, _agentKey), new AgentCoreTests.PretendHost(), [], AgentCoreTests.AnyPort, new SelfUpdateOptions
        {
            BinaryPath = Program,
            Supervised = true,
            RuntimeId = "linux-x64",
            HttpHandler = () => new AgentCoreTests.Download(() => new StringContent("new")),
            RestartDelay = TimeSpan.Zero,
            Restart = restart ?? (() => { }),
            TrialTime = trialTime,
        });
    }

    private AgentClient Client => new(new AgentRoundTripTests.SimpleHttpFactory(), new AgentRoundTripTests.FixedKey(_hubKey), NullLogger<AgentClient>.Instance);

    private Server ServerOf(WebApplication agent) =>
        new() { Id = Guid.Empty, Name = "web1", AgentUrl = agent.Urls.Single(), AgentPublicKeyPem = Signing.ExportPublicPem(_agentKey) };

    /// <summary>The running (old) agent installs the new program on the hub's order.</summary>
    private async Task UpdateAsync()
    {
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var agent = Agent(TimeSpan.FromMinutes(1), restarted.SetResult);
        await agent.StartAsync();
        var order = await Client.OrderUpdateAsync(ServerOf(agent), Convert.ToHexString(SHA256.HashData("new"u8)), default);
        Assert.True(order.Ok, order.Error);
        await restarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("new", Running);
        // The hub still asks the old process how the job went: that does not say anything about the new program.
        Assert.True((await Client.GetAsync(ServerOf(agent), $"v1/jobs/{order.Value!.Id}", ProtocolJson.Default.JobInfo, default)).Ok);
    }

    [Fact]
    public async Task Program_that_never_gets_to_serve_is_replaced_by_the_previous_one()
    {
        await UpdateAsync();
        for (var i = 0; i < UpdateTrial.MaxStarts; i++)
        {
            Assert.True(Start()); // and then it crashes
            Assert.Equal("new", Running);
        }
        Assert.False(Start());
        Assert.Equal("old", Running);
        Assert.Contains("previous program is back", Assert.Single(_journal));

        // The old one stays, however often it is started.
        for (var i = 0; i < 10; i++) Assert.True(Start());
        Assert.Equal("old", Running);
        Assert.Equal(["hostcontrol-agent"], Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Program_that_answers_the_hub_or_serves_for_a_while_stays(bool hubAsks)
    {
        await UpdateAsync();
        Assert.True(Start());
        Assert.True(Start());
        await using (var agent = Agent(hubAsks ? TimeSpan.FromMinutes(1) : TimeSpan.FromMilliseconds(50)))
        {
            await agent.StartAsync();
            if (hubAsks) Assert.True((await Client.GetAsync(ServerOf(agent), "v1/info", ProtocolJson.Default.AgentInfo, default)).Ok);
            for (var i = 0; i < 400 && File.Exists(UpdateTrial.StatePath(Program)); i++) await Task.Delay(25);
        }
        for (var i = 0; i < 10; i++) Assert.True(Start());
        Assert.Equal("new", Running);
        Assert.Empty(_journal);
    }

    [Fact]
    public async Task Update_that_cannot_be_installed_leaves_an_agent_that_takes_jobs()
    {
        // The state of the trial can be neither written nor deleted.
        Directory.CreateDirectory(UpdateTrial.StatePath(Program));
        await using var agent = Agent(TimeSpan.FromMinutes(1), () => Assert.Fail("restarted without an update"));
        await agent.StartAsync();
        var order = await Client.OrderUpdateAsync(ServerOf(agent), Convert.ToHexString(SHA256.HashData("new"u8)), default);
        Assert.True(order.Ok, order.Error);
        var jobs = agent.Services.GetRequiredService<JobManager>();
        for (var i = 0; i < 400 && jobs.Get(order.Value!.Id)!.State == JobStates.Running; i++) await Task.Delay(25);
        Assert.Equal((JobStates.Failed, 1), (jobs.Get(order.Value!.Id)!.State, jobs.Get(order.Value!.Id)!.ExitCode));
        Assert.Equal("old", Running);
        Assert.False(jobs.IsClosed);
    }

    [Fact]
    public async Task Program_installed_by_hand_meanwhile_is_not_on_trial()
    {
        await UpdateAsync();
        Assert.True(Start());
        File.WriteAllText(Program, "by hand");
        for (var i = 0; i < 10; i++) Assert.True(Start());
        Assert.Equal("by hand", Running);
        Assert.False(File.Exists(UpdateTrial.StatePath(Program)));
    }

    [Fact]
    public void Restart_without_an_update_counts_nothing()
    {
        for (var i = 0; i < 10; i++) Assert.True(Start());
        Assert.Equal("old", Running);
        Assert.Equal(["hostcontrol-agent"], Directory.GetFiles(_dir).Select(Path.GetFileName));
    }
}
