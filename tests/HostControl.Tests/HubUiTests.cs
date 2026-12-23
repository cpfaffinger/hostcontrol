using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.Extensions.DependencyInjection;

namespace HostControl.Tests;

/// <summary>What the pages of the hub show and order, rendered for real (see <see cref="HubUiHost"/>).</summary>
public sealed class HubUiTests : IAsyncLifetime
{
    private HubUiHost _hub = null!;

    public async Task InitializeAsync() => _hub = await HubUiHost.StartAsync();

    public async Task DisposeAsync() => await _hub.DisposeAsync();

    private static string UnitPage(Server s, string kind, string name) => $"/Units/{s.Id}/{kind}/{name}";

    private static StageImage Image(string stage, string? digest = HubUiHost.OldDigest, string? reference = HubUiHost.Ref, string profile = "dev") =>
        new(stage, "web_" + stage, reference, "sha256:1", digest, "8.5.13-1", DateTimeOffset.UtcNow.AddDays(-14), true, null, "running", profile);

    private static ComposeProjectImages Images(string project, string state = "running", bool outdated = false) =>
        new(project, state, true, [new ComposeServiceImage("app", project + "-app-1", "running", "postgres:18", "sha256:1", "sha256:1", outdated, false, null)]);

    private Task HistoryAsync(Server s, string kind, string unit, string result, string? detail = null) => _hub.DbAsync(async db =>
    {
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        db.ImageUpdates.Add(new ImageUpdate
        {
            ServerId = s.Id, Server = s.Name, Kind = kind, Unit = unit, Result = result, Trigger = "auto", User = "auto", Detail = detail,
            StartedAt = at, FinishedAt = result == "running" ? null : at.AddMinutes(1),
        });
        await db.SaveChangesAsync();
    });

    /// <summary>The part of the page between a marker and the end of the element's section.</summary>
    private static string Section(string page, string id) => Regex.Match(page, $"<section[^>]*id=\"{id}\".*?</section>", RegexOptions.Singleline).Value;

    /// <summary>Text of the badge in a card's title row.</summary>
    private static (string Tone, string Text) TitleBadge(string section)
    {
        var m = Regex.Match(section, "card-title-row.*?<span class=\"badge ([^\"]*)\"><span class=\"dot\"></span>([^<]*)</span>", RegexOptions.Singleline);
        return (m.Groups[1].Value.Trim(), m.Groups[2].Value.Trim());
    }

    // ---- unit page: jobs ----

    private async Task<(HttpStatusCode Status, JsonElement Body)> PollAsync(Server s, string kind, string name, string job)
    {
        var r = await _hub.SendAsync(HttpMethod.Get, $"{UnitPage(s, kind, name)}?handler=Job&id={job}");
        return (r.StatusCode, JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement);
    }

    [Fact]
    public async Task Job_poll_tells_a_silent_agent_from_a_job_that_is_gone()
    {
        var (web1, agent) = await _hub.AddServerAsync("web1");
        agent.Stage("shop");
        var job = agent.Job(UnitKinds.Dockerweb, "shop", "restart");

        agent.Broken[$"v1/jobs/{job.Id}"] = (500, "docker is busy");
        // 503, not 502: Cloudflare replaces a 502 with its own page, and the script loses the JSON.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await PollAsync(web1, UnitKinds.Dockerweb, "shop", job.Id)).Status);
        agent.Broken.Clear();
        agent.Down = true;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await PollAsync(web1, UnitKinds.Dockerweb, "shop", job.Id)).Status);
        agent.Down = false;
        Assert.Equal("running", (await PollAsync(web1, UnitKinds.Dockerweb, "shop", job.Id)).Body.GetProperty("state").GetString());
        agent.Jobs.Clear(); // the agent restarted
        Assert.Equal(HttpStatusCode.NotFound, (await PollAsync(web1, UnitKinds.Dockerweb, "shop", job.Id)).Status);
    }

    [Fact]
    public async Task Looking_at_an_old_finished_job_writes_nothing_into_the_audit_log()
    {
        // An old ?job= address opened after a hub restart: the follower of the hub that started the job has written the result.
        var (web1, agent) = await _hub.AddServerAsync("web1");
        agent.Stage("shop");
        var job = agent.Job(UnitKinds.Dockerweb, "shop", "backup-restore 0", JobStates.Failed, 1, "no space left\n");

        var (status, body) = await PollAsync(web1, UnitKinds.Dockerweb, "shop", job.Id);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("failed", body.GetProperty("state").GetString());
        Assert.Empty(await _hub.AuditAsync());
    }

    [Theory]
    [InlineData("partial", "warn", "teilweise")]
    [InlineData("pending", "warn", "neues Image bereit")]
    [InlineData("rollback-failed", "bad", "Rollback fehlgeschlagen")]
    [InlineData("held", "neutral", "zurückgehalten")]
    [InlineData("current", "neutral", "war aktuell")]
    public async Task Job_poll_of_an_update_carries_its_result_instead_of_the_marker_line(string result, string tone, string text)
    {
        var (web1, agent) = await _hub.AddServerAsync("web1");
        agent.Project("wiki");
        var outcome = new ComposeUpdateOutcome(result, [new ComposeImageChange("app", "wiki:3", "sha256:1", "sha256:2", "3.0", "3.1")], ["pull: db: timeout"], "a note");
        var job = agent.Job(UnitKinds.Compose, "wiki", "compose-update", JobStates.Failed, 1,
            "$ docker compose pull\n[hostcontrol] new images: app\n" + ComposeUpdateOutcome.Marker + JsonSerializer.Serialize(outcome, ProtocolJson.Default.ComposeUpdateOutcome) + "\n");

        var (_, body) = await PollAsync(web1, UnitKinds.Compose, "wiki", job.Id);
        Assert.Equal("$ docker compose pull\n[hostcontrol] new images: app\n", body.GetProperty("output").GetString());
        var shown = body.GetProperty("result");
        Assert.Equal((tone, text), (shown.GetProperty("tone").GetString(), shown.GetProperty("text").GetString()));
        Assert.Contains("pull: db: timeout", shown.GetProperty("detail").GetString());
        Assert.Matches(@"wiki:3 .*3\.0 → 3\.1", shown.GetProperty("detail").GetString()); // the exact wording belongs to ComposeService
    }

    [Fact]
    public async Task Job_poll_of_an_image_update_carries_its_result_and_other_jobs_have_none()
    {
        var (web1, agent) = await _hub.AddServerAsync("web1");
        agent.Stage("shop");
        var outcome = new ImageUpdateOutcome("rolled-back", HubUiHost.Ref, "8.5.13-1", null, "8.5.14-1", null, "web_shop is unhealthy");
        var update = agent.Job(UnitKinds.Dockerweb, "shop", "image-update", JobStates.Failed, 1,
            "pulling\n" + ImageUpdateOutcome.Marker + JsonSerializer.Serialize(outcome, ProtocolJson.Default.ImageUpdateOutcome));
        var body = (await PollAsync(web1, UnitKinds.Dockerweb, "shop", update.Id)).Body;
        Assert.DoesNotContain("hostcontrol-result", body.GetProperty("output").GetString());
        Assert.Equal("zurückgerollt", body.GetProperty("result").GetProperty("text").GetString());
        Assert.Equal("web_shop is unhealthy", body.GetProperty("result").GetProperty("detail").GetString());

        var restart = agent.Job(UnitKinds.Dockerweb, "shop", "restart", JobStates.Succeeded, 0, "done\n");
        body = (await PollAsync(web1, UnitKinds.Dockerweb, "shop", restart.Id)).Body;
        Assert.Equal(JsonValueKind.Null, body.GetProperty("result").ValueKind);
        Assert.Equal("done\n", body.GetProperty("output").GetString());
    }

    [Fact]
    public async Task Job_poll_says_when_the_hub_has_not_recorded_the_update_yet()
    {
        // The page reloads itself after a job; before the history entry is written it would show the update as still running.
        var (web1, agent) = await _hub.AddServerAsync("web1");
        agent.Stage("shop");
        agent.Stages.Add(Image("shop"));
        _hub.Services.GetRequiredService<ImageService>().PollInterval = TimeSpan.FromMilliseconds(700);
        var r = await _hub.PostAsync(UnitPage(web1, UnitKinds.Dockerweb, "shop"), "ImageUpdate", []);
        var id = Regex.Match(r.Headers.Location!.ToString(), "job=([0-9a-f]{32})").Groups[1].Value;
        agent.Jobs[id] = agent.Jobs[id] with { State = JobStates.Succeeded, ExitCode = 0, FinishedAt = DateTimeOffset.UtcNow };

        Assert.False((await PollAsync(web1, UnitKinds.Dockerweb, "shop", id)).Body.GetProperty("settled").GetBoolean());
        await Eventually(async () => (await PollAsync(web1, UnitKinds.Dockerweb, "shop", id)).Body.GetProperty("settled").GetBoolean());
        Assert.DoesNotContain("wird aktualisiert", await _hub.GetAsync(UnitPage(web1, UnitKinds.Dockerweb, "shop")));
    }

    [Fact]
    public async Task Page_loaded_again_after_a_job_reads_the_update_cards_again()
    {
        // The image and compose lists are kept for a minute: after "Stoppen" the page would still offer the update of a running unit.
        var (web1, agent) = await _hub.AddServerAsync("dev1");
        agent.Project("wiki");
        agent.Projects.Add(Images("wiki"));
        agent.Stage("shop");
        agent.Stages.Add(Image("shop"));
        var (wiki, shop) = (UnitPage(web1, UnitKinds.Compose, "wiki"), UnitPage(web1, UnitKinds.Dockerweb, "shop"));
        Assert.Contains("handler=ComposeUpdate", await _hub.GetAsync(wiki));
        Assert.Contains("handler=ImageUpdate", await _hub.GetAsync(shop));

        agent.Projects[0] = Images("wiki", "stopped");
        agent.Stages[0] = agent.Stages[0] with { State = "exited" };
        var job = new string('a', 32);
        Assert.Contains("handler=ComposeUpdate", await _hub.GetAsync($"{wiki}?job={job}")); // the job has only started
        Assert.DoesNotContain("handler=ComposeUpdate", await _hub.GetAsync($"{wiki}?job={job}&done=1"));
        Assert.DoesNotContain("handler=ImageUpdate", await _hub.GetAsync($"{shop}?job={job}&done=open"));
    }

    private static async Task Eventually(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await condition()) return;
            await Task.Delay(25);
        }
        Assert.Fail("did not happen in time");
    }

    // ---- unit page: actions ----

    [Theory]
    [InlineData("missing", "active", false)] // docker compose down by hand: the monitor starts it again unless the service is stopped
    [InlineData("stopped", "active", false)]
    [InlineData("missing", "inactive", true)]
    [InlineData("stopped", "failed", true)]
    [InlineData("running", "inactive", false)]
    public async Task Stop_is_offered_while_the_systemd_service_is_active(string state, string active, bool disabled)
    {
        var (web1, agent) = await _hub.AddServerAsync("web1");
        agent.Project("wiki", state, active);
        var page = await _hub.GetAsync(UnitPage(web1, UnitKinds.Compose, "wiki"));
        var button = Regex.Match(page, "name=\"action\" value=\"stop\".*?<button([^>]*)>", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("btn danger", button);
        Assert.Equal(disabled, button.Contains("disabled", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unmanaged_unit_whose_service_failed_is_not_said_to_be_unwatched()
    {
        var (web1, agent) = await _hub.AddServerAsync("web1");
        agent.Project("wiki", "running", "failed");
        agent.Project("chat", "running", "inactive");
        Assert.DoesNotContain("lässt die Unit deshalb in Ruhe", await _hub.GetAsync(UnitPage(web1, UnitKinds.Compose, "wiki")));
        Assert.Contains("lässt die Unit deshalb in Ruhe", await _hub.GetAsync(UnitPage(web1, UnitKinds.Compose, "chat")));
        await _hub.LoadUnitsAsync(web1);
        var overview = await _hub.GetAsync("/");
        Assert.Contains("docker-compose@chat ist inactive: nicht überwacht", overview);
        Assert.DoesNotContain("docker-compose@wiki ist failed: nicht überwacht", overview);
    }

    // ---- unit page: backups ----

    private List<ActionRequest> Saves(HubUiAgent agent) => agent.Orders.Where(o => o.Path.EndsWith("/save", StringComparison.Ordinal))
        .Select(o => JsonSerializer.Deserialize(o.Body, ProtocolJson.Default.ActionRequest)!).ToList();

    [Theory]
    [InlineData(true, "dev")]
    [InlineData(false, "prd")]
    public async Task Overwriting_a_backup_of_a_production_unit_needs_its_name(bool productionServer, string profile)
    {
        var (web1, agent) = await _hub.AddServerAsync("web1", productionServer);
        agent.Stage("shop", profile, backups: [0]);
        var page = UnitPage(web1, UnitKinds.Dockerweb, "shop");
        Dictionary<string, string> form = new() { ["slot"] = "0", ["op"] = "save", ["overwrite"] = "true" };

        Assert.Contains("zur Bestätigung den Unit-Namen", await _hub.SubmitAsync(page, "Backup", form));
        Assert.Contains("zur Bestätigung den Unit-Namen", await _hub.SubmitAsync(page, "Backup", new(form) { ["confirm"] = "other" }));
        Assert.Empty(agent.Orders);

        await _hub.SubmitAsync(page, "Backup", new(form) { ["confirm"] = "shop" });
        Assert.True(Assert.Single(Saves(agent)).Overwrite);
    }

    [Fact]
    public async Task Overwriting_a_backup_asks_first_and_a_new_backup_never_overwrites_one()
    {
        var (web1, agent) = await _hub.AddServerAsync("dev1");
        agent.Stage("shop", backups: [0]);
        var page = UnitPage(web1, UnitKinds.Dockerweb, "shop");
        var backups = Section(await _hub.GetAsync(page), "backups");
        var forms = Regex.Matches(backups, "<form[^>]*>.*?</form>", RegexOptions.Singleline).Select(m => m.Value).Where(f => f.Contains("value=\"save\"")).ToList();
        Assert.Equal(2, forms.Count);
        Assert.Contains("name=\"overwrite\" value=\"false\"", forms[0]); // Neues Backup
        Assert.Contains("name=\"overwrite\" value=\"true\"", forms[1]);
        Assert.Matches("class=\"[^\"]*confirm-form[^\"]*\" data-confirm=\"Backup 0 ", forms[1]);

        // "Neues Backup (Platz 1)" from a second tab, after the first one has filled the slot.
        agent.Units[0] = agent.Units[0] with { Backups = [.. agent.Units[0].Backups, new BackupInfo(1, DateTimeOffset.UtcNow, 1, true, true)] };
        var shown = await _hub.SubmitAsync(page, "Backup", new() { ["slot"] = "1", ["op"] = "save", ["overwrite"] = "false" });
        Assert.Contains("Platz 1 ist inzwischen belegt", shown);
        Assert.Contains("Neues Backup (Platz 2)", shown);
        Assert.False(Assert.Single(Saves(agent)).Overwrite);

        await _hub.SubmitAsync(page, "Backup", new() { ["slot"] = "0", ["op"] = "save", ["overwrite"] = "true" });
        Assert.True(Saves(agent)[1].Overwrite);
        Assert.Contains(agent.Jobs.Values, j => j.Action == "backup-save 0");
    }

    [Fact]
    public async Task A_page_from_before_the_update_does_not_overwrite_and_a_busy_unit_is_not_a_used_slot()
    {
        var (web1, agent) = await _hub.AddServerAsync("dev1");
        agent.Stage("shop", backups: [0]);
        var page = UnitPage(web1, UnitKinds.Dockerweb, "shop");
        Assert.Contains("Platz 0 ist inzwischen belegt", await _hub.SubmitAsync(page, "Backup", new() { ["slot"] = "0", ["op"] = "save" }));

        agent.Broken["v1/units/dockerweb/shop/backups/3/save"] = (409, "another job for this unit is still running, or the agent is restarting after an update");
        var busy = await _hub.SubmitAsync(page, "Backup", new() { ["slot"] = "3", ["op"] = "save", ["overwrite"] = "false" });
        Assert.DoesNotContain("belegt", busy);
        Assert.Contains("läuft noch ein anderer Auftrag", busy);

        // Any other conflict says what it is.
        agent.Broken["v1/units/dockerweb/shop/backups/3/save"] = (409, "container web_shop belongs to the stage in /srv/other");
        var conflict = await _hub.SubmitAsync(page, "Backup", new() { ["slot"] = "3", ["op"] = "save", ["overwrite"] = "false" });
        Assert.DoesNotContain("belegt", conflict);
        Assert.Contains("belongs to the stage in /srv/other", conflict);
    }

    // ---- unit page: monitor and history ----

    [Fact]
    public async Task Monitor_input_of_a_unit_survives_an_error()
    {
        var (web1, agent) = await _hub.AddServerAsync("web1");
        agent.Project("wiki");
        await _hub.LoadMonitorAsync(web1);
        var page = UnitPage(web1, UnitKinds.Compose, "wiki");
        const string urls = "http://127.0.0.1:1/a\nhttp://127.0.0.1:2/b";
        Dictionary<string, string> form = new() { ["mode"] = "url", ["urls"] = urls, ["autoRestart"] = "false" };

        // The agent refuses the settings.
        agent.Broken["v1/monitor"] = (400, "bad url");
        var shown = await TextOfErrorAsync(page, "Monitor", form);
        Assert.Contains("Überwachung nicht gespeichert: bad url", shown);
        Assert.Contains(urls, shown);
        Assert.Matches("value=\"url\" selected", shown);
        Assert.DoesNotMatch("name=\"autoRestart\" value=\"true\" checked", shown);

        // The agent is not reachable at all: the page has no unit to show, the input is still there.
        agent.Broken.Clear();
        var token = await _hub.PostAsync(page, "Monitor", form);
        Assert.Equal(HttpStatusCode.Redirect, token.StatusCode); // saved: redirect as before
        agent.Units.Clear();
        agent.Broken["v1/units/compose/wiki"] = (500, "docker is down");
        agent.Broken["v1/monitor"] = (500, "docker is down");
        shown = await TextOfErrorAsync(page, "Monitor", new(form) { ["urls"] = urls + "\nhttp://127.0.0.1:3/c" });
        Assert.Contains("http://127.0.0.1:3/c", shown);
    }

    /// <summary>The page a failed form answers with: directly, not after a redirect.</summary>
    private async Task<string> TextOfErrorAsync(string page, string handler, Dictionary<string, string> fields) =>
        await HubUiHost.TextAsync(await _hub.PostAsync(page, handler, fields));

    [Fact]
    public async Task Unit_page_marks_an_old_monitor_state()
    {
        var (web1, agent) = await _hub.AddServerAsync("web1");
        agent.Project("wiki");
        var at = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        agent.Monitor = new MonitorStatus(new MonitorSettings(Enabled: true), at, [new MonitorUnitState("compose/wiki", "containers", null, true, "ok", null, at, at, 0, null)], [], null);
        await _hub.LoadMonitorAsync(web1);
        var page = UnitPage(web1, UnitKinds.Compose, "wiki");
        Assert.Equal(("ok", "gesund"), TitleBadge(Section(await _hub.GetAsync(page), "monitor")));

        agent.Broken["v1/monitor"] = (500, "timeout");
        await _hub.LoadMonitorAsync(web1);
        var card = Section(await _hub.GetAsync(page), "monitor");
        Assert.Equal("neutral", TitleBadge(card).Tone);
        Assert.Contains("Letzter Abruf fehlgeschlagen (timeout)", card);
        Assert.Contains(HostControl.Hub.Pages.Display.Time(at), card);
    }

    [Theory]
    [InlineData(UnitKinds.Compose)]
    [InlineData(UnitKinds.Dockerweb)]
    public async Task Unit_page_shows_history_and_monitor_while_the_agent_is_silent(string kind)
    {
        var (web1, agent) = await _hub.AddServerAsync("web1");
        agent.Monitor = agent.Monitor with { Units = [new MonitorUnitState($"{kind}/wiki", "containers", null, true, "failing", "HTTP 502", null, null, 0, null)] };
        await _hub.LoadMonitorAsync(web1);
        await HistoryAsync(web1, kind, "wiki", "rolled-back", "app exited after the update");
        agent.Down = true;
        await _hub.LoadMonitorAsync(web1);

        var page = await _hub.GetAsync(UnitPage(web1, kind, "wiki"));
        Assert.Contains("Agent: agent unreachable", page);
        Assert.Contains("app exited after the update", page);
        Assert.Contains("zurückgerollt", page);
        Assert.Contains("HTTP 502", Section(page, "monitor"));
        Assert.Contains("Letzter Abruf fehlgeschlagen", Section(page, "monitor"));
    }

    [Fact]
    public async Task History_shows_every_result_with_its_reason()
    {
        var (web1, agent) = await _hub.AddServerAsync("web1", production: true);
        agent.Project("wiki");
        agent.Stage("shop");
        agent.Projects.Add(Images("wiki"));
        agent.Stages.Add(Image("shop"));
        await HistoryAsync(web1, UnitKinds.Compose, "wiki", "held", "postgres:18 wartet auf eine Person");
        await HistoryAsync(web1, UnitKinds.Dockerweb, "shop", "skipped", "stage asks for another image");
        await HistoryAsync(web1, UnitKinds.Dockerweb, "shop", "rollback-failed", "old image is gone");
        await HistoryAsync(web1, UnitKinds.Dockerweb, "shop", "running");
        await HistoryAsync(web1, UnitKinds.Dockerweb, "shop", "word-of-tomorrow", "something new");

        foreach (var page in new[] { await _hub.GetAsync($"/Servers/{web1.Id}"), await _hub.GetAsync(UnitPage(web1, UnitKinds.Dockerweb, "shop")) })
        {
            Assert.Contains("<span class=\"badge neutral\">übersprungen</span>", page);
            Assert.Contains("stage asks for another image", page);
            Assert.Contains("<span class=\"badge bad\">Rollback fehlgeschlagen</span>", page);
            Assert.Contains("old image is gone", page);
            Assert.Contains("<span class=\"badge neutral\">läuft</span>", page);
            Assert.Contains("<span class=\"badge neutral\">word-of-tomorrow</span>", page);
        }
        foreach (var page in new[] { await _hub.GetAsync($"/Servers/{web1.Id}"), await _hub.GetAsync(UnitPage(web1, UnitKinds.Compose, "wiki")) })
        {
            Assert.Contains("<span class=\"badge neutral\">zurückgehalten</span>", page);
            Assert.Contains("postgres:18 wartet auf eine Person", page);
        }
    }

    // ---- server page ----

    [Fact]
    public async Task Second_update_of_everything_does_not_start_what_is_already_running()
    {
        var (web1, agent) = await _hub.AddServerAsync("dev1");
        agent.Stages.Add(Image("shop"));
        agent.Stage("shop");
        agent.Projects.Add(Images("wiki"));
        agent.Project("wiki");
        var page = $"/Servers/{web1.Id}";
        Assert.Contains("Image-Update für 1 Stage gestartet", await _hub.SubmitAsync(page, "ImageUpdateAll", []));
        await Eventually(() => Task.FromResult(agent.Jobs.Count == 1));
        Assert.Contains("laufen schon", await _hub.SubmitAsync(page, "ImageUpdateAll", []));

        Assert.Contains("Update für 1 Projekt gestartet", await _hub.SubmitAsync(page, "ComposeUpdateAll", []));
        await Eventually(() => Task.FromResult(agent.Jobs.Count == 2));
        Assert.Contains("laufen schon", await _hub.SubmitAsync(page, "ComposeUpdateAll", []));
        Assert.Equal(2, agent.Jobs.Count);
    }

    [Fact]
    public async Task Stage_in_a_restart_loop_can_get_the_image_that_repairs_it()
    {
        var (web1, agent) = await _hub.AddServerAsync("dev1");
        agent.Stage("shop", state: "restarting");
        agent.Stages.Add(Image("shop") with { State = "restarting" });
        Assert.Contains("handler=ImageUpdate", Section(await _hub.GetAsync(UnitPage(web1, UnitKinds.Dockerweb, "shop")), "image"));
        Assert.Contains("Image-Update für 1 Stage gestartet", await _hub.SubmitAsync($"/Servers/{web1.Id}", "ImageUpdateAll", []));
    }

    [Fact]
    public async Task Note_of_the_agent_about_a_unit_is_shown()
    {
        var (web1, agent) = await _hub.AddServerAsync("web1");
        agent.Stage("shop");
        agent.Units[0] = agent.Units[0] with { Summary = agent.Units[0].Summary with { Note = "same STAGENAME in the .env as /srv/shop-copy" } };
        var note = "Hinweis des Agents:</strong> same STAGENAME in the .env as /srv/shop-copy";
        Assert.Contains(note, await _hub.GetAsync(UnitPage(web1, UnitKinds.Dockerweb, "shop")));
        await _hub.LoadUnitsAsync(web1);
        Assert.Contains("title=\"same STAGENAME in the .env as /srv/shop-copy\"", await _hub.GetAsync("/"));
    }

    [Fact]
    public async Task Server_page_names_the_database_that_waits_beside_an_applied_update()
    {
        var (web1, agent) = await _hub.AddServerAsync("web1", production: true);
        agent.Projects.AddRange([Images("wiki"), Images("chat")]);
        await HistoryAsync(web1, UnitKinds.Compose, "wiki", "updated", "postgres:18: Neues Datenbank-Image wartet auf ein Update von Hand\nsecond line");
        await HistoryAsync(web1, UnitKinds.Compose, "chat", "current", "nothing to say");
        var card = Section(await _hub.GetAsync($"/Servers/{web1.Id}"), "compose");
        Assert.Contains("postgres:18: Neues Datenbank-Image wartet auf ein Update von Hand", card);
        Assert.DoesNotContain("nothing to say", Regex.Match(card, "<ul.*?</ul>", RegexOptions.Singleline).Value);
    }

    [Fact]
    public async Task Connection_check_redirects_to_the_full_page_with_its_result()
    {
        var (web1, agent) = await _hub.AddServerAsync("web1");
        agent.Stage("shop");
        agent.Stages.Add(Image("shop", HubUiHost.NewDigest));
        var r = await _hub.PostAsync($"/Servers/{web1.Id}", "Check", []);
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode); // a reload must not send the form again
        var page = await _hub.GetAsync(r.Headers.Location!.ToString());
        Assert.Contains("Agent antwortet: host, Version 1.0", page);
        Assert.Contains("Docker 29.1.2", page);
        Assert.Contains("40.0 GB frei von 100.0 GB", page.Replace(',', '.'));
        Assert.Contains($"/Units/{web1.Id}/dockerweb/shop#image", page);
        Assert.DoesNotContain("Noch kein Stand", Section(page, "images"));
    }

    [Fact]
    public async Task Update_badges_are_green_only_when_everything_was_checked()
    {
        var (web1, agent) = await _hub.AddServerAsync("web1");
        agent.Stages.AddRange([Image("a", HubUiHost.NewDigest), Image("b", reference: "registry.example.com/x:1")]);
        agent.Projects.AddRange([Images("wiki"), Images("chat")]);
        await HistoryAsync(web1, UnitKinds.Compose, "wiki", "current");
        var page = await _hub.GetAsync($"/Servers/{web1.Id}");
        Assert.Equal(("neutral", "1 unklar"), TitleBadge(Section(page, "images")));
        Assert.Equal(("neutral", "1 nicht geprüft"), TitleBadge(Section(page, "compose")));

        await HistoryAsync(web1, UnitKinds.Compose, "chat", "held", "postgres:18 wartet auf eine Person");
        Assert.Equal(("neutral", "1 zurückgehalten"), TitleBadge(Section(await _hub.GetAsync($"/Servers/{web1.Id}"), "compose")));
        await HistoryAsync(web1, UnitKinds.Compose, "chat", "updated");
        Assert.Equal(("ok", "aktuell"), TitleBadge(Section(await _hub.GetAsync($"/Servers/{web1.Id}"), "compose")));
        await HistoryAsync(web1, UnitKinds.Compose, "chat", "pending");
        Assert.Equal(("warn", "1 bereit"), TitleBadge(Section(await _hub.GetAsync($"/Servers/{web1.Id}"), "compose")));
        await HistoryAsync(web1, UnitKinds.Compose, "chat", "rollback-failed");
        Assert.Equal(("bad", "1 mit Fehler"), TitleBadge(Section(await _hub.GetAsync($"/Servers/{web1.Id}"), "compose")));
    }

    [Fact]
    public async Task Monitor_link_leads_to_the_entries_of_this_server()
    {
        var (web1, agent) = await _hub.AddServerAsync("web1");
        agent.Monitor = agent.Monitor with { Events = [new MonitorEvent(1, DateTimeOffset.UtcNow, "compose/wiki", "restarted", "neu gestartet")] };
        await _hub.LoadMonitorAsync(web1);
        Assert.Contains("href=\"/Audit?user=monitor&server=web1\"", await _hub.GetAsync($"/Servers/{web1.Id}"));
    }

    [Fact]
    public async Task Emptied_number_of_the_monitor_form_is_an_error_not_the_default()
    {
        var (web1, agent) = await _hub.AddServerAsync("web1");
        agent.Monitor = agent.Monitor with { Settings = new MonitorSettings(Enabled: true, MaxRestarts: 1, MailTo: ["ops@example.com"]) };
        await _hub.LoadMonitorAsync(web1);
        var page = $"/Servers/{web1.Id}";
        Assert.Equal(5, Regex.Matches(await _hub.GetAsync(page), "<input type=\"number\" name=\"Monitor\\.[^>]* required").Count);
        Dictionary<string, string> form = new()
        {
            ["Monitor.Enabled"] = "true", ["Monitor.IntervalMinutes"] = "7", ["Monitor.Attempts"] = "3", ["Monitor.RetryDelaySeconds"] = "15",
            ["Monitor.MaxRestarts"] = "", ["Monitor.RestartWindowHours"] = "6", ["Monitor.WatchAll"] = "false", ["Monitor.MailTo"] = "new@example.com", ["Monitor.MailFrom"] = "",
        };
        var shown = await TextOfErrorAsync(page, "Monitor", form);
        Assert.Contains("Überwachung nicht gespeichert", shown);
        Assert.Equal(1, agent.Monitor.Settings.MaxRestarts);
        Assert.Empty(agent.Orders);
        AssertEntered(shown);
        Assert.Matches("name=\"Monitor.MaxRestarts\"[^>]* value=\"\"", shown);

        // The agent does not take them: what was typed is still there, and the settings are open.
        form["Monitor.MaxRestarts"] = "2";
        agent.Broken["v1/monitor"] = (500, "timeout");
        shown = await TextOfErrorAsync(page, "Monitor", form);
        AssertEntered(shown);
        Assert.Matches("name=\"Monitor.MaxRestarts\"[^>]* value=\"2\"", shown);
        Assert.Contains("href=\"/Servers\"", shown);

        agent.Broken.Clear();
        Assert.Contains("Überwachung gespeichert", await _hub.SubmitAsync(page, "Monitor", form));
        Assert.Equal((2, 420, false), (agent.Monitor.Settings.MaxRestarts, agent.Monitor.Settings.IntervalSeconds, agent.Monitor.Settings.WatchAll));

        static void AssertEntered(string page)
        {
            Assert.Matches("name=\"Monitor.IntervalMinutes\"[^>]* value=\"7\"", page);
            Assert.Matches("name=\"Monitor.MailTo\"[^>]*value=\"new@example.com\"", page);
            Assert.DoesNotMatch("name=\"Monitor.WatchAll\" value=\"true\" checked", page);
            Assert.Matches("<details class=\"monitor-settings[^>]* open", page);
        }
    }

    [Fact]
    public async Task Checks_of_units_that_are_gone_are_shown_and_can_be_removed()
    {
        var (web1, agent) = await _hub.AddServerAsync("host0");
        agent.Project("wiki");
        agent.Monitor = agent.Monitor with
        {
            Settings = new MonitorSettings(Enabled: true, WatchAll: false, Checks: [new MonitorCheck("compose/bagel", "http://127.0.0.1:8001/"), new MonitorCheck("compose/wiki", "http://127.0.0.1:8002/")]),
        };
        await _hub.LoadMonitorAsync(web1);
        var page = $"/Servers/{web1.Id}";
        Assert.DoesNotContain("compose/bagel", await _hub.GetAsync(page)); // the unit list is not known yet: nobody can tell

        await _hub.LoadUnitsAsync(web1);
        var shown = await _hub.GetAsync(page);
        Assert.Contains("compose/bagel", shown);
        Assert.Contains("http://127.0.0.1:8001/", shown);
        Assert.DoesNotContain("value=\"compose/wiki\"", shown);
        Assert.DoesNotContain("handler=RemoveCheck", await _hub.GetAsync(page, "vic:viewer"));

        // A unit that is there is not touched, whatever an old page posts.
        Assert.Contains("gibt es auf host0", await _hub.SubmitAsync(page, "RemoveCheck", new() { ["unit"] = "compose/wiki" }));
        Assert.Equal(2, agent.Monitor.Settings.Checks!.Count);
        Assert.Equal(HttpStatusCode.Forbidden, (await _hub.PostAsync(page, "RemoveCheck", new() { ["unit"] = "compose/bagel" }, "olga:operator")).StatusCode);

        shown = await _hub.SubmitAsync(page, "RemoveCheck", new() { ["unit"] = "compose/bagel" });
        Assert.DoesNotContain("value=\"compose/bagel\"", shown);
        Assert.Equal("compose/wiki", Assert.Single(agent.Monitor.Settings.Checks!).Unit);
        Assert.Contains((await _hub.AuditAsync()), e => e.Action == "monitor-settings" && e.Detail!.Contains("compose/bagel"));
    }

    [Fact]
    public async Task Production_mark_survives_a_refused_new_server()
    {
        await _hub.AddServerAsync("web1");
        Dictionary<string, string> form = new() { ["name"] = "web1", ["agentUrl"] = "https://web1-agent.example.com", ["production"] = "true" };
        Assert.Matches("name=\"production\" value=\"true\" checked", await TextOfErrorAsync("/Servers/Add", "", form));
        form.Remove("production");
        Assert.DoesNotMatch("name=\"production\" value=\"true\" checked", await TextOfErrorAsync("/Servers/Add", "", form));
    }

    // ---- overview ----

    private static string Value(string page, string id) => Regex.Match(page, $"id=\"{id}\">([^<]*)<").Groups[1].Value;

    private static Dictionary<string, string> Row(string page, string unit)
    {
        var tag = Regex.Matches(page, "<a class=\"unit-row\"[^>]*>").Select(m => m.Value).Single(t => t.Contains($"/{unit}\"", StringComparison.Ordinal));
        return Regex.Matches(tag, "data-([a-z]+)=\"([^\"]*)\"").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
    }

    [Fact]
    public async Task Overview_counts_failing_checks_failed_services_and_silent_servers_as_problems()
    {
        var (web1, one) = await _hub.AddServerAsync("web1");
        one.Project("guacamole");
        one.Project("fine");
        one.Project("pp", "missing", "failed"); // did not start after the reboot
        one.Project("old", "missing", "inactive");
        one.Monitor = one.Monitor with { Units = [new MonitorUnitState("compose/guacamole", "url", "http://127.0.0.1:1/", true, "suspended", "HTTP 502", null, null, 3, null)] };
        var (web2, two) = await _hub.AddServerAsync("web2");
        two.Project("lost");
        two.Project("lostold", "missing", "inactive");
        await _hub.LoadUnitsAsync(web1);
        await _hub.LoadMonitorAsync(web1);
        await _hub.LoadUnitsAsync(web2);

        var page = await _hub.GetAsync("/");
        Assert.Equal("1", Row(page, "guacamole")["problem"]);
        Assert.Equal("1", Row(page, "pp")["problem"]);
        Assert.Equal("0", Row(page, "pp")["dormant"]);
        Assert.Equal("0", Row(page, "fine")["problem"]);
        Assert.Equal(("2", "3", "2", "2"), (Value(page, "kpi-problems"), Value(page, "kpi-running"), Value(page, "kpi-dormant"), Value(page, "count-problem")));

        // web2 is gone: what its units do is unknown, the server itself is the problem.
        two.Down = true;
        await _hub.LoadUnitsAsync(web2);
        page = await _hub.GetAsync("/");
        Assert.Equal(("0", "0", "1"), (Row(page, "lost")["running"], Row(page, "lost")["problem"], Row(page, "lost")["unknown"]));
        Assert.Equal(("3", "2", "1", "3"), (Value(page, "kpi-problems"), Value(page, "kpi-running"), Value(page, "kpi-dormant"), Value(page, "count-problem")));
        Assert.Equal("2", Value(page, "kpi-unknown"));
        Assert.Matches($"data-server=\"{web2.Id}\"[^>]*data-unreachable=\"1\"", page);
        Assert.Matches($"data-server=\"{web1.Id}\"[^>]*data-unreachable=\"0\"", page);
    }
}
