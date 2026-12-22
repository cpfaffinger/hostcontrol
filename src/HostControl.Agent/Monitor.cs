using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HostControl.Protocol;

namespace HostControl.Agent;

/// <summary>Where the monitor keeps its files, and timing overrides for tests.</summary>
public sealed record MonitorOptions(string Dir)
{
    /// <summary>Wait before the first round after the agent started (containers come up after a reboot).</summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Factor for every wait of the monitor (tests use a tiny one).</summary>
    public double TimeScale { get; init; } = 1;

    /// <summary>The clock for the restart window (tests move it).</summary>
    public Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.UtcNow;

    public string SendmailPath { get; init; } = "/usr/sbin/sendmail";
    /// <summary>Config file of the cron script this monitor replaces; its checks are taken over once.</summary>
    public string LegacyConfig { get; init; } = "/etc/pulseservice.conf";
}

/// <summary>
/// Watches the units of this host on its own, also while the hub is unreachable (it replaces the old
/// monitoring cron script). A unit is down when its check fails <see cref="MonitorSettings.Attempts"/> times
/// in a row. Then the monitor restarts it through its systemd service - at most MaxRestarts times within the
/// restart window, after that it only reports until the unit is healthy again - and mails the recipients.
/// Units whose systemd service is not active were stopped on purpose and are left alone, and nothing is
/// restarted while a job of the unit (backup, restore, start/stop) or an agent update runs.
/// </summary>
public sealed class UnitMonitor(AgentState agent, HostInventory inventory, UnitOperations ops, JobManager jobs, IProcessRunner runner,
    MonitorOptions options, ILogger<UnitMonitor> log) : BackgroundService
{
    private const int MaxEvents = 300;
    private static readonly TimeSpan RestartJobTimeout = TimeSpan.FromMinutes(16);

    private readonly ConcurrentDictionary<string, UnitState> _states = new(StringComparer.Ordinal);
    private readonly List<MonitorEvent> _events = LoadEvents(options.Dir);
    private readonly SemaphoreSlim _wake = new(0);
    private readonly HttpClient _http = CreateHttpClient();
    private MonitorSettings _settings = LoadSettings(options.Dir, log);
    private DateTimeOffset? _lastRunAt;

    /// <summary>What is wrong with a unit. <see cref="Unknown"/>: docker itself did not answer, a restart of the unit would not help.</summary>
    private sealed record Failure(string Text, bool Unknown = false);

    private sealed class UnitState
    {
        public string Mode = "off";
        public string? Url;
        public IReadOnlyList<string>? MoreUrls;
        public bool AutoRestart = true;
        public string Status = "pending";
        /// <summary>
        /// The last status that was a problem (failing, restarted, suspended) until the unit is healthy, stopped or no
        /// longer watched. <see cref="Status"/> does not tell: it is "busy" while a job runs or systemd starts the unit.
        /// </summary>
        public string? Incident;
        public string? Detail;
        public DateTimeOffset? CheckedAt;
        public DateTimeOffset? Since;
        public readonly List<DateTimeOffset> Restarts = [];
        public DateTimeOffset? LastRestartAt;
    }

    public static string SettingsPath(string dir) => Path.Combine(dir, "monitor.json");
    public static string EventsPath(string dir) => Path.Combine(dir, "monitor-events.json");

    public MonitorSettings Settings => _settings;

    // --- settings ---------------------------------------------------------------------------------------------

    /// <summary>Checks and normalizes settings from the hub; returns the error text when they are not usable.</summary>
    public static (MonitorSettings? Settings, string? Error) Normalize(MonitorSettings? s)
    {
        if (s is null) return (null, "settings missing");
        if (s.IntervalSeconds is < 60 or > 3600) return (null, "intervalSeconds must be 60-3600");
        if (s.Attempts is < 1 or > 10) return (null, "attempts must be 1-10");
        if (s.RetryDelaySeconds is < 5 or > 120) return (null, "retryDelaySeconds must be 5-120");
        if (s.MaxRestarts is < 1 or > 20) return (null, "maxRestarts must be 1-20");
        if (s.RestartWindowMinutes is < 10 or > 1440) return (null, "restartWindowMinutes must be 10-1440");
        var mail = new List<string>();
        foreach (var raw in s.MailTo ?? [])
        {
            var m = raw?.Trim() ?? "";
            if (m.Length == 0) continue;
            if (!IsMailAddress(m)) return (null, $"not a mail address: '{m}'");
            if (!mail.Contains(m, StringComparer.OrdinalIgnoreCase)) mail.Add(m);
        }
        var from = string.IsNullOrWhiteSpace(s.MailFrom) ? null : s.MailFrom.Trim();
        if (from is not null && !IsMailAddress(from.Replace("{host}", "host", StringComparison.Ordinal))) return (null, $"not a sender address: '{from}'");
        var checks = new List<MonitorCheck>();
        foreach (var c in s.Checks ?? [])
        {
            var unit = c.Unit?.Trim() ?? "";
            var slash = unit.IndexOf('/');
            if (slash <= 0 || !UnitKinds.IsValid(unit[..slash]) || !UnitNames.IsValid(unit[(slash + 1)..])) return (null, $"unit must be kind/name: '{unit}'");
            if (checks.Any(x => x.Unit == unit)) return (null, $"unit listed twice: {unit}");
            var urls = new List<string>();
            foreach (var raw in MonitorCheck.AllUrls(c))
            {
                var url = raw?.Trim() ?? "";
                if (url.Length == 0) continue;
                if (!(Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && string.IsNullOrEmpty(u.UserInfo)))
                    return (null, $"url of {unit} must be an absolute http(s) URL: '{url}'");
                if (!urls.Contains(url, StringComparer.Ordinal)) urls.Add(url);
            }
            if (urls.Count > 10) return (null, $"at most 10 urls per unit ({unit})");
            checks.Add(new MonitorCheck(unit, urls.FirstOrDefault(), c.AutoRestart, c.Enabled, urls.Count > 1 ? urls[1..] : null));
        }
        return (s with { MailTo = mail, MailFrom = from, Checks = checks }, null);
    }

    private static bool IsMailAddress(string s) =>
        Regex.IsMatch(s, @"^[^@\s<>,;""]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}$") && s.Length <= 254;

    public void Apply(MonitorSettings normalized)
    {
        AgentConfig.WriteOwnerOnly(SettingsPath(options.Dir), JsonSerializer.Serialize(normalized, ProtocolJson.Default.MonitorSettings));
        _settings = normalized;
        log.LogInformation("monitor settings changed: {State}, {Checks} own checks", normalized.Enabled ? "on" : "off", normalized.Checks?.Count ?? 0);
        _wake.Release();
    }

    private static MonitorSettings LoadSettings(string dir, ILogger log)
    {
        try
        {
            var path = SettingsPath(dir);
            if (!File.Exists(path)) return new MonitorSettings();
            var (s, error) = Normalize(JsonSerializer.Deserialize(File.ReadAllText(path), ProtocolJson.Default.MonitorSettings));
            if (s is not null) return s;
            log.LogWarning("monitor settings ignored: {Error}", error);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            log.LogWarning("monitor settings unreadable: {Error}", ex.Message);
        }
        return new MonitorSettings();
    }

    private static List<MonitorEvent> LoadEvents(string dir)
    {
        try
        {
            var path = EventsPath(dir);
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), ProtocolJson.Default.ListMonitorEvent) ?? [] : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return [];
        }
    }

    // --- status -------------------------------------------------------------------------------------------------

    public MonitorStatus Status(LegacyMonitorInfo? legacy)
    {
        var units = _states.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s =>
        {
            var u = s.Value;
            lock (u)
            {
                var since = options.Now() - TimeSpan.FromMinutes(_settings.RestartWindowMinutes);
                return new MonitorUnitState(s.Key, u.Mode, u.Url, u.AutoRestart, u.Status, u.Detail, u.CheckedAt, u.Since,
                    u.Restarts.Count(r => r > since), u.LastRestartAt, u.MoreUrls);
            }
        }).ToList();
        List<MonitorEvent> events;
        lock (_events) events = [.. _events];
        return new MonitorStatus(_settings, _lastRunAt, units, events, legacy);
    }

    private void AddEvent(string unit, string type, string text)
    {
        lock (_events)
        {
            var id = _events.Count == 0 ? 1 : _events[^1].Id + 1;
            _events.Add(new MonitorEvent(id, DateTimeOffset.UtcNow, unit, type, text));
            if (_events.Count > MaxEvents) _events.RemoveRange(0, _events.Count - MaxEvents);
            try
            {
                AgentConfig.WriteOwnerOnly(EventsPath(options.Dir), JsonSerializer.Serialize(_events, ProtocolJson.Default.ListMonitorEvent));
            }
            catch (IOException ex)
            {
                log.LogWarning("monitor events not saved: {Error}", ex.Message);
            }
        }
        log.LogInformation("monitor {Unit}: {Type} - {Text}", unit, type, text);
    }

    // --- rounds -------------------------------------------------------------------------------------------------

    private TimeSpan Scaled(TimeSpan t) => TimeSpan.FromMilliseconds(Math.Max(1, t.TotalMilliseconds * options.TimeScale));

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            await _wake.WaitAsync(Scaled(options.StartDelay), stop);
            while (!stop.IsCancellationRequested)
            {
                var s = _settings;
                if (s.Enabled)
                {
                    try
                    {
                        await RunOnceAsync(stop);
                    }
                    catch (Exception ex) when (!stop.IsCancellationRequested)
                    {
                        log.LogWarning("monitor round failed: {Error}", ex.Message);
                    }
                }
                await _wake.WaitAsync(Scaled(TimeSpan.FromSeconds(s.Enabled ? s.IntervalSeconds : 60)), stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // agent stops
        }
    }

    /// <summary>One round over all units (public for tests).</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        var s = _settings;
        var defs = inventory.Discover();
        var systemd = await inventory.SystemdAsync(defs.Select(d => d.SystemdUnit).ToList(), ct);
        IReadOnlyList<HostInventory.DockerContainer>? containers;
        try
        {
            containers = await inventory.ContainersAsync(ct);
        }
        catch (InvalidOperationException ex)
        {
            // docker does not answer: the units ask again on their own, those watched by URL do not need it.
            log.LogWarning("monitor: {Error}", ex.Message);
            containers = null;
        }
        var checks = (s.Checks ?? []).ToDictionary(c => c.Unit, StringComparer.Ordinal);
        await Parallel.ForEachAsync(defs, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (def, token) => await CheckUnitAsync(def, s, checks.GetValueOrDefault(def.Key), systemd, containers, token));
        foreach (var gone in _states.Keys.Except(defs.Select(d => d.Key)).ToList()) _states.TryRemove(gone, out _);
        _lastRunAt = DateTimeOffset.UtcNow;
    }

    private async Task CheckUnitAsync(UnitDef def, MonitorSettings s, MonitorCheck? own, IReadOnlyDictionary<string, (string Active, string Enabled)> systemd,
        IReadOnlyList<HostInventory.DockerContainer>? containers, CancellationToken ct)
    {
        var st = _states.GetOrAdd(def.Key, _ => new UnitState());
        var check = own ?? (s.WatchAll ? new MonitorCheck(def.Key) : null);
        lock (st)
        {
            st.Mode = check is null || !check.Enabled ? "off" : MonitorCheck.AllUrls(check).Count == 0 ? "containers" : "url";
            st.Url = check?.Url;
            st.MoreUrls = check?.MoreUrls;
            st.AutoRestart = check?.AutoRestart ?? false;
        }
        if (check is null || !check.Enabled)
        {
            SetStatus(st, "off", null);
            return;
        }

        var (active, _) = systemd.GetValueOrDefault(def.SystemdUnit, ("unknown", ""));
        // First, as systemd reports a unit that is being restarted as inactive for a moment.
        if (active is "activating" or "deactivating" or "reloading" || jobs.IsClosed || jobs.IsBusy(def))
        {
            SetStatus(st, "busy", active is "activating" or "deactivating" or "reloading" ? $"systemd: {active}" : "job running");
            return;
        }
        // A oneshot service stays "active" while its containers run; "inactive" means someone stopped the unit.
        if (active is "inactive" or "unknown")
        {
            SetStatus(st, "stopped", $"systemd: {active}");
            return;
        }

        var failure = await ProbeAsync(def, check, containers, ct);
        for (var attempt = 2; failure is not null && attempt <= s.Attempts; attempt++)
        {
            await Task.Delay(Scaled(TimeSpan.FromSeconds(s.RetryDelaySeconds)), ct);
            if (jobs.IsClosed || jobs.IsBusy(def))
            {
                SetStatus(st, "busy", "job running");
                return;
            }
            failure = await ProbeAsync(def, check, null, ct);
        }

        if (failure is null)
        {
            string? previous;
            lock (st) previous = st.Incident;
            SetStatus(st, "ok", null);
            if (previous is not null)
            {
                AddEvent(def.Key, "recovered", "läuft wieder");
                await MailAsync(s, def, "läuft wieder", $"{def.Key} ist wieder gesund (vorher: {StatusText(previous)}).", ct);
            }
            return;
        }
        await HandleDownAsync(def, st, check, s, failure, ct);
    }

    private async Task HandleDownAsync(UnitDef def, UnitState st, MonitorCheck check, MonitorSettings s, Failure problem, CancellationToken ct)
    {
        var failure = problem.Text;
        string? previous;
        int restartsInWindow;
        lock (st)
        {
            previous = st.Incident;
            var since = options.Now() - TimeSpan.FromMinutes(s.RestartWindowMinutes);
            st.Restarts.RemoveAll(r => r <= since);
            restartsInWindow = st.Restarts.Count;
        }
        var attempts = $"{s.Attempts}× im Abstand von {s.RetryDelaySeconds} s";

        if (problem.Unknown)
        {
            // Nobody knows how the containers are: an open incident stays as it is.
            SetStatus(st, previous ?? "failing", failure);
            if (previous is null)
            {
                AddEvent(def.Key, "down", failure);
                await MailAsync(s, def, "nicht prüfbar", $"Docker antwortet nicht, der Zustand von {def.Key} ist unbekannt ({attempts} versucht): {failure}\nDie Unit wird deshalb nicht neu gestartet.", ct);
            }
            return;
        }
        if (!check.AutoRestart)
        {
            SetStatus(st, "failing", failure);
            if (previous != "failing")
            {
                AddEvent(def.Key, "down", failure);
                await MailAsync(s, def, "gestört", $"Die Prüfung von {def.Key} ist {attempts} fehlgeschlagen: {failure}\nAutomatischer Neustart ist für diese Unit aus.", ct);
            }
            return;
        }
        // Once suspended until it is healthy again, also when the restarts are older than the window by then.
        if (previous == "suspended" || restartsInWindow >= s.MaxRestarts)
        {
            SetStatus(st, "suspended", failure);
            if (previous != "suspended")
            {
                AddEvent(def.Key, "suspended", $"{failure}; {restartsInWindow} Neustarts in {s.RestartWindowMinutes} min – keine weiteren automatischen Neustarts");
                await MailAsync(s, def, "automatische Neustarts ausgesetzt",
                    $"{def.Key} ist weiterhin gestört ({failure}), obwohl es in den letzten {s.RestartWindowMinutes} Minuten {restartsInWindow}-mal neu gestartet wurde.\n" +
                    "Weitere automatische Neustarts sind ausgesetzt, bis die Unit wieder gesund ist. Bitte selbst nachsehen.", ct);
            }
            return;
        }

        var job = ops.Lifecycle(def, "restart");
        if (job is null)
        {
            SetStatus(st, "busy", "job running");
            return;
        }
        lock (st)
        {
            st.Restarts.Add(options.Now());
            st.LastRestartAt = options.Now();
        }
        log.LogWarning("monitor {Unit}: down ({Failure}) - restarting", def.Key, failure);
        var done = await WaitForJobAsync(job.Id, ct);
        if (done?.State != JobStates.Succeeded)
        {
            var tail = string.Join(" | ", (done?.Output ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(3));
            var text = $"{failure}; Neustart fehlgeschlagen (Exit {done?.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"}): {tail}";
            SetStatus(st, "failing", text);
            AddEvent(def.Key, "restart-failed", text);
            await MailAsync(s, def, "Neustart fehlgeschlagen", $"Die Prüfung von {def.Key} ist {attempts} fehlgeschlagen: {failure}\nDer automatische Neustart ist fehlgeschlagen:\n{done?.Output?.Trim()}", ct);
            return;
        }

        // Give it time to come up, then say in one mail whether the restart helped.
        var after = problem;
        for (var i = 0; i < 4 && after is not null; i++)
        {
            await Task.Delay(Scaled(TimeSpan.FromSeconds(s.RetryDelaySeconds)), ct);
            after = await ProbeAsync(def, check, null, ct);
        }
        var n = restartsInWindow + 1;
        if (after is null)
        {
            SetStatus(st, "ok", null);
            AddEvent(def.Key, "restarted", $"{failure} – neu gestartet, läuft wieder");
            await MailAsync(s, def, "neu gestartet – läuft wieder",
                $"Die Prüfung von {def.Key} ist {attempts} fehlgeschlagen: {failure}\nDie Unit wurde über ihren systemd-Dienst neu gestartet und ist wieder gesund.\n" +
                $"Automatischer Neustart {n} von höchstens {s.MaxRestarts} in {s.RestartWindowMinutes} Minuten.", ct);
        }
        else
        {
            SetStatus(st, "restarted", after.Text);
            AddEvent(def.Key, "restarted", $"{failure} – neu gestartet, weiterhin gestört: {after.Text}");
            await MailAsync(s, def, "neu gestartet – weiterhin gestört",
                $"Die Prüfung von {def.Key} ist {attempts} fehlgeschlagen: {failure}\nDie Unit wurde neu gestartet, ist aber noch nicht gesund: {after.Text}\n" +
                $"Automatischer Neustart {n} von höchstens {s.MaxRestarts} in {s.RestartWindowMinutes} Minuten; die nächste Runde prüft erneut.", ct);
        }
    }

    private async Task<JobInfo?> WaitForJobAsync(string id, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow + RestartJobTimeout;
        while (DateTimeOffset.UtcNow < until)
        {
            var job = jobs.Get(id);
            if (job is null || job.State != JobStates.Running) return job;
            await Task.Delay(Scaled(TimeSpan.FromSeconds(2)), ct);
        }
        return jobs.Get(id);
    }

    private static void SetStatus(UnitState st, string status, string? detail)
    {
        lock (st)
        {
            st.Incident = status switch
            {
                "failing" or "restarted" or "suspended" => status,
                "busy" => st.Incident,
                _ => null,
            };
            if (st.Status != status) st.Since = DateTimeOffset.UtcNow;
            st.Status = status;
            st.Detail = detail;
            st.CheckedAt = DateTimeOffset.UtcNow;
        }
    }

    private static string StatusText(string status) => status switch
    {
        "failing" => "gestört",
        "restarted" => "neu gestartet, noch gestört",
        "suspended" => "Neustarts ausgesetzt",
        _ => status,
    };

    // --- probes -------------------------------------------------------------------------------------------------

    /// <summary>Null when healthy, else what is wrong.</summary>
    private async Task<Failure?> ProbeAsync(UnitDef def, MonitorCheck check, IReadOnlyList<HostInventory.DockerContainer>? containers, CancellationToken ct)
    {
        var urls = MonitorCheck.AllUrls(check);
        if (urls.Count > 0)
        {
            // All of them must answer; the first problem is enough (and names the URL when there are several).
            foreach (var url in urls)
            {
                if (await ProbeUrlAsync(url, ct) is { } problem) return new Failure(urls.Count == 1 ? problem : $"{url}: {problem}");
            }
            return null;
        }
        try
        {
            containers ??= await inventory.ContainersAsync(ct);
        }
        catch (InvalidOperationException ex)
        {
            return new Failure(ex.Message, Unknown: true);
        }
        return ContainerProblem(def, containers) is { } text ? new Failure(text) : null;
    }

    /// <summary>What is wrong with the containers of the unit, or null when they all run (or finished their one-shot job) and none is unhealthy.</summary>
    public static string? ContainerProblem(UnitDef def, IReadOnlyList<HostInventory.DockerContainer> all)
    {
        var mine = all.Where(c => def.Kind == UnitKinds.Dockerweb
            ? c.Name == def.ContainerName || PathEquals(c.WorkingDir, def.Path)
            : PathEquals(c.WorkingDir, def.Path)).ToList();
        if (mine.Count == 0) return "keine Container";
        // A finished one-shot container (init, migration) is not down; restarting the unit for it would loop.
        var down = mine.Where(c => c.State != "running" && !c.Completed).ToList();
        if (down.Count > 0) return string.Join(", ", down.Select(c => $"Container {c.Name} {c.State}"));
        var unhealthy = mine.Where(c => c.Health == "unhealthy").ToList();
        if (unhealthy.Count > 0) return string.Join(", ", unhealthy.Select(c => $"Container {c.Name} unhealthy"));
        return null;

        static bool PathEquals(string? a, string b) => a is not null && string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.Ordinal);
    }

    private async Task<string?> ProbeUrlAsync(string url, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return response.IsSuccessStatusCode ? null : $"HTTP {(int)response.StatusCode}";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "keine Antwort in 10 s";
        }
        catch (HttpRequestException ex)
        {
            return "nicht erreichbar: " + (ex.InnerException?.Message ?? ex.Message);
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            UseProxy = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            // Containers often publish only TLS with a self-signed certificate; the certificate is not what is watched.
            SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true },
        };
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"hostcontrol-agent/{ProtocolInfo.ProductVersion} (monitor)");
        return http;
    }

    // --- mail ---------------------------------------------------------------------------------------------------

    /// <summary>Mails all recipients through the local sendmail (Postfix), like the old cron script did.</summary>
    private async Task MailAsync(MonitorSettings s, UnitDef def, string what, string text, CancellationToken ct)
    {
        if (s.MailTo is not { Count: > 0 } to) return;
        var host = Dns.GetHostName();
        var link = string.IsNullOrEmpty(agent.Config.HubUrl) ? null : $"{agent.Config.HubUrl}/Units/{agent.Config.ServerId}/{def.Kind}/{def.Name}";
        var body = new StringBuilder()
            .AppendLine(text)
            .AppendLine()
            .AppendLine($"Server:  {agent.Config.Name} ({host})")
            .AppendLine($"Unit:    {def.Key} (systemd {def.SystemdUnit})")
            .AppendLine($"Zeit:    {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        if (link is not null) body.AppendLine($"Hub:     {link}");
        body.AppendLine().Append("Diese Mail kommt von der Überwachung des HostControl-Agents.");
        var (ok, error) = await SendMailAsync(s, to, $"[HostControl] {agent.Config.Name}: {def.Name} {what}", body.ToString(), def.Key, ct);
        if (!ok) AddEvent(def.Key, "mail-failed", error!);
    }

    public async Task<(bool Ok, string? Error)> SendMailAsync(MonitorSettings s, IReadOnlyList<string> to, string subject, string body, string? unit, CancellationToken ct)
    {
        var host = Dns.GetHostName();
        var slug = new string(host.ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.').ToArray());
        var from = (s.MailFrom ?? "hostcontrol@{host}").Replace("{host}", slug, StringComparison.Ordinal);
        var message = new StringBuilder()
            .Append("From: ").Append(from).Append('\n')
            .Append("To: ").Append(string.Join(", ", to)).Append('\n')
            .Append("Subject: ").Append(EncodeHeader(subject)).Append('\n')
            .Append("MIME-Version: 1.0\n")
            .Append("Content-Type: text/plain; charset=UTF-8\n")
            .Append("Content-Transfer-Encoding: 8bit\n")
            .Append("Auto-Submitted: auto-generated\n");
        if (unit is not null) message.Append("X-HostControl-Unit: ").Append(unit).Append('\n');
        message.Append('\n').Append(body.Replace("\r", "")).Append('\n');
        var r = await runner.RunAsync(options.SendmailPath, ["-t", "-i"], TimeSpan.FromSeconds(60), ct: ct, input: message.ToString());
        if (r.Ok) return (true, null);
        var error = r.ExitCode == ProcessRunner.CannotStart ? $"{options.SendmailPath} fehlt (Postfix installieren)" : $"sendmail Exit {r.ExitCode}: {r.Output.Trim()}";
        log.LogWarning("monitor mail failed: {Error}", error);
        return (false, error);
    }

    private static string EncodeHeader(string text) =>
        text.All(c => c < 128) ? text : "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "?=";

    public override void Dispose()
    {
        _http.Dispose();
        _wake.Dispose();
        base.Dispose();
    }
}

/// <summary>
/// The old monitoring cron script (a shell script in root's crontab with an ini file of URL checks and restart
/// commands): reads its checks so the monitor can take them over, and switches its cron entry off.
/// </summary>
public sealed class LegacyMonitor(IProcessRunner runner, HostInventory inventory, MonitorOptions options)
{
    private const string Marker = "#hostcontrol-off# ";
    private const string Script = "pulseservice.sh";
    private static readonly Regex Restart = new(@"^systemctl\s+restart\s+(dockerweb|docker-compose)@([A-Za-z0-9][A-Za-z0-9._-]*?)(?:\.service)?\s*$", RegexOptions.CultureInvariant);

    /// <summary>The checks of the config file, mapped to units of this host, or null without config file.</summary>
    public async Task<LegacyMonitorInfo?> ReadAsync(CancellationToken ct)
    {
        if (!File.Exists(options.LegacyConfig)) return null;
        var (checks, unmapped) = Parse(await File.ReadAllTextAsync(options.LegacyConfig, ct), inventory.Discover());
        var cron = await runner.RunAsync("crontab", ["-l", "-u", "root"], TimeSpan.FromSeconds(10), ct: ct);
        return new LegacyMonitorInfo(cron.Ok && IsActive(cron.Output), checks, unmapped);
    }

    public static (List<MonitorCheck> Checks, List<string> Unmapped) Parse(string conf, IReadOnlyList<UnitDef> units)
    {
        var checks = new List<MonitorCheck>();
        var unmapped = new List<string>();
        string? section = null, url = null, command = null;
        void Flush()
        {
            if (section is null || url is null || command is null) return;
            var m = Restart.Match(command);
            var unit = m.Success
                ? units.FirstOrDefault(u => u.SystemdUnit == $"{m.Groups[1].Value}@{m.Groups[2].Value}")
                : null;
            if (unit is null) unmapped.Add($"[{section}] {command}");
            else if (checks.FindIndex(c => c.Unit == unit.Key) is var i and >= 0)
            {
                // Several entries for one unit (e.g. web and ingest of one compose project): all URLs are checked.
                var c = checks[i];
                if (!MonitorCheck.AllUrls(c).Contains(url, StringComparer.Ordinal)) checks[i] = c with { MoreUrls = [.. c.MoreUrls ?? [], url] };
            }
            else checks.Add(new MonitorCheck(unit.Key, url));
        }
        foreach (var raw in conf.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line[0] == '[' && line[^1] == ']')
            {
                Flush();
                (section, url, command) = (line[1..^1], null, null);
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var (key, value) = (line[..eq].Trim(), line[(eq + 1)..].Trim());
            if (key == "url") url = value;
            else if (key == "command") command = value;
        }
        Flush();
        return (checks, unmapped);
    }

    public static bool IsActive(string crontab) =>
        crontab.Replace("\r", "").Split('\n').Any(l => !l.TrimStart().StartsWith('#') && l.Contains(Script, StringComparison.Ordinal));

    /// <summary>Comments out (or back in) root's crontab lines that run the old script. Returns what happened.</summary>
    public async Task<(bool Ok, string Text)> SetCronAsync(bool enabled, CancellationToken ct)
    {
        var current = await runner.RunAsync("crontab", ["-l", "-u", "root"], TimeSpan.FromSeconds(10), ct: ct);
        if (!current.Ok) return (false, "crontab -l failed: " + current.Output.Trim());
        var changed = 0;
        var lines = current.Output.Replace("\r", "").TrimEnd('\n').Split('\n').Select(l =>
        {
            if (!enabled && !l.TrimStart().StartsWith('#') && l.Contains(Script, StringComparison.Ordinal)) { changed++; return Marker + l; }
            if (enabled && l.StartsWith(Marker, StringComparison.Ordinal)) { changed++; return l[Marker.Length..]; }
            return l;
        }).ToList();
        if (changed == 0) return (true, enabled ? "no line of the old monitoring script was switched off by HostControl" : "the old monitoring script is not in root's crontab (already off)");
        var write = await runner.RunAsync("crontab", ["-u", "root", "-"], TimeSpan.FromSeconds(10), ct: ct, input: string.Join('\n', lines) + "\n");
        return write.Ok
            ? (true, enabled ? $"old monitoring script switched on again ({changed} line(s))" : $"old monitoring script switched off ({changed} line(s), marked '{Marker.Trim()}')")
            : (false, "crontab write failed: " + write.Output.Trim());
    }
}
