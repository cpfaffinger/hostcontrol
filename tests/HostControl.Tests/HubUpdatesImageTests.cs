using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HostControl.Tests;

/// <summary>Image updates of the stages: what the hub orders, when, and what it remembers.</summary>
public sealed class HubUpdatesImageTests : HubUpdatesWorld
{
    private static async Task<(StartedImageUpdate? Started, string? Error, int Status)> StartAsync(ServiceProvider hub, Server server, string stage, string trigger = "manual")
    {
        await using var scope = hub.CreateAsyncScope();
        return await hub.GetRequiredService<ImageService>().StartAsync(server, stage, trigger, "cp", stage, scope.ServiceProvider.GetRequiredService<AgentClient>(), default);
    }

    private static async Task<ServerImages> RefreshAsync(ServiceProvider hub, Server server)
    {
        await using var scope = hub.CreateAsyncScope();
        return await hub.GetRequiredService<ImageService>().RefreshAsync(server, scope.ServiceProvider.GetRequiredService<AgentClient>(), default);
    }

    private static Task AddHistoryAsync(ServiceProvider hub, params ImageUpdate[] rows) => DbAsync(hub, db =>
    {
        db.ImageUpdates.AddRange(rows);
        return db.SaveChangesAsync();
    });

    // ---- the order names the image (F35, K3) ----

    [Fact]
    public async Task Order_names_the_image_the_decision_was_made_on()
    {
        var hub = await HubAsync(OpenWindow(), _dev);
        Agent(_dev).Stages.Add(Stage("a", "dev"));
        await RoundAsync(hub);
        Assert.Equal(new ImageUpdateRequest("a", Ref, NewDigest), Assert.Single(Agent(_dev).ImageOrders));
    }

    [Fact]
    public async Task Production_does_not_get_a_build_that_was_pushed_during_the_round()
    {
        var hub = await HubAsync(OpenWindow(), _dev, _prd);
        await AddHistoryAsync(hub, RanOnDev(BetweenDigest));
        Agent(_dev).Stages.Add(Stage("a", "dev"));
        Agent(_prd).Stages.Add(Stage("shop", "prd"));
        Agent(_dev).OnUpdate = _ =>
        {
            _net.Digest = NewestDigest; // CI pushes the next build while dev1 updates
            return Outcome("updated", NewDigest);
        };
        await RoundAsync(hub);
        Assert.Equal(NewDigest, Assert.Single(Agent(_dev).ImageOrders).Digest);
        Assert.Empty(Agent(_prd).Orders); // the tag names an image that has run nowhere yet
    }

    [Fact]
    public async Task Update_by_hand_orders_what_the_page_showed_and_after_a_skip_whatever_the_stage_asks_for()
    {
        var hub = await HubAsync(ClosedWindow(), _dev);
        Agent(_dev).Stages.Add(Stage("a", "dev"));
        await RefreshAsync(hub, _dev);
        _net.Digest = NewestDigest;
        // DOCKERWEB_TAG in the .env was changed since: the agent does not take an image of another tag.
        Agent(_dev).OnUpdate = _ => new ImageUpdateOutcome("skipped", "ghcr.io/cpfaffinger/dockerweb:php84", null, null, null, null, "the stage asks for php84 now");
        var (first, _, _) = await StartAsync(hub, _dev, "a");
        await first!.Done;
        Assert.Equal((Ref, NewDigest), (Agent(_dev).ImageOrders[0].Reference, Agent(_dev).ImageOrders[0].Digest));
        Assert.Contains("von Hand ausgelöst", Assert.Single(await HistoryAsync(hub)).Detail);

        // Nobody knows yet which image that is: a rollback the agent does not name says nothing about the one the page showed.
        Agent(_dev).OnUpdate = _ => new ImageUpdateOutcome("rolled-back", null, null, null, null, null, "not healthy");
        var (second, _, _) = await StartAsync(hub, _dev, "a");
        await second!.Done;
        Assert.Equal((null, null), (Agent(_dev).ImageOrders[1].Reference, Agent(_dev).ImageOrders[1].Digest));
        Assert.Null((await HistoryAsync(hub))[1].ToDigest);
        Assert.Null(hub.GetRequiredService<ImageService>().FailedDigest(_dev.Id, "a"));

        Agent(_dev).OnUpdate = _ => Outcome("updated", NewDigest);
        foreach (var named in new[] { false, true })
        {
            var (next, _, _) = await StartAsync(hub, _dev, "a");
            await next!.Done;
            Assert.Equal(named, Agent(_dev).ImageOrders[^1].Digest is not null);
        }
    }

    [Fact]
    public async Task Skip_of_a_stopped_stage_does_not_loosen_the_next_order()
    {
        var hub = await HubAsync(ClosedWindow(), _dev);
        Agent(_dev).Stages.Add(Stage("a", "dev"));
        foreach (var reference in new[] { Ref, null }) // stopped, or without a container
        {
            Agent(_dev).OnUpdate = _ => new ImageUpdateOutcome("skipped", reference, null, null, null, null, "start the stage first");
            for (var i = 0; i < 2; i++)
            {
                var (started, _, _) = await StartAsync(hub, _dev, "a");
                await started!.Done;
            }
        }
        Assert.All(Agent(_dev).ImageOrders, o => Assert.Equal((Ref, NewDigest), (o.Reference, o.Digest)));
    }

    [Theory]
    [InlineData("running", true, true)]
    [InlineData("exited", true, false)] // never updated by itself: the tag would stay behind for good
    [InlineData("running", false, false)]
    public async Task Tag_stays_while_another_stage_with_it_has_to_wait(string state, bool autoUpdate, bool keep)
    {
        // Production with 24 h of waiting; one stage asked for none of it (DOCKERWEB_UPDATE_MIN_AGE=0).
        var hub = await HubAsync(OpenWindow(), _dev, _prd);
        await AddHistoryAsync(hub, RanOnDev(NewDigest, hoursAgo: 1));
        Agent(_prd).Stages.AddRange([Stage("early", "prd") with { MinAge = "0" }, Stage("shop", "prd") with { State = state, AutoUpdate = autoUpdate }]);
        await RoundAsync(hub);
        var order = Assert.Single(Agent(_prd).ImageOrders);
        Assert.Equal(("early", keep), (order.Confirm, order.KeepTag));
    }

    [Fact]
    public async Task Tag_moves_when_all_stages_with_it_are_due()
    {
        var hub = await HubAsync(OpenWindow(), _dev);
        Agent(_dev).Stages.AddRange([Stage("a", "dev"), Stage("b", "dev")]);
        await RoundAsync(hub);
        Assert.Equal([false, false], Agent(_dev).ImageOrders.Select(o => o.KeepTag));
    }

    // ---- what a failure means (F38) ----

    [Fact]
    public async Task Failure_that_is_not_the_images_is_retried_after_an_hour_and_holds_nobody_back()
    {
        var hub = await HubAsync(OpenWindow(), _dev, _prd);
        await AddHistoryAsync(hub, RanOnDev(NewDigest));
        Agent(_dev).Stages.Add(Stage("b", "dev"));
        Agent(_prd).Stages.Add(Stage("shop", "prd"));
        Agent(_dev).OnUpdate = _ => Outcome("failed", NewDigest, "docker pull: timeout");
        await RoundAsync(hub);
        Assert.Single(Agent(_dev).Orders);
        Assert.Single(Agent(_prd).Orders); // the image has run on dev1 for two days
        Assert.Null(hub.GetRequiredService<ImageService>().FailedDigest(_dev.Id, "b"));

        await RoundAsync(hub);
        Assert.Single(Agent(_dev).Orders); // not every ten minutes

        var again = await HubAsync(OpenWindow(), _dev, _prd);
        await RoundAsync(again);
        Assert.Single(Agent(_dev).Orders); // nor right after a restart of the hub

        Agent(_dev).OnUpdate = _ => Outcome("updated", NewDigest);
        await RoundAsync(again, () => DateTimeOffset.UtcNow.AddMinutes(61));
        Assert.Equal(2, Agent(_dev).Orders.Count);
        Assert.Null(again.GetRequiredService<ImageService>().RetryAt(_dev.Id, "b"));
    }

    [Fact]
    public async Task Old_entries_of_failed_updates_no_longer_hold_production_back()
    {
        var hub = await HubAsync(OpenWindow(), _dev, _prd);
        var at = DateTimeOffset.UtcNow.AddHours(-20);
        await AddHistoryAsync(hub, RanOnDev(NewDigest),
            new ImageUpdate { ServerId = _dev.Id, Unit = "b", Reference = Ref, ToDigest = NewDigest, Result = "failed", Trigger = "auto", StartedAt = at, FinishedAt = at });
        Agent(_prd).Stages.Add(Stage("shop", "prd"));
        await RoundAsync(hub);
        Assert.Single(Agent(_prd).Orders);
    }

    [Theory]
    [InlineData("rolled-back")]
    [InlineData("rollback-failed")]
    public async Task Stage_in_a_restart_loop_is_updated_and_its_failure_counts_against_no_image(string result)
    {
        // The new image may be what repairs it. When it goes on crashing, that is no news about the image.
        var hub = await HubAsync(OpenWindow(), _dev, _prd);
        await AddHistoryAsync(hub, RanOnDev(NewDigest));
        Agent(_dev).Stages.Add(Stage("b", "dev") with { State = "restarting" });
        Agent(_prd).Stages.Add(Stage("shop", "prd"));
        Agent(_dev).OnUpdate = _ => Outcome(result, NewDigest, "container web_b restarting");
        await RoundAsync(hub);
        Assert.Single(Agent(_dev).Orders);
        Assert.Single(Agent(_prd).Orders);
        var row = (await HistoryAsync(hub)).Single(h => h.Unit == "b");
        Assert.Equal("failed", row.Result);
        Assert.Contains("Neustart-Schleife", row.Detail);
        Assert.Contains("container web_b restarting", row.Detail);
        var images = hub.GetRequiredService<ImageService>();
        Assert.NotNull(images.DueSince(_dev, images.Cached(_dev.Id)!.Stage("b")!));

        // The hub may restart while the update runs.
        Agent(_dev).Busy = true;
        var (started, _, _) = await StartAsync(hub, _dev, "b");
        var again = await HubAsync(ClosedWindow(), _dev, _prd);
        await again.GetRequiredService<ImageService>().ResumeAsync(default);
        Agent(_dev).Busy = false;
        await started!.Done;
        await UntilAsync(() => !again.GetRequiredService<ImageService>().IsRunning(_dev.Id, "b"), "the resumed update");
        Assert.Null(again.GetRequiredService<ImageService>().FailedDigest(_dev.Id, "b"));
    }

    // ---- the history (F41, F45, F49) ----

    [Fact]
    public async Task Every_entry_has_job_container_and_versions_also_when_the_agent_names_nothing()
    {
        var hub = await HubAsync(OpenWindow(), _dev);
        Agent(_dev).Stages.AddRange([Stage("a", "dev"), Stage("b", "dev"), Stage("c", "dev")]);
        Agent(_dev).OnUpdate = _ => new ImageUpdateOutcome("rolled-back", null, null, null, null, null, "not healthy");
        await RoundAsync(hub);
        var rows = await HistoryAsync(hub);
        Assert.Equal(["web_a", "web_b", "web_c"], rows.Select(r => r.Container));
        Assert.All(rows, r =>
        {
            Assert.NotNull(r.JobId);
            Assert.Equal((Ref, "8.5.13-1", OldDigest, "8.5.14-1", NewDigest), (r.Reference, r.FromVersion, r.FromDigest, r.ToVersion, r.ToDigest));
            Assert.Equal(NewDigest, hub.GetRequiredService<ImageService>().FailedDigest(_dev.Id, r.Unit));
        });
    }

    [Fact]
    public async Task Update_under_way_is_in_the_history_and_followed_again_after_a_restart_of_the_hub()
    {
        var agent = Agent(_dev);
        agent.Stages.Add(Stage("a", "dev"));
        agent.Busy = true;
        var hub = await HubAsync(ClosedWindow(), _dev);
        var (started, _, _) = await StartAsync(hub, _dev, "a");
        var open = Assert.Single(await HistoryAsync(hub));
        Assert.Equal(("running", "web_a", started!.Job.Id, NewDigest), (open.Result, open.Container, open.JobId, open.ToDigest));
        Assert.Null(open.FinishedAt);
        agent.Busy = false;
        await started.Done;

        // An entry of a hub that has died: nobody follows its job.
        agent.Busy = true;
        agent.OnUpdate = _ => Outcome("rolled-back", NewDigest, "not healthy");
        JobInfo job = null!;
        await using (var scope = hub.CreateAsyncScope())
            job = (await scope.ServiceProvider.GetRequiredService<AgentClient>().OrderImageUpdateAsync(_dev, "a", new ImageUpdateRequest("a"), default)).Value!;
        await AddHistoryAsync(hub, new ImageUpdate { ServerId = _dev.Id, Server = "dev1", Unit = "a", Container = "web_a", ToDigest = NewDigest, Result = "running", Trigger = "auto", JobId = job.Id });
        var again = await HubAsync(ClosedWindow(), _dev);
        var images = again.GetRequiredService<ImageService>();
        await images.ResumeAsync(default);
        await images.ResumeAsync(default); // called every round
        Assert.True(images.IsRunning(_dev.Id, "a"));
        agent.Busy = false;
        await UntilAsync(() => !images.IsRunning(_dev.Id, "a"), "the resumed update");
        var rows = await HistoryAsync(again);
        Assert.Equal(["updated", "rolled-back"], rows.Select(r => r.Result));
        Assert.NotNull(rows[1].FinishedAt);
        Assert.Equal(NewDigest, images.FailedDigest(_dev.Id, "a"));
        Assert.Equal(2, (await AuditAsync(again, "image-update-done")).Count);
    }

    [Fact]
    public async Task Cached_images_stay_known_after_an_update_but_are_read_again()
    {
        var hub = await HubAsync(ClosedWindow(), _dev);
        Agent(_dev).Stages.Add(Stage("a", "dev"));
        await RefreshAsync(hub, _dev);
        var (started, _, _) = await StartAsync(hub, _dev, "a");
        await started!.Done;
        var images = hub.GetRequiredService<ImageService>();
        Assert.NotNull(images.Cached(_dev.Id)?.Stage("a"));
        Agent(_dev).Stages[0] = Stage("a", "dev") with { Digest = NewDigest };
        await using var scope = hub.CreateAsyncScope();
        var fresh = await images.GetAsync(_dev, scope.ServiceProvider.GetRequiredService<AgentClient>(), TimeSpan.FromHours(1), default);
        Assert.Equal("current", fresh.Stage("a")!.State);
    }

    // ---- database and agent do not answer (F31, F42) ----

    [Fact]
    public async Task Result_is_recorded_although_the_database_was_away()
    {
        var hub = await HubAsync(ClosedWindow(), _dev);
        var agent = Agent(_dev);
        agent.Stages.Add(Stage("a", "dev"));
        agent.OnUpdate = _ => Outcome("rolled-back", NewDigest, "not healthy");
        agent.Busy = true;
        var (started, _, _) = await StartAsync(hub, _dev, "a");
        DatabaseDown = true;
        await Task.Delay(100); // several looks at the job
        agent.Busy = false;
        await Task.Delay(100);
        Assert.False(started!.Done.IsCompleted);
        DatabaseDown = false;
        Assert.Equal("rolled-back", (await started.Done.WaitAsync(TimeSpan.FromSeconds(20))).Result);
        Assert.Equal("rolled-back", Assert.Single(await HistoryAsync(hub)).Result);
        Assert.Single(await AuditAsync(hub, "image-update-done"));
        Assert.Equal(NewDigest, hub.GetRequiredService<ImageService>().FailedDigest(_dev.Id, "a"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the start could not be written either
    public async Task Result_is_written_again_until_the_database_takes_it(bool lostStart)
    {
        var hub = await HubAsync(ClosedWindow(), _dev);
        var agent = Agent(_dev);
        agent.Stages.Add(Stage("a", "dev"));
        agent.Busy = true;
        agent.OnUpdate = _ =>
        {
            DatabaseDown = lostStart;
            return Outcome("rolled-back", NewDigest, "not healthy");
        };
        var (started, _, _) = await StartAsync(hub, _dev, "a");
        DatabaseDown = false;
        Assert.Equal(lostStart ? 0 : 1, (await HistoryAsync(hub)).Count);
        agent.OnResult = () => DatabaseDown = true; // away from the moment on in which the hub has the result
        agent.Busy = false;
        await UntilAsync(() => DatabaseDown, "the result");
        await Task.Delay(100);
        Assert.False(started!.Done.IsCompleted);
        DatabaseDown = false;
        await started.Done.WaitAsync(TimeSpan.FromSeconds(20));
        var row = Assert.Single(await HistoryAsync(hub));
        Assert.Equal(("rolled-back", "web_a", NewDigest, "cp"), (row.Result, row.Container, row.ToDigest, row.User));
        Assert.Single(await AuditAsync(hub, "image-update-done"));
    }

    [Fact]
    public async Task Update_that_takes_too_long_says_nothing_about_the_image()
    {
        // The agent's own limits add up to 46 minutes: the hub must not give up before.
        Assert.True(new ImageService(null!, null!, null!, null!, Options.Create(new HubOptions()), Microsoft.Extensions.Logging.Abstractions.NullLogger<ImageService>.Instance).JobTimeout > TimeSpan.FromMinutes(46));

        var hub = await HubAsync(ClosedWindow(), _dev);
        var images = hub.GetRequiredService<ImageService>();
        images.JobTimeout = TimeSpan.FromMilliseconds(50);
        Agent(_dev).Stages.Add(Stage("a", "dev"));
        Agent(_dev).Busy = true;
        var (started, _, _) = await StartAsync(hub, _dev, "a");
        await started!.Done.WaitAsync(TimeSpan.FromSeconds(20));
        var row = Assert.Single(await HistoryAsync(hub));
        Assert.Equal("failed", row.Result);
        Assert.Contains("noch nicht fertig", row.Detail);
        Assert.Null(images.FailedDigest(_dev.Id, "a"));
    }

    [Fact]
    public async Task Agent_that_restarted_ends_the_wait()
    {
        var hub = await HubAsync(ClosedWindow(), _dev);
        Agent(_dev).Stages.Add(Stage("a", "dev"));
        Agent(_dev).Busy = true;
        var (started, _, _) = await StartAsync(hub, _dev, "a");
        Agent(_dev).ForgetJobs();
        Assert.Equal("failed", (await started!.Done.WaitAsync(TimeSpan.FromSeconds(20))).Result);
        Assert.Null(hub.GetRequiredService<ImageService>().FailedDigest(_dev.Id, "a"));
    }

    // ---- lists (F83, F91) and switches (F47) ----

    [Fact]
    public async Task Second_list_leaves_out_what_waits_or_runs_already()
    {
        var hub = await HubAsync(ClosedWindow(), _dev);
        var agent = Agent(_dev);
        agent.Stages.AddRange([Stage("a", "dev"), Stage("b", "dev"), Stage("c", "dev")]);
        agent.Busy = true;
        var images = hub.GetRequiredService<ImageService>();
        var first = images.UpdateAllAsync(_dev, ["a", "b"], "manual", "cp");
        await UntilAsync(() => images.IsRunning(_dev.Id, "a") && !images.IsQueued(_dev.Id, "a"), "the first stage");
        Assert.True(images.IsQueued(_dev.Id, "b"));
        var second = images.UpdateAllAsync(_dev, ["a", "b", "c"], "manual", "cp");
        Assert.True(images.IsQueued(_dev.Id, "c"));
        await Task.Delay(50);
        Assert.False(images.IsRunning(_dev.Id, "c")); // one stage of a server after the other
        agent.Busy = false;
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(["dockerweb/a/image-update", "dockerweb/b/image-update", "dockerweb/c/image-update"], agent.Orders);
        Assert.False(images.IsQueued(_dev.Id, "b"));
        Assert.All(await HistoryAsync(hub), r => Assert.Equal("updated", r.Result));
    }

    [Fact]
    public async Task Refused_update_of_a_list_leaves_an_entry()
    {
        var hub = await HubAsync(ClosedWindow(), _dev);
        Agent(_dev).Stages.AddRange([Stage("a", "dev"), Stage("b", "dev")]);
        Agent(_dev).Refuses = (409, "a backup of this stage is running");
        await hub.GetRequiredService<ImageService>().UpdateAllAsync(_dev, ["a", "b"], "manual", "cp").WaitAsync(TimeSpan.FromSeconds(20));
        var rows = await HistoryAsync(hub);
        Assert.Equal([("a", "skipped", "cp"), ("b", "skipped", "cp")], rows.Select(r => (r.Unit, r.Result, r.User)));
        Assert.All(rows, r => Assert.Contains("nicht gestartet: a backup of this stage is running", r.Detail));
        Assert.All(rows, r => Assert.NotNull(r.FinishedAt));
    }

    [Fact]
    public async Task Switching_automatic_updates_off_stops_the_running_round()
    {
        var hub = await HubAsync(OpenWindow(), _dev);
        var o = hub.GetRequiredService<IOptions<HubOptions>>().Value;
        var agent = Agent(_dev);
        agent.Stages.AddRange([Stage("a", "dev"), Stage("b", "dev")]);
        agent.Projects.AddRange([Project("one"), Project("two")]);
        agent.OnUpdate = _ =>
        {
            o.ImageAutoUpdate = false;
            return Outcome("updated", NewDigest);
        };
        agent.OnCompose = _ =>
        {
            o.ComposeAutoUpdate = false;
            return new ComposeUpdateOutcome("current", [], [], null);
        };
        await RoundAsync(hub);
        Assert.Equal(["dockerweb/a/image-update", "compose/one/compose-update"], agent.Orders);
    }

    // ---- due and held (F39, F44) ----

    [Fact]
    public async Task Stage_stays_overdue_when_newer_builds_keep_coming()
    {
        var hub = await HubAsync(ClosedWindow(), _dev);
        var images = hub.GetRequiredService<ImageService>();
        var first = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-2), TimeSpan.Zero);
        _net.Built = first;
        Agent(_dev).Stages.AddRange([Stage("a", "dev"), Stage("aged", "dev") with { MinAge = "24h" }]);
        var before = await RefreshAsync(hub, _dev);
        Assert.Equal(first, images.DueSince(_dev, before.Stage("a")!));

        (_net.Digest, _net.Version, _net.Built) = (NewestDigest, "8.5.15-1", DateTimeOffset.UtcNow.AddHours(-1));
        await images.LookAgainAsync(before.Stage("a")!, default); // past the registry cache
        var after = await RefreshAsync(hub, _dev);
        Assert.Equal(NewestDigest, after.Stage("a")!.Latest!.Digest);
        Assert.Equal(first, images.DueSince(_dev, after.Stage("a")!));
        // The minimum age counts from the first build the stage missed: with a build a day it would never be reached.
        Assert.Equal(first.AddHours(24), images.DueSince(_dev, after.Stage("aged")!));
        Assert.Null(images.AutoHold(_dev, after.Stage("aged")!, DateTimeOffset.UtcNow));

        // Once updated it starts anew.
        Agent(_dev).Stages[0] = Stage("a", "dev") with { ImageId = "sha256:2", Digest = NewDigest };
        var updated = await RefreshAsync(hub, _dev);
        Assert.True(images.DueSince(_dev, updated.Stage("a")!) > first.AddDays(1));
    }

    [Fact]
    public async Task Minimum_age_does_not_let_an_image_into_production_that_ran_nowhere()
    {
        var hub = await HubAsync(ClosedWindow(), _dev, _prd);
        var images = hub.GetRequiredService<ImageService>();
        _net.Built = DateTimeOffset.UtcNow.AddHours(-40);
        Agent(_prd).Stages.Add(Stage("aged", "prd") with { MinAge = "24h" });
        var before = await RefreshAsync(hub, _prd);
        Assert.Null(images.AutoHold(_prd, before.Stage("aged")!, DateTimeOffset.UtcNow));
        (_net.Digest, _net.Version, _net.Built) = (NewestDigest, "8.5.15-1", DateTimeOffset.UtcNow.AddHours(-1));
        await images.LookAgainAsync(before.Stage("aged")!, default);
        var after = await RefreshAsync(hub, _prd);
        Assert.Contains("frühestens ab", images.AutoHold(_prd, after.Stage("aged")!, DateTimeOffset.UtcNow));

        await AddHistoryAsync(hub, RanOnDev(NewestDigest, hoursAgo: 0.5));
        await images.LoadProofsAsync(default);
        Assert.Null(images.AutoHold(_prd, after.Stage("aged")!, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task After_a_restart_failed_attempts_tell_since_when_a_stage_is_behind()
    {
        var hub = await HubAsync(ClosedWindow(), _dev);
        var tried = DateTimeOffset.UtcNow.AddHours(-50);
        _net.Built = DateTimeOffset.UtcNow.AddHours(-2);
        await AddHistoryAsync(hub,
            new ImageUpdate { ServerId = _dev.Id, Unit = "a", Reference = Ref, FromDigest = OldDigest, ToDigest = BetweenDigest, Result = "failed", Trigger = "auto", StartedAt = tried, FinishedAt = tried },
            new ImageUpdate { ServerId = _dev.Id, Unit = "b", Reference = Ref, FromDigest = BetweenDigest, ToDigest = OldDigest, Result = "failed", Trigger = "auto", StartedAt = tried, FinishedAt = tried });
        Agent(_dev).Stages.AddRange([Stage("a", "dev"), Stage("b", "dev")]);
        await RoundAsync(hub);
        var images = hub.GetRequiredService<ImageService>();
        Assert.Equal(tried, images.DueSince(_dev, images.Cached(_dev.Id)!.Stage("a")!));
        Assert.True(images.DueSince(_dev, images.Cached(_dev.Id)!.Stage("b")!) > tried); // it ran another image then
    }

    [Fact]
    public async Task Unknown_digest_of_a_stage_does_not_release_production()
    {
        var hub = await HubAsync(ClosedWindow(), _dev, _prd);
        var old = RanOnDev(OldDigest);
        old.ToVersion = "8.5.13-1";
        var next = RanOnDev(NewDigest, hoursAgo: 1);
        next.ToVersion = "8.5.14-1";
        await AddHistoryAsync(hub, old, next);
        // The image lost its digest when the tag moved on; it is the one that has run on dev1 for two days.
        Agent(_prd).Stages.AddRange([Stage("shop", "prd") with { Digest = null }, Stage("blank", "prd") with { Digest = null, Version = null }]);
        await RoundAsync(hub);
        var images = hub.GetRequiredService<ImageService>();
        foreach (var stage in new[] { "shop", "blank" })
            Assert.Contains("frühestens ab", images.AutoHold(_prd, images.Cached(_prd.Id)!.Stage(stage)!, DateTimeOffset.UtcNow));
        Assert.Null(images.AutoHold(_prd, images.Cached(_prd.Id)!.Stage("shop")!, DateTimeOffset.UtcNow.AddHours(24)));
    }

    [Fact]
    public async Task Same_build_without_digest_is_current()
    {
        var hub = await HubAsync(ClosedWindow(), _prd);
        Agent(_prd).Stages.Add(Stage("shop", "prd") with { Digest = null, Version = "8.5.14-1", Created = _net.Built });
        Assert.Equal("current", (await RefreshAsync(hub, _prd)).Stage("shop")!.State);
    }
}
