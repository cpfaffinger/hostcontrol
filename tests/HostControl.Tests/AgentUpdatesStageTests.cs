using HostControl.Agent;
using HostControl.Protocol;

namespace HostControl.Tests;

/// <summary>Image updates of dockerweb stages, whose tag all stages of the host share (see <see cref="FakeDocker"/>).</summary>
public sealed class AgentUpdatesStageTests : IDisposable
{
    private const string Php85 = "ghcr.io/cpfaffinger/dockerweb:php85", Php84 = "ghcr.io/cpfaffinger/dockerweb:php84";

    private static string Id(int n) => "sha256:" + n.ToString("d64");
    private static string Digest(int n) => "sha256:" + n.ToString("d64").Replace('0', 'd');

    /// <summary>Builds of php85 in order: A is the oldest. Php84 is one of the other PHP version.</summary>
    private static readonly string A = Id(1), B = Id(2), C = Id(3), Old84 = Id(84);

    private readonly FakeDocker _docker = new();
    private readonly UpdateHost _host;

    public AgentUpdatesStageTests() => _host = Host(_docker);

    public void Dispose() => _host.Dispose();

    private static UpdateHost Host(FakeDocker docker)
    {
        foreach (var (id, n, version) in new[] { (A, 1, "8.5.13-1"), (B, 2, "8.5.13-2"), (C, 3, "8.5.13-3"), (Old84, 84, "8.4.20-1") })
            docker.Add(id, "web-" + version, version, digest: docker.Containerd ? id : Digest(n), present: id == A || id == Old84);
        docker.SetTag(Php85, A);
        docker.SetTag(Php84, Old84);
        docker.Registry[Php85] = B;
        docker.Registry[Php84] = Old84;
        return new UpdateHost(docker);
    }

    private static void Broken(FakeDocker.Container c) => c.Health = "unhealthy";

    private string? RunsAfterRestart => _docker.Tag(Php85);

    private void NoRollbackTagsLeft() => Assert.DoesNotContain(_docker.Tags.Keys, t => t.StartsWith("hostcontrol-rollback/", StringComparison.Ordinal));

    // ---- the shared tag ----

    [Fact]
    public async Task Rollback_of_a_stage_that_changed_its_php_version_leaves_the_tag_of_the_others()
    {
        var shop = _host.Stage("shop", Php84, Old84, asksFor: Php85);
        _host.Stage("blog", Php85, A);
        _docker.Behaviour[B] = Broken;
        var (outcome, _) = await _host.UpdateStageAsync(shop);
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Equal((Old84, "healthy"), (_docker["web_shop"].ImageId, _docker["web_shop"].Health));
        Assert.Equal(A, RunsAfterRestart);
        NoRollbackTagsLeft();
    }

    [Fact]
    public async Task Rollback_leaves_the_tag_where_it_was_when_other_stages_run_a_newer_image()
    {
        _docker.Present.Add(B);
        _docker.SetTag(Php85, B);
        _docker.Registry[Php85] = C;
        var shop = _host.Stage("shop", Php85, A);
        _host.Stage("blog", Php85, B);
        _docker.Behaviour[C] = Broken;
        var (outcome, _) = await _host.UpdateStageAsync(shop);
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Equal(A, _docker["web_shop"].ImageId);
        Assert.Equal(B, RunsAfterRestart);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Image_that_failed_on_a_stage_does_not_stay_under_the_tag_because_another_stage_runs_it(bool containerd)
    {
        var docker = new FakeDocker { Containerd = containerd };
        using var host = Host(docker);
        var (one, two) = (host.Stage("one", Php85, A), host.Stage("two", Php85, A));
        host.Stage("three", Php85, A);
        docker.Behaviour[B] = c => c.Health = c.Name == "web_two" ? "unhealthy" : "healthy";
        Assert.Equal("updated", (await host.UpdateStageAsync(one)).Outcome.Result);
        var (outcome, _) = await host.UpdateStageAsync(two);
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Equal((B, A), (docker["web_one"].ImageId, docker["web_two"].ImageId));
        // The hub holds the image back for two and three now: their next restart must not install it.
        Assert.Equal(A, docker.Tag(Php85));
        Assert.Contains("also for the units of this host that run the new one", outcome.Detail);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stage_that_was_stopped_while_its_update_waited_stays_down(bool whilePulling)
    {
        var (one, two) = (_host.Stage("one", Php85, A), _host.Stage("two", Php85, A));
        _host.Stage("three", Php85, A); // keeps the old image on the host
        void Stop() => _docker.Containers.RemoveAll(c => c.Name == "web_two");
        if (whilePulling)
        {
            _docker.OnCall = line => { if (line.StartsWith("docker pull", StringComparison.Ordinal)) Stop(); };
            await _host.UpdateStageAsync(two);
        }
        else
        {
            _docker.OnCall = line => { if (line.EndsWith("@one", StringComparison.Ordinal) && line.Contains("compose up", StringComparison.Ordinal)) Stop(); };
            await _host.OverlapAsync("one", () => _host.Images.Update(one)!, () => _host.Images.Update(two)!);
        }
        Assert.DoesNotContain(_docker.Containers, c => c.Name == "web_two");
        Assert.DoesNotContain(_docker.Calls, c => c.Contains("compose up", StringComparison.Ordinal) && c.EndsWith("@two", StringComparison.Ordinal));
        Assert.Equal(whilePulling ? A : B, RunsAfterRestart);
        NoRollbackTagsLeft();
    }

    [Fact]
    public async Task Docker_that_does_not_answer_for_a_moment_does_not_pass_for_a_stopped_stage()
    {
        var shop = _host.Stage("shop", Php85, A);
        var pulled = false;
        _docker.OnCall = line =>
        {
            if (line.StartsWith("docker pull", StringComparison.Ordinal)) pulled = true;
            else if (pulled && line.StartsWith("docker inspect -f {{.Image}}", StringComparison.Ordinal)) (_docker.InspectFails, pulled) = (1, false);
        };
        Assert.Equal("updated", (await _host.UpdateStageAsync(shop)).Outcome.Result);
        Assert.Equal(B, _docker["web_shop"].ImageId);
    }

    [Fact]
    public async Task Update_moves_the_tag_unless_other_stages_wait()
    {
        var shop = _host.Stage("shop", Php85, A);
        _host.Stage("live", Php85, A);
        var (outcome, _) = await _host.UpdateStageAsync(shop);
        Assert.Equal(("updated", null), (outcome.Result, outcome.Detail));
        Assert.Equal((B, B), (_docker["web_shop"].ImageId, RunsAfterRestart));
        NoRollbackTagsLeft();
    }

    [Fact]
    public async Task Kept_tag_names_the_image_of_the_waiting_stages_again()
    {
        var shop = _host.Stage("shop", Php85, A);
        _host.Stage("live", Php85, A);
        var (outcome, job) = await _host.UpdateStageAsync(shop, new ImageUpdateRequest(Reference: Php85, Digest: Digest(2), KeepTag: true));
        Assert.Equal("updated", outcome.Result);
        Assert.Equal(JobStates.Succeeded, job.State);
        Assert.Equal((B, A), (_docker["web_shop"].ImageId, RunsAfterRestart));
        Assert.Contains(Php85, outcome.Detail);
        NoRollbackTagsLeft();
    }

    [Fact]
    public async Task Kept_tag_that_was_missing_names_what_the_other_stages_run()
    {
        _docker.SetTag(Php85, null);
        var shop = _host.Stage("shop", Php85, A);
        _docker.Present.Add(C);
        _host.Stage("live", Php85, C);
        await _host.UpdateStageAsync(shop, new ImageUpdateRequest(KeepTag: true));
        Assert.Equal((B, C), (_docker["web_shop"].ImageId, RunsAfterRestart));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Kept_tag_goes_back_to_the_waiting_stages_when_it_had_moved_ahead_before(bool current)
    {
        // An earlier update has left the new image under the tag, and the other stages would start it.
        _docker.Present.Add(B);
        _docker.SetTag(Php85, B);
        var shop = _host.Stage("shop", Php85, current ? B : A);
        _host.Stage("live", Php85, A);
        _host.Stage("blog", Php85, A);
        _host.Stage("lab", Php85, B);
        var (outcome, _) = await _host.UpdateStageAsync(shop, new ImageUpdateRequest(Reference: Php85, Digest: Digest(2), KeepTag: true));
        Assert.Equal(current ? "current" : "updated", outcome.Result);
        Assert.Equal((B, A), (_docker["web_shop"].ImageId, RunsAfterRestart));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Kept_tag_moves_on_when_no_other_stage_waits_any_more(bool current)
    {
        // Two stages ordered by hand at the same time: for the hub each one still waited when it ordered the other. The
        // next restart (or the reboot of the host) would otherwise put both back on the old image, without a word.
        var order = new ImageUpdateRequest(Reference: Php85, Digest: Digest(2), KeepTag: true);
        var (shop, live) = (_host.Stage("shop", Php85, A), _host.Stage("live", Php85, A));
        await _host.UpdateStageAsync(shop, order);
        Assert.Equal(A, RunsAfterRestart);
        if (current) _docker["web_live"].ImageId = B;
        var (outcome, _) = await _host.UpdateStageAsync(live, order);
        Assert.Equal((current ? "current" : "updated", null), (outcome.Result, outcome.Detail));
        Assert.Equal((B, B, B), (_docker["web_shop"].ImageId, _docker["web_live"].ImageId, RunsAfterRestart));
    }

    [Fact]
    public async Task Failed_pull_of_a_new_tag_does_not_give_its_name_to_the_old_image()
    {
        // The next stage with php86 on this host would start PHP 8.4 instead of pulling.
        const string php86 = "ghcr.io/cpfaffinger/dockerweb:php86";
        var (outcome, _) = await _host.UpdateStageAsync(_host.Stage("shop", Php84, Old84, asksFor: php86));
        Assert.Equal("failed", outcome.Result);
        Assert.Null(_docker.Tag(php86));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Current_stage_is_left_alone(bool containerd)
    {
        var docker = new FakeDocker { Containerd = containerd };
        using var host = Host(docker);
        docker.Registry[Php85] = A;
        var (shop, tags) = (host.Stage("shop", Php85, A), docker.Tags.OrderBy(t => t.Key).ToList());
        Assert.Equal("current", (await host.UpdateStageAsync(shop)).Outcome.Result);
        Assert.Equal(tags, docker.Tags.OrderBy(t => t.Key));
        Assert.DoesNotContain(docker.Calls, c => c.Contains("compose up", StringComparison.Ordinal)
            || c.StartsWith("docker tag", StringComparison.Ordinal) && !c.Contains(" hostcontrol-rollback/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stages_with_the_same_tag_are_not_updated_at_the_same_time()
    {
        var shop = _host.Stage("shop", Php85, A);
        var live = _host.Stage("live", Php85, A);
        _docker.Behaviour[B] = Broken;
        await _host.OverlapAsync("shop", () => _host.Images.Update(shop)!, () => _host.Images.Update(live)!);
        var ups = _docker.Calls.Where(c => c.Contains("compose up", StringComparison.Ordinal)).Select(c => c[(c.LastIndexOf('@') + 1)..]);
        Assert.Equal(["shop", "shop", "live", "live"], ups);
        Assert.Equal((A, A, A), (_docker["web_shop"].ImageId, _docker["web_live"].ImageId, RunsAfterRestart));
    }

    [Fact]
    public async Task Failed_pull_restores_a_missing_tag()
    {
        _docker.SetTag(Php85, null);
        _docker.PullError = "toomanyrequests";
        var (outcome, _) = await _host.UpdateStageAsync(_host.Stage("shop", Php85, A));
        Assert.Equal("failed", outcome.Result);
        Assert.Equal(A, RunsAfterRestart);
    }

    // ---- exactly the image the hub decided on ----

    [Fact]
    public async Task Ordered_digest_is_installed_even_when_the_tag_has_moved_on()
    {
        _docker.Registry[Php85] = C;
        var shop = _host.Stage("shop", Php85, A);
        var (outcome, _) = await _host.UpdateStageAsync(shop, new ImageUpdateRequest(Reference: Php85, Digest: Digest(2)));
        Assert.Equal(("updated", Digest(2)), (outcome.Result, outcome.ToDigest));
        Assert.Equal((B, B), (_docker["web_shop"].ImageId, RunsAfterRestart));
        Assert.Contains($"docker pull ghcr.io/cpfaffinger/dockerweb@{Digest(2)}", _docker.Calls);
        Assert.DoesNotContain($"docker pull {Php85}", _docker.Calls);
    }

    [Fact]
    public async Task Stage_that_asks_for_another_image_now_is_skipped()
    {
        var shop = _host.Stage("shop", Php84, Old84, asksFor: Php85);
        var (outcome, _) = await _host.UpdateStageAsync(shop, new ImageUpdateRequest(Reference: Php84, Digest: Digest(84)));
        Assert.Equal("skipped", outcome.Result);
        Assert.Contains(Php85, outcome.Detail);
        Assert.DoesNotContain(_docker.Calls, c => c.StartsWith("docker pull", StringComparison.Ordinal) || c.Contains("compose up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ordered_digest_that_runs_already_changes_nothing()
    {
        var shop = _host.Stage("shop", Php85, A);
        var (outcome, _) = await _host.UpdateStageAsync(shop, new ImageUpdateRequest(Reference: Php85, Digest: Digest(1)));
        Assert.Equal("current", outcome.Result);
        Assert.DoesNotContain(_docker.Calls, c => c.Contains("compose up", StringComparison.Ordinal));
        Assert.Equal(A, RunsAfterRestart);
    }

    [Fact]
    public async Task Stage_that_is_current_does_not_change_the_tag_for_the_others()
    {
        // The others still run A and wait; a look at this stage alone must not give them B with their next restart.
        _docker.Present.Add(B);
        var shop = _host.Stage("shop", Php85, B);
        _host.Stage("live", Php85, A);
        var (outcome, _) = await _host.UpdateStageAsync(shop);
        Assert.Equal("current", outcome.Result);
        Assert.Equal(A, RunsAfterRestart);

        // And not backwards either, when the ordered image is older than what the tag names by now.
        _docker.SetTag(Php85, B);
        (outcome, _) = await _host.UpdateStageAsync(_host.Stage("old", Php85, A), new ImageUpdateRequest(Reference: Php85, Digest: Digest(1)));
        Assert.Equal("current", outcome.Result);
        Assert.Equal(B, RunsAfterRestart);
    }

    // ---- when a stage counts as fine, and rollbacks that do not work ----

    [Fact]
    public async Task Stage_in_a_restart_loop_gets_a_new_image()
    {
        var shop = _host.Stage("shop", Php85, A);
        (_docker["web_shop"].State, _docker["web_shop"].Health, _docker["web_shop"].RestartCount) = ("restarting", "starting", 12);
        var (outcome, _) = await _host.UpdateStageAsync(shop);
        Assert.Equal("updated", outcome.Result);
        Assert.Equal(B, _docker["web_shop"].ImageId);
    }

    [Fact]
    public async Task Stage_without_health_check_that_crashes_after_the_start_is_rolled_back()
    {
        var shop = _host.Stage("shop", Php85, A);
        _docker["web_shop"].Health = null;
        _docker.Projects["shop"].Services[0].Health = null;
        _docker.Behaviour[B] = c => { if (c.Looks == 2) c.Crash(); };
        var (outcome, _) = await _host.UpdateStageAsync(shop);
        Assert.Equal("rolled-back", outcome.Result);
        Assert.Contains("restarted", outcome.Detail);
        Assert.Equal(A, _docker["web_shop"].ImageId);
    }

    [Fact]
    public async Task Tag_that_cannot_be_put_back_is_a_failed_rollback()
    {
        _docker.TagErrors.Add(Php85);
        _docker.Behaviour[B] = Broken;
        var (outcome, _) = await _host.UpdateStageAsync(_host.Stage("shop", Php85, A));
        Assert.Equal("rollback-failed", outcome.Result);
        Assert.Contains("no space left", outcome.Detail);
    }

    [Fact]
    public async Task Old_image_that_does_not_get_healthy_again_is_a_failed_rollback()
    {
        var shop = _host.Stage("shop", Php85, A);
        var first = _docker["web_shop"];
        _docker.Behaviour[B] = Broken;
        _docker.Behaviour[A] = c => { if (c != first) c.Health = "unhealthy"; };
        var (outcome, job) = await _host.UpdateStageAsync(shop);
        Assert.Equal("rollback-failed", outcome.Result);
        Assert.Equal(JobStates.Failed, job.State);
        Assert.Equal(A, RunsAfterRestart);
    }

    [Fact]
    public async Task Stage_without_a_rollback_image_is_not_touched_while_it_is_healthy()
    {
        var gone = _docker.Add(Id(9), "web-gone", "8.5.12-9", present: false).Id;
        var shop = _host.Stage("shop", Php85, gone);
        var (outcome, _) = await _host.UpdateStageAsync(shop);
        Assert.Equal("failed", outcome.Result);
        Assert.Contains("no rollback image", outcome.Detail);
        Assert.Equal(gone, _docker["web_shop"].ImageId);
        Assert.Equal(A, RunsAfterRestart);

        _docker["web_shop"].Health = "unhealthy";
        (outcome, _) = await _host.UpdateStageAsync(shop);
        Assert.Equal("updated", outcome.Result);
        Assert.Equal(B, _docker["web_shop"].ImageId);
    }

    // ---- what the stages run ----

    [Fact]
    public async Task Digest_of_a_stage_is_known_after_the_shared_tag_has_moved_on_a_containerd_host()
    {
        var docker = new FakeDocker { Containerd = true };
        using var host = Host(docker);
        host.Stage("live", Php85, A);
        var shop = host.Stage("shop", Php85, A);
        Assert.Equal("updated", (await host.UpdateStageAsync(shop)).Outcome.Result);
        var stages = (await host.Images.StagesAsync(default)).ToDictionary(s => s.Name);
        Assert.Equal((A, "8.5.13-1"), (stages["live"].Digest, stages["live"].Version));
        Assert.Equal((B, "8.5.13-2"), (stages["shop"].Digest, stages["shop"].Version));

        // Even when docker has dropped the image record itself.
        docker.Present.Remove(A);
        stages = (await host.Images.StagesAsync(default)).ToDictionary(s => s.Name);
        Assert.Equal((A, "8.5.13-1"), (stages["live"].Digest, stages["live"].Version));
        Assert.Equal((B, "8.5.13-2"), (stages["shop"].Digest, stages["shop"].Version));
    }

    [Fact]
    public async Task Copied_stage_does_not_show_the_container_of_the_original()
    {
        // The .env was copied with its STAGENAME: both directories name the container web_shop, which runs from the first one.
        _host.Stage("shop", Php85, A);
        var copy = Directory.CreateDirectory(Path.Combine(_host.Stages, "copy")).FullName;
        File.WriteAllText(Path.Combine(copy, "docker-compose.yml"), "");
        File.WriteAllText(Path.Combine(copy, ".env"), "STAGENAME=shop\n");
        var stages = (await _host.Images.StagesAsync(default)).ToDictionary(s => s.Name);
        Assert.Equal((A, "running"), (stages["shop"].ImageId, stages["shop"].State));
        Assert.Equal((null, "missing"), (stages["copy"].ImageId, stages["copy"].State));
    }

    [Fact]
    public async Task Digest_of_an_image_that_was_never_pulled_stays_unknown()
    {
        var local = _docker.Add(Id(7), "web-local", "local").Id;
        _docker.SetTag("dockerweb85:1", local);
        _host.Stage("lab", "dockerweb85:1", local);
        Assert.Null(Assert.Single(await _host.Images.StagesAsync(default)).Digest);
    }
}
