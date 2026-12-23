using System.Net;
using System.Net.Http.Json;
using System.Text;
using HostControl.Hub.Api;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HostControl.Tests;

/// <summary>The hub's side of the agents' monitors: changes, events, and what a cancelled request leaves behind.</summary>
public sealed class HubCoreMonitorTests : IAsyncLifetime
{
    private HubCoreHarness _h = null!;

    public async Task InitializeAsync() => _h = await HubCoreHarness.StartAsync();
    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    // ---- parallel changes (F50) ----

    [Fact]
    public async Task Checks_of_two_units_saved_at_the_same_moment_are_both_kept()
    {
        // The agent takes a moment, so all changes would start from the same settings.
        var normal = _h.Agent;
        _h.Agent = async (c, ct) => { await Task.Delay(30, ct); return await normal(c, ct); };
        var http = await _h.ApiAsync("alice", ApiScopes.ServersWrite, ApiScopes.ProductionControl);
        var units = new[] { "dockerweb/dev1", "dockerweb/shop", "compose/wiki" };
        var saved = await Task.WhenAll(units.Select((u, i) =>
            http.PutAsync($"servers/web1/units/{u}/monitor", Json($"{{\"mode\":\"url\",\"urls\":[\"http://127.0.0.1:{i + 1}/\"]}}"))));
        Assert.All(saved, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(units.Order(), _h.Monitor.Checks!.Select(c => c.Unit).Order());
    }

    // ---- refused input (F68) and unknown units (F69) ----

    [Fact]
    public async Task Input_the_agent_refuses_is_400_not_retry_later()
    {
        var http = await _h.ApiAsync("alice", ApiScopes.ServersWrite, ApiScopes.ProductionControl);
        var url = await http.PutAsync("servers/web1/units/dockerweb/dev1/monitor", Json("{\"mode\":\"url\",\"urls\":[\"not a url\"]}"));
        Assert.Equal(HttpStatusCode.BadRequest, url.StatusCode);
        Assert.Contains("not a url", await HubCoreHarness.ErrorOf(url));
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PutAsync("servers/web1/units/dockerweb/dev1/monitor", Json("{\"mode\":\"url\"}"))).StatusCode);
        // The agent would fail on it, which reads as "try again later".
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PutAsync("servers/web1/monitor", Json("{\"enabled\":true,\"checks\":[null]}"))).StatusCode);

        var normal = _h.Agent;
        _h.Agent = (c, ct) => c.Path == "/v1/monitor/test-mail" ? Task.FromResult(HubCoreHarness.Refuse(400, "no recipient: set mailTo first or pass one")) : normal(c, ct);
        var mail = await http.PostAsync("servers/web1/monitor/test-mail", null);
        Assert.Equal(HttpStatusCode.BadRequest, mail.StatusCode);
        _h.Agent = (_, _) => throw new HttpRequestException("connection refused");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.PostAsync("servers/web1/monitor/test-mail", null)).StatusCode);
    }

    [Fact]
    public async Task A_unit_that_does_not_exist_is_404_but_its_leftover_check_can_be_removed()
    {
        _h.Monitor = new MonitorSettings(Checks: [new MonitorCheck("compose/bagel", "http://127.0.0.1:1/"), new MonitorCheck("compose/wiki", "http://127.0.0.1:2/")]);
        var http = await _h.ApiAsync("alice", ApiScopes.UnitsRead, ApiScopes.ServersWrite, ApiScopes.ProductionControl);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("servers/web1/units/dockerweb/shpo/monitor")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PutAsync("servers/web1/units/dockerweb/shpo/monitor", Json("{\"mode\":\"containers\"}"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PutAsync("servers/web1/units/dockerweb/shpo/monitor", Json("{\"mode\":\"off\"}"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PutAsync("servers/web1/units/compose/bagel/monitor", Json("{\"mode\":\"containers\"}"))).StatusCode);
        Assert.Equal(2, _h.Monitor.Checks!.Count);
        Assert.Equal("url", (await http.GetFromJsonAsync<ApiUnitMonitor>("servers/web1/units/compose/wiki/monitor"))!.Mode);

        Assert.Equal(HttpStatusCode.OK, (await http.PutAsync("servers/web1/units/compose/bagel/monitor", Json("{\"mode\":\"off\"}"))).StatusCode);
        Assert.Equal("compose/wiki", Assert.Single(_h.Monitor.Checks!).Unit);
    }

    // ---- events (F51) ----

    private async Task ImportAsync(params MonitorEvent[] events)
    {
        await using var scope = _h.Hub.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
        await MonitorRefreshService.ImportEventsAsync(db, scope.ServiceProvider.GetRequiredService<AuditService>(), await db.Servers.SingleAsync(s => s.Name == "web1"), events);
    }

    private async Task<string[]> EventsAsync() => (await _h.DbAsync(db => db.Audit.Where(a => a.User == "monitor").OrderBy(a => a.Id).ToListAsync())).Select(a => a.Detail!).ToArray();

    [Fact]
    public async Task Events_of_a_new_event_file_are_not_skipped_when_its_counter_has_caught_up()
    {
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        await ImportAsync(new(1, at, "dockerweb/shop", "down", "old 1"), new(2, at.AddMinutes(1), "dockerweb/shop", "recovered", "old 2"));
        // The agent lost its file and has counted to 2 again before the hub looked.
        MonitorEvent[] again = [new(1, at.AddHours(1), "dockerweb/shop", "down", "new 1"), new(2, at.AddHours(1).AddMinutes(1), "dockerweb/shop", "recovered", "new 2")];
        await ImportAsync(again);
        Assert.Equal(["old 1", "old 2", "new 1", "new 2"], await EventsAsync());
        await ImportAsync(again);
        await ImportAsync([.. again, new(3, at.AddHours(1).AddMinutes(2), "dockerweb/shop", "down", "new 3")]);
        Assert.Equal(["old 1", "old 2", "new 1", "new 2", "new 3"], await EventsAsync());
    }

    [Fact]
    public async Task Events_already_in_the_log_are_not_written_again()
    {
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        MonitorEvent[] events = [new(1, at, "dockerweb/shop", "down", "a"), new(2, at.AddMinutes(1), "dockerweb/shop", "recovered", "b")];
        await ImportAsync(events);
        // A hub that died between the entries and the new id, or a server enrolled again with its old event file.
        await _h.DbAsync(async db => { (await db.Servers.SingleAsync(s => s.Name == "web1")).MonitorEventId = null; return await db.SaveChangesAsync(); });
        await ImportAsync(events);
        Assert.Equal(["a", "b"], await EventsAsync());
        Assert.Equal(2, await _h.DbAsync(async db => (await db.Servers.SingleAsync(s => s.Name == "web1")).MonitorEventId));
        await ImportAsync();
        Assert.Null(await _h.DbAsync(async db => (await db.Servers.SingleAsync(s => s.Name == "web1")).MonitorEventId));
    }

    // ---- a browser that leaves (F52) ----

    [Fact]
    public async Task A_cancelled_page_request_leaves_no_agent_error_for_everybody()
    {
        using var left = new CancellationTokenSource();
        var normal = _h.Agent;
        _h.Agent = async (c, ct) => { if (c.Method == "GET") { left.Cancel(); await Task.Delay(Timeout.Infinite, ct); } return await normal(c, ct); };
        await using var scope = _h.Hub.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var server = await sp.GetRequiredService<HubDbContext>().Servers.SingleAsync(s => s.Name == "web1");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sp.GetRequiredService<MonitorService>().GetAsync(server, left.Token));
        Assert.Null(sp.GetRequiredService<MonitorCache>().Get(server.Id));
        var (images, compose) = (sp.GetRequiredService<ImageService>(), sp.GetRequiredService<ComposeService>());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => images.GetAsync(server, sp.GetRequiredService<AgentClient>(), TimeSpan.Zero, left.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => compose.GetAsync(server, sp.GetRequiredService<AgentClient>(), TimeSpan.Zero, left.Token));
        Assert.Null(images.Cached(server.Id));
        Assert.Null(compose.Cached(server.Id));
    }

    [Fact]
    public async Task An_order_on_its_way_is_not_cut_short_by_the_browser_leaving()
    {
        // The agent may already have the order; without its answer the start would be missing in the log.
        using var left = new CancellationTokenSource();
        var normal = _h.Agent;
        _h.Agent = async (c, ct) => { left.Cancel(); await Task.Delay(50, ct); return await normal(c, ct); };
        await using var scope = _h.Hub.Services.CreateAsyncScope();
        var server = await scope.ServiceProvider.GetRequiredService<HubDbContext>().Servers.SingleAsync(s => s.Name == "web1");
        var r = await scope.ServiceProvider.GetRequiredService<AgentClient>().SendAsync(server, HttpMethod.Post, "v1/units/dockerweb/dev1/restart",
            new ActionRequest(), ProtocolJson.Default.JobInfo, left.Token);
        Assert.True(r.Ok, r.Error);
    }

    [Fact]
    public async Task An_agent_that_hangs_is_an_error_in_the_unit_list_not_an_exception()
    {
        _h.Agent = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null!; };
        var cache = _h.Hub.Services.GetRequiredService<UnitCache>();
        var snapshot = await cache.GetAsync(_h.Web1, TimeSpan.Zero, default);
        Assert.Null(snapshot.Units);
        Assert.Equal("agent did not answer in time", snapshot.Error);
    }
}
