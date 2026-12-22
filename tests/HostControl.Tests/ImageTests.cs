using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HostControl.Agent;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HostControl.Tests;

public sealed class ImageTests : IDisposable
{
    private const string Ref = "ghcr.io/cpfaffinger/dockerweb:php85";
    private const string OldId = "sha256:0000000000000000000000000000000000000000000000000000000000000001";
    private const string NewId = "sha256:0000000000000000000000000000000000000000000000000000000000000002";
    private const string OldDigest = "sha256:aaaa000000000000000000000000000000000000000000000000000000000001";
    private const string NewDigest = "sha256:bbbb000000000000000000000000000000000000000000000000000000000002";

    private readonly string _root = Directory.CreateTempSubdirectory("hc-images").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // ---- agent: references and the update job ----

    [Theory]
    [InlineData("ghcr.io/cpfaffinger/dockerweb:php85", "ghcr.io/cpfaffinger/dockerweb")]
    [InlineData("ghcr.io/cpfaffinger/dockerweb", "ghcr.io/cpfaffinger/dockerweb")]
    [InlineData("localhost:5000/web:1", "localhost:5000/web")]
    [InlineData("localhost:5000/web", "localhost:5000/web")]
    [InlineData("ghcr.io/x/y@sha256:abc", "ghcr.io/x/y")]
    public void Repository_of_a_reference(string reference, string repository) => Assert.Equal(repository, ImageRef.Repository(reference));

    [Fact]
    public void Digest_belongs_to_the_reference_repository()
    {
        string[] digests = ["docker.io/library/other@sha256:1", "ghcr.io/cpfaffinger/dockerweb@sha256:2"];
        Assert.Equal("sha256:2", ImageRef.DigestFor(Ref, digests));
        Assert.Null(ImageRef.DigestFor("dockerweb85:1", digests));
    }

    [Fact]
    public async Task Update_pulls_recreates_and_reports_the_versions()
    {
        var docker = new ScriptedDocker { PulledId = NewId };
        var outcome = await RunUpdateAsync(docker);
        Assert.Equal("updated", outcome.Result);
        Assert.Equal(("8.5.13-1", OldDigest), (outcome.FromVersion, outcome.FromDigest));
        Assert.Equal(("8.5.13-2", NewDigest), (outcome.ToVersion, outcome.ToDigest));
        Assert.Contains("docker pull " + Ref, docker.Calls);
        Assert.Contains("docker compose up -d --no-deps web @stage01", docker.Calls);
        Assert.DoesNotContain(docker.Calls, c => c.StartsWith("docker tag", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unchanged_image_leaves_the_container_alone()
    {
        var docker = new ScriptedDocker { PulledId = OldId };
        var outcome = await RunUpdateAsync(docker);
        Assert.Equal("current", outcome.Result);
        Assert.DoesNotContain(docker.Calls, c => c.Contains("compose up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unhealthy_new_image_is_rolled_back()
    {
        var docker = new ScriptedDocker { PulledId = NewId, Health = "unhealthy" };
        var (outcome, job) = await RunUpdateJobAsync(docker);
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Equal(JobStates.Failed, job.State);
        Assert.Contains($"docker tag {OldId} {Ref}", docker.Calls);
        Assert.Equal(2, docker.Calls.Count(c => c.Contains("compose up", StringComparison.Ordinal)));
        Assert.Contains("not healthy", outcome.Detail);
    }

    [Fact]
    public async Task Stopped_stage_is_skipped()
    {
        var docker = new ScriptedDocker { PulledId = NewId, State = "exited" };
        var outcome = await RunUpdateAsync(docker);
        Assert.Equal("skipped", outcome.Result);
        Assert.DoesNotContain(docker.Calls, c => c.StartsWith("docker pull", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Failed_pull_changes_nothing()
    {
        var docker = new ScriptedDocker { PulledId = NewId, PullFails = true };
        var outcome = await RunUpdateAsync(docker);
        Assert.Equal("failed", outcome.Result);
        Assert.DoesNotContain(docker.Calls, c => c.Contains("compose up", StringComparison.Ordinal));
    }

    private async Task<ImageUpdateOutcome> RunUpdateAsync(ScriptedDocker docker) => (await RunUpdateJobAsync(docker)).Outcome;

    private async Task<(ImageUpdateOutcome Outcome, JobInfo Job)> RunUpdateJobAsync(ScriptedDocker docker)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "stage01")).FullName;
        var stage = new UnitDef(UnitKinds.Dockerweb, "stage01", dir, "dockerweb@stage01", "web_stage01", new Dictionary<string, string>(), "dev", null);
        var jobs = new JobManager(NullLogger<JobManager>.Instance);
        var options = new ImageOptions(_root) { HealthTimeout = TimeSpan.FromMilliseconds(300), PollInterval = TimeSpan.FromMilliseconds(20) };
        var ops = new ImageOperations(null!, docker, jobs, options);
        var job = ops.Update(stage)!;
        for (var i = 0; i < 200 && jobs.Get(job.Id)!.State == JobStates.Running; i++) await Task.Delay(25);
        var done = jobs.Get(job.Id)!;
        Assert.NotEqual(JobStates.Running, done.State);
        return (ImageService.OutcomeOf(done), done);
    }

    /// <summary>docker as the update job sees it: one stage container, an old and (after the pull) a new image.</summary>
    private sealed class ScriptedDocker : IProcessRunner
    {
        public string PulledId { get; init; } = OldId;
        public string State { get; init; } = "running";
        public string Health { get; init; } = "healthy";
        public bool PullFails { get; init; }
        public List<string> Calls { get; } = [];
        private bool _pulled;
        private bool _tagged;

        public Task<ProcResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, string? workDir = null,
            Action<string>? onLine = null, CancellationToken ct = default, string? input = null)
        {
            var line = file + " " + string.Join(' ', args);
            if (workDir is not null && args[0] == "compose") line += " @" + Path.GetFileName(workDir);
            lock (Calls) Calls.Add(line);
            var (exit, output) = args switch
            {
                ["inspect", "-f", var f, "web_stage01"] when f.StartsWith("{{.Image}}", StringComparison.Ordinal) =>
                    (0, $"{OldId}|{State}|web|{Ref}\n"),
                ["inspect", "-f", _, "web_stage01"] => (0, (_tagged || _pulled && PulledId == OldId ? "healthy" : Health) + "\n"),
                // As docker compose does: the images of the service and of what it depends on, in random order.
                ["compose", "config", "--images", "web"] => (0, "mariadb:11\n" + Ref + "\n"),
                ["compose", "config", "--format", "json"] => (0, """{"services":{"db":{"image":"mariadb:11"},"web":{"depends_on":{"db":{}},"image":"REF"}}}""".Replace("REF", Ref) + "\n"),
                ["image", "inspect", "--format", _, var what] => (0, Image(what == OldId || what == Ref && (!_pulled || _tagged) ? OldId : PulledId)),
                ["pull", _] => PullFails ? (1, "error pulling\n") : Pull(),
                ["tag", _, _] => Tag(),
                ["compose", "up", ..] => (0, " Container web_stage01  Started\n"),
                _ => (0, ""),
            };
            if (onLine is not null)
                foreach (var l in output.Split('\n', StringSplitOptions.RemoveEmptyEntries)) onLine(l);
            return Task.FromResult(new ProcResult(exit, output, false));
        }

        private (int, string) Pull()
        {
            _pulled = true;
            return (0, "php85: Pulling from cpfaffinger/dockerweb\nStatus: Downloaded newer image\n");
        }

        private (int, string) Tag()
        {
            _tagged = true;
            return (0, "");
        }

        private static string Image(string id) => id == OldId
            ? $$"""{"Id":"{{OldId}}","RepoDigests":["ghcr.io/cpfaffinger/dockerweb@{{OldDigest}}"],"Version":"8.5.13-1","Created":"2026-12-03T10:00:00Z"}""" + "\n"
            : $$"""{"Id":"{{NewId}}","RepoDigests":["ghcr.io/cpfaffinger/dockerweb@{{NewDigest}}"],"Version":"8.5.13-2","Created":"2026-12-15T10:00:00Z"}""" + "\n";
    }

    // ---- agent: the host's own updater ----

    private const string Housekeeping = """
        # docker-housekeeping
        COMPOSE_ENABLED="true"
        DOCKERWEB_ENABLED="auto"   # run dockerweb-update
        MAIL_TO=""
        """;

    [Fact]
    public void Housekeeping_switch_is_reversible_exactly()
    {
        var conf = Housekeeping.Replace("\r", "") + "\n";
        Assert.Equal("auto", LegacyImageUpdater.Enabled(conf));
        var off = LegacyImageUpdater.Rewrite(conf, enabled: false)!;
        Assert.Equal("false", LegacyImageUpdater.Enabled(off));
        Assert.Contains("#hostcontrol-off# DOCKERWEB_ENABLED=\"auto\"", off);
        Assert.Null(LegacyImageUpdater.Rewrite(off, enabled: false));
        Assert.Equal(conf, LegacyImageUpdater.Rewrite(off, enabled: true));
        Assert.Null(LegacyImageUpdater.Rewrite(conf, enabled: true));
    }

    [Fact]
    public async Task Legacy_updater_is_switched_off_and_on_again()
    {
        var options = new ImageOptions(_root)
        {
            HousekeepingConfig = Path.Combine(_root, "docker-housekeeping.conf"),
            UpdaterScript = Path.Combine(_root, "dockerweb-update"),
        };
        File.WriteAllText(options.HousekeepingConfig, Housekeeping);
        File.WriteAllText(options.UpdaterScript, "#!/bin/bash");
        var systemd = new FakeSystemd { TimerEnabled = true };
        var legacy = new LegacyImageUpdater(systemd, options);

        Assert.Equal(new LegacyImageUpdaterInfo(true, true, false), await legacy.ReadAsync(default));
        var (ok, text) = await legacy.SetAsync(enabled: false, default);
        Assert.True(ok, text);
        Assert.Equal(new LegacyImageUpdaterInfo(false, false, true), await legacy.ReadAsync(default));
        Assert.Contains("systemctl disable --now dockerweb-update.timer", systemd.Calls);

        (ok, text) = await legacy.SetAsync(enabled: true, default);
        Assert.True(ok, text);
        Assert.Equal(new LegacyImageUpdaterInfo(true, true, false), await legacy.ReadAsync(default));
        Assert.Equal(Housekeeping.Replace("\r", "") + "\n", File.ReadAllText(options.HousekeepingConfig));
    }

    [Fact]
    public async Task Removed_updater_is_not_reported_even_with_the_switch_left_in_the_config()
    {
        var options = new ImageOptions(_root)
        {
            HousekeepingConfig = Path.Combine(_root, "docker-housekeeping.conf"),
            UpdaterScript = Path.Combine(_root, "dockerweb-update"),
        };
        File.WriteAllText(options.HousekeepingConfig, LegacyImageUpdater.Rewrite(Housekeeping, enabled: false));
        Assert.Null(await new LegacyImageUpdater(new FakeSystemd(), options).ReadAsync(default));
    }

    [Fact]
    public async Task Host_without_old_updater_reports_none()
    {
        var options = new ImageOptions(_root) { HousekeepingConfig = Path.Combine(_root, "none.conf"), UpdaterScript = Path.Combine(_root, "none") };
        Assert.Null(await new LegacyImageUpdater(new FakeSystemd(), options).ReadAsync(default));
    }

    private sealed class FakeSystemd : IProcessRunner
    {
        public bool TimerEnabled { get; set; }
        public List<string> Calls { get; } = [];

        public Task<ProcResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, string? workDir = null,
            Action<string>? onLine = null, CancellationToken ct = default, string? input = null)
        {
            Calls.Add(file + " " + string.Join(' ', args));
            var output = args[0] switch
            {
                "is-enabled" => TimerEnabled ? "enabled\n" : "disabled\n",
                "disable" => Set(false),
                "enable" => Set(true),
                _ => "",
            };
            return Task.FromResult(new ProcResult(0, output, false));
        }

        private string Set(bool enabled)
        {
            TimerEnabled = enabled;
            return "";
        }
    }

    // ---- hub: registry, comparison, rules ----

    [Fact]
    public async Task Registry_reports_digest_version_and_build_time_of_a_multi_arch_tag()
    {
        var handler = new FakeRegistry();
        var registry = new RegistryClient(new HandlerFactory(handler), NullLogger<RegistryClient>.Instance);
        var image = await registry.LatestAsync(Ref, default);
        Assert.Null(image.Error);
        Assert.Equal(NewDigest, image.Digest);
        Assert.Equal("8.5.13-20261215-b8357ae", image.Version);
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 17, 2, 0, TimeSpan.Zero), image.Created);
        await registry.LatestAsync(Ref, default);
        Assert.Equal(1, handler.ManifestCalls);

        var foreign = await registry.LatestAsync("dockerweb85:1", default);
        Assert.NotNull(foreign.Error);
    }

    private sealed class FakeRegistry : HttpMessageHandler
    {
        public int ManifestCalls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/token") return Json("""{"token":"anon"}""");
            Assert.Equal("Bearer anon", request.Headers.Authorization?.ToString());
            if (path == "/v2/cpfaffinger/dockerweb/manifests/php85")
            {
                Interlocked.Increment(ref ManifestCalls);
                var r = Json("""
                    {"schemaVersion":2,"mediaType":"application/vnd.oci.image.index.v1+json","manifests":[
                      {"digest":"sha256:arm","platform":{"architecture":"arm64","os":"linux"}},
                      {"digest":"sha256:amd","platform":{"architecture":"amd64","os":"linux"}},
                      {"digest":"sha256:att","platform":{"architecture":"unknown","os":"unknown"}}]}
                    """);
                r.Result.Headers.Add("Docker-Content-Digest", NewDigest);
                return r;
            }
            if (path == "/v2/cpfaffinger/dockerweb/manifests/sha256:amd") return Json("""{"config":{"digest":"sha256:cfg"}}""");
            if (path == "/v2/cpfaffinger/dockerweb/blobs/sha256:cfg")
                return Json("""{"created":"2026-12-15T17:00:00Z","config":{"Labels":{"org.opencontainers.image.version":"8.5.13-20261215-b8357ae","org.opencontainers.image.created":"2026-12-15T17:02:00Z"}}}""");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Json(string body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static StageImage Stage(string? digest, string profile = "dev", bool auto = true, string? minAge = null) =>
        new("shop", "web_shop", Ref, OldId, digest, "8.5.13-1", null, auto, minAge, "running", profile);

    private static RegistryImage Latest(DateTimeOffset built) => new(Ref, NewDigest, "8.5.13-2", built, null, DateTimeOffset.UtcNow);

    [Fact]
    public void Comparison_by_registry_digest()
    {
        var latest = Latest(DateTimeOffset.UtcNow);
        Assert.Equal("current", ImageService.Compare(Stage(NewDigest), latest).State);
        Assert.Equal("update", ImageService.Compare(Stage(OldDigest), latest).State);
        Assert.Equal("update", ImageService.Compare(Stage(null), latest).State);
        Assert.Equal("unknown", ImageService.Compare(Stage(OldDigest), latest with { Digest = null, Error = "x" }).State);
        Assert.Equal("missing", ImageService.Compare(Stage(OldDigest) with { Reference = null }, latest).State);
    }

    [Theory]
    [InlineData("24h", 24 * 60)]
    [InlineData("2d", 48 * 60)]
    [InlineData("90m", 90)]
    [InlineData("3600", 60)]
    [InlineData("0", 0)]
    public void Minimum_age_as_dockerweb_update_reads_it(string value, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), ImageService.MinAge(value));

    [Fact]
    public void Production_waits_for_the_delay_and_for_failures_elsewhere()
    {
        var images = new ImageService(null!, null!, null!, null!, Options.Create(new HubOptions { ImageProductionDelayHours = 24 }), NullLogger<ImageService>.Instance);
        var dev = new Server { Id = Guid.NewGuid(), Name = "dev1" };
        var now = new DateTimeOffset(2026, 12, 15, 3, 30, 0, TimeSpan.Zero);
        StageImageState State(StageImage s, DateTimeOffset built)
        {
            var (state, text) = ImageService.Compare(s, Latest(built));
            return new StageImageState(s, Latest(built), state, text);
        }

        Assert.Null(images.AutoHold(dev, State(Stage(OldDigest), now.AddHours(-1)), now));
        Assert.Contains("frühestens", images.AutoHold(dev, State(Stage(OldDigest, "prd"), now.AddHours(-1)), now));
        Assert.Null(images.AutoHold(dev, State(Stage(OldDigest, "prd"), now.AddHours(-25)), now));
        Assert.Null(images.AutoHold(dev, State(Stage(OldDigest, "prd", minAge: "0"), now.AddHours(-1)), now));
        Assert.Contains("frühestens", images.AutoHold(dev, State(Stage(OldDigest, minAge: "2d"), now.AddHours(-25)), now));
        Assert.Contains("DOCKERWEB_AUTOUPDATE", images.AutoHold(dev, State(Stage(OldDigest, auto: false), now.AddHours(-25)), now));
        Assert.Contains("frühestens", images.AutoHold(new Server { Name = "web1", Production = true }, State(Stage(OldDigest), now.AddHours(-1)), now));
    }

    [Fact]
    public void Production_follows_what_ran_on_servers_without_production()
    {
        var images = new ImageService(null!, null!, null!, null!, Options.Create(new HubOptions { ImageProductionDelayHours = 24 }), NullLogger<ImageService>.Instance);
        var web = new Server { Id = Guid.NewGuid(), Name = "web1", Production = true };
        var now = new DateTimeOffset(2026, 12, 18, 3, 30, 0, TimeSpan.Zero);
        const string Between = "sha256:5555555555555555555555555555555555555555555555555555555555555555";
        // A build every few hours: the newest is only two hours old.
        var latest = Latest(now.AddHours(-2));
        string? Hold(params ImageProof[] proofs)
        {
            images.Proofs = proofs;
            var stage = Stage(OldDigest) with { Created = now.AddDays(-14) };
            var (state, text) = ImageService.Compare(stage, latest);
            return images.AutoHold(web, new StageImageState(stage, latest, state, text), now);
        }

        // Newer images have run on dev for a day, the newest since tonight: production takes the newest.
        Assert.Null(Hold(new ImageProof(Ref, Between, now.AddHours(-48)), new ImageProof(Ref, NewDigest, now.AddMinutes(-20))));
        // The first newer image on dev is younger than the delay.
        Assert.Contains("frühestens ab", Hold(new ImageProof(Ref, NewDigest, now.AddMinutes(-20))));
        // The newest image has not run on dev (yet).
        Assert.Contains("wartet", Hold(new ImageProof(Ref, Between, now.AddHours(-48))));
        // Updates on dev to the image production runs, or before production's image was built, are not newer.
        Assert.Contains("frühestens ab", Hold(new ImageProof(Ref, OldDigest, now.AddHours(-30)), new ImageProof(Ref, NewDigest, now.AddMinutes(-20))));
        Assert.Contains("frühestens ab", Hold(new ImageProof(Ref, Between, now.AddDays(-20)), new ImageProof(Ref, NewDigest, now.AddMinutes(-20))));
        // Another tag on dev says nothing about this one: the delay counts from the build.
        Assert.Contains("frühestens ab", Hold(new ImageProof(Ref + "-other", NewDigest, now.AddHours(-48))));
        Assert.Null(images.AutoHold(web, new StageImageState(Stage(OldDigest), Latest(now.AddHours(-25)), "update", ""), now));
    }

    [Fact]
    public void Update_window_may_span_midnight()
    {
        var utc = TimeZoneInfo.Utc;
        var night = new UpdateWindow(new TimeOnly(23, 0), new TimeOnly(2, 0), utc);
        Assert.True(night.Contains(new DateTimeOffset(2026, 12, 15, 23, 30, 0, TimeSpan.Zero)));
        Assert.True(night.Contains(new DateTimeOffset(2026, 12, 16, 1, 59, 0, TimeSpan.Zero)));
        Assert.False(night.Contains(new DateTimeOffset(2026, 12, 16, 2, 0, 0, TimeSpan.Zero)));
        var vienna = UpdateWindow.Parse("03:00-05:00", "Europe/Vienna");
        Assert.True(vienna.Contains(new DateTimeOffset(2026, 12, 15, 2, 30, 0, TimeSpan.Zero))); // 03:30 CET
        Assert.False(vienna.Contains(new DateTimeOffset(2026, 12, 15, 4, 30, 0, TimeSpan.Zero)));
        Assert.Equal(new TimeOnly(3, 0), UpdateWindow.Parse("nonsense", null).From);
    }

    [Fact]
    public void Outcome_comes_from_the_last_marker_line()
    {
        var outcome = new ImageUpdateOutcome("updated", Ref, "a", null, "b", null, null);
        var output = "$ docker pull x\n" + ImageUpdateOutcome.Marker + JsonSerializer.Serialize(outcome, ProtocolJson.Default.ImageUpdateOutcome) + "\n";
        var job = new JobInfo("0123456789abcdef0123456789abcdef", "dockerweb", "shop", "image-update", JobStates.Succeeded, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0, output);
        Assert.Equal(outcome, ImageService.OutcomeOf(job));
        Assert.Equal("failed", ImageService.OutcomeOf(job with { Output = "agent crashed", State = JobStates.Failed }).Result);
    }
}
