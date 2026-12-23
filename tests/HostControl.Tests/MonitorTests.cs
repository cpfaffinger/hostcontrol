using System.Security.Cryptography;
using System.Text;
using HostControl.Agent;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace HostControl.Tests;

/// <summary>The agent's own unit monitor.</summary>
public sealed class MonitorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hc-monitor").FullName;
    private readonly ECDsa _key = Signing.CreateKey();
    private readonly HostRunner _runner = new();
    private readonly AgentState _state;
    private readonly MonitorOptions _options;
    private readonly LegacyMonitor _legacy;
    private UnitMonitor _monitor;
    private TimeSpan _later;

    public MonitorTests()
    {
        var stages = Directory.CreateDirectory(Path.Combine(_root, "stages")).FullName;
        var compose = Directory.CreateDirectory(Path.Combine(_root, "compose")).FullName;
        foreach (var name in new[] { "shop", "blog" })
        {
            var dir = Directory.CreateDirectory(Path.Combine(stages, name)).FullName;
            File.WriteAllText(Path.Combine(dir, "docker-compose.yml"), "services: {}");
            File.WriteAllText(Path.Combine(dir, ".env"), $"STAGENAME={name}\nDOCKERWEB_PROFILE=prd\n");
            _runner.Containers[$"web_{name}"] = ("running", "healthy", dir);
        }
        var wiki = Directory.CreateDirectory(Path.Combine(compose, "wiki")).FullName;
        File.WriteAllText(Path.Combine(wiki, "compose.yaml"), "services: {}");
        _runner.Containers["wiki-app-1"] = ("running", null, wiki);
        _runner.Containers["wiki-db-1"] = ("running", "healthy", wiki);

        _state = new AgentState(new AgentConfig { ServerId = Guid.NewGuid().ToString(), Name = "web1", HubUrl = "https://hub.example.com", StagesRoot = stages, ComposeRoot = compose }, _key);
        _options = new MonitorOptions(Directory.CreateDirectory(Path.Combine(_root, "conf")).FullName)
        {
            TimeScale = 0.0005,
            LegacyConfig = Path.Combine(_root, "pulseservice.conf"),
            Now = () => DateTimeOffset.UtcNow + _later,
        };
        _monitor = NewMonitor();
        _legacy = new LegacyMonitor(_runner, new HostInventory(_state, _runner), _options);
    }

    /// <summary>The monitor as a (re)started agent has it: only the files in its directory are left of the one before.</summary>
    private UnitMonitor NewMonitor()
    {
        var jobs = new JobManager(NullLogger<JobManager>.Instance);
        return new UnitMonitor(_state, new HostInventory(_state, _runner), new UnitOperations(_runner, jobs), jobs, _runner, _options, NullLogger<UnitMonitor>.Instance);
    }

    public void Dispose()
    {
        _monitor.Dispose();
        _key.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private void Configure(MonitorSettings s)
    {
        var (normalized, error) = UnitMonitor.Normalize(s);
        Assert.Null(error);
        _monitor.Apply(normalized!);
    }

    private MonitorUnitState Unit(string key) => _monitor.Status(null).Units.Single(u => u.Unit == key);

    private IEnumerable<string> Events => _monitor.Status(null).Events.Select(e => $"{e.Unit} {e.Type}");

    private void SetContainer(string name, string state)
    {
        lock (_runner) _runner.Containers[name] = _runner.Containers[name] with { State = state };
    }

    private void AddProject(string name)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "compose", name)).FullName;
        File.WriteAllText(Path.Combine(dir, "compose.yaml"), "services: {}");
        lock (_runner) _runner.Containers[$"{name}-app-1"] = ("running", null, dir);
    }

    /// <summary>One round and the restarts it began.</summary>
    private async Task RoundAsync()
    {
        await _monitor.RunOnceAsync(default);
        await _monitor.RestartsDoneAsync();
    }

    [Fact]
    public async Task Exited_container_is_restarted_once_and_one_mail_says_it_runs_again()
    {
        Configure(new MonitorSettings(Enabled: true, MailTo: ["ops@example.com"], MailFrom: "{host}@example.com"));
        _runner.Containers["web_shop"] = _runner.Containers["web_shop"] with { State = "exited" };
        _runner.OnRestart = unit => { if (unit == "dockerweb@shop") _runner.Containers["web_shop"] = _runner.Containers["web_shop"] with { State = "running" }; };

        await RoundAsync();

        Assert.Equal(["dockerweb@shop"], _runner.Restarts);
        var shop = Unit("dockerweb/shop");
        Assert.Equal("ok", shop.Status);
        Assert.Equal(1, shop.Restarts);
        Assert.Equal("ok", Unit("dockerweb/blog").Status);
        Assert.Equal("ok", Unit("compose/wiki").Status);
        var e = Assert.Single(_monitor.Status(null).Events);
        Assert.Equal("restarted", e.Type);
        Assert.Contains("läuft wieder", e.Text);
        var mail = Assert.Single(_runner.Mails);
        Assert.Contains("To: ops@example.com", mail);
        Assert.Contains("Subject: =?UTF-8?B?", mail); // "–" needs encoding
        Assert.Contains("https://hub.example.com/Units/", mail);
        Assert.Contains("Container web_shop exited", mail);
    }

    [Fact]
    public async Task Restarts_stop_at_the_limit_and_recovery_is_reported_once()
    {
        Configure(new MonitorSettings(Enabled: true, MaxRestarts: 2, MailTo: ["ops@example.com"]));
        _runner.Containers["wiki-app-1"] = _runner.Containers["wiki-app-1"] with { State = "restarting" };

        for (var i = 0; i < 4; i++) await RoundAsync();

        Assert.Equal(["docker-compose@wiki", "docker-compose@wiki"], _runner.Restarts);
        Assert.Equal("suspended", Unit("compose/wiki").Status);
        Assert.Equal(["restarted", "restarted", "suspended"], _monitor.Status(null).Events.Select(e => e.Type));
        Assert.Equal(3, _runner.Mails.Count); // no mail for the fourth round: nothing changed

        _runner.Containers["wiki-app-1"] = _runner.Containers["wiki-app-1"] with { State = "running" };
        await RoundAsync();
        await RoundAsync();
        Assert.Equal("ok", Unit("compose/wiki").Status);
        Assert.Equal("recovered", _monitor.Status(null).Events[^1].Type);
        Assert.Equal(4, _runner.Mails.Count);
    }

    [Fact]
    public async Task Suspended_unit_stays_suspended_until_healthy_also_after_the_restart_window()
    {
        Configure(new MonitorSettings(Enabled: true, MaxRestarts: 1, RestartWindowMinutes: 10));
        _runner.Containers["wiki-app-1"] = _runner.Containers["wiki-app-1"] with { State = "restarting" };
        await RoundAsync();
        await RoundAsync();
        Assert.Equal("suspended", Unit("compose/wiki").Status);

        _later = TimeSpan.FromMinutes(30);
        await RoundAsync();
        Assert.Single(_runner.Restarts);
        Assert.Equal("suspended", Unit("compose/wiki").Status);
        Assert.Equal(["restarted", "suspended"], _monitor.Status(null).Events.Select(e => e.Type));

        // Healthy once: the next failure is restarted again.
        _runner.Containers["wiki-app-1"] = _runner.Containers["wiki-app-1"] with { State = "running" };
        await RoundAsync();
        _runner.Containers["wiki-app-1"] = _runner.Containers["wiki-app-1"] with { State = "exited" };
        await RoundAsync();
        Assert.Equal(2, _runner.Restarts.Count);
    }

    [Theory]
    [InlineData("activating")]
    [InlineData("deactivating")]
    public async Task Incident_stays_open_while_the_unit_is_being_started_or_stopped(string systemd)
    {
        Configure(new MonitorSettings(Enabled: true, Checks: [new MonitorCheck("dockerweb/shop", AutoRestart: false)]));
        _runner.Containers["web_shop"] = _runner.Containers["web_shop"] with { State = "exited" };
        await RoundAsync();
        Assert.Equal("failing", Unit("dockerweb/shop").Status);

        _runner.Active["dockerweb@shop.service"] = systemd;
        await RoundAsync();
        Assert.Equal("busy", Unit("dockerweb/shop").Status);
        _runner.Active.Clear();
        await RoundAsync();
        Assert.Equal(["down"], _monitor.Status(null).Events.Select(e => e.Type)); // still the same incident

        _runner.Active["dockerweb@shop.service"] = systemd;
        await RoundAsync();
        _runner.Active.Clear();
        _runner.Containers["web_shop"] = _runner.Containers["web_shop"] with { State = "running" };
        await RoundAsync();
        Assert.Equal(["down", "recovered"], _monitor.Status(null).Events.Select(e => e.Type));
    }

    [Fact]
    public async Task Docker_that_does_not_answer_is_reported_without_restarts_and_urls_are_still_checked()
    {
        await using var app = WebApplication.CreateSlimBuilder().Build();
        var url = $"http://127.0.0.1:{AgentRoundTripTests.FreePort()}";
        app.Urls.Add(url);
        app.MapGet("/health", () => Results.Ok());
        await app.StartAsync();
        Configure(new MonitorSettings(Enabled: true, MailTo: ["ops@example.com"], Checks: [new MonitorCheck("dockerweb/shop", url + "/health")]));
        _runner.DockerDown = true;

        await RoundAsync();
        await RoundAsync();

        Assert.Empty(_runner.Restarts);
        Assert.Equal("ok", Unit("dockerweb/shop").Status);
        Assert.Equal("failing", Unit("dockerweb/blog").Status);
        Assert.Contains("docker ps failed", Unit("compose/wiki").Detail);
        Assert.Equal(["compose/wiki down", "dockerweb/blog down"], _monitor.Status(null).Events.Select(e => $"{e.Unit} {e.Type}").Order());
        Assert.Equal(2, _runner.Mails.Count);

        _runner.DockerDown = false;
        await RoundAsync();
        Assert.Equal(["compose/wiki", "dockerweb/blog"], _monitor.Status(null).Events.Where(e => e.Type == "recovered").Select(e => e.Unit).Order());
    }

    [Fact]
    public async Task Stopped_units_and_units_with_a_job_are_left_alone()
    {
        Configure(new MonitorSettings(Enabled: true));
        _runner.Inactive.Add("dockerweb@shop.service");
        _runner.Containers.Remove("web_shop");

        await RoundAsync();

        Assert.Empty(_runner.Restarts);
        Assert.Equal("stopped", Unit("dockerweb/shop").Status);
        Assert.Empty(_monitor.Status(null).Events);
    }

    [Fact]
    public async Task Unhealthy_container_counts_as_down_but_starting_does_not()
    {
        Configure(new MonitorSettings(Enabled: true));
        _runner.Containers["web_shop"] = _runner.Containers["web_shop"] with { Health = "starting" };
        _runner.Containers["web_blog"] = _runner.Containers["web_blog"] with { Health = "unhealthy" };

        await RoundAsync();

        Assert.Equal("ok", Unit("dockerweb/shop").Status);
        Assert.Equal(["dockerweb@blog"], _runner.Restarts);
    }

    [Fact]
    public async Task Url_check_without_auto_restart_only_reports()
    {
        await using var app = WebApplication.CreateSlimBuilder().Build();
        var healthy = false;
        var url = $"http://127.0.0.1:{AgentRoundTripTests.FreePort()}";
        app.Urls.Add(url);
        app.MapGet("/health", () => healthy ? Results.Ok() : Results.StatusCode(503));
        await app.StartAsync();
        url += "/health";
        Configure(new MonitorSettings(Enabled: true, WatchAll: false, MailTo: ["ops@example.com"], Checks: [new MonitorCheck("dockerweb/shop", url, AutoRestart: false)]));

        await RoundAsync();
        await RoundAsync();

        Assert.Empty(_runner.Restarts);
        var shop = Unit("dockerweb/shop");
        Assert.Equal(("failing", "url", "HTTP 503"), (shop.Status, shop.Mode, shop.Detail));
        Assert.Equal("off", Unit("dockerweb/blog").Status); // watchAll off, no own check
        Assert.Single(_runner.Mails);
        Assert.Equal("down", Assert.Single(_monitor.Status(null).Events).Type);

        healthy = true;
        await RoundAsync();
        Assert.Equal("ok", Unit("dockerweb/shop").Status);
        Assert.Equal(2, _runner.Mails.Count);
    }

    [Fact]
    public async Task All_urls_of_a_unit_must_answer()
    {
        await using var app = WebApplication.CreateSlimBuilder().Build();
        var ingestUp = true;
        var url = $"http://127.0.0.1:{AgentRoundTripTests.FreePort()}";
        app.Urls.Add(url);
        app.MapGet("/web", () => Results.Ok());
        app.MapGet("/ingest", () => ingestUp ? Results.Ok() : Results.StatusCode(502));
        await app.StartAsync();
        Configure(new MonitorSettings(Enabled: true, WatchAll: false,
            Checks: [new MonitorCheck("compose/wiki", url + "/web", AutoRestart: false, MoreUrls: [url + "/ingest", url + "/web"])]));

        await RoundAsync();
        var wiki = Unit("compose/wiki");
        Assert.Equal(("ok", "url"), (wiki.Status, wiki.Mode));
        Assert.Equal([url + "/ingest"], wiki.MoreUrls); // the duplicate is gone

        ingestUp = false;
        await RoundAsync();
        wiki = Unit("compose/wiki");
        Assert.Equal("failing", wiki.Status);
        Assert.Equal($"{url}/ingest: HTTP 502", wiki.Detail);
    }

    [Fact]
    public void Settings_are_checked()
    {
        Assert.Equal("intervalSeconds must be 60-3600", UnitMonitor.Normalize(new MonitorSettings(IntervalSeconds: 5)).Error);
        Assert.Contains("not a mail address", UnitMonitor.Normalize(new MonitorSettings(MailTo: ["nobody"])).Error);
        Assert.Contains("kind/name", UnitMonitor.Normalize(new MonitorSettings(Checks: [new MonitorCheck("shop")])).Error);
        Assert.Contains("http(s)", UnitMonitor.Normalize(new MonitorSettings(Checks: [new MonitorCheck("dockerweb/shop", "file:///etc/passwd")])).Error);
        Assert.Contains("twice", UnitMonitor.Normalize(new MonitorSettings(Checks: [new MonitorCheck("dockerweb/shop"), new MonitorCheck("dockerweb/shop")])).Error);
        Assert.Contains("http(s)", UnitMonitor.Normalize(new MonitorSettings(Checks: [new MonitorCheck("dockerweb/shop", "http://127.0.0.1/", MoreUrls: ["ftp://x"])])).Error);
        Assert.Contains("at most 10", UnitMonitor.Normalize(new MonitorSettings(Checks: [new MonitorCheck("dockerweb/shop", "http://127.0.0.1/0",
            MoreUrls: [.. Enumerable.Range(1, 10).Select(i => $"http://127.0.0.1/{i}")])])).Error);
        var (s, _) = UnitMonitor.Normalize(new MonitorSettings(MailTo: [" a@example.com ", "A@example.com", ""], MailFrom: "{host}@example.com"));
        Assert.Equal(["a@example.com"], s!.MailTo);
    }

    [Fact]
    public void A_unit_gets_its_own_entry_only_where_it_differs_from_the_server_default()
    {
        var settings = new MonitorSettings(Enabled: true, WatchAll: true, Checks: [new MonitorCheck("compose/x", "http://127.0.0.1:9/")]);
        MonitorSettings With(MonitorSettings s, string unit, string mode, string[]? urls = null, bool auto = true)
        {
            var (r, error) = MonitorService.WithUnit(s, unit, new MonitorService.UnitCheck(mode, urls ?? [], auto));
            Assert.Null(error);
            return r!;
        }
        var s = With(settings, "dockerweb/a", "containers");
        s = With(s, "dockerweb/b", "url", [" http://127.0.0.1:28001/health.php "]);
        s = With(s, "compose/c", "off");
        s = With(s, "compose/d", "containers", auto: false);
        s = With(s, "compose/e", "url", ["http://127.0.0.1:5000/api/health", "http://127.0.0.1:5001/api/health"]);
        s = With(s, "compose/x", "containers"); // back to the default: its entry goes
        Assert.Equal(["compose/c off", "compose/d no-restart", "compose/e url", "dockerweb/b url"],
            s.Checks!.Select(c => $"{c.Unit} {(!c.Enabled ? "off" : c.Url is not null ? "url" : !c.AutoRestart ? "no-restart" : "?")}"));
        Assert.Equal("http://127.0.0.1:28001/health.php", s.Checks!.Single(c => c.Unit == "dockerweb/b").Url);
        Assert.Equal(["http://127.0.0.1:5000/api/health", "http://127.0.0.1:5001/api/health"], MonitorCheck.AllUrls(s.Checks!.Single(c => c.Unit == "compose/e")));
        Assert.Equal(new MonitorService.UnitCheck("url", ["http://127.0.0.1:5000/api/health", "http://127.0.0.1:5001/api/health"], true).Urls,
            MonitorService.CheckOf(s, "compose/e").Urls);
        Assert.Equal("containers", MonitorService.CheckOf(s, "dockerweb/a").Mode);
        Assert.Equal("off", MonitorService.CheckOf(s, "compose/c").Mode);
        Assert.False(MonitorService.CheckOf(s, "compose/d").AutoRestart);
        Assert.Contains("Adresse", MonitorService.WithUnit(s, "dockerweb/b", new MonitorService.UnitCheck("url", [], true)).Error);
        // Without watchAll an unlisted unit is not watched, and "off" needs no entry.
        Assert.Equal("off", MonitorService.CheckOf(s with { WatchAll = false }, "dockerweb/z").Mode);
        Assert.DoesNotContain(With(s with { WatchAll = false }, "compose/c", "off").Checks!, c => c.Unit == "compose/c");
    }

    [Fact]
    public void Server_values_change_timing_and_mail_but_keep_the_units()
    {
        var settings = new MonitorSettings(Checks: [new MonitorCheck("dockerweb/b", "http://127.0.0.1:1/")]);
        var values = new MonitorService.ServerValues { Enabled = true, IntervalMinutes = 99, MailTo = "a@example.com; b@example.com", MailFrom = " " };
        var s = MonitorService.WithServerValues(settings, values);
        Assert.True(s.Enabled);
        Assert.Equal(3600, s.IntervalSeconds);
        Assert.Equal(["a@example.com", "b@example.com"], s.MailTo);
        Assert.Null(s.MailFrom);
        Assert.Equal(settings.Checks, s.Checks);
        Assert.Equal(60, MonitorService.ServerValues.From(s).IntervalMinutes);
    }

    [Fact]
    public async Task Checks_of_the_old_cron_script_are_taken_over_and_its_cron_switched_off()
    {
        File.WriteAllText(Path.Combine(_root, "pulseservice.conf"), """
            # comment
            [dockerweb_shop]
            url=http://127.0.0.1:28001/health.php
            command=systemctl restart dockerweb@shop.service

            [compose_wiki]
            url=http://127.0.0.1:33004/healthz
            command=systemctl restart docker-compose@wiki.service

            [compose_wiki_ingest]
            url=http://127.0.0.1:33005/api/health
            command=systemctl restart docker-compose@wiki.service

            [gone]
            url=http://127.0.0.1:28009/
            command=systemctl restart dockerweb@old_stage.service

            [bridge]
            url=http://127.0.0.1:33024/healthz/live
            command=systemctl restart fiskus-bridge.service
            """);
        _runner.Crontab = "MAILTO=\"\"\n# pulseservice: restart unhealthy production containers\n*/5 * * * * /usr/local/bin/pulseservice.sh >> /var/log/pulseservice.log 2>&1\n0 3 * * * /root/backup\n";

        var info = await _legacy.ReadAsync(default);
        Assert.NotNull(info);
        Assert.True(info.CronActive);
        Assert.Equal(["dockerweb/shop http://127.0.0.1:28001/health.php", "compose/wiki http://127.0.0.1:33004/healthz http://127.0.0.1:33005/api/health"],
            info.Checks.Select(c => $"{c.Unit} {string.Join(' ', MonitorCheck.AllUrls(c))}"));
        Assert.Equal(2, info.Unmapped.Count);

        var (ok, text) = await _legacy.SetCronAsync(false, default);
        Assert.True(ok, text);
        Assert.Contains("#hostcontrol-off# */5 * * * * /usr/local/bin/pulseservice.sh", _runner.Crontab);
        Assert.Contains("\n0 3 * * * /root/backup\n", _runner.Crontab);
        Assert.False((await _legacy.ReadAsync(default))!.CronActive);

        Assert.True((await _legacy.SetCronAsync(true, default)).Ok);
        Assert.True((await _legacy.ReadAsync(default))!.CronActive);
    }

    [Fact]
    public async Task Settings_and_events_survive_a_restart_of_the_agent()
    {
        Configure(new MonitorSettings(Enabled: true, MailTo: ["ops@example.com"]));
        _runner.Containers["web_blog"] = _runner.Containers["web_blog"] with { State = "exited" };
        await RoundAsync();

        var dir = Path.Combine(_root, "conf");
        var again = new UnitMonitor(new AgentState(new AgentConfig { StagesRoot = _root, ComposeRoot = _root }, _key), null!, null!, null!, _runner,
            new MonitorOptions(dir), NullLogger<UnitMonitor>.Instance);
        var status = again.Status(null);
        Assert.True(status.Settings.Enabled);
        Assert.Equal(["ops@example.com"], status.Settings.MailTo);
        Assert.Equal("dockerweb/blog", Assert.Single(status.Events).Unit);
        again.Dispose();
    }

    [Fact]
    public async Task Unit_stopped_on_the_shell_during_the_checks_is_not_started_again()
    {
        Configure(new MonitorSettings(Enabled: true, MailTo: ["ops@example.com"]));
        SetContainer("web_shop", "exited");
        var looks = 0;
        // "systemctl stop dockerweb@shop" while the monitor is between two attempts.
        _runner.OnInspect = () => { if (++looks == 2) _runner.Inactive.Add("dockerweb@shop.service"); };

        await RoundAsync();

        Assert.Empty(_runner.Restarts);
        Assert.Equal("stopped", Unit("dockerweb/shop").Status);
        Assert.Empty(Events);
        Assert.Empty(_runner.Mails);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Systemd_that_does_not_answer_keeps_open_incidents_and_stopped_units(bool cutOff)
    {
        Configure(new MonitorSettings(Enabled: true, MaxRestarts: 1, MailTo: ["ops@example.com"], Checks: [new MonitorCheck("dockerweb/blog", AutoRestart: false)]));
        SetContainer("wiki-app-1", "exited");
        SetContainer("web_blog", "exited");
        _runner.Inactive.Add("dockerweb@shop.service");
        SetContainer("web_shop", "exited");
        await RoundAsync();
        await RoundAsync();
        string[] States() => [Unit("compose/wiki").Status, Unit("dockerweb/blog").Status, Unit("dockerweb/shop").Status];
        Assert.Equal(["suspended", "failing", "stopped"], States());
        var (events, mails) = (Events.ToList(), _runner.Mails.Count);

        // Either systemctl runs into its timeout, or it answers with only a part of the units.
        if (cutOff) _runner.UnansweredUnits = ["docker-compose@wiki.service", "dockerweb@blog.service", "dockerweb@shop.service"];
        else _runner.SystemctlDown = true;
        await RoundAsync();
        Assert.Equal(["suspended", "failing", "stopped"], States());
        (_runner.SystemctlDown, _runner.UnansweredUnits) = (false, []);
        await RoundAsync();

        Assert.Equal(["suspended", "failing", "stopped"], States());
        Assert.Equal(events, Events);
        Assert.Equal(mails, _runner.Mails.Count);
        Assert.Equal(["docker-compose@wiki"], _runner.Restarts);
    }

    [Fact]
    public async Task Unit_that_fails_while_systemd_does_not_answer_is_reported_but_restarted_only_afterwards()
    {
        Configure(new MonitorSettings(Enabled: true, MailTo: ["ops@example.com"]));
        _runner.SystemctlDown = true;
        SetContainer("web_shop", "exited");
        _runner.OnRestart = _ => SetContainer("web_shop", "running");

        await RoundAsync();
        await RoundAsync();
        Assert.Empty(_runner.Restarts);
        Assert.Equal(["dockerweb/shop down"], Events);
        Assert.Equal("failing", Unit("dockerweb/shop").Status);
        Assert.Contains("Container web_shop exited", Unit("dockerweb/shop").Detail);
        Assert.Equal("ok", Unit("dockerweb/blog").Status); // its containers run, whatever systemd says
        Assert.Contains("systemd antwortet nicht", Assert.Single(_runner.Mails));

        _runner.SystemctlDown = false;
        await RoundAsync();
        Assert.Equal(["dockerweb@shop"], _runner.Restarts);
        Assert.Equal(["dockerweb/shop down", "dockerweb/shop restarted"], Events);
    }

    [Fact]
    public async Task Unit_that_is_down_once_docker_answers_again_is_reported_although_docker_was_reported_before()
    {
        Configure(new MonitorSettings(Enabled: true, MailTo: ["ops@example.com"], WatchAll: false, Checks: [new MonitorCheck("dockerweb/shop", AutoRestart: false)]));
        _runner.DockerDown = true;
        await RoundAsync();
        Assert.Contains("docker ps failed", Assert.Single(_monitor.Status(null).Events).Text);

        _runner.DockerDown = false;
        SetContainer("web_shop", "exited");
        await RoundAsync();
        await RoundAsync();

        Assert.Equal(["dockerweb/shop down", "dockerweb/shop down"], Events);
        Assert.Contains("Container web_shop exited", _monitor.Status(null).Events[^1].Text);
        Assert.Equal(2, _runner.Mails.Count);
        // docker away again and back: still the same failure.
        _runner.DockerDown = true;
        await RoundAsync();
        _runner.DockerDown = false;
        await RoundAsync();
        Assert.Equal(2, _runner.Mails.Count);
    }

    [Fact]
    public async Task Incidents_and_restart_counts_survive_a_restart_of_the_agent()
    {
        Configure(new MonitorSettings(Enabled: true, MaxRestarts: 2, MailTo: ["ops@example.com"], Checks: [new MonitorCheck("dockerweb/blog", AutoRestart: false)]));
        SetContainer("wiki-app-1", "exited");
        SetContainer("web_blog", "exited");
        await RoundAsync();
        Assert.Equal("restarted", Unit("compose/wiki").Status);
        var since = Unit("dockerweb/blog").Since;

        // The agent restarts after one of two restarts, and again once restarts are suspended.
        _monitor.Dispose();
        _monitor = NewMonitor();
        Assert.Equal(("restarted", 1), (Unit("compose/wiki").Status, Unit("compose/wiki").Restarts));
        Assert.Equal(since, Unit("dockerweb/blog").Since);
        await RoundAsync();
        await RoundAsync();
        Assert.Equal("suspended", Unit("compose/wiki").Status);
        _monitor.Dispose();
        _monitor = NewMonitor();
        await RoundAsync();

        Assert.Equal(2, _runner.Restarts.Count);
        Assert.Equal("suspended", Unit("compose/wiki").Status);
        Assert.Equal(1, Events.Count(e => e == "dockerweb/blog down"));
        // Repaired while the agent was away: the incident is closed.
        _monitor.Dispose();
        _monitor = NewMonitor();
        SetContainer("wiki-app-1", "running");
        await RoundAsync();
        Assert.Equal("compose/wiki recovered", Events.Last());
    }

    [Fact]
    public async Task State_of_units_that_are_gone_or_a_broken_file_does_no_harm()
    {
        Configure(new MonitorSettings(Enabled: true, Checks: [new MonitorCheck("dockerweb/blog", AutoRestart: false)]));
        SetContainer("web_blog", "exited");
        await RoundAsync();
        Directory.Delete(Path.Combine(_root, "stages", "blog"), recursive: true);
        _monitor.Dispose();
        _monitor = NewMonitor();
        await RoundAsync();
        Assert.DoesNotContain(_monitor.Status(null).Units, u => u.Unit == "dockerweb/blog");

        _monitor.Dispose();
        foreach (var file in Directory.GetFiles(_options.Dir, "monitor-state*")) File.WriteAllText(file, "[{\"unit\":");
        _monitor = NewMonitor();
        await RoundAsync();
        Assert.Equal("ok", Unit("dockerweb/shop").Status);
    }

    [Fact]
    public async Task Hanging_restart_of_one_unit_does_not_stop_the_checks_of_the_others()
    {
        Configure(new MonitorSettings(Enabled: true, MailTo: ["ops@example.com"]));
        SetContainer("wiki-app-1", "exited");
        var hang = new TaskCompletionSource();
        _runner.RestartHangs = hang.Task;

        await _monitor.RunOnceAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("busy", Unit("compose/wiki").Status);
        await UntilAsync(() => _runner.Restarts.Count == 1); // it runs next to the round, and must be the one that hangs
        SetContainer("web_shop", "exited");
        _runner.OnRestart = unit => { if (unit == "dockerweb@shop") SetContainer("web_shop", "running"); else SetContainer("wiki-app-1", "running"); };
        await _monitor.RunOnceAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        await UntilAsync(() => Unit("dockerweb/shop").Status == "ok");
        Assert.Equal("busy", Unit("compose/wiki").Status);
        Assert.Equal(["docker-compose@wiki", "dockerweb@shop"], _runner.Restarts);

        hang.SetResult();
        await _monitor.RestartsDoneAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["ok", "ok"], new[] { Unit("compose/wiki").Status, Unit("dockerweb/shop").Status });
        Assert.Equal(["compose/wiki restarted", "dockerweb/shop restarted"], Events.Order());
        Assert.Equal(1, Unit("compose/wiki").Restarts);
    }

    [Fact]
    public async Task Restart_that_had_to_wait_for_its_turn_is_left_out_when_the_unit_was_stopped_meanwhile()
    {
        Configure(new MonitorSettings(Enabled: true));
        foreach (var name in new[] { "x1", "x2" }) AddProject(name);
        foreach (var name in _runner.Containers.Keys.ToList()) SetContainer(name, "exited");
        var hang = new TaskCompletionSource();
        (_runner.RestartHangs, _runner.HangingRestarts) = (hang.Task, 4);
        _runner.OnRestart = unit => { foreach (var c in _runner.Containers.Where(c => Path.GetFileName(c.Value.Dir) == unit.Split('@')[1]).Select(c => c.Key).ToList()) SetContainer(c, "running"); };

        await _monitor.RunOnceAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        await UntilAsync(() => _runner.Restarts.Count == 4);
        string[] units = ["dockerweb@shop", "dockerweb@blog", "docker-compose@wiki", "docker-compose@x1", "docker-compose@x2"];
        var waiting = units.Except(_runner.Restarts).Single();
        lock (_runner) _runner.Inactive.Add(waiting + ".service");
        hang.SetResult();
        await _monitor.RestartsDoneAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await RoundAsync();

        Assert.DoesNotContain(waiting, _runner.Restarts);
        Assert.Single(_monitor.Status(null).Units, u => u.Status == "stopped");
    }

    [Fact]
    public async Task Unit_stopped_through_HostControl_after_a_failed_start_is_not_started_again()
    {
        Configure(new MonitorSettings(Enabled: true));
        // Its last start failed: systemd calls it "failed", and does so also after "docker compose down".
        _runner.Active["docker-compose@wiki.service"] = "failed";
        var jobs = new JobManager(NullLogger<JobManager>.Instance);
        var wiki = new HostInventory(_state, _runner).Find("compose", "wiki")!;
        var stop = new UnitOperations(_runner, jobs).Lifecycle(wiki, "stop")!;
        await UntilAsync(() => jobs.Get(stop.Id)!.State != JobStates.Running);
        Assert.Equal(JobStates.Succeeded, jobs.Get(stop.Id)!.State);

        await RoundAsync();

        Assert.Empty(_runner.Restarts);
        Assert.Equal("stopped", Unit("compose/wiki").Status);
    }

    [Theory]
    [InlineData(true)] // "docker compose down" removed everything, but failed in the end (its network is still in use)
    [InlineData(false)] // containers are left: nobody may say that the project is stopped
    public async Task Failed_stop_of_a_running_unit_counts_as_stopped_only_when_nothing_is_left(bool removed)
    {
        Configure(new MonitorSettings(Enabled: true));
        _runner.OnStop = service =>
        {
            // Real systemd: "systemctl stop" exits with 0, the unit is "failed" when its ExecStop failed.
            _runner.Active[service] = "failed";
            if (removed) foreach (var c in new[] { "wiki-app-1", "wiki-db-1" }) _runner.Containers.Remove(c);
        };
        var jobs = new JobManager(NullLogger<JobManager>.Instance);
        var stop = new UnitOperations(_runner, jobs).Lifecycle(new HostInventory(_state, _runner).Find("compose", "wiki")!, "stop")!;
        await UntilAsync(() => jobs.Get(stop.Id)!.State != JobStates.Running);
        Assert.Equal(removed ? JobStates.Succeeded : JobStates.Failed, jobs.Get(stop.Id)!.State);

        await RoundAsync();

        Assert.Empty(_runner.Restarts);
        Assert.Equal(removed ? "stopped" : "ok", Unit("compose/wiki").Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Copy_of_a_stage_that_is_watched_by_url_is_not_restarted_while_the_original_runs(bool dockerAnswers)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "stages", "shop_copy")).FullName;
        File.WriteAllText(Path.Combine(dir, "docker-compose.yml"), "services: {}");
        File.WriteAllText(Path.Combine(dir, ".env"), "STAGENAME=shop\nDOCKERWEB_PROFILE=dev\n");
        Configure(new MonitorSettings(Enabled: true, WatchAll: false, Checks: [new MonitorCheck("dockerweb/shop_copy", $"http://127.0.0.1:{AgentRoundTripTests.FreePort()}/")]));
        _runner.DockerDown = !dockerAnswers;

        await RoundAsync();

        Assert.Empty(_runner.Restarts);
        Assert.Equal("failing", Unit("dockerweb/shop_copy").Status);
    }

    [Fact]
    public async Task Restarts_dated_in_the_future_do_not_count_once_the_clock_is_right_again()
    {
        Configure(new MonitorSettings(Enabled: true, MaxRestarts: 1));
        _runner.OnRestart = _ => SetContainer("wiki-app-1", "running");
        _later = TimeSpan.FromDays(400); // the clock of the host is wrong
        SetContainer("wiki-app-1", "exited");
        await RoundAsync();
        _later = TimeSpan.Zero;
        Assert.Equal(0, Unit("compose/wiki").Restarts);
        SetContainer("wiki-app-1", "exited");
        await RoundAsync();

        Assert.Equal(2, _runner.Restarts.Count);
        Assert.Equal("ok", Unit("compose/wiki").Status);
    }

    [Fact]
    public async Task Agent_that_is_stopped_during_a_check_reports_no_incident_for_it()
    {
        Configure(new MonitorSettings(Enabled: true, Attempts: 2, MailTo: ["ops@example.com"], Checks: [new MonitorCheck("dockerweb/blog", AutoRestart: false)]));
        SetContainer("web_blog", "exited");
        using var stop = new CancellationTokenSource();
        var looks = 0;
        _runner.OnInspect = () => { if (++looks == 2) stop.Cancel(); }; // the last attempt
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _monitor.RunOnceAsync(stop.Token));
        Assert.Empty(Events);

        _monitor.Dispose();
        _monitor = NewMonitor();
        SetContainer("web_blog", "running");
        await RoundAsync();
        Assert.Empty(Events);
        Assert.Empty(_runner.Mails);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mail_under_way_is_sent_although_the_agent_is_stopped(bool autoRestart)
    {
        // The incident is saved as reported: nobody would send that mail later.
        Configure(new MonitorSettings(Enabled: true, Attempts: 1, MailTo: ["ops@example.com"], Checks: [new MonitorCheck("dockerweb/blog", AutoRestart: autoRestart)]));
        SetContainer("web_blog", "exited");
        var (started, finish) = (new TaskCompletionSource(), new TaskCompletionSource());
        _runner.OnMail = () => { started.TrySetResult(); return finish.Task; };
        await _monitor.StartAsync(default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var stopped = _monitor.StopAsync(default);
        await Task.Delay(100);
        Assert.False(stopped.IsCompleted);
        finish.SetResult();
        await stopped.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Single(_runner.Mails);
    }

    [Fact]
    public async Task Many_units_that_fail_in_the_first_round_are_all_reported()
    {
        for (var i = 0; i < 150; i++) AddProject($"p{i}");
        Configure(new MonitorSettings(Enabled: true, Attempts: 1, Checks: [.. Enumerable.Range(0, 150).Select(i => new MonitorCheck($"compose/p{i}", AutoRestart: false))]));
        for (var i = 0; i < 150; i++) SetContainer($"p{i}-app-1", "exited");
        await RoundAsync();
        Assert.Equal(150, Events.Count(e => e.EndsWith(" down", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Left_over_container_of_docker_compose_run_is_not_part_of_the_unit()
    {
        Configure(new MonitorSettings(Enabled: true));
        _runner.Containers["wiki-app-run-0a1b2c"] = ("exited", null, _runner.Containers["wiki-app-1"].Dir);
        _runner.OneOff.Add("wiki-app-run-0a1b2c");

        await RoundAsync();

        Assert.Empty(_runner.Restarts);
        Assert.Equal("ok", Unit("compose/wiki").Status);
    }

    [Fact]
    public async Task Crontab_is_read_only_now_and_then()
    {
        Assert.Null(await _legacy.ReadAsync(default));
        Assert.Equal(0, _runner.CrontabReads); // no old script on this host

        File.WriteAllText(Path.Combine(_root, "pulseservice.conf"), "[a]\nurl=http://127.0.0.1:1/\ncommand=systemctl restart dockerweb@shop\n");
        _runner.Crontab = "*/5 * * * * /usr/local/bin/pulseservice.sh\n";
        for (var i = 0; i < 5; i++) Assert.True((await _legacy.ReadAsync(default))!.CronActive);
        Assert.Equal(1, _runner.CrontabReads);

        // Changed through HostControl: visible at once. Changed by hand: after half an hour.
        Assert.True((await _legacy.SetCronAsync(false, default)).Ok);
        Assert.False((await _legacy.ReadAsync(default))!.CronActive);
        _runner.Crontab = "*/5 * * * * /usr/local/bin/pulseservice.sh\n";
        Assert.False((await _legacy.ReadAsync(default))!.CronActive);
        _later = TimeSpan.FromMinutes(31);
        Assert.True((await _legacy.ReadAsync(default))!.CronActive);
    }

    private static async Task UntilAsync(Func<bool> reached)
    {
        for (var i = 0; i < 400 && !reached(); i++) await Task.Delay(25);
        Assert.True(reached());
    }

    /// <summary>docker, systemctl, sendmail and crontab of a pretend host.</summary>
    private sealed class HostRunner : IProcessRunner
    {
        public readonly Dictionary<string, (string State, string? Health, string Dir)> Containers = new(StringComparer.Ordinal);
        public readonly HashSet<string> Inactive = [];
        /// <summary>Units whose ActiveState is neither active nor inactive.</summary>
        public readonly Dictionary<string, string> Active = [];
        public bool DockerDown;
        /// <summary>systemctl runs into its timeout.</summary>
        public bool SystemctlDown;
        /// <summary>Units "systemctl show" says nothing about.</summary>
        public string[] UnansweredUnits = [];
        /// <summary>Containers of "docker compose run".</summary>
        public readonly HashSet<string> OneOff = [];
        /// <summary>Runs before docker inspect answers.</summary>
        public Action? OnInspect;
        /// <summary>Runs when sendmail is started; it ends with this task.</summary>
        public Func<Task>? OnMail;
        /// <summary>Holds back the end of the next <see cref="HangingRestarts"/> "systemctl restart".</summary>
        public Task? RestartHangs;
        public int HangingRestarts = 1;
        public int CrontabReads;
        private readonly List<string> _restarts = [];
        private readonly List<string> _mails = [];
        // Copies: automatic restarts go on while a test looks at them.
        public IReadOnlyList<string> Restarts { get { lock (this) return [.. _restarts]; } }
        public IReadOnlyList<string> Mails { get { lock (this) return [.. _mails]; } }
        public Action<string>? OnRestart;
        /// <summary>What "systemctl stop" of a service does.</summary>
        public Action<string>? OnStop;
        public string Crontab = "";

        public async Task<ProcResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, string? workDir = null,
            Action<string>? onLine = null, CancellationToken ct = default, string? input = null)
        {
            string output = "";
            Task? hang = null;
            lock (this)
            {
                if (file == "systemctl" && SystemctlDown) return new ProcResult(124, $"[hostcontrol] stopped after {timeout.TotalSeconds:0} s\n", true);
                if (file == "docker" && DockerDown) return new ProcResult(1, "Cannot connect to the Docker daemon\n", false);
                var names = Containers.Keys.ToList();
                switch (file, args.FirstOrDefault())
                {
                    case ("docker", "ps"):
                        output = string.Join("\n", names.Select(Id)) + "\n";
                        break;
                    case ("docker", "inspect"):
                        OnInspect?.Invoke();
                        var sb = new StringBuilder();
                        foreach (var name in names)
                        {
                            var (state, health, dir) = Containers[name];
                            // docker prints what the format asks for, so a label nobody asks for stays unseen.
                            string? oneOff = args[2].Contains("com.docker.compose.oneoff", StringComparison.Ordinal) ? OneOff.Contains(name) ? "True" : "False" : null;
                            sb.Append(System.Text.Json.JsonSerializer.Serialize(new { Name = "/" + name, State = state, Health = health, Image = "img", StartedAt = "2026-12-01T10:00:00Z", WorkingDir = dir, OneOff = oneOff })).Append('\n');
                        }
                        output = sb.ToString();
                        break;
                    case ("systemctl", "show"):
                        output = string.Join("\n\n", args.Where(a => a.EndsWith(".service", StringComparison.Ordinal) && !UnansweredUnits.Contains(a))
                            .Select(u => $"Id={u}\nActiveState={Active.GetValueOrDefault(u, Inactive.Contains(u) ? "inactive" : "active")}\nUnitFileState=enabled")) + "\n";
                        break;
                    case ("systemctl", "is-active"):
                        var active = Active.GetValueOrDefault(args[^1], Inactive.Contains(args[^1]) ? "inactive" : "active");
                        return new ProcResult(active == "active" ? 0 : 3, active + "\n", false);
                    case ("systemctl", "restart"):
                        var unit = args[^1][..^".service".Length];
                        _restarts.Add(unit);
                        if (HangingRestarts-- > 0) hang = RestartHangs;
                        if (hang is null) OnRestart?.Invoke(unit);
                        break;
                    case ("systemctl", "stop"):
                        OnStop?.Invoke(args[^1]);
                        break;
                    case ("docker", "compose") when args[1] == "ps":
                        output = string.Concat(names.Where(n => Containers[n].Dir == workDir).Select(n => Id(n) + "\n"));
                        break;
                    case ("systemctl", "reset-failed"):
                        if (Active.Remove(args[^1])) Inactive.Add(args[^1]);
                        break;
                    case ("docker", "compose") when args[1] == "down":
                        foreach (var name in names.Where(n => Containers[n].Dir == workDir)) Containers.Remove(name);
                        break;
                    case ("crontab", "-l"):
                        CrontabReads++;
                        output = Crontab;
                        break;
                    case ("crontab", "-u"):
                        Crontab = input ?? "";
                        break;
                }
            }
            if (file.EndsWith("sendmail", StringComparison.Ordinal))
            {
                if (OnMail is not null) await OnMail();
                if (!ct.IsCancellationRequested) lock (this) _mails.Add(input ?? "");
            }
            if (hang is not null)
            {
                await hang;
                lock (this) OnRestart?.Invoke(args[^1][..^".service".Length]);
            }
            // As ProcessRunner does: the program is stopped, the result says so.
            if (ct.IsCancellationRequested) return new ProcResult(-1, output + "[hostcontrol] cancelled\n", false);
            return new ProcResult(0, output, false);
        }

        private static string Id(string name) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name)));
    }
}
