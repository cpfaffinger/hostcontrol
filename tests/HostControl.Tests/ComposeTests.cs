using HostControl.Agent;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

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

    // ---- agent: the update job ----

    [Fact]
    public async Task Built_and_pulled_images_are_applied_like_the_systemd_service()
    {
        var docker = new ScriptedCompose(_root) { BuildTo = WebNew, PullTo = DbNew };
        var (outcome, job) = await RunAsync(docker);
        Assert.Equal("updated", outcome.Result);
        Assert.Equal(JobStates.Succeeded, job.State);
        Assert.Equal(["db", "web"], outcome.Changes.Select(c => c.Service).Order());
        Assert.Contains("docker compose pull --quiet --ignore-buildable @app", docker.Calls);
        Assert.Contains("env BUILDX_NO_DEFAULT_ATTESTATIONS=1 docker compose build --pull --quiet @app", docker.Calls);
        Assert.Contains("docker compose up -d --remove-orphans @app", docker.Calls);
        Assert.DoesNotContain(docker.Calls, c => c.StartsWith("docker tag", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Nothing_new_recreates_nothing()
    {
        var docker = new ScriptedCompose(_root);
        var (outcome, _) = await RunAsync(docker);
        Assert.Equal("current", outcome.Result);
        Assert.DoesNotContain(docker.Calls, c => c.Contains("compose up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Same_content_under_another_image_id_is_not_an_update()
    {
        // containerd image store: a rebuild without attestations gets another id for the same layers and config.
        var docker = new ScriptedCompose(_root) { BuildTo = WebSame };
        var (outcome, _) = await RunAsync(docker);
        Assert.Equal("current", outcome.Result);
        Assert.DoesNotContain(docker.Calls, c => c.Contains("compose up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Container_that_does_not_come_up_is_rolled_back()
    {
        var docker = new ScriptedCompose(_root) { BuildTo = WebNew, NewImageState = "exited" };
        var (outcome, job) = await RunAsync(docker);
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Equal(JobStates.Failed, job.State);
        Assert.Contains($"docker tag {WebOld} app-web", docker.Calls);
        Assert.Equal(2, docker.Calls.Count(c => c.Contains("compose up", StringComparison.Ordinal)));
        Assert.Contains("app-web-1 exited", outcome.Detail);
        Assert.Equal(WebOld, docker.Tags["app-web"]);
    }

    [Fact]
    public async Task Check_only_pulls_and_builds_but_recreates_nothing()
    {
        var docker = new ScriptedCompose(_root) { BuildTo = WebNew };
        var (outcome, job) = await RunAsync(docker, apply: false);
        Assert.Equal("pending", outcome.Result);
        Assert.Equal(JobStates.Succeeded, job.State);
        Assert.Contains(docker.Calls, c => c.Contains("compose build", StringComparison.Ordinal));
        Assert.DoesNotContain(docker.Calls, c => c.Contains("compose up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Images_that_failed_before_are_held_back()
    {
        var docker = new ScriptedCompose(_root) { BuildTo = WebNew };
        var (outcome, _) = await RunAsync(docker, hold: [WebNew]);
        Assert.Equal("held", outcome.Result);
        Assert.DoesNotContain(docker.Calls, c => c.Contains("compose up", StringComparison.Ordinal));
        // The tag points at what runs again, so a restart does not pick the held image up.
        Assert.Equal(WebOld, docker.Tags["app-web"]);
    }

    [Fact]
    public async Task Failed_build_is_reported_while_the_pulled_image_is_applied()
    {
        var docker = new ScriptedCompose(_root) { PullTo = DbNew, BuildFails = true };
        var (outcome, job) = await RunAsync(docker);
        Assert.Equal("partial", outcome.Result);
        Assert.Equal(JobStates.Failed, job.State);
        Assert.Single(outcome.Changes);
        Assert.Contains(outcome.Errors, e => e.StartsWith("build:", StringComparison.Ordinal) && e.Contains("failed to solve", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Failed_build_without_anything_new_fails()
    {
        var docker = new ScriptedCompose(_root) { BuildFails = true };
        var (outcome, _) = await RunAsync(docker);
        Assert.Equal("failed", outcome.Result);
        Assert.Contains("failed to solve", outcome.Detail);
    }

    [Fact]
    public async Task Stopped_project_is_skipped()
    {
        var docker = new ScriptedCompose(_root) { WebState = "exited", DbState = "exited" };
        var (outcome, _) = await RunAsync(docker);
        Assert.Equal("skipped", outcome.Result);
        Assert.DoesNotContain(docker.Calls, c => c.Contains("compose pull", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Partly_stopped_project_recreates_only_the_running_services()
    {
        var docker = new ScriptedCompose(_root) { BuildTo = WebNew, PullTo = DbNew, DbState = "exited", DbExit = 137 };
        var (outcome, _) = await RunAsync(docker);
        Assert.Equal("updated", outcome.Result);
        Assert.Contains("docker compose up -d --no-deps web @app", docker.Calls);
        Assert.DoesNotContain("docker compose up -d --remove-orphans @app", docker.Calls);
    }

    private async Task<(ComposeUpdateOutcome Outcome, JobInfo Job)> RunAsync(ScriptedCompose docker, bool apply = true, string[]? hold = null)
    {
        var project = new UnitDef(UnitKinds.Compose, "app", docker.Dir, "docker-compose@app", null, new Dictionary<string, string>(), null, null);
        var jobs = new JobManager(NullLogger<JobManager>.Instance);
        var options = new ImageOptions(_root) { ComposeHealthTimeout = TimeSpan.FromMilliseconds(300), PollInterval = TimeSpan.FromMilliseconds(20) };
        var ops = new ComposeOperations(null!, new ImageOperations(null!, docker, jobs, options), docker, jobs, options);
        var job = ops.Update(project, apply, hold)!;
        for (var i = 0; i < 200 && jobs.Get(job.Id)!.State == JobStates.Running; i++) await Task.Delay(25);
        var done = jobs.Get(job.Id)!;
        Assert.NotEqual(JobStates.Running, done.State);
        return (ComposeService.OutcomeOf(done), done);
    }

    /// <summary>docker as the compose job sees it: project "app" with a built service web and a pulled service db.</summary>
    private sealed class ScriptedCompose : IProcessRunner
    {
        public ScriptedCompose(string root) => Dir = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;

        public string Dir { get; }
        public string? BuildTo { get; init; }
        public string? PullTo { get; init; }
        public bool BuildFails { get; init; }
        public string WebState { get; init; } = "running";
        public string DbState { get; init; } = "running";
        public int DbExit { get; init; }
        public string NewImageState { get; init; } = "running";
        public List<string> Calls { get; } = [];
        public Dictionary<string, string> Tags { get; } = new() { ["app-web"] = WebOld, ["postgres:18"] = DbOld };
        private readonly Dictionary<string, (string Image, string State, int Exit)> _containers = new();

        private (string Image, string State, int Exit) Container(string name, string image, string state, int exit) =>
            _containers.TryGetValue(name, out var c) ? c : _containers[name] = (image, state, exit);

        public Task<ProcResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, string? workDir = null,
            Action<string>? onLine = null, CancellationToken ct = default, string? input = null)
        {
            var line = file + " " + string.Join(' ', args);
            if (workDir is not null && args.Contains("compose")) line += " @" + Path.GetFileName(workDir);
            lock (Calls) Calls.Add(line);
            var web = Container("app-web-1", WebOld, WebState, WebState == "exited" ? 1 : 0);
            var db = Container("app-db-1", DbOld, DbState, DbExit);
            var (exit, output) = args switch
            {
                ["ps", "-aq", ..] => (0, new string('a', 64) + "\n" + new string('b', 64) + "\n"),
                ["inspect", "--format", _, ..] => (0, Json("app-web-1", "web", "app-web", web) + Json("app-db-1", "db", "postgres:18", db)),
                ["compose", "config", "--format", "json"] => (0, """{"name":"app","services":{"web":{"build":{"context":"."}},"db":{"image":"postgres:18"}}}"""),
                ["compose", "pull", ..] => Pull(),
                ["BUILDX_NO_DEFAULT_ATTESTATIONS=1", "docker", "compose", "build", ..] => Build(),
                ["image", "inspect", "--format", _, var r] => Tags.TryGetValue(r, out var id) ? (0, Image(id)) : (1, "No such image\n"),
                ["image", "inspect", "-f", _, var id] => (0, (id == WebSame ? WebOld : id) + "\n"),
                ["inspect", "-f", _, _] => (0, "\n"),
                ["tag", var from, var to] => Tag(from, to),
                ["compose", "up", ..] => Up(args),
                _ => (0, ""),
            };
            if (onLine is not null)
                foreach (var l in output.Split('\n', StringSplitOptions.RemoveEmptyEntries)) onLine(l);
            return Task.FromResult(new ProcResult(exit, output, false));
        }

        private (int, string) Pull()
        {
            if (PullTo is not null) Tags["postgres:18"] = PullTo;
            return (0, "");
        }

        private (int, string) Build()
        {
            if (BuildFails) return (1, "target web: failed to solve: process \"/bin/sh -c dotnet restore\" did not complete successfully\n");
            if (BuildTo is not null) Tags["app-web"] = BuildTo;
            return (0, "");
        }

        private (int, string) Tag(string from, string to)
        {
            Tags[to] = from;
            return (0, "");
        }

        private (int, string) Up(IReadOnlyList<string> args)
        {
            var only = args.Contains("--no-deps") ? args.SkipWhile(a => a != "--no-deps").Skip(1).ToHashSet() : null;
            foreach (var (name, service, reference, isNew) in new[] { ("app-web-1", "web", "app-web", WebOld), ("app-db-1", "db", "postgres:18", DbOld) })
            {
                if (only is not null && !only.Contains(service)) continue;
                var image = Tags[reference];
                var state = image == isNew ? "running" : NewImageState;
                _containers[name] = (image, state, state == "exited" ? 1 : 0);
            }
            return (0, " Container app-web-1  Started\n");
        }

        private string Json(string name, string service, string reference, (string Image, string State, int Exit) c) =>
            $$"""{"Name":"/{{name}}","Service":"{{service}}","OneOff":"False","WorkingDir":"{{Dir.Replace("\\", "\\\\")}}","State":"{{c.State}}","Health":null,"ExitCode":{{c.Exit}},"Restart":"unless-stopped","Image":"{{reference}}","ImageId":"{{c.Image}}","Version":null}""" + "\n";

        private static string Image(string id) =>
            $$"""{"Id":"{{id}}","RepoDigests":[],"Version":null,"Created":null}""" + "\n";
    }

    // ---- agent: parsing and docker-housekeeping ----

    [Fact]
    public void Build_services_are_read_from_the_compose_config()
    {
        const string config = "time=\"...\" level=warning msg=\"version is obsolete\"\n" +
                              """{"name":"x","services":{"app":{"build":{"context":"."},"image":"x-app"},"db":{"image":"postgres:18"}}}""";
        Assert.Equal(["app"], ComposeOperations.BuildServices(config));
        Assert.Empty(ComposeOperations.BuildServices("not json"));
        // stderr is read from another pipe: its warnings can end up behind the document or between its lines.
        const string mixed = "WARNING: Error loading config file: /root/.docker/config.json: permission denied\n{\n\"services\": {\ntime=\"...\" level=warning msg=\"version is obsolete\"\n\"app\": {\"build\": {}}\n}\n}\n" +
                             "WARN[0000] The \"X\" variable is not set. Defaulting to a blank string.\n";
        Assert.Equal(["app"], ComposeOperations.BuildServices(mixed));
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
        var legacy = new LegacyComposeUpdater(state, options);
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
