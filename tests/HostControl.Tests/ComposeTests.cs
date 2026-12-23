using HostControl.Agent;
using HostControl.Hub.Services;
using HostControl.Protocol;

namespace HostControl.Tests;

public sealed class ComposeTests : IDisposable
{
    private const string WebOld = "sha256:1000000000000000000000000000000000000000000000000000000000000001";
    private const string WebNew = "sha256:1000000000000000000000000000000000000000000000000000000000000002";
    private const string WebSame = "sha256:1000000000000000000000000000000000000000000000000000000000000003";
    private const string DbOld = "sha256:2000000000000000000000000000000000000000000000000000000000000001";
    private const string DbNew = "sha256:2000000000000000000000000000000000000000000000000000000000000002";

    private readonly string _root = Directory.CreateTempSubdirectory("hc-compose").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // ---- agent: the update job (more in AgentUpdatesComposeTests) ----

    [Fact]
    public async Task Built_and_pulled_images_are_applied_like_the_systemd_service()
    {
        var (outcome, job) = await RunAsync(web: WebNew, db: DbNew);
        Assert.Equal("updated", outcome.Result);
        Assert.Equal(JobStates.Succeeded, job.State);
        Assert.Equal([("db", "postgres:18"), ("web", "app-web")], outcome.Changes.Select(c => (c.Service, c.Reference)).Order());
        Assert.Contains("docker compose pull --quiet --ignore-buildable @app", _docker.Calls);
        Assert.Contains("env BUILDX_NO_DEFAULT_ATTESTATIONS=1 docker compose build --pull web @app", _docker.Calls);
        Assert.Contains("docker compose up -d --remove-orphans @app", _docker.Calls);
        Assert.Equal((WebNew, DbNew), (_docker.Tag("app-web"), _docker.Tag("postgres:18")));
    }

    [Fact]
    public async Task Nothing_new_recreates_nothing()
    {
        var (outcome, _) = await RunAsync();
        Assert.Equal("current", outcome.Result);
        Assert.Empty(Ups);
    }

    [Fact]
    public async Task Same_content_under_another_image_id_is_not_an_update()
    {
        // containerd image store: a rebuild without attestations gets another id for the same layers and config.
        var (outcome, _) = await RunAsync(web: WebSame);
        Assert.Equal("current", outcome.Result);
        Assert.Empty(Ups);
    }

    [Fact]
    public async Task Container_that_does_not_come_up_is_rolled_back()
    {
        _docker.Behaviour[WebNew] = c => (c.State, c.ExitCode) = ("exited", 1);
        var (outcome, job) = await RunAsync(web: WebNew);
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Equal(JobStates.Failed, job.State);
        Assert.Equal(2, Ups.Count());
        Assert.Contains("app-web-1 exited", outcome.Detail);
        Assert.Equal((WebOld, WebOld), (_docker.Tag("app-web"), _docker["app-web-1"].ImageId));
    }

    [Fact]
    public async Task Check_only_pulls_and_builds_but_recreates_nothing()
    {
        var (outcome, job) = await RunAsync(web: WebNew, apply: false);
        Assert.Equal("pending", outcome.Result);
        Assert.Equal(JobStates.Succeeded, job.State);
        Assert.Contains(_docker.Calls, c => c.Contains("compose build", StringComparison.Ordinal));
        Assert.Empty(Ups);
    }

    [Fact]
    public async Task Images_that_failed_before_are_held_back()
    {
        var (outcome, _) = await RunAsync(web: WebNew, hold: [WebNew]);
        Assert.Equal("held", outcome.Result);
        Assert.Empty(Ups);
        // The tag points at what runs again, so a restart does not pick the held image up.
        Assert.Equal(WebOld, _docker.Tag("app-web"));
    }

    private const string BuildFailure = "target web: failed to solve: process \"/bin/sh -c dotnet restore\" did not complete successfully";

    [Fact]
    public async Task Failed_build_is_reported_while_the_pulled_image_is_applied()
    {
        _docker.BuildError = BuildFailure;
        var (outcome, job) = await RunAsync(db: DbNew);
        Assert.Equal("partial", outcome.Result);
        Assert.Equal(JobStates.Failed, job.State);
        Assert.Single(outcome.Changes);
        Assert.Contains(outcome.Errors, e => e.StartsWith("build:", StringComparison.Ordinal) && e.Contains("failed to solve", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Failed_build_without_anything_new_fails()
    {
        _docker.BuildError = BuildFailure;
        var (outcome, _) = await RunAsync();
        Assert.Equal("failed", outcome.Result);
        Assert.Contains("failed to solve", outcome.Detail);
    }

    [Fact]
    public async Task Stopped_project_is_skipped()
    {
        var (outcome, _) = await RunAsync(web: WebNew, webState: "exited", dbState: "exited");
        Assert.Equal("skipped", outcome.Result);
        Assert.DoesNotContain(_docker.Calls, c => c.Contains("compose pull", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Partly_stopped_project_recreates_only_the_running_services()
    {
        var (outcome, _) = await RunAsync(web: WebNew, db: DbNew, dbState: "exited");
        Assert.Equal("updated", outcome.Result);
        Assert.Equal(["docker compose up -d --no-deps web @app"], Ups);
        Assert.Equal("exited", _docker["app-db-1"].State);
    }

    private readonly FakeDocker _docker = new();

    private IEnumerable<string> Ups => _docker.Calls.Where(c => c.Contains("compose up", StringComparison.Ordinal));

    /// <summary>
    /// Updates project "app" with a built service web and a pulled service db (postgres:18);
    /// <paramref name="web"/> and <paramref name="db"/> are what the build and the pull bring.
    /// </summary>
    private async Task<(ComposeUpdateOutcome Outcome, JobInfo Job)> RunAsync(string web = WebOld, string db = DbOld, bool apply = true, string[]? hold = null,
        string webState = "running", string dbState = "running")
    {
        using var host = new UpdateHost(_docker);
        foreach (var (id, content) in new[] { (WebOld, "web-old"), (WebNew, "web-new"), (WebSame, "web-old"), (DbOld, "db-old"), (DbNew, "db-new") })
            _docker.Add(id, content, labels: false, present: id == WebOld || id == DbOld);
        var dir = host.ComposeDir("app");
        _docker.Project(dir, new FakeDocker.Service { Name = "web", Build = new() { ["context"] = dir } }, new FakeDocker.Service { Name = "db", Reference = "postgres:18" });
        File.WriteAllText(Path.Combine(dir, "Dockerfile"), "FROM base");
        _docker.SetTag("app-web", WebOld);
        _docker.SetTag("postgres:18", DbOld);
        _docker.Builds["app-web:latest"] = web;
        _docker.Registry["postgres:18"] = db;
        _docker.Run(dir, "web", "app-web", WebOld).State = webState;
        _docker.Run(dir, "db", "postgres:18", DbOld).State = dbState;
        foreach (var c in _docker.Containers) c.ExitCode = c.State == "exited" ? 137 : 0;
        return await host.UpdateProjectAsync(host.Project("app"), apply, hold);
    }

    // ---- agent: parsing and docker-housekeeping ----

    [Fact]
    public void Build_services_are_read_from_the_compose_config()
    {
        File.WriteAllText(Path.Combine(_root, "Dockerfile"), "FROM base");
        const string config = "time=\"...\" level=warning msg=\"version is obsolete\"\n" +
                              """{"name":"x","services":{"app":{"build":{"context":"."},"image":"x-app"},"db":{"image":"postgres:18"}}}""";
        Assert.Equal(["app"], ComposeOperations.Services(config, _root).Where(s => s.Build).Select(s => s.Name));
        Assert.Empty(ComposeOperations.Services("not json", _root));
        // stderr is read from another pipe: its warnings can end up behind the document or between its lines.
        const string mixed = "WARNING: Error loading config file: /root/.docker/config.json: permission denied\n{\n\"services\": {\ntime=\"...\" level=warning msg=\"version is obsolete\"\n\"app\": {\"build\": {\"context\": \".\"}}\n}\n}\n" +
                             "WARN[0000] The \"X\" variable is not set. Defaulting to a blank string.\n";
        Assert.Equal(["app"], ComposeOperations.Services(mixed, _root).Where(s => s.Build).Select(s => s.Name));
    }

    [Fact]
    public void One_off_containers_are_not_part_of_the_project()
    {
        var output = """{"Name":"/x-app-1","Service":"app","OneOff":"False","WorkingDir":"/p","State":"running","Health":null,"ExitCode":0,"Restart":"always","Image":"x","ImageId":"sha256:1","Version":null}""" + "\n" +
                     """{"Name":"/x-app-run-123","Service":"app","OneOff":"True","WorkingDir":"/p","State":"exited","Health":null,"ExitCode":0,"Restart":"no","Image":"x","ImageId":"sha256:1","Version":null}""" + "\n" +
                     """{"Name":"/x-init-1","Service":"init","OneOff":"False","WorkingDir":"/p","State":"exited","Health":null,"ExitCode":0,"Restart":"no","Image":"x","ImageId":"sha256:1","Version":null}""";
        var list = ComposeOperations.ParseContainers(output);
        Assert.Equal(["x-app-1", "x-init-1"], list.Select(c => c.Name));
        Assert.True(list[1].Completed);
        Assert.Equal("running", ComposeOperations.StateOf(list));
    }

    private const string Housekeeping = """
        # docker-housekeeping
        COMPOSE_ENABLED="auto"          # true|false|auto
        DOCKERWEB_ENABLED="auto"
        MAIL_TO=""
        """;

    [Fact]
    public void Both_phases_switch_independently_and_reversibly()
    {
        var conf = Housekeeping.Replace("\r", "") + "\n";
        var web = HousekeepingSwitch.Rewrite(conf, "DOCKERWEB_ENABLED", "images by HostControl", enabled: false)!;
        var both = HousekeepingSwitch.Rewrite(web, "COMPOSE_ENABLED", "compose by HostControl", enabled: false)!;
        Assert.Equal("false", HousekeepingSwitch.Value(both, "COMPOSE_ENABLED"));
        Assert.Equal("false", HousekeepingSwitch.Value(both, "DOCKERWEB_ENABLED"));
        Assert.True(HousekeepingSwitch.IsOurs(both, "COMPOSE_ENABLED"));
        Assert.Null(HousekeepingSwitch.Rewrite(both, "COMPOSE_ENABLED", "x", enabled: false));

        // Switching compose on again leaves the dockerweb phase off.
        var composeOn = HousekeepingSwitch.Rewrite(both, "COMPOSE_ENABLED", "x", enabled: true)!;
        Assert.Equal(web, composeOn);
        Assert.Equal("auto", HousekeepingSwitch.Value(composeOn, "COMPOSE_ENABLED"));
        Assert.False(HousekeepingSwitch.IsOurs(composeOn, "COMPOSE_ENABLED"));
        Assert.True(HousekeepingSwitch.IsOurs(composeOn, "DOCKERWEB_ENABLED"));
        Assert.Equal(conf, LegacyImageUpdater.Rewrite(composeOn, enabled: true));
    }

    [Fact]
    public async Task Compose_phase_is_reported_and_switched()
    {
        var options = new ImageOptions(_root)
        {
            HousekeepingConfig = Path.Combine(_root, "docker-housekeeping.conf"),
            HousekeepingScript = Path.Combine(_root, "docker-housekeeping"),
        };
        var composeRoot = Directory.CreateDirectory(Path.Combine(_root, "compose")).FullName;
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var state = new AgentState(new AgentConfig { ComposeRoot = composeRoot }, key);
        var legacy = new LegacyComposeUpdater(state, new HostTools(), options);
        File.WriteAllText(options.HousekeepingConfig, Housekeeping);
        Assert.Null(await legacy.ReadAsync(default));

        File.WriteAllText(options.HousekeepingScript, "#!/bin/bash");
        Assert.Equal(new LegacyComposeUpdaterInfo(true, false), await legacy.ReadAsync(default));
        var (ok, text) = await legacy.SetAsync(enabled: false, default);
        Assert.True(ok, text);
        Assert.Equal(new LegacyComposeUpdaterInfo(false, true), await legacy.ReadAsync(default));
        (ok, text) = await legacy.SetAsync(enabled: true, default);
        Assert.True(ok, text);
        Assert.Equal(Housekeeping.Replace("\r", "") + "\n", File.ReadAllText(options.HousekeepingConfig));
    }

    // ---- hub ----

    private static ComposeProjectImages Project(string name, string state = "running", bool auto = true, string reference = "postgres:18") =>
        new(name, state, auto, [new ComposeServiceImage("app", name + "-app-1", "running", reference, "sha256:1", "sha256:1", false, false, null)]);

    [Fact]
    public void Nightly_run_takes_running_projects_once_and_the_hub_itself_last()
    {
        var state = new ServerCompose([
            Project("hostcontrol", reference: "ghcr.io/cpfaffinger/hostcontrol:latest"), Project("zeta"), Project("alpha"),
            Project("stopped", state: "stopped"), Project("manual", auto: false), Project("done"), Project("half", state: "partial"),
        ], null, null, DateTimeOffset.UtcNow);
        Assert.Equal(["alpha", "half", "zeta", "hostcontrol"], ComposeService.AutoCandidates(state, new HashSet<string> { "done" }));
    }

    [Fact]
    public void History_detail_lists_errors_and_changes()
    {
        var o = new ComposeUpdateOutcome("partial", [new ComposeImageChange("db", "postgres:18", DbOld, DbNew, null, "18.2")],
            ["build: failed to solve"], "build: failed to solve");
        Assert.Equal("build: failed to solve\ndb: postgres:18 200000000000 → 18.2", ComposeService.DetailOf(o));
        Assert.Null(ComposeService.DetailOf(new ComposeUpdateOutcome("current", [], [], null)));
    }

    [Fact]
    public void Outcome_falls_back_to_the_job_state()
    {
        var job = new JobInfo("1", "compose", "app", "compose-update", JobStates.Failed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1, "boom\n");
        var o = ComposeService.OutcomeOf(job);
        Assert.Equal(("failed", "boom"), (o.Result, o.Detail));
    }
}
