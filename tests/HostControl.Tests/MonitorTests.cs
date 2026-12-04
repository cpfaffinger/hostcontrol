using System.Security.Cryptography;
using System.Text;
using HostControl.Agent;
using HostControl.Protocol;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace HostControl.Tests;

/// <summary>The agent's own unit monitor (successor of the pulseservice cron script).</summary>
public sealed class MonitorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hc-monitor").FullName;
    private readonly ECDsa _key = Signing.CreateKey();
    private readonly HostRunner _runner = new();
    private readonly UnitMonitor _monitor;
    private readonly Pulseservice _pulse;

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

        var config = new AgentConfig { ServerId = Guid.NewGuid().ToString(), Name = "web1", HubUrl = "https://hub.example.com", StagesRoot = stages, ComposeRoot = compose };
        var state = new AgentState(config, _key);
        var inventory = new HostInventory(state, _runner);
        var jobs = new JobManager(NullLogger<JobManager>.Instance);
        var options = new MonitorOptions(Directory.CreateDirectory(Path.Combine(_root, "conf")).FullName)
        {
            TimeScale = 0.0005,
            PulseserviceConfig = Path.Combine(_root, "pulseservice.conf"),
        };
        _monitor = new UnitMonitor(state, inventory, new UnitOperations(_runner, jobs), jobs, _runner, options, NullLogger<UnitMonitor>.Instance);
        _pulse = new Pulseservice(_runner, inventory, options);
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

    [Fact]
    public async Task Exited_container_is_restarted_once_and_one_mail_says_it_runs_again()
    {
        Configure(new MonitorSettings(Enabled: true, MailTo: ["ops@example.com"], MailFrom: "{host}@example.com"));
        _runner.Containers["web_shop"] = _runner.Containers["web_shop"] with { State = "exited" };
        _runner.OnRestart = unit => { if (unit == "dockerweb@shop") _runner.Containers["web_shop"] = _runner.Containers["web_shop"] with { State = "running" }; };

        await _monitor.RunOnceAsync(default);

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

        for (var i = 0; i < 4; i++) await _monitor.RunOnceAsync(default);

        Assert.Equal(["docker-compose@wiki", "docker-compose@wiki"], _runner.Restarts);
        Assert.Equal("suspended", Unit("compose/wiki").Status);
        Assert.Equal(["restarted", "restarted", "suspended"], _monitor.Status(null).Events.Select(e => e.Type));
        Assert.Equal(3, _runner.Mails.Count); // no mail for the fourth round: nothing changed

        _runner.Containers["wiki-app-1"] = _runner.Containers["wiki-app-1"] with { State = "running" };
        await _monitor.RunOnceAsync(default);
        await _monitor.RunOnceAsync(default);
        Assert.Equal("ok", Unit("compose/wiki").Status);
        Assert.Equal("recovered", _monitor.Status(null).Events[^1].Type);
        Assert.Equal(4, _runner.Mails.Count);
    }

    [Fact]
    public async Task Stopped_units_and_units_with_a_job_are_left_alone()
    {
        Configure(new MonitorSettings(Enabled: true));
        _runner.Inactive.Add("dockerweb@shop.service");
        _runner.Containers.Remove("web_shop");

        await _monitor.RunOnceAsync(default);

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

        await _monitor.RunOnceAsync(default);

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

        await _monitor.RunOnceAsync(default);
        await _monitor.RunOnceAsync(default);

        Assert.Empty(_runner.Restarts);
        var shop = Unit("dockerweb/shop");
        Assert.Equal(("failing", "url", "HTTP 503"), (shop.Status, shop.Mode, shop.Detail));
        Assert.Equal("off", Unit("dockerweb/blog").Status); // watchAll off, no own check
        Assert.Single(_runner.Mails);
        Assert.Equal("down", Assert.Single(_monitor.Status(null).Events).Type);

        healthy = true;
        await _monitor.RunOnceAsync(default);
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

        await _monitor.RunOnceAsync(default);
        var wiki = Unit("compose/wiki");
        Assert.Equal(("ok", "url"), (wiki.Status, wiki.Mode));
        Assert.Equal([url + "/ingest"], wiki.MoreUrls); // the duplicate is gone

        ingestUp = false;
        await _monitor.RunOnceAsync(default);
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
    public void Page_form_stores_only_what_differs_from_the_default()
    {
        var form = new HostControl.Hub.Pages.Servers.MonitorModel.SettingsForm { Enabled = true, IntervalMinutes = 5, MailTo = "a@example.com; b@example.com" };
        HostControl.Hub.Pages.Servers.MonitorModel.RowForm Row(string unit, string mode, string? url = null, bool auto = true) => new() { Unit = unit, Mode = mode, Url = url, AutoRestart = auto };
        var (s, error) = HostControl.Hub.Pages.Servers.MonitorModel.Build(form,
            [Row("dockerweb/a", "containers"), Row("dockerweb/b", "url", " http://127.0.0.1:28001/health.php "), Row("compose/c", "off"), Row("compose/d", "containers", auto: false),
             Row("compose/e", "url", "http://127.0.0.1:5000/api/health, http://127.0.0.1:5001/api/health")]);
        Assert.Null(error);
        Assert.Equal(300, s!.IntervalSeconds);
        Assert.Equal(["a@example.com", "b@example.com"], s.MailTo);
        Assert.Equal(["http://127.0.0.1:5000/api/health", "http://127.0.0.1:5001/api/health"], MonitorCheck.AllUrls(s.Checks!.Single(c => c.Unit == "compose/e")));
        Assert.Equal(["dockerweb/b url", "compose/c off", "compose/d no-restart", "compose/e url"],
            s.Checks!.Select(c => $"{c.Unit} {(!c.Enabled ? "off" : c.Url is not null ? "url" : !c.AutoRestart ? "no-restart" : "?")}"));
        Assert.Equal("http://127.0.0.1:28001/health.php", s.Checks![0].Url);
        Assert.Contains("Adresse", HostControl.Hub.Pages.Servers.MonitorModel.Build(form, [Row("dockerweb/b", "url")]).Error);
    }

    [Fact]
    public async Task Pulseservice_checks_are_taken_over_and_its_cron_switched_off()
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

        var info = await _pulse.ReadAsync(default);
        Assert.NotNull(info);
        Assert.True(info.CronActive);
        Assert.Equal(["dockerweb/shop http://127.0.0.1:28001/health.php", "compose/wiki http://127.0.0.1:33004/healthz http://127.0.0.1:33005/api/health"],
            info.Checks.Select(c => $"{c.Unit} {string.Join(' ', MonitorCheck.AllUrls(c))}"));
        Assert.Equal(2, info.Unmapped.Count);

        var (ok, text) = await _pulse.SetCronAsync(false, default);
        Assert.True(ok, text);
        Assert.Contains("#hostcontrol-off# */5 * * * * /usr/local/bin/pulseservice.sh", _runner.Crontab);
        Assert.Contains("\n0 3 * * * /root/backup\n", _runner.Crontab);
        Assert.False((await _pulse.ReadAsync(default))!.CronActive);

        Assert.True((await _pulse.SetCronAsync(true, default)).Ok);
        Assert.True((await _pulse.ReadAsync(default))!.CronActive);
    }

    [Fact]
    public async Task Settings_and_events_survive_a_restart_of_the_agent()
    {
        Configure(new MonitorSettings(Enabled: true, MailTo: ["ops@example.com"]));
        _runner.Containers["web_blog"] = _runner.Containers["web_blog"] with { State = "exited" };
        await _monitor.RunOnceAsync(default);

        var dir = Path.Combine(_root, "conf");
        var again = new UnitMonitor(new AgentState(new AgentConfig { StagesRoot = _root, ComposeRoot = _root }, _key), null!, null!, null!, _runner,
            new MonitorOptions(dir), NullLogger<UnitMonitor>.Instance);
        var status = again.Status(null);
        Assert.True(status.Settings.Enabled);
        Assert.Equal(["ops@example.com"], status.Settings.MailTo);
        Assert.Equal("dockerweb/blog", Assert.Single(status.Events).Unit);
        again.Dispose();
    }

    /// <summary>docker, systemctl, sendmail and crontab of a pretend host.</summary>
    private sealed class HostRunner : IProcessRunner
    {
        public readonly Dictionary<string, (string State, string? Health, string Dir)> Containers = new(StringComparer.Ordinal);
        public readonly HashSet<string> Inactive = [];
        public readonly List<string> Restarts = [];
        public readonly List<string> Mails = [];
        public Action<string>? OnRestart;
        public string Crontab = "";

        public Task<ProcResult> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, string? workDir = null,
            Action<string>? onLine = null, CancellationToken ct = default, string? input = null)
        {
            string output = "";
            lock (this)
            {
                var names = Containers.Keys.ToList();
                switch (file, args.FirstOrDefault())
                {
                    case ("docker", "ps"):
                        output = string.Join("\n", names.Select(Id)) + "\n";
                        break;
                    case ("docker", "inspect"):
                        var sb = new StringBuilder();
                        foreach (var name in names)
                        {
                            var (state, health, dir) = Containers[name];
                            sb.Append(System.Text.Json.JsonSerializer.Serialize(new { Name = "/" + name, State = state, Health = health, Image = "img", StartedAt = "2026-12-01T10:00:00Z", WorkingDir = dir })).Append('\n');
                        }
                        output = sb.ToString();
                        break;
                    case ("systemctl", "show"):
                        output = string.Join("\n\n", args.Where(a => a.EndsWith(".service", StringComparison.Ordinal))
                            .Select(u => $"Id={u}\nActiveState={(Inactive.Contains(u) ? "inactive" : "active")}\nUnitFileState=enabled")) + "\n";
                        break;
                    case ("systemctl", "is-active"):
                        output = Inactive.Contains(args[^1]) ? "inactive\n" : "active\n";
                        break;
                    case ("systemctl", "restart"):
                        var unit = args[^1][..^".service".Length];
                        Restarts.Add(unit);
                        OnRestart?.Invoke(unit);
                        break;
                    case ("crontab", "-l"):
                        output = Crontab;
                        break;
                    case ("crontab", "-u"):
                        Crontab = input ?? "";
                        break;
                    default:
                        if (file.EndsWith("sendmail", StringComparison.Ordinal)) Mails.Add(input ?? "");
                        break;
                }
            }
            return Task.FromResult(new ProcResult(0, output, false));
        }

        private static string Id(string name) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name)));
    }
}
