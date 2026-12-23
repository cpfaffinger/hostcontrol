using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using HostControl.Hub.Api;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace HostControl.Tests;

/// <summary>What the API accepts, what it answers when something is wrong, and what it asks production:control for.</summary>
public sealed class HubCoreApiTests : IAsyncLifetime
{
    private HubCoreHarness _h = null!;

    public async Task InitializeAsync() => _h = await HubCoreHarness.StartAsync();
    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
    private static Task<string> ErrorOf(HttpResponseMessage r) => HubCoreHarness.ErrorOf(r);
    private Task<Server> ServerAsync(string name = "web1") => _h.DbAsync(db => db.Servers.AsNoTracking().SingleAsync(s => s.Name == name));

    private Task MarkProductionAsync() => _h.DbAsync(async db =>
    {
        (await db.Servers.SingleAsync(s => s.Name == "web1")).Production = true;
        return await db.SaveChangesAsync();
    });

    // ---- errors (F70) ----

    [Fact]
    public async Task Every_error_is_json_and_says_what_is_wrong()
    {
        var http = await _h.ApiAsync("alice", [.. ApiScopes.AllowedFor(Roles.Admin)]);

        var unknown = await http.GetAsync("nope");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Contains("/api/v1/nope", await ErrorOf(unknown));

        var method = await http.PatchAsync("servers/web1", Json("{}"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, method.StatusCode);
        Assert.Contains("GET", await ErrorOf(method));

        var malformed = await http.PutAsync("servers/web1/production", Json("{\"production\": tru"));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Contains("JSON", await ErrorOf(malformed));

        var text = await http.PutAsync("servers/web1/production", new StringContent("production=true", Encoding.UTF8, "text/plain"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, text.StatusCode);
        Assert.Contains("application/json", await ErrorOf(text));

        var parameter = await http.GetAsync("units?maxAge=soon");
        Assert.Equal(HttpStatusCode.BadRequest, parameter.StatusCode);
        Assert.Contains("maxAge", await ErrorOf(parameter));

        var type = await http.PutAsync("servers/web1/production", Json("{\"production\": \"yes\"}"));
        Assert.Equal(HttpStatusCode.BadRequest, type.StatusCode);
        var error = await ErrorOf(type);
        Assert.Contains("production", error);
        Assert.DoesNotContain("HostControl.", error); // no .NET type names

        var none = await http.PutAsync("servers/web1/production", null);
        Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        Assert.Contains("body", await ErrorOf(none));
    }

    // ---- request bodies (F62) ----

    [Fact]
    public async Task A_misspelled_or_missing_field_does_not_unmark_a_production_server()
    {
        await MarkProductionAsync();
        var http = await _h.ApiAsync("alice", ApiScopes.ServersRead, ApiScopes.ServersWrite, ApiScopes.ProductionControl);

        var misspelled = await http.PutAsync("servers/web1/production", Json("{\"produktion\": true}"));
        Assert.Equal(HttpStatusCode.BadRequest, misspelled.StatusCode);
        Assert.Contains("produktion", await ErrorOf(misspelled));
        var empty = await http.PutAsync("servers/web1/production", Json("{}"));
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Contains("production", await ErrorOf(empty));
        Assert.True((await ServerAsync()).Production);

        Assert.Equal(HttpStatusCode.OK, (await http.PutAsync("servers/web1/production", Json("{\"production\": false}"))).StatusCode);
        Assert.False((await ServerAsync()).Production);
    }

    [Fact]
    public async Task The_whole_monitor_answer_sent_back_does_not_switch_the_monitor_off()
    {
        _h.Monitor = new MonitorSettings(Enabled: true, MailTo: ["ops@example.com"], Checks: [new MonitorCheck("dockerweb/dev1", "http://127.0.0.1:1/")]);
        var http = await _h.ApiAsync("alice", ApiScopes.ServersRead, ApiScopes.ServersWrite, ApiScopes.ProductionControl);
        var answer = await http.GetStringAsync("servers/web1/monitor");

        var whole = await http.PutAsync("servers/web1/monitor", Json(answer));
        Assert.Equal(HttpStatusCode.BadRequest, whole.StatusCode);
        Assert.True(_h.Monitor.Enabled);
        var without = await http.PutAsync("servers/web1/monitor", Json("{\"intervalSeconds\": 120}"));
        Assert.Equal(HttpStatusCode.BadRequest, without.StatusCode);
        Assert.Contains("enabled", await ErrorOf(without));
        var nested = await http.PutAsync("servers/web1/monitor", Json("{\"enabled\": true, \"checks\": [{\"unit\": \"dockerweb/dev1\", \"adress\": \"x\"}]}"));
        Assert.Equal(HttpStatusCode.BadRequest, nested.StatusCode);
        Assert.Contains("adress", await ErrorOf(nested));
        Assert.Single(_h.Monitor.Checks!);

        // The way the guide describes: change the settings part and send it back.
        var settings = JsonDocument.Parse(answer).RootElement.GetProperty("settings").GetRawText();
        Assert.Equal(HttpStatusCode.OK, (await http.PutAsync("servers/web1/monitor", Json(settings))).StatusCode);
        Assert.Single(_h.Monitor.Checks!);
    }

    [Fact]
    public async Task Bodies_of_the_guide_still_work()
    {
        var http = await _h.ApiAsync("alice", [.. ApiScopes.AllowedFor(Roles.Admin)]);
        const string shop = "servers/web1/units/dockerweb/shop";
        Assert.Equal(HttpStatusCode.Accepted, (await http.PostAsync("servers/web1/units/dockerweb/dev1/restart", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await http.PostAsync("servers/web1/units/dockerweb/dev1/start", Json("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await http.PostAsync(shop + "/restart", Json("{\"confirm\": \"shop\"}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await http.PostAsync("servers/web1/units/dockerweb/dev1/backups/1/save", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PutAsync(shop + "/monitor", Json("{\"mode\": \"url\", \"urls\": [\"http://127.0.0.1:28001/health.php\"]}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsync("servers", Json("{\"name\": \"web2\", \"agentUrl\": \"https://web2-agent.example.com\"}"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PutAsync("servers/web2/agent-url", Json("{\"agentUrl\": \"https://web3-agent.example.com\"}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsync("users", Json("{\"name\": \"nina\"}"))).StatusCode);

        // A misspelled confirmation is an error, not "no confirmation".
        var typo = await http.PostAsync(shop + "/stop", Json("{\"confrim\": \"shop\"}"));
        Assert.Equal(HttpStatusCode.BadRequest, typo.StatusCode);
        Assert.Contains("confrim", await ErrorOf(typo));
    }

    // ---- production (F60, F61, F67) ----

    [Fact]
    public async Task Write_preset_cannot_make_admins()
    {
        Assert.DoesNotContain(ApiScopes.UsersWrite, ApiScopes.WritePreset(Roles.Admin));
        Assert.Contains(ApiScopes.UsersWrite, ApiScopes.AllowedFor(Roles.Admin));

        var http = await _h.ApiAsync("alice", ApiScopes.UsersRead, ApiScopes.UsersWrite);
        foreach (var body in new[] { "{\"name\":\"eve\",\"role\":\"admin\"}", "{\"name\":\"eve\",\"role\":\"operator\"}", "{\"name\":\"alice\"}", "{\"name\":\"olga\"}" })
        {
            var r = await http.PostAsync("users", Json(body));
            Assert.True(r.StatusCode == HttpStatusCode.Forbidden, $"{body}: {(int)r.StatusCode}");
            Assert.Contains("production:control", await ErrorOf(r));
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PutAsync("users/vic/role", Json("{\"role\":\"operator\"}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PutAsync("users/olga/role", Json("{\"role\":\"admin\"}"))).StatusCode);
        Assert.Equal(0, await _h.DbAsync(db => db.InviteCodes.CountAsync()));
        Assert.Null(await _h.DbAsync(db => db.Users.FirstOrDefaultAsync(u => u.UserName == "eve")));

        // Viewers and taking rights away stay possible.
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsync("users", Json("{\"name\":\"eve\"}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsync("users", Json("{\"name\":\"vic\"}"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PutAsync("users/bob/role", Json("{\"role\":\"operator\"}"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PutAsync("users/olga/role", Json("{\"role\":\"viewer\"}"))).StatusCode);

        var full = await _h.ApiAsync("alice", ApiScopes.UsersWrite, ApiScopes.ProductionControl);
        Assert.Equal(HttpStatusCode.OK, (await full.PutAsync("users/olga/role", Json("{\"role\":\"admin\"}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await full.PostAsync("users", Json("{\"name\":\"alice\"}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await full.PostAsync("users", Json("{\"name\":\"max\",\"role\":\"admin\"}"))).StatusCode);
    }

    [Fact]
    public async Task Compose_check_on_production_needs_the_scope_and_the_confirmation()
    {
        const string check = "servers/web1/units/compose/wiki/compose-update?check=true";
        var plain = await _h.ApiAsync("olga", ApiScopes.UnitsControl);
        Assert.Equal(HttpStatusCode.Accepted, (await plain.PostAsync(check, null)).StatusCode);

        await MarkProductionAsync();
        var orders = _h.Calls.Count(c => c.Method == "POST");
        var refused = await plain.PostAsync(check, Json("{\"confirm\": \"wiki\"}"));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("production:control", await ErrorOf(refused));
        var full = await _h.ApiAsync("olga", ApiScopes.UnitsControl, ApiScopes.ProductionControl);
        Assert.Equal((HttpStatusCode)428, (await full.PostAsync(check, null)).StatusCode);
        Assert.Equal(orders, _h.Calls.Count(c => c.Method == "POST"));
    }

    [Fact]
    public async Task Monitoring_of_production_units_and_removing_a_production_server_need_the_scope()
    {
        _h.Monitor = new MonitorSettings(Enabled: true, MailTo: ["ops@example.com"]);
        var plain = await _h.ApiAsync("alice", ApiScopes.ServersRead, ApiScopes.ServersWrite, ApiScopes.UnitsRead);
        var full = await _h.ApiAsync("alice", ApiScopes.ServersWrite, ApiScopes.ProductionControl);

        // shop is a prd stage on a server without the mark; the server-wide settings apply to it too.
        Assert.Equal(HttpStatusCode.OK, (await plain.PutAsync("servers/web1/units/dockerweb/dev1/monitor", Json("{\"mode\":\"off\"}"))).StatusCode);
        var prd = await plain.PutAsync("servers/web1/units/dockerweb/shop/monitor", Json("{\"mode\":\"off\"}"));
        Assert.Equal(HttpStatusCode.Forbidden, prd.StatusCode);
        Assert.Contains("production:control", await ErrorOf(prd));
        var all = await plain.PutAsync("servers/web1/monitor", Json("{\"enabled\":false}"));
        Assert.Equal(HttpStatusCode.Forbidden, all.StatusCode);
        Assert.Contains("dockerweb/shop", await ErrorOf(all));

        await MarkProductionAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.PutAsync("servers/web1/units/dockerweb/dev1/monitor", Json("{\"mode\":\"containers\"}"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.PutAsync("servers/web1/monitor", Json("{\"enabled\":false}"))).StatusCode);
        Assert.True(_h.Monitor.Enabled);
        var delete = await plain.DeleteAsync("servers/web1?confirm=web1");
        Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
        Assert.Contains("production:control", await ErrorOf(delete));

        Assert.Equal(HttpStatusCode.OK, (await full.PutAsync("servers/web1/units/dockerweb/shop/monitor", Json("{\"mode\":\"off\"}"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await full.PutAsync("servers/web1/monitor", Json("{\"enabled\":false}"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await full.DeleteAsync("servers/web1?confirm=web1")).StatusCode);
    }

    // ---- answers that are not the agent's (F63) ----

    [Theory]
    [InlineData(404)]
    [InlineData(403)]
    [InlineData(409)]
    public async Task Status_of_a_proxy_is_not_taken_for_the_agents_own(int status)
    {
        var http = await _h.ApiAsync("vic", ApiScopes.UnitsRead);
        _h.Agent = (_, _) => Task.FromResult(new HubCoreHarness.Answer(status, "<html>nginx</html>", Signed: false));
        var proxy = await http.GetAsync("servers/web1/units/dockerweb/shop");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, proxy.StatusCode);
        Assert.Contains(status.ToString(), await ErrorOf(proxy));

        await using var scope = _h.Hub.Services.CreateAsyncScope();
        var r = await scope.ServiceProvider.GetRequiredService<AgentClient>().GetAsync(await ServerAsync(), "v1/jobs/x", ProtocolJson.Default.JobInfo, default);
        Assert.Equal((false, 502), (r.Ok, r.Status));

        // Signed by the agent, the status counts.
        _h.Agent = (_, _) => Task.FromResult(HubCoreHarness.Refuse(status, "agent says no"));
        var own = await http.GetAsync("servers/web1/units/dockerweb/shop");
        Assert.Equal(status, (int)own.StatusCode);
        Assert.Equal("agent says no", await ErrorOf(own));
    }

    // ---- backups (F82) ----

    [Fact]
    public async Task Save_with_overwrite_false_keeps_a_filled_slot()
    {
        var http = await _h.ApiAsync("olga", ApiScopes.BackupsWrite);
        const string slots = "servers/web1/units/dockerweb/dev1/backups/";
        var filled = await http.PostAsync(slots + "3/save", Json("{\"overwrite\": false}"));
        Assert.Equal(HttpStatusCode.Conflict, filled.StatusCode);
        Assert.Contains("slot 3", await ErrorOf(filled));
        Assert.DoesNotContain(_h.Calls, c => c.Method == "POST");

        Assert.Equal(HttpStatusCode.Accepted, (await http.PostAsync(slots + "4/save", Json("{\"overwrite\": false}"))).StatusCode);
        Assert.Contains("\"overwrite\":false", _h.Calls.Last(c => c.Method == "POST").Body);
        // Left out, saving replaces the slot as before.
        Assert.Equal(HttpStatusCode.Accepted, (await http.PostAsync(slots + "3/save", null)).StatusCode);

        // The agent has the last word: it answers 409 when the slot was filled meanwhile.
        var normal = _h.Agent;
        _h.Agent = (c, ct) => c.Method == "POST" ? Task.FromResult(HubCoreHarness.Refuse(409, "slot 5 holds a backup")) : normal(c, ct);
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsync(slots + "5/save", Json("{\"overwrite\": false}"))).StatusCode);
    }

    [Fact]
    public async Task The_openapi_document_names_the_errors_of_unreadable_input()
    {
        var doc = await new HttpClient().GetFromJsonAsync<JsonElement>(_h.Base + "/api/v1/openapi.json");
        var bodies = 0;
        foreach (var op in doc.GetProperty("paths").EnumerateObject().SelectMany(p => p.Value.EnumerateObject()).Select(o => o.Value))
        {
            var id = op.GetProperty("operationId").GetString();
            var answers = op.GetProperty("responses");
            var body = op.TryGetProperty("requestBody", out _);
            var number = op.TryGetProperty("parameters", out var parameters) && parameters.EnumerateArray().Any(p =>
                p.GetProperty("in").GetString() == "query" && p.GetProperty("schema").GetProperty("type").ToString() != "string");
            if (body) bodies++;
            Assert.True(!body && !number || answers.TryGetProperty("400", out _), $"{id}: 400 is missing");
            Assert.True(!body || answers.TryGetProperty("415", out _), $"{id}: 415 is missing");
        }
        Assert.True(bodies >= 12, $"only {bodies} operations with a body");
    }

    // ---- waiting and paging (F74, F77) ----

    [Fact]
    public async Task Waits_stay_below_the_proxy_timeout_and_the_guide_names_the_paging()
    {
        var doc = await new HttpClient().GetFromJsonAsync<JsonElement>(_h.Base + "/api/v1/openapi.json");
        var update = doc.GetProperty("paths").GetProperty("/api/v1/servers/{server}/agent/update").GetProperty("post");
        var wait = update.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "wait").GetProperty("schema");
        Assert.Equal(60, wait.GetProperty("maximum").GetInt32());

        var guide = await new HttpClient().GetStringAsync(_h.Base + "/api/v1/guide.md");
        Assert.DoesNotContain("Lists are never paged", guide);
        Assert.Contains("before=", guide[guide.IndexOf("## Audit log", StringComparison.Ordinal)..]);
        foreach (var word in new[] { "\"overwrite\": false", "rollback-failed", "`running`", "Datenbank-Images in Produktion automatisch aktualisieren",
                     "`update-failure-mail`", "starts the old image again", "no rollback image" })
            Assert.Contains(word, guide);
    }
}
