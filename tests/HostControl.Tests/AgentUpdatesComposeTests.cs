using System.Text.Json.Nodes;
using HostControl.Agent;
using HostControl.Protocol;

namespace HostControl.Tests;

/// <summary>Compose updates on a host whose images, tags and containers behave as docker's (see <see cref="FakeDocker"/>).</summary>
public sealed class AgentUpdatesComposeTests : IDisposable
{
    private static string Id(int n) => "sha256:" + n.ToString("d64");

    private static readonly string WebOld = Id(101), WebNew = Id(102), DbOld = Id(201), DbNew = Id(202), DbSame = Id(203), ApiOld = Id(301), ApiNew = Id(302);

    private readonly FakeDocker _docker = new();
    private readonly UpdateHost _host;

    public AgentUpdatesComposeTests() => _host = Host(_docker);

    public void Dispose() => _host.Dispose();

    /// <summary>Project "app": web is built here, db (postgres:18) and api are pulled.</summary>
    private static UpdateHost Host(FakeDocker docker)
    {
        var host = new UpdateHost(docker);
        docker.Add(WebOld, "web-old", "1.0");
        docker.Add(WebNew, "web-new", "1.1", present: false);
        docker.Add(DbOld, "pg-18.1", digest: DbOld);
        docker.Add(DbNew, "pg-18.2", digest: DbNew, present: false);
        docker.Add(DbSame, "pg-18.1", digest: DbSame, present: false);
        docker.Add(ApiOld, "api-old", "2.0", digest: ApiOld);
        docker.Add(ApiNew, "api-new", "2.1", digest: ApiNew, present: false);
        var dir = host.ComposeDir("app");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Dockerfile"), "FROM base");
        File.WriteAllText(Path.Combine(dir, "docker-compose.yml"), "");
        docker.Project(dir, new FakeDocker.Service { Name = "web", Build = Context(dir) }, new FakeDocker.Service { Name = "db", Reference = "postgres:18" },
            new FakeDocker.Service { Name = "api", Reference = "ghcr.io/x/api:1.4" });
        docker.SetTag("app-web", WebOld);
        docker.SetTag("postgres:18", DbOld);
        docker.SetTag("ghcr.io/x/api:1.4", ApiOld);
        docker.Registry["postgres:18"] = DbOld;
        docker.Registry["ghcr.io/x/api:1.4"] = ApiOld;
        docker.Builds["app-web:latest"] = WebOld;
        docker.Run(dir, "web", "app-web", WebOld);
        docker.Run(dir, "db", "postgres:18", DbOld);
        docker.Run(dir, "api", "ghcr.io/x/api:1.4", ApiOld);
        return host;
    }

    private static JsonObject Context(string dir) => new() { ["context"] = dir, ["dockerfile"] = "Dockerfile" };

    /// <summary>Another project of the host with one service on a shared reference.</summary>
    private UnitDef Other(string name, string reference, string imageId)
    {
        _docker.Project(_host.ComposeDir(name), new FakeDocker.Service { Name = "db", Reference = reference });
        File.WriteAllText(Path.Combine(_host.ComposeDir(name), "docker-compose.yml"), "");
        _docker.Run(_host.ComposeDir(name), "db", reference, imageId);
        return _host.Project(name);
    }

    private Task<(ComposeUpdateOutcome Outcome, JobInfo Job)> RunAsync(bool apply = true, string[]? hold = null, string[]? holdReferences = null) =>
        _host.UpdateProjectAsync(_host.Project("app"), apply, hold, holdReferences);

    private bool Upped => _docker.Calls.Any(c => c.Contains("compose up", StringComparison.Ordinal));

    private void NoRollbackTagsLeft() => Assert.DoesNotContain(_docker.Tags.Keys, t => t.StartsWith("hostcontrol-rollback/", StringComparison.Ordinal));

    // ---- which images are new ----

    [Fact]
    public async Task Image_without_labels_is_updated()
    {
        // As postgres, redis and guacd.
        _docker.Add(DbOld, "pg-18.1", labels: false, digest: DbOld);
        _docker.Add(DbNew, "pg-18.2", labels: false, digest: DbNew, present: false);
        _docker.Registry["postgres:18"] = DbNew;
        var (outcome, _) = await RunAsync();
        Assert.Equal("updated", outcome.Result);
        Assert.Equal(["db"], outcome.Changes.Select(c => c.Service));
        Assert.Equal(DbNew, _docker["app-db-1"].ImageId);
        Assert.Equal(DbNew, _docker.Tag("postgres:18"));
        NoRollbackTagsLeft();
    }

    [Fact]
    public async Task Listing_sees_the_newer_image_without_labels()
    {
        _docker.Add(DbNew, "pg-18.2", labels: false);
        _docker.SetTag("postgres:18", DbNew);
        var app = Assert.Single(await _host.Projects.ProjectsAsync(default));
        Assert.True(app.Services.Single(s => s.Service == "db").Outdated);
        Assert.False(app.Services.Single(s => s.Service == "web").Outdated);
    }

    [Fact]
    public async Task Image_that_cannot_be_inspected_is_reported()
    {
        _docker.InspectErrors["postgres:18"] = "Error response from daemon: blob not found";
        var (outcome, job) = await RunAsync();
        Assert.Equal("failed", outcome.Result);
        Assert.Contains(outcome.Errors, e => e.Contains("postgres:18", StringComparison.Ordinal) && e.Contains("blob not found", StringComparison.Ordinal));
        Assert.Contains("blob not found", job.Output);
        Assert.False(Upped);
    }

    [Fact]
    public async Task Changed_reference_in_the_compose_file_is_an_update()
    {
        _docker.Projects["app"].Services.Single(s => s.Name == "api").Reference = "ghcr.io/x/api:1.5";
        _docker.Registry["ghcr.io/x/api:1.5"] = ApiNew;
        var (outcome, _) = await RunAsync();
        Assert.Equal("updated", outcome.Result);
        var change = Assert.Single(outcome.Changes);
        Assert.Equal(("api", "ghcr.io/x/api:1.5", ApiNew), (change.Service, change.Reference, change.ToImageId));
        Assert.Equal(("ghcr.io/x/api:1.5", ApiNew), (_docker["app-api-1"].Reference, _docker["app-api-1"].ImageId));
    }

    [Fact]
    public async Task Rollback_of_a_changed_reference_brings_the_old_image_back()
    {
        _docker.Projects["app"].Services.Single(s => s.Name == "api").Reference = "ghcr.io/x/api:1.5";
        _docker.Registry["ghcr.io/x/api:1.5"] = ApiNew;
        _docker.Behaviour[ApiNew] = c => (c.State, c.ExitCode) = ("exited", 1);
        var (outcome, job) = await RunAsync();
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Equal((ApiOld, "running"), (_docker["app-api-1"].ImageId, _docker["app-api-1"].State));
        Assert.Contains("still asks for ghcr.io/x/api:1.5", job.Output);
        Assert.Equal(ApiOld, _docker.Tag("ghcr.io/x/api:1.4"));
    }

    [Fact]
    public async Task Service_whose_new_reference_does_not_exist_does_not_stop_the_others()
    {
        // "compose up" of the whole project would try to pull the missing image and fail, and web would be rolled back.
        _docker.Projects["app"].Services.Single(s => s.Name == "api").Reference = "ghcr.io/x/api:9.9";
        _docker.Builds["app-web:latest"] = WebNew;
        var (outcome, _) = await RunAsync();
        Assert.Equal("partial", outcome.Result);
        Assert.Equal(["web"], outcome.Changes.Select(c => c.Service));
        Assert.Contains(outcome.Errors, e => e.StartsWith("pull:", StringComparison.Ordinal) && e.Contains("ghcr.io/x/api:9.9", StringComparison.Ordinal));
        Assert.Equal((WebNew, ApiOld), (_docker["app-web-1"].ImageId, _docker["app-api-1"].ImageId));
        // The old image does not get the name of one that does not exist.
        Assert.Equal(("ghcr.io/x/api:1.4", null), (_docker["app-api-1"].Reference, _docker.Tag("ghcr.io/x/api:9.9")));
    }

    // ---- tags of changes that are not applied ----

    [Fact]
    public async Task Check_only_leaves_nothing_new_for_the_next_restart()
    {
        _docker.Builds["app-web:latest"] = WebNew;
        _docker.Registry["postgres:18"] = DbNew;
        var (outcome, _) = await RunAsync(apply: false);
        Assert.Equal("pending", outcome.Result);
        Assert.Equal(["db", "web"], outcome.Changes.Select(c => c.Service).Order());
        Assert.False(Upped);
        Assert.Equal((WebOld, DbOld), (_docker.Tag("app-web"), _docker.Tag("postgres:18")));
        NoRollbackTagsLeft();
    }

    [Fact]
    public async Task Check_only_keeps_the_tag_where_it_was_when_the_containers_of_the_host_disagree()
    {
        // Another project runs a newer image already; the tag named that one before the check.
        var newest = _docker.Add(Id(204), "pg-18.3", digest: Id(204), present: false).Id;
        _docker.Present.Add(DbNew);
        _docker.SetTag("postgres:18", DbNew);
        Other("wiki", "postgres:18", DbNew);
        _docker.Registry["postgres:18"] = newest;
        var (outcome, _) = await RunAsync(apply: false);
        Assert.Equal("pending", outcome.Result);
        Assert.Equal(DbNew, _docker.Tag("postgres:18"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Current_project_is_left_alone(bool containerd, bool gone)
    {
        var docker = new FakeDocker { Containerd = containerd };
        using var host = Host(docker);
        // Seen on a host with the containerd store: docker has forgotten the id web was created from, its tag names the same build under another one.
        if (gone) docker["app-web-1"].ImageId = docker.Add(Id(100), "web-old", "1.0", present: false).Id;
        var before = docker.Tags.OrderBy(t => t.Key).ToList();
        var containers = docker.Containers.ToList();
        var (outcome, job) = await host.UpdateProjectAsync(host.Project("app"));
        Assert.Equal(("current", 0), (outcome.Result, outcome.Errors.Count));
        Assert.Equal(before, docker.Tags.OrderBy(t => t.Key));
        Assert.Equal(containers, docker.Containers);
        Assert.DoesNotContain(docker.Calls, c => c.Contains("compose up", StringComparison.Ordinal)
            || c.StartsWith("docker tag", StringComparison.Ordinal) && !c.Contains(" hostcontrol-rollback/", StringComparison.Ordinal));
        Assert.DoesNotContain("No such image", job.Output);
    }

    [Fact]
    public async Task Check_only_of_a_changed_reference_says_that_a_restart_does_not_change_over()
    {
        _docker.Projects["app"].Services.Single(s => s.Name == "api").Reference = "ghcr.io/x/api:1.5";
        _docker.Registry["ghcr.io/x/api:1.5"] = ApiNew;
        var (outcome, job) = await RunAsync(apply: false);
        Assert.Equal("pending", outcome.Result);
        Assert.Equal(ApiOld, _docker.Tag("ghcr.io/x/api:1.5"));
        Assert.Contains("ghcr.io/x/api:1.5 names the image api runs now", outcome.Detail);
        Assert.Contains("ghcr.io/x/api:1.5 names the image api runs now", job.Output);
    }

    [Fact]
    public async Task Same_content_under_another_id_leaves_the_tag_on_the_image_in_use()
    {
        _docker.Registry["postgres:18"] = DbSame;
        var (outcome, _) = await RunAsync();
        Assert.Equal("current", outcome.Result);
        Assert.False(Upped);
        Assert.Equal(DbOld, _docker.Tag("postgres:18"));
    }

    [Fact]
    public async Task Missing_tag_of_a_running_image_is_restored()
    {
        _docker.SetTag("postgres:18", null);
        _docker.PullError = "toomanyrequests: You have reached your pull rate limit";
        var (outcome, _) = await RunAsync();
        Assert.Equal("failed", outcome.Result);
        Assert.Equal(DbOld, _docker.Tag("postgres:18"));
    }

    [Fact]
    public async Task Held_image_is_left_out_while_the_others_are_applied()
    {
        _docker.Builds["app-web:latest"] = WebNew;
        _docker.Registry["postgres:18"] = DbNew;
        var (outcome, _) = await RunAsync(hold: [WebNew]);
        Assert.Equal("updated", outcome.Result);
        Assert.Equal(["db"], outcome.Changes.Select(c => c.Service));
        Assert.Equal(["web"], outcome.Held!.Select(c => c.Service));
        Assert.Equal((WebOld, DbNew), (_docker["app-web-1"].ImageId, _docker["app-db-1"].ImageId));
        Assert.Equal((WebOld, DbNew), (_docker.Tag("app-web"), _docker.Tag("postgres:18")));
    }

    [Fact]
    public async Task Held_reference_is_compared_with_what_the_service_asks_for_now()
    {
        _docker.Projects["app"].Services.Single(s => s.Name == "db").Reference = "postgres:19";
        _docker.Registry["postgres:19"] = DbNew;
        _docker.Registry["ghcr.io/x/api:1.4"] = ApiNew;
        var (outcome, _) = await RunAsync(holdReferences: ["docker.io/library/postgres:19"]);
        Assert.Equal("updated", outcome.Result);
        Assert.Equal(["db"], outcome.Held!.Select(c => c.Service));
        // "compose up" would recreate the database for the changed reference alone: only api is named.
        Assert.Contains("docker compose up -d --no-deps api @app", _docker.Calls);
        Assert.Equal(("postgres:18", DbOld), (_docker["app-db-1"].Reference, _docker["app-db-1"].ImageId));
        Assert.NotEqual(DbNew, _docker.Tag("postgres:19"));
    }

    [Fact]
    public async Task Held_reference_counts_as_well_when_only_the_container_still_has_it()
    {
        // The hub knows the references of the containers. A new major version that somebody has written into the compose
        // file must not reach the database at night just because its name is not on the list.
        _docker.Projects["app"].Services.Single(s => s.Name == "db").Reference = "postgres:19";
        _docker.Registry["postgres:19"] = DbNew;
        _docker.Registry["ghcr.io/x/api:1.4"] = ApiNew;
        string? during = null;
        _docker.OnCall = line => { if (line.Contains("compose build", StringComparison.Ordinal)) during = _docker.Tag("postgres:19"); };
        var (outcome, _) = await RunAsync(holdReferences: ["postgres:18"]);
        Assert.Equal("updated", outcome.Result);
        Assert.Equal(("db", "postgres:19", DbNew), Assert.Single(outcome.Held!) is var h ? (h.Service, h.Reference, h.ToImageId) : default);
        Assert.Equal(("postgres:18", DbOld), (_docker["app-db-1"].Reference, _docker["app-db-1"].ImageId));
        Assert.NotEqual(DbNew, during);
        Assert.NotEqual(DbNew, _docker.Tag("postgres:19"));
    }

    [Fact]
    public async Task Only_held_images_end_as_held()
    {
        _docker.Registry["postgres:18"] = DbNew;
        var (outcome, job) = await RunAsync(holdReferences: ["postgres:18"]);
        Assert.Equal("held", outcome.Result);
        Assert.Equal(JobStates.Succeeded, job.State);
        Assert.Equal(DbNew, Assert.Single(outcome.Held!).ToImageId);
        Assert.False(Upped);
        Assert.Equal(DbOld, _docker.Tag("postgres:18"));
    }

    [Fact]
    public async Task Held_reference_that_is_built_here_does_not_keep_the_new_build()
    {
        _docker.Builds["app-web:latest"] = WebNew;
        var (outcome, _) = await RunAsync(holdReferences: ["app-web"]);
        Assert.Equal("held", outcome.Result);
        Assert.Equal(("web", "app-web", WebNew), Assert.Single(outcome.Held!) is var h ? (h.Service, h.Reference, h.ToImageId) : default);
        Assert.Equal(WebOld, _docker.Tag("app-web"));
    }

    [Fact]
    public async Task Held_database_is_not_under_the_tag_while_the_rest_is_built()
    {
        _docker.Registry["postgres:18"] = DbNew;
        string? during = null;
        _docker.OnCall = line => { if (line.Contains("compose build", StringComparison.Ordinal)) during = _docker.Tag("postgres:18"); };
        await RunAsync(holdReferences: ["postgres:18"]);
        Assert.Equal(DbOld, during);
    }

    [Fact]
    public async Task Tag_of_a_stopped_service_goes_back()
    {
        _docker.Builds["app-web:latest"] = WebNew;
        _docker.Registry["postgres:18"] = DbNew;
        (_docker["app-db-1"].State, _docker["app-db-1"].ExitCode) = ("exited", 137);
        var (outcome, _) = await RunAsync();
        Assert.Equal("updated", outcome.Result);
        Assert.Equal(["web"], outcome.Changes.Select(c => c.Service));
        Assert.Contains("db", outcome.Detail);
        Assert.Equal(("exited", DbOld), (_docker["app-db-1"].State, _docker["app-db-1"].ImageId));
        Assert.Equal((WebNew, DbOld), (_docker.Tag("app-web"), _docker.Tag("postgres:18")));
    }

    // ---- rollback ----

    [Fact]
    public async Task Rebuilt_image_is_rolled_back_on_a_containerd_host()
    {
        // The rebuild takes the tag, and with it docker loses the record of the image the container runs.
        var docker = new FakeDocker { Containerd = true };
        using var host = Host(docker);
        docker.Builds["app-web:latest"] = WebNew;
        docker.Behaviour[WebNew] = c => (c.State, c.ExitCode) = ("exited", 1);
        var (outcome, _) = await host.UpdateProjectAsync(host.Project("app"));
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Equal((WebOld, "running"), (docker["app-web-1"].ImageId, docker["app-web-1"].State));
        Assert.Equal(WebOld, docker.Tag("app-web"));
        Assert.Equal([WebNew], outcome.FailedImages);
        Assert.DoesNotContain(docker.Tags.Keys, t => t.StartsWith("hostcontrol-rollback/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Service_without_a_rollback_image_is_left_out()
    {
        // Seen on a host with the containerd store: the image the container was created from is gone, its tag names another build.
        var gone = _docker.Add(Id(100), "web-older", "0.9", present: false).Id;
        _docker["app-web-1"].ImageId = gone;
        _docker.Builds["app-web:latest"] = WebNew;
        _docker.Registry["postgres:18"] = DbNew;
        var (outcome, job) = await RunAsync();
        Assert.Equal("partial", outcome.Result);
        Assert.Equal(["db"], outcome.Changes.Select(c => c.Service));
        Assert.Contains(outcome.Errors, e => e.Contains("no rollback image for web", StringComparison.Ordinal));
        Assert.Contains("no rollback image for web", job.Output);
        Assert.Equal((gone, DbNew), (_docker["app-web-1"].ImageId, _docker["app-db-1"].ImageId));
        // Not the new build, and not without a tag either: what a restart would have started before.
        Assert.Equal(WebOld, _docker.Tag("app-web"));
    }

    [Fact]
    public async Task Running_image_whose_id_is_gone_is_rolled_back_to_the_same_content()
    {
        var docker = new FakeDocker { Containerd = true };
        using var host = Host(docker);
        var gone = docker.Add(Id(100), "web-old", "1.0", present: false).Id;
        docker["app-web-1"].ImageId = gone;
        docker.Builds["app-web:latest"] = WebNew;
        docker.Behaviour[WebNew] = c => (c.State, c.ExitCode) = ("exited", 1);
        var (outcome, _) = await host.UpdateProjectAsync(host.Project("app"));
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Equal(WebOld, docker["app-web-1"].ImageId);
    }

    [Fact]
    public async Task Broken_service_without_a_rollback_image_is_updated_all_the_same()
    {
        _docker["app-web-1"].ImageId = _docker.Add(Id(100), "web-older", "0.9", present: false).Id;
        _docker["app-web-1"].Health = "unhealthy";
        _docker.Builds["app-web:latest"] = WebNew;
        var (outcome, _) = await RunAsync();
        Assert.Equal("updated", outcome.Result);
        Assert.Equal(WebNew, _docker["app-web-1"].ImageId);
    }

    [Fact]
    public async Task Rollback_that_cannot_restore_the_old_image_says_so()
    {
        _docker["app-web-1"].ImageId = _docker.Add(Id(100), "web-older", "0.9", present: false).Id;
        _docker["app-web-1"].State = "restarting";
        _docker.Builds["app-web:latest"] = WebNew;
        _docker.Behaviour[WebNew] = c => (c.State, c.ExitCode) = ("exited", 1);
        var (outcome, job) = await RunAsync();
        Assert.Equal("rollback-failed", outcome.Result);
        Assert.Equal(JobStates.Failed, job.State);
    }

    [Fact]
    public async Task Tag_that_cannot_be_put_back_is_a_failed_rollback()
    {
        // "compose up" starts the bad image again then, and it can look fine for as long as somebody watches.
        _docker.Builds["app-web:latest"] = WebNew;
        _docker.TagErrors.Add("app-web:latest");
        var crashed = false;
        _docker.Behaviour[WebNew] = c =>
        {
            if (crashed) return;
            (c.State, c.ExitCode, crashed) = ("exited", 1, true);
        };
        var (outcome, _) = await RunAsync();
        Assert.Equal("rollback-failed", outcome.Result);
        Assert.Contains("no space left", outcome.Detail);
        Assert.Contains(outcome.Errors, e => e.Contains("app-web:latest could not be put back", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Old_image_that_does_not_come_up_again_is_a_failed_rollback()
    {
        _docker.Builds["app-web:latest"] = WebNew;
        _docker.Behaviour[WebNew] = c => (c.State, c.ExitCode) = ("exited", 1);
        // The migration of the new version has changed the database: the old one crashes on it once recreated.
        var first = _docker["app-web-1"];
        _docker.Behaviour[WebOld] = c => { if (c != first) (c.State, c.ExitCode) = ("exited", 3); };
        var (outcome, _) = await RunAsync();
        Assert.Equal("rollback-failed", outcome.Result);
        Assert.Contains("after the rollback", outcome.Detail);
        Assert.Equal(WebOld, _docker.Tag("app-web"));
    }

    [Fact]
    public async Task Failed_up_blames_all_new_images()
    {
        _docker.Builds["app-web:latest"] = WebNew;
        _docker.Registry["postgres:18"] = DbNew;
        _docker.OnCall = line => _docker.UpError = _docker.Tag("postgres:18") == DbNew ? "dependency failed to start" : null;
        var (outcome, _) = await RunAsync();
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Equal(new[] { WebNew, DbNew }.Order(), outcome.FailedImages!.Order());
    }

    [Fact]
    public async Task Only_the_image_of_the_failing_service_is_blamed()
    {
        _docker.Builds["app-web:latest"] = WebNew;
        _docker.Registry["postgres:18"] = DbNew;
        _docker.Behaviour[WebNew] = c => (c.State, c.ExitCode) = ("exited", 1);
        var (outcome, _) = await RunAsync();
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Equal([WebNew], outcome.FailedImages);
        Assert.Equal((WebOld, DbOld), (_docker.Tag("app-web"), _docker.Tag("postgres:18")));
    }

    // ---- when a container counts as fine ----

    [Theory]
    [InlineData("exited")]
    [InlineData("restarting")]
    [InlineData("restarted")]
    public async Task Container_without_health_check_that_crashes_after_the_start_is_rolled_back(string how)
    {
        _docker.Builds["app-web:latest"] = WebNew;
        _docker.Behaviour[WebNew] = c =>
        {
            // Fine at the first look.
            if (c.Looks != 2) return;
            if (how == "restarted") c.Crash();
            else (c.State, c.ExitCode) = (how, 1);
        };
        var (outcome, _) = await RunAsync();
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Contains("app-web-1", outcome.Detail);
        Assert.Equal(WebOld, _docker["app-web-1"].ImageId);
    }

    [Fact]
    public async Task One_shot_container_that_finished_is_fine()
    {
        var migrate = _docker.Add(Id(401), "migrate-old", "1.0").Id;
        var next = _docker.Add(Id(402), "migrate-new", "1.1", present: false).Id;
        _docker.Projects["app"].Services.Add(new FakeDocker.Service { Name = "migrate", Reference = "ghcr.io/x/migrate:1", Restart = "no" });
        _docker.SetTag("ghcr.io/x/migrate:1", migrate);
        _docker.Registry["ghcr.io/x/migrate:1"] = next;
        var c = _docker.Run(_host.ComposeDir("app"), "migrate", "ghcr.io/x/migrate:1", migrate);
        (c.State, c.Restart) = ("exited", "no");
        _docker.Behaviour[next] = c => { if (c.Looks == 2) c.State = "exited"; };
        var (outcome, _) = await RunAsync();
        Assert.Equal("updated", outcome.Result);
        Assert.Equal((next, "exited"), (_docker["app-migrate-1"].ImageId, _docker["app-migrate-1"].State));
    }

    [Fact]
    public async Task Project_in_a_restart_loop_gets_the_image_that_repairs_it()
    {
        foreach (var c in _docker.Containers) (c.State, c.RestartCount) = ("restarting", 7);
        Assert.Equal("partial", Assert.Single(await _host.Projects.ProjectsAsync(default)).State);
        _docker.Builds["app-web:latest"] = WebNew;
        var (outcome, _) = await RunAsync();
        Assert.Equal("updated", outcome.Result);
        Assert.Equal((WebNew, "running"), (_docker["app-web-1"].ImageId, _docker["app-web-1"].State));
    }

    [Fact]
    public async Task Container_that_was_unhealthy_before_does_not_count_against_the_update()
    {
        _docker["app-db-1"].Health = "unhealthy";
        _docker.Builds["app-web:latest"] = WebNew;
        var (outcome, _) = await RunAsync();
        Assert.Equal("updated", outcome.Result);
        Assert.Equal(WebNew, _docker["app-web-1"].ImageId);
    }

    [Fact]
    public async Task Update_does_not_wait_for_a_dependency_that_was_unhealthy_before()
    {
        // "compose up" of the whole project would stop there with web created but not started, before and after a rollback.
        _docker["app-db-1"].Health = "unhealthy";
        _docker.Projects["app"].Services.Single(s => s.Name == "web").NeedsHealthy = "db";
        _docker.Builds["app-web:latest"] = WebNew;
        var (outcome, _) = await RunAsync();
        Assert.Equal("updated", outcome.Result);
        Assert.Equal((WebNew, "running"), (_docker["app-web-1"].ImageId, _docker["app-web-1"].State));
    }

    [Fact]
    public async Task Docker_that_does_not_answer_for_a_moment_does_not_end_the_wait()
    {
        // The new containers would run on without anybody looking at them, and nothing would be rolled back.
        _docker.Builds["app-web:latest"] = WebNew;
        _docker.Behaviour[WebNew] = c => (c.State, c.ExitCode) = ("exited", 1);
        _docker.OnCall = line => { if (line.Contains("compose up", StringComparison.Ordinal)) _docker.PsFails = 2; };
        var (outcome, _) = await RunAsync();
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Equal((WebOld, "running"), (_docker["app-web-1"].ImageId, _docker["app-web-1"].State));
    }

    [Fact]
    public async Task Incomplete_answer_about_the_containers_is_no_answer()
    {
        // docker reports db and then gives up: web, which is broken, is not in the answer.
        _docker["app-db-1"].Health = "healthy";
        _docker.Builds["app-web:latest"] = WebNew;
        _docker.Behaviour[WebNew] = c => (c.State, c.ExitCode) = ("exited", 1);
        _docker.OnCall = line => { if (line.Contains("compose up", StringComparison.Ordinal)) _docker.InspectBreaks = 1; };
        var (outcome, _) = await RunAsync();
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Equal((WebOld, "running"), (_docker["app-web-1"].ImageId, _docker["app-web-1"].State));

        // Nor does the job start from half a project, or the page show it as one.
        _docker.OnCall = null;
        _docker.InspectBreaks = 2;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.Projects.ProjectsAsync(default));
        (outcome, _) = await RunAsync();
        Assert.Equal("failed", outcome.Result);
        Assert.Contains("docker inspect failed", outcome.Detail);
    }

    [Fact]
    public async Task Container_that_is_removed_during_the_question_does_not_count()
    {
        // docker names it as unknown and answers for all the others.
        _docker.Gone = new string('f', 64);
        Assert.Equal("current", (await RunAsync()).Outcome.Result);
        Assert.Equal("running", Assert.Single(await _host.Projects.ProjectsAsync(default)).State);
    }

    [Fact]
    public async Task Containers_that_are_gone_after_the_start_are_no_success()
    {
        _docker.Builds["app-web:latest"] = WebNew;
        var gone = false;
        _docker.OnCall = line =>
        {
            if (line.Contains("compose up", StringComparison.Ordinal)) gone = !gone;
            else if (gone) _docker.Containers.Clear();
        };
        var (outcome, _) = await RunAsync();
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Equal(WebOld, _docker["app-web-1"].ImageId);
    }

    // ---- only some services of the project ----

    [Fact]
    public async Task Service_that_goes_down_with_the_update_of_another_one_counts_although_it_is_not_named()
    {
        // web is held, so only db is named; api was fine and does not survive the new database.
        _docker.Builds["app-web:latest"] = WebNew;
        _docker.Registry["postgres:18"] = DbNew;
        _docker.Behaviour[ApiOld] = c => { if (_docker["app-db-1"].ImageId == DbNew) (c.State, c.ExitCode) = ("exited", 1); };
        var (outcome, _) = await RunAsync(hold: [WebNew]);
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Contains("app-api-1", outcome.Detail);
        Assert.Equal((DbOld, "running"), (_docker["app-db-1"].ImageId, _docker["app-api-1"].State));
        Assert.Equal((WebOld, DbOld), (_docker["app-web-1"].ImageId, _docker.Tag("postgres:18")));
    }

    [Fact]
    public async Task Container_of_a_service_that_is_not_in_the_compose_file_does_not_break_the_rollback()
    {
        // A service of a profile: "compose up" knows no such service and would do nothing at all.
        var routing = _docker.Add(Id(701), "routing", "3.9").Id;
        _docker.Run(_host.ComposeDir("app"), "routing", "ghcr.io/x/routing:3.9", routing);
        _docker.Builds["app-web:latest"] = WebNew;
        _docker.Registry["postgres:18"] = DbNew;
        _docker.Behaviour[routing] = c => { if (_docker["app-db-1"].ImageId == DbNew) (c.State, c.ExitCode) = ("exited", 1); };
        var (outcome, _) = await RunAsync(hold: [WebNew]);
        Assert.Equal("rollback-failed", outcome.Result);
        Assert.Contains("app-routing-1", outcome.Detail);
        Assert.Equal((DbOld, "running"), (_docker["app-db-1"].ImageId, _docker["app-db-1"].State));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Service_that_has_to_follow_a_recreated_one_is_named_with_it(bool network)
    {
        // In the network of web it would stay in that of the container that is gone; restart: true asks for a restart.
        // Compose sees to both itself, but not with --no-deps.
        var api = _docker.Projects["app"].Services.Single(s => s.Name == "api");
        if (network) api.NetworkOf = "web";
        else api.RestartsWith = "web";
        _docker.Builds["app-web:latest"] = WebNew;
        _docker.Registry["postgres:18"] = DbNew;
        await RunAsync(holdReferences: ["postgres:18"]);
        Assert.Contains("docker compose up -d --no-deps api web @app", _docker.Calls);
    }

    [Fact]
    public async Task Services_that_follow_each_other_are_all_named()
    {
        // api is in the network of sidecar, which is in that of web: the network is that of web for all three.
        var services = _docker.Projects["app"].Services;
        services.Add(new FakeDocker.Service { Name = "sidecar", Reference = "ghcr.io/x/api:1.4", NetworkOf = "web" });
        _docker.Run(_host.ComposeDir("app"), "sidecar", "ghcr.io/x/api:1.4", ApiOld);
        services.Single(s => s.Name == "api").NetworkOf = "sidecar";
        _docker.Builds["app-web:latest"] = WebNew;
        _docker.Registry["postgres:18"] = DbNew;
        await RunAsync(holdReferences: ["postgres:18"]);
        Assert.Contains("docker compose up -d --no-deps api sidecar web @app", _docker.Calls);
    }

    [Fact]
    public async Task Image_that_cannot_be_read_does_not_stop_the_other_services()
    {
        _docker.InspectErrors["postgres:18"] = "Error response from daemon: blob not found";
        _docker.Builds["app-web:latest"] = WebNew;
        var (outcome, _) = await RunAsync();
        Assert.Equal("partial", outcome.Result);
        Assert.Equal((WebNew, DbOld), (_docker["app-web-1"].ImageId, _docker["app-db-1"].ImageId));
    }

    [Fact]
    public async Task Services_that_move_to_one_common_image_have_no_way_back()
    {
        // One reference cannot name the two old images again: a rollback would start worker with the image of api.
        var services = _docker.Projects["app"].Services;
        services.Add(new FakeDocker.Service { Name = "worker", Reference = "ghcr.io/x/worker:1.4" });
        var worker = _docker.Add(Id(601), "worker-old", "1.4", digest: Id(601)).Id;
        _docker.SetTag("ghcr.io/x/worker:1.4", worker);
        _docker.Registry["ghcr.io/x/worker:1.4"] = worker;
        _docker.Run(_host.ComposeDir("app"), "worker", "ghcr.io/x/worker:1.4", worker);
        foreach (var s in services.Where(s => s.Name is "api" or "worker")) s.Reference = "ghcr.io/x/mono:2.0";
        _docker.Registry["ghcr.io/x/mono:2.0"] = ApiNew;
        var (outcome, _) = await RunAsync();
        Assert.Equal("failed", outcome.Result);
        Assert.Contains(outcome.Errors, e => e.Contains("no rollback image for api, worker", StringComparison.Ordinal));
        Assert.Equal((ApiOld, worker), (_docker["app-api-1"].ImageId, _docker["app-worker-1"].ImageId));
        // And the restart the message asks for must not do that either.
        Assert.Equal(ApiNew, _docker.Tag("ghcr.io/x/mono:2.0"));
    }

    // ---- build ----

    [Fact]
    public async Task Service_without_a_dockerfile_on_the_host_is_pulled()
    {
        // The compose file still has build sections for images that are published.
        var dir = _host.ComposeDir("app");
        File.Delete(Path.Combine(dir, "Dockerfile"));
        var web = _docker.Projects["app"].Services.Single(s => s.Name == "web");
        web.Reference = "ghcr.io/x/web:sha-1";
        _docker.SetTag("ghcr.io/x/web:sha-1", WebOld);
        _docker["app-web-1"].Reference = "ghcr.io/x/web:sha-1";
        _docker.Registry["ghcr.io/x/web:sha-1"] = WebNew;
        var (outcome, job) = await RunAsync();
        Assert.Equal("updated", outcome.Result);
        Assert.Equal(WebNew, _docker["app-web-1"].ImageId);
        Assert.DoesNotContain(_docker.Calls, c => c.Contains("compose build", StringComparison.Ordinal));
        Assert.Contains("web: no", job.Output);
    }

    [Fact]
    public async Task Only_services_with_a_dockerfile_are_built()
    {
        var dir = _host.ComposeDir("app");
        _docker.Projects["app"].Services.Add(new FakeDocker.Service { Name = "worker", Reference = "ghcr.io/x/worker:1", Build = Context(Path.Combine(dir, "gone")) });
        _docker.Projects["app"].Services.Add(new FakeDocker.Service { Name = "inline", Reference = "app-inline", Build = new() { ["context"] = dir, ["dockerfile_inline"] = "FROM x" } });
        _docker.Projects["app"].Services.Add(new FakeDocker.Service { Name = "remote", Reference = "app-remote", Build = new() { ["context"] = "https://github.com/x/y.git" } });
        _docker.Registry["ghcr.io/x/worker:1"] = _docker.Add(Id(501), "worker", "1").Id;
        await RunAsync();
        var build = Assert.Single(_docker.Calls, c => c.Contains("compose build", StringComparison.Ordinal));
        Assert.Equal("env BUILDX_NO_DEFAULT_ATTESTATIONS=1 docker compose build --pull inline remote web @app", build);
        Assert.Contains("docker compose pull --quiet worker @app", _docker.Calls);
    }

    private const string AuditBuild = """
        #1 [internal] load build definition from Dockerfile
        #1 DONE 0.0s
        #17 [build 5/9] RUN dotnet restore src/Shop.Api/Shop.Api.csproj --locked-mode
        #17 34.88 /src/src/Shop.Payments/Shop.Payments.csproj : error NU1903: Warning As Error: Package 'System.Formats.Cbor' 10.0.15 has a known high severity vulnerability, https://github.com/advisories/GHSA-jhxf-6qff-p2jg [/src/src/Shop.Api/Shop.Api.csproj]
        #17 34.88 /src/src/Shop.Stock/Shop.Stock.csproj : error NU1903: Warning As Error: Package 'System.Formats.Cbor' 10.0.15 has a known high severity vulnerability, https://github.com/advisories/GHSA-jhxf-6qff-p2jg [/src/src/Shop.Api/Shop.Api.csproj]
        #17 35.10 /src/src/Shop.Stock/Shop.Stock.csproj : error NU1903: Warning As Error: Package 'System.Formats.Cbor' 10.0.15 has a known high severity vulnerability, https://github.com/advisories/GHSA-jhxf-6qff-p2jg [/src/src/Shop.Worker/Shop.Worker.csproj]
        #17 36.73   Failed to restore /src/src/Shop.Payments/Shop.Payments.csproj (in 18.07 sec).
        #19 [web 4/6] RUN npm ci --no-audit --no-fund --loglevel=error
        #17 ERROR: process "/bin/sh -c dotnet restore src/Shop.Api/Shop.Api.csproj --locked-mode" did not complete successfully: exit code: 1
        ------
         > [build 5/9] RUN dotnet restore src/Shop.Api/Shop.Api.csproj --locked-mode:
        38.96 /src/src/Shop.Receipts/Shop.Receipts.csproj : error NU1903: Warning As Error: Package 'System.Formats.Cbor' 10.0.15 has a known high severity vulnerability, https://github.com/advisories/GHSA-jhxf-6qff-p2jg [/src/src/Shop.Api/Shop.Api.csproj]
        ------
        Dockerfile:18
        --------------------
          16 |
          18 | >>> RUN dotnet restore src/Shop.Api/Shop.Api.csproj --locked-mode
          20 |
        --------------------
        target web: failed to solve: process "/bin/sh -c dotnet restore src/Shop.Api/Shop.Api.csproj --locked-mode" did not complete successfully: exit code: 1
        """;

    [Fact]
    public async Task Failed_build_names_its_cause()
    {
        _docker.BuildError = AuditBuild.Replace("\r", "");
        var (outcome, job) = await RunAsync();
        Assert.Equal("failed", outcome.Result);
        var error = Assert.Single(outcome.Errors);
        Assert.StartsWith("build: /src/src/Shop.Payments/Shop.Payments.csproj : error NU1903: Warning As Error: Package 'System.Formats.Cbor' 10.0.15", error);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(error, "NU1903"));
        Assert.EndsWith("did not complete successfully: exit code: 1", error);
        Assert.InRange(error.Length, 100, 1300);
        Assert.Contains("[build 5/9] RUN dotnet restore", job.Output);
        // docker prints the log of a failed step only without --quiet.
        Assert.DoesNotContain(_docker.Calls, c => c.Contains("compose build", StringComparison.Ordinal) && c.Contains("--quiet", StringComparison.Ordinal));
    }

    // ---- other projects and containers that have nothing to do with the update ----

    [Theory]
    [InlineData(true)] // it failed in app: rolled back there
    [InlineData(false)] // it waits for a person there
    public async Task Tag_stays_on_the_image_another_project_runs_already_and_the_result_says_so(bool failed)
    {
        // Pointing it back would start the other project's data with an older database at its next restart.
        _docker.Registry["postgres:18"] = DbNew;
        var wiki = Other("wiki", "postgres:18", DbOld);
        await _host.UpdateProjectAsync(wiki);
        _docker.Behaviour[DbNew] = c => { if (failed && c.Name == "app-db-1") (c.State, c.ExitCode) = ("exited", 1); };
        var (outcome, _) = failed ? await RunAsync() : await RunAsync(holdReferences: ["postgres:18"]);
        Assert.Equal(failed ? "rolled-back" : "held", outcome.Result);
        Assert.Contains("a restart of app starts it, too", outcome.Detail);
        // The night after a failure the hub holds the image back by its id.
        if (failed) Assert.Equal("held", (await RunAsync(hold: [DbNew])).Outcome.Result);

        Assert.Equal("current", (await _host.UpdateProjectAsync(wiki, holdReferences: ["postgres:18"])).Outcome.Result);
        await _docker.RunAsync("docker", ["compose", "up", "-d", "--remove-orphans"], TimeSpan.FromSeconds(1), _host.ComposeDir("wiki"));
        Assert.Equal((DbOld, DbNew), (_docker["app-db-1"].ImageId, _docker["wiki-db-1"].ImageId));
    }

    [Fact]
    public async Task Tag_of_a_held_database_goes_back_also_when_the_image_in_use_once_failed_here()
    {
        _docker.Registry["postgres:18"] = DbNew;
        var (outcome, _) = await RunAsync(hold: [DbOld], holdReferences: ["postgres:18"]);
        Assert.Equal(("held", DbOld), (outcome.Result, _docker.Tag("postgres:18")));
        Assert.DoesNotContain("restart", outcome.Detail);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // the pull was so quick that both looks saw the same start
    public async Task Container_in_a_restart_loop_does_not_count_against_the_update_of_another_service(bool duringPull)
    {
        _docker.Registry["ghcr.io/x/api:1.4"] = ApiNew;
        var (web, last, up) = (_docker["app-web-1"], DateTime.UtcNow, false);
        Crash();
        _docker.OnCall = line =>
        {
            // Again and again, before and during the update; it runs at every look.
            up |= line.Contains("compose up", StringComparison.Ordinal);
            if (up ? DateTime.UtcNow - last >= TimeSpan.FromMilliseconds(40) : duringPull && line.Contains("compose pull", StringComparison.Ordinal)) Crash();
        };
        void Crash()
        {
            last = DateTime.UtcNow;
            web.Crash();
            web.StartedAt = DateTimeOffset.UtcNow.AddSeconds(10).ToString("O"); // just now, however slow this computer is
        }
        var (outcome, _) = await RunAsync();
        Assert.Equal(("updated", ApiNew), (outcome.Result, _docker["app-api-1"].ImageId));
        Assert.Single(_docker.Calls, c => c.Contains("compose up", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0, false, "loop")] // steady before
    [InlineData(0, true, "loop")] // had restarted once while the images were pulled
    [InlineData(0, true, "exited")]
    [InlineData(0, true, "restarting")]
    [InlineData(24, true, "loop")] // one that ends itself every hour: that is no loop either
    public async Task Unchanged_container_that_breaks_because_of_the_update_undoes_it(int restarts, bool restartedBefore, string how)
    {
        _docker.Registry["ghcr.io/x/api:1.4"] = ApiNew;
        var web = _docker["app-web-1"];
        (web.RestartCount, web.StartedAt) = (restarts, DateTimeOffset.UtcNow.AddHours(-1).ToString("O"));
        if (restartedBefore) _docker.OnCall = line => { if (line.Contains("compose pull", StringComparison.Ordinal)) web.Crash(); };
        _docker.Behaviour[WebOld] = c =>
        {
            if (_docker["app-api-1"].ImageId != ApiNew) c.State = "running";
            else if (how == "loop") c.Crash();
            else (c.State, c.ExitCode) = (how, 1);
        };
        var (outcome, _) = await RunAsync();
        Assert.Equal(("rolled-back", ApiOld, "running"), (outcome.Result, _docker["app-api-1"].ImageId, web.State));
    }

    [Theory]
    [InlineData("running", "unhealthy")] // its health check timed out while the host was busy building
    [InlineData("restarting", null)]
    public async Task Container_in_trouble_only_while_the_images_were_built_still_counts_when_the_update_stops_it(string state, string? health)
    {
        _docker.Registry["ghcr.io/x/api:1.4"] = ApiNew;
        var (web, building, applied) = (_docker["app-web-1"], false, false);
        _docker.OnCall = line => building |= line.Contains("compose build", StringComparison.Ordinal);
        _docker.Behaviour[WebOld] = c =>
        {
            if (_docker["app-api-1"].ImageId == ApiNew) (applied, c.State, c.Health, c.ExitCode) = (true, "exited", null, 1);
            else (c.State, c.Health) = building && !applied ? (state, health) : ("running", null);
        };
        var (outcome, _) = await RunAsync();
        Assert.Equal(("rolled-back", ApiOld, "running"), (outcome.Result, _docker["app-api-1"].ImageId, web.State));
    }

    [Fact]
    public async Task Container_that_stopped_by_itself_before_anything_was_changed_does_not_undo_the_update()
    {
        _docker.Registry["ghcr.io/x/api:1.4"] = ApiNew;
        var web = _docker["app-web-1"];
        _docker.OnCall = line => { if (line.Contains("compose build", StringComparison.Ordinal)) (web.State, web.ExitCode) = ("exited", 1); };
        Assert.Equal(("updated", ApiNew), ((await RunAsync()).Outcome.Result, _docker["app-api-1"].ImageId));
    }

    [Fact]
    public async Task New_service_that_is_not_created_because_another_container_is_in_trouble_is_named()
    {
        _docker.Registry["ghcr.io/x/api:1.4"] = ApiNew;
        _docker.Projects["app"].Services.Add(new FakeDocker.Service { Name = "cache", Reference = "ghcr.io/x/cache:1" });
        _docker.Registry["ghcr.io/x/cache:1"] = DbOld;
        var web = _docker["app-web-1"];
        _docker.OnCall = line => { if (line.Contains("compose build", StringComparison.Ordinal)) web.Health = "unhealthy"; };
        var (outcome, _) = await RunAsync();
        Assert.Equal("updated", outcome.Result);
        Assert.DoesNotContain(_docker.Containers, c => c.Service == "cache");
        Assert.Contains("not created: cache", outcome.Detail);
    }

    [Fact]
    public async Task New_service_is_created_although_a_container_restarted_once_during_the_build()
    {
        _docker.Registry["ghcr.io/x/api:1.4"] = ApiNew;
        _docker.Projects["app"].Services.Add(new FakeDocker.Service { Name = "cache", Reference = "ghcr.io/x/cache:1" });
        _docker.Registry["ghcr.io/x/cache:1"] = DbOld;
        var web = _docker["app-web-1"];
        _docker.OnCall = line => { if (line.Contains("compose build", StringComparison.Ordinal)) web.Crash(); };
        Assert.Equal("updated", (await RunAsync()).Outcome.Result);
        Assert.Contains(_docker.Containers, c => c.Service == "cache");
    }

    [Fact]
    public async Task Project_that_was_stopped_during_its_update_stays_down()
    {
        _docker.Registry["postgres:18"] = DbNew;
        _docker.OnCall = line => { if (line.Contains("compose build", StringComparison.Ordinal)) _docker.Containers.Clear(); };
        var (outcome, _) = await RunAsync();
        Assert.Equal("skipped", outcome.Result);
        Assert.Empty(_docker.Containers);
        Assert.Equal(DbOld, _docker.Tag("postgres:18"));
        NoRollbackTagsLeft();
    }

    // ---- one tag, several jobs ----

    [Fact]
    public async Task Jobs_on_the_same_reference_do_not_overlap()
    {
        _docker.Registry["postgres:18"] = DbNew;
        var wiki = Other("wiki", "docker.io/library/postgres:18", DbOld);
        await _host.OverlapAsync("app", () => _host.Projects.Update(_host.Project("app"), true, null)!, () => _host.Projects.Update(wiki, true, null)!);
        var pulls = _docker.Calls.FindIndex(c => c.Contains("compose pull", StringComparison.Ordinal) && c.EndsWith("@wiki", StringComparison.Ordinal));
        var last = _docker.Calls.FindLastIndex(c => c.EndsWith("@app", StringComparison.Ordinal));
        Assert.True(pulls > last, "the pull of wiki started while app was still updating");
        Assert.Equal(DbNew, _docker["wiki-db-1"].ImageId);
    }
}
