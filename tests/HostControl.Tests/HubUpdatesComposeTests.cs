using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.Extensions.DependencyInjection;

namespace HostControl.Tests;

/// <summary>Compose updates started by the hub: what is held back, what the history says, in which order they run.</summary>
public sealed class HubUpdatesComposeTests : HubUpdatesWorld
{
    private const string OtherImage = "sha256:eeee000000000000000000000000000000000000000000000000000000000006";

    private static ComposeImageChange Change(string service, string reference, string to) => new(service, reference, "sha256:1", to, null, null);

    private static async Task<StartedComposeUpdate> StartAsync(ServiceProvider hub, Server server, string project)
    {
        await using var scope = hub.CreateAsyncScope();
        var (started, error, _) = await hub.GetRequiredService<ComposeService>().StartAsync(server, project, true, "manual", "cp", project,
            scope.ServiceProvider.GetRequiredService<AgentClient>(), default);
        Assert.True(started is not null, error);
        return started;
    }

    // ---- databases on production (F37) ----

    [Theory]
    [InlineData("postgres:18-alpine", true)]
    [InlineData("docker.io/library/postgres@sha256:abc", true)]
    [InlineData("registry.example.com:5000/library/mariadb", true)]
    [InlineData("timescale/timescaledb-ha:pg17", true)]
    [InlineData("postgis/postgis:16-3.4", true)]
    [InlineData("pgvector/pgvector:pg17", true)]
    [InlineData("bitnami/mysql:8", true)]
    [InlineData("Mongo:7", true)]
    [InlineData("mcr.microsoft.com/mssql/server:2022-latest", true)]
    [InlineData("quay.io/prometheuscommunity/postgres-exporter:latest", false)]
    [InlineData("prom/mysqld-exporter", false)]
    [InlineData("mongo-express:1", false)]
    [InlineData("postgres/backup-tool:1", false)]
    [InlineData("example/server:postgres", false)]
    [InlineData("redis:8", false)]
    [InlineData("valkey/valkey:8", false)]
    [InlineData("nginx", false)]
    public void Databases_are_recognised_by_the_repository_name(string reference, bool database) =>
        Assert.Equal(database, ComposeService.IsDatabase(reference));

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)] // switched on in the settings
    [InlineData(false, false, false)] // not production
    public async Task Nightly_run_holds_database_images_back_on_production(bool production, bool automatic, bool held)
    {
        Configure = o => o.ComposeDatabaseAutoUpdate = automatic;
        var server = production ? _prd : _dev;
        Agent(server).Projects.Add(Project("wiki", "ghcr.io/example/wiki:latest", "postgres:18-alpine", "redis:8", "postgres:18-alpine"));
        var hub = await HubAsync(OpenWindow(), server);
        await RoundAsync(hub);
        var order = Assert.Single(Agent(server).ComposeOrders);
        Assert.Equal(held ? ["postgres:18-alpine"] : null, order.HoldReferences);

        // A person's update applies everything.
        await (await StartAsync(hub, server, "wiki")).Done;
        Assert.Null(Agent(server).ComposeOrders[1].HoldReferences);
    }

    [Fact]
    public async Task Held_database_is_in_the_history_once_per_new_image()
    {
        var agent = Agent(_prd);
        agent.Projects.Add(Project("wiki", "postgres:18-alpine"));
        var to = NewImage;
        agent.OnCompose = _ => new ComposeUpdateOutcome("held", [], [], "nothing to apply", Held: [Change("db", "postgres:18-alpine", to)]);
        var hub = await HubAsync(OpenWindow(), _prd);
        await RoundAsync(hub);
        var row = Assert.Single(await HistoryAsync(hub));
        Assert.Equal(("held", "postgres:18-alpine", "db"), (row.Result, row.Reference, row.Container));
        Assert.Equal("Neues Datenbank-Image wartet auf ein Update von Hand: postgres:18-alpine (db) 1 → cccc00000000", row.Detail);
        Assert.True(Assert.Single(await AuditAsync(hub, "compose-update-done")).Success);

        await RoundAsync(hub);
        Assert.Single(agent.Orders); // once a night
        await RoundAsync(hub, () => DateTimeOffset.UtcNow.AddHours(24));
        Assert.Equal(2, agent.Orders.Count);
        Assert.Single(await HistoryAsync(hub)); // nothing new
        await RoundAsync(hub, () => DateTimeOffset.UtcNow.AddHours(1));
        Assert.Equal(2, agent.Orders.Count); // it was looked at, although no entry says so

        to = OtherImage;
        await RoundAsync(hub, () => DateTimeOffset.UtcNow.AddHours(24));
        Assert.Equal(2, (await HistoryAsync(hub)).Count);
    }

    [Fact]
    public async Task Hub_that_restarts_in_the_window_does_not_look_at_waiting_databases_again_the_same_night()
    {
        var agent = Agent(_prd);
        agent.Projects.Add(Project("wiki", "postgres:18-alpine"));
        agent.OnCompose = _ => new ComposeUpdateOutcome("held", [], [], "nothing to apply", Held: [Change("db", "postgres:18-alpine", NewImage)]);
        var hub = await HubAsync(OpenWindow(), _prd);
        await RoundAsync(hub);
        await DbAsync(hub, async db =>
        {
            foreach (var h in db.ImageUpdates) (h.StartedAt, h.FinishedAt) = (h.StartedAt.AddDays(-1), h.FinishedAt?.AddDays(-1));
            foreach (var a in db.Audit) a.At = a.At.AddDays(-1);
            await db.SaveChangesAsync();
        });
        // The next night finds the same and leaves no entry in the history; then the hub updates itself.
        await RoundAsync(await HubAsync(OpenWindow(), _prd));
        Assert.Equal(2, agent.Orders.Count);
        Assert.Single(await HistoryAsync(hub));
        await RoundAsync(await HubAsync(OpenWindow(), _prd));
        Assert.Equal(2, agent.Orders.Count);
    }

    [Fact]
    public void Text_names_what_was_applied_and_what_waits()
    {
        var o = new ComposeUpdateOutcome("updated", [Change("app", "wiki:1", OtherImage)], [], null, Held: [Change("db", "postgres:18", NewImage), Change("cron", "wiki-cron:1", NewDigest)]);
        Assert.Equal("""
            app: wiki:1 1 → eeee00000000
            Neues Datenbank-Image wartet auf ein Update von Hand: postgres:18 (db) 1 → cccc00000000
            Zurückgehalten, weil das Update hier schon einmal zurückgerollt wurde: wiki-cron:1 (cron) 1 → bbbb00000000
            """.ReplaceLineEndings("\n"), ComposeService.DetailOf(o, [NewDigest]));
        // An agent from before the list of held images names them as changes.
        Assert.Contains("wartet auf ein Update von Hand: postgres:18 (db)", ComposeService.DetailOf(new ComposeUpdateOutcome("held", [Change("db", "postgres:18", NewImage)], [], "held back")));

        var warned = new ComposeUpdateOutcome("held", [], [], "left to a person - not applied automatically; postgres:18 names the new image already", Held: [Change("db", "postgres:18", NewImage)]);
        Assert.Equal("Neues Datenbank-Image wartet auf ein Update von Hand: postgres:18 (db) 1 → cccc00000000\npostgres:18 names the new image already", ComposeService.DetailOf(warned));
    }

    [Theory]
    [InlineData("abcdef", "abcd")]
    [InlineData("a\0bc", "abc")]
    [InlineData("abc\U0001F680", "abc")] // the limit falls into the middle of a character
    [InlineData("ab\U0001F680", "ab\U0001F680")]
    [InlineData("\0", null)]
    public void Texts_of_the_history_are_cut_so_that_postgres_takes_them(string text, string? stored) =>
        Assert.Equal(stored, UpdateJobs.Cut(text, 4));

    // ---- images that were rolled back (F21) ----

    [Fact]
    public async Task Only_the_image_that_did_not_get_healthy_is_held_back_until_it_was_applied()
    {
        var agent = Agent(_dev);
        agent.Projects.Add(Project("wiki", "wiki:1", "wiki-cron:1"));
        var hub = await HubAsync(ClosedWindow(), _dev);
        var compose = hub.GetRequiredService<ComposeService>();
        ComposeImageChange[] both = [Change("app", "wiki:1", NewImage), Change("cron", "wiki-cron:1", OtherImage)];

        agent.OnCompose = _ => new ComposeUpdateOutcome("rolled-back", both, [], "app exited", FailedImages: [NewImage]);
        await (await StartAsync(hub, _dev, "wiki")).Done;
        Assert.Equal([NewImage], compose.FailedImages(_dev.Id, "wiki"));

        // The other one is applied: the bad one stays on the list.
        agent.OnCompose = _ => new ComposeUpdateOutcome("updated", [both[1]], [], null, Held: [both[0]]);
        await (await StartAsync(hub, _dev, "wiki")).Done;
        Assert.Equal([NewImage], compose.FailedImages(_dev.Id, "wiki"));

        // A second bad one is added to it. An agent that cannot tell which: all.
        agent.OnCompose = _ => new ComposeUpdateOutcome("rollback-failed", [Change("cron", "wiki-cron:1", NewDigest)], [], "cron exited");
        await (await StartAsync(hub, _dev, "wiki")).Done;
        Assert.Equal([NewImage, NewDigest], compose.FailedImages(_dev.Id, "wiki"));
        var last = (await AuditAsync(hub, "compose-update-done"))[^1];
        Assert.False(last.Success);
        Assert.Contains("rollback-failed: cron exited", last.Detail);

        agent.OnCompose = _ => new ComposeUpdateOutcome("updated", [both[0]], [], null);
        await (await StartAsync(hub, _dev, "wiki")).Done;
        Assert.Equal([NewDigest], compose.FailedImages(_dev.Id, "wiki"));
    }

    [Fact]
    public async Task Failure_that_is_not_the_images_holds_nothing_back()
    {
        var agent = Agent(_dev);
        agent.Projects.Add(Project("wiki", "wiki:1"));
        agent.OnCompose = _ => new ComposeUpdateOutcome("failed", [Change("app", "wiki:1", NewImage)], ["pull: timeout"], null);
        var hub = await HubAsync(ClosedWindow(), _dev);
        await (await StartAsync(hub, _dev, "wiki")).Done;
        Assert.Empty(hub.GetRequiredService<ComposeService>().FailedImages(_dev.Id, "wiki"));
    }

    // ---- order (F80, F49) and lists (F83, F91) ----

    [Fact]
    public async Task List_updates_the_project_of_the_hub_last()
    {
        var agent = Agent(_dev);
        agent.Projects.AddRange([Project("hostcontrol", "ghcr.io/example/hostcontrol:latest"), Project("wiki"), Project("zeta")]);
        var hub = await HubAsync(ClosedWindow(), _dev);
        await RoundAsync(hub);
        await hub.GetRequiredService<ComposeService>().UpdateAllAsync(_dev, ["hostcontrol", "zeta", "wiki"], "manual", "cp").WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(["compose/zeta/compose-update", "compose/wiki/compose-update", "compose/hostcontrol/compose-update"], agent.Orders);
    }

    [Fact]
    public async Task Nightly_run_updates_the_hub_only_after_all_other_servers()
    {
        // The hub runs on dev1, whose turn comes first; web1 still has work then.
        Agent(_dev).Projects.AddRange([Project("hostcontrol", "ghcr.io/example/hostcontrol:latest"), Project("zeta")]);
        Agent(_prd).Projects.Add(Project("shop"));
        Agent(_dev).OnCompose = name =>
        {
            if (name == "hostcontrol") Assert.Equal(["compose/shop/compose-update"], Agent(_prd).Orders);
            return new ComposeUpdateOutcome("current", [], [], null);
        };
        await RoundAsync(await HubAsync(OpenWindow(), _dev, _prd));
        Assert.Equal(["compose/zeta/compose-update", "compose/hostcontrol/compose-update"], Agent(_dev).Orders);
        Assert.Single(Agent(_prd).Orders);
    }

    [Fact]
    public async Task Second_list_leaves_out_what_waits_and_a_refused_update_leaves_an_entry()
    {
        var agent = Agent(_dev);
        agent.Projects.AddRange([Project("one"), Project("two")]);
        agent.Busy = true;
        var hub = await HubAsync(ClosedWindow(), _dev);
        var compose = hub.GetRequiredService<ComposeService>();
        var first = compose.UpdateAllAsync(_dev, ["one", "two"], "manual", "cp");
        await UntilAsync(() => compose.IsRunning(_dev.Id, "one") && !compose.IsQueued(_dev.Id, "one"), "the first project");
        Assert.True(compose.IsQueued(_dev.Id, "two"));
        var second = compose.UpdateAllAsync(_dev, ["one", "two"], "manual", "cp");
        await UntilAsync(async () => (await HistoryAsync(hub)).Count == 1, "the entry of the first project");
        agent.Refuses = (409, "a job of this project is running");
        agent.Busy = false;
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal([("one", "current"), ("two", "skipped")], (await HistoryAsync(hub)).Select(r => (r.Unit, r.Result)));
        Assert.Contains("a job of this project is running", (await HistoryAsync(hub))[1].Detail);
    }

    // ---- the database does not answer (F42) ----

    [Fact]
    public async Task Result_is_recorded_although_the_database_was_away()
    {
        // The hub's own project: its database is recreated during the update.
        var agent = Agent(_dev);
        agent.Projects.Add(Project("hostcontrol"));
        agent.Busy = true;
        var hub = await HubAsync(ClosedWindow(), _dev);
        var started = await StartAsync(hub, _dev, "hostcontrol");
        DatabaseDown = true;
        await Task.Delay(100);
        agent.Busy = false;
        await Task.Delay(100);
        DatabaseDown = false;
        await started.Done.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("current", Assert.Single(await HistoryAsync(hub)).Result);
        Assert.Single(await AuditAsync(hub, "compose-update-done"));
        // The agent's own limits add up to about two hours.
        Assert.True(new ComposeService(null!, null!, null!, null!, null!).JobTimeout > TimeSpan.FromMinutes(125));
    }
}
