using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.Extensions.DependencyInjection;

namespace HostControl.Tests;

/// <summary>The hub's nightly update round and its unit lists, against scripted agents and registry answers.</summary>
public sealed class HubUpdateTests : HubUpdatesWorld
{
    [Fact]
    public async Task No_update_starts_after_the_window_has_closed()
    {
        var hub = await HubAsync("03:00-05:00", _dev);
        var now = new DateTimeOffset(2026, 12, 18, 4, 58, 0, TimeSpan.Zero);
        var agent = Agent(_dev);
        agent.Stages.AddRange([Stage("a", "dev"), Stage("b", "dev")]);
        agent.Projects.Add(Project("wiki"));
        agent.OnUpdate = _ =>
        {
            now = now.AddMinutes(5); // the first update takes until after the window
            return Outcome("updated", NewDigest);
        };

        await RoundAsync(hub, () => now);
        Assert.Equal(["dockerweb/a/image-update"], agent.Orders);

        // The next night goes on with the rest.
        now = now.AddDays(1).AddMinutes(-30);
        agent.Stages.RemoveAt(0);
        await RoundAsync(hub, () => now);
        Assert.Equal(["dockerweb/a/image-update", "dockerweb/b/image-update", "compose/wiki/compose-update"], agent.Orders);
    }

    [Fact]
    public async Task Production_takes_the_image_that_ran_elsewhere_in_the_same_round()
    {
        var hub = await HubAsync(OpenWindow(), _dev, _prd);
        await DbAsync(hub, db =>
        {
            db.ImageUpdates.Add(RanOnDev(BetweenDigest));
            return db.SaveChangesAsync();
        });
        Agent(_dev).Stages.Add(Stage("a", "dev"));
        Agent(_prd).Stages.Add(Stage("shop", "prd"));

        await RoundAsync(hub);
        Assert.Equal(["dockerweb/a/image-update"], Agent(_dev).Orders);
        Assert.Equal(["dockerweb/shop/image-update"], Agent(_prd).Orders);
    }

    [Theory]
    [InlineData("rolled-back", true)]
    [InlineData("rolled-back", false)] // the agent did not name the image: it is the one that was ordered
    [InlineData("rollback-failed", true)]
    public async Task Failed_image_is_not_tried_again_after_a_restart_of_the_hub(string result, bool named)
    {
        Agent(_dev).Stages.Add(Stage("a", "dev"));
        Agent(_prd).Stages.Add(Stage("shop", "prd"));
        Agent(_dev).OnUpdate = _ => Outcome(result, named ? NewDigest : null, "not healthy");
        await RoundAsync(await HubAsync(OpenWindow(), _dev, _prd));
        Assert.Single(Agent(_dev).Orders);

        var again = await HubAsync(OpenWindow(), _dev, _prd);
        await RoundAsync(again);
        Assert.Single(Agent(_dev).Orders);
        Assert.Empty(Agent(_prd).Orders); // held back: the update failed elsewhere
        var images = again.GetRequiredService<ImageService>();
        Assert.Equal(NewDigest, images.FailedDigest(_dev.Id, "a"));
        Assert.Contains("anderswo fehlgeschlagen", images.AutoHold(_prd, images.Cached(_prd.Id)!.Stage("shop")!, DateTimeOffset.UtcNow));

        // A removed server no longer holds production back.
        images.Forget(_dev.Id);
        Assert.DoesNotContain("anderswo fehlgeschlagen", images.AutoHold(_prd, images.Cached(_prd.Id)!.Stage("shop")!, DateTimeOffset.UtcNow) ?? "");
    }

    [Fact]
    public async Task Failure_that_was_settled_later_or_on_a_removed_server_is_not_restored()
    {
        var hub = await HubAsync("03:00-05:00", _dev);
        await using (var scope = hub.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            var gone = Guid.NewGuid();
            db.ImageUpdates.AddRange(
                new ImageUpdate { ServerId = _dev.Id, Unit = "a", Result = "rolled-back", ToDigest = NewDigest },
                new ImageUpdate { ServerId = _dev.Id, Unit = "a", Result = "updated", ToDigest = NewDigest },
                new ImageUpdate { ServerId = _dev.Id, Unit = "b", Result = "rolled-back", ToDigest = NewDigest },
                new ImageUpdate { ServerId = _dev.Id, Unit = "b", Result = "skipped" },
                new ImageUpdate { ServerId = gone, Unit = "c", Result = "rolled-back", ToDigest = NewDigest });
            await db.SaveChangesAsync();
        }
        await RoundAsync(hub, () => new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        var images = hub.GetRequiredService<ImageService>();
        Assert.Null(images.FailedDigest(_dev.Id, "a"));
        Assert.Equal(NewDigest, images.FailedDigest(_dev.Id, "b"));
        await using (var scope = hub.CreateAsyncScope())
            Assert.All(scope.ServiceProvider.GetRequiredService<HubDbContext>().ImageUpdates.Where(h => h.Unit == "c").ToList(), h => Assert.Null(images.FailedDigest(h.ServerId, "c")));
    }

    [Fact]
    public async Task Compose_images_that_were_rolled_back_are_held_back_after_a_restart_of_the_hub()
    {
        var agent = Agent(_dev);
        agent.Projects.Add(Project("wiki"));
        var changes = new[] { new ComposeImageChange("app", "wiki-app", "sha256:1", NewImage, null, null), new ComposeImageChange("db", "postgres:18", "sha256:2", NewDigest, null, null) };
        agent.OnCompose = _ => new ComposeUpdateOutcome("rolled-back", changes, [], "app exited");
        await RoundAsync(await HubAsync(OpenWindow(), _dev));
        Assert.Single(agent.Orders);

        var again = await HubAsync(OpenWindow(), _dev);
        Assert.Equal([NewImage, NewDigest], again.GetRequiredService<ComposeService>().FailedImages(_dev.Id, "wiki"));

        again.GetRequiredService<ComposeService>().Forget(_dev.Id);
        Assert.Empty(again.GetRequiredService<ComposeService>().FailedImages(_dev.Id, "wiki"));
        Assert.Empty((await HubAsync(OpenWindow(), _dev)).GetRequiredService<ComposeService>().FailedImages(_dev.Id, "wiki"));
    }

    // ---- unit lists ----

    private static UnitSummary Unit(string state) => new(UnitKinds.Dockerweb, "a", null, "dev", "dockerweb@a", "enabled", "active", state, null, [], null, null);

    [Fact]
    public async Task Last_known_units_keep_the_time_they_were_read()
    {
        var cache = (await HubAsync("03:00-05:00", _dev)).GetRequiredService<UnitCache>();
        var agent = Agent(_dev);
        agent.Units = () => [Unit("running")];
        var first = await cache.GetAsync(_dev.Id, TimeSpan.Zero, default);

        // An action invalidated the list, then the agent did not answer.
        cache.Invalidate(_dev.Id);
        Assert.Equal(first.FetchedAt, cache.Get(_dev.Id)!.FetchedAt);
        agent.Units = null;
        var failed = await cache.GetAsync(_dev.Id, TimeSpan.FromMinutes(1), default);
        Assert.NotNull(failed.Error);
        Assert.Equal(first.FetchedAt, failed.LastKnownAt);
        Assert.Equal("running", Assert.Single(failed.LastKnownUnits!).State);
    }

    [Fact]
    public async Task List_read_while_an_action_started_is_read_again()
    {
        var cache = (await HubAsync("03:00-05:00", _dev)).GetRequiredService<UnitCache>();
        var agent = Agent(_dev);
        agent.Units = () =>
        {
            cache.Invalidate(_dev.Id); // the action starts while the agent's answer is on its way
            return [Unit("running")];
        };
        await cache.GetAsync(_dev.Id, TimeSpan.Zero, default);
        agent.Units = () => [Unit("stopped")];
        var next = await cache.GetAsync(_dev.Id, TimeSpan.FromMinutes(1), default);
        Assert.Equal("stopped", Assert.Single(next.Units!).State);
    }
}
