using System.Net;
using System.Text;
using System.Text.Json;
using HostControl.Hub.Data;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Services;

/// <summary>A stage whose automatic image update is overdue.</summary>
public sealed record ImageLag(Server Server, StageImageState State, DateTimeOffset DueSince, string? Hold, bool Failed)
{
    public string Key => $"{Server.Id}/{State.Stage.Name}";
    public bool Production => ProductionRules.IsProduction(Server, State.Stage.Profile);
}

/// <summary>The last image update of a stage, for the mail.</summary>
public sealed record LastImageUpdate(string Result, DateTimeOffset At, string? ToVersion, string? Detail);

/// <summary>What the hub mailed about a lagging stage (kept in the data directory, so a restart does not mail again).</summary>
public sealed record LagNotice(string Server, string Stage, string? Version, DateTimeOffset FirstMail, DateTimeOffset LastMail);

/// <summary>What one check decided: mail or not, which stages are new and which no longer lag.</summary>
public sealed record LagDecision(bool Mail, bool Reminder, IReadOnlySet<string> New, IReadOnlyList<LagNotice> Resolved);

/// <summary>
/// Mails a warning when dockerweb stages stay behind their tag longer than <see cref="HubOptions.ImageLagWarnHours"/>
/// after their automatic update became due: when a stage starts lagging, every
/// <see cref="HubOptions.ImageLagRemindHours"/> while any still does, and once when they are all current again.
/// </summary>
public sealed class ImageLagAlerts(ImageService images, MailService mail, IServiceScopeFactory scopes, IOptions<HubOptions> options,
    ILogger<ImageLagAlerts> log)
{
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, LagNotice>? _notices;
    private DateTimeOffset _failedAt = DateTimeOffset.MinValue;
    private string? _offLogged;

    /// <summary>File of the notices; tests point it elsewhere.</summary>
    public string StatePath { get; set; } = Path.Combine(options.Value.DataPath, "image-lag-alerts.json");

    /// <summary>The stages of these servers whose update has been due for at least <paramref name="warn"/>.</summary>
    public static IReadOnlyList<ImageLag> Find(ImageService images, IEnumerable<Server> servers, DateTimeOffset now, TimeSpan warn) =>
        Find(images, servers.Select(s => (s, images.Cached(s.Id)?.Stages ?? [])), now, warn);

    /// <summary>The stages whose update has been due for at least <paramref name="warn"/>, from the given image states.</summary>
    public static IReadOnlyList<ImageLag> Find(ImageService images, IEnumerable<(Server Server, IReadOnlyList<StageImageState> Stages)> states,
        DateTimeOffset now, TimeSpan warn)
    {
        var lags = new List<ImageLag>();
        foreach (var (server, stages) in states)
        {
            foreach (var s in stages)
            {
                if (images.DueSince(server, s) is not { } due || now - due < warn) continue;
                var failed = s.Latest?.Digest is { } d && images.FailedDigest(server.Id, s.Stage.Name) == d;
                lags.Add(new ImageLag(server, s, due, images.AutoHold(server, s, now), failed));
            }
        }
        return lags.OrderByDescending(l => l.Production).ThenBy(l => l.Server.Name, StringComparer.Ordinal)
            .ThenBy(l => l.State.Stage.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Whether to mail now: a stage starts lagging, the reminder is due, or stages are current again. Nothing is said
    /// about the notices in <paramref name="unknown"/>, whose stage nobody could look at.
    /// </summary>
    public static LagDecision Decide(IReadOnlyDictionary<string, LagNotice> notices, IReadOnlyList<ImageLag> lags, DateTimeOffset now, TimeSpan remind,
        IReadOnlySet<string>? unknown = null)
    {
        var current = lags.Select(l => l.Key).ToHashSet(StringComparer.Ordinal);
        var added = current.Where(k => !notices.ContainsKey(k)).ToHashSet(StringComparer.Ordinal);
        var resolved = notices.Where(n => !current.Contains(n.Key) && unknown?.Contains(n.Key) != true).Select(n => n.Value).OrderBy(n => n.Server).ThenBy(n => n.Stage).ToList();
        var reminder = added.Count == 0 && lags.Count > 0 && remind > TimeSpan.Zero
                       && notices.Where(n => current.Contains(n.Key)).Max(n => n.Value.LastMail) + remind <= now;
        // The mail without any lag says that all stages are current: not while the state of one is unknown.
        var clear = resolved.Count > 0 && (lags.Count > 0 || unknown is not { Count: > 0 });
        return new LagDecision(added.Count > 0 || reminder || clear, reminder, added, resolved);
    }

    /// <summary>Looks at the cached image states of all servers and mails if <see cref="Decide"/> says so.</summary>
    public Task CheckAsync(IReadOnlyList<Server> servers, DateTimeOffset now, CancellationToken ct) =>
        CheckAsync(servers.Select(s => (s, images.Cached(s.Id)?.Stages)).ToList(), now, ct);

    /// <summary>Stages null: the hub does not know them (the agent has not answered since the hub started).</summary>
    internal async Task CheckAsync(IReadOnlyList<(Server Server, IReadOnlyList<StageImageState>? Stages)> states, DateTimeOffset now, CancellationToken ct)
    {
        var o = options.Value;
        if (o.ImageLagWarnHours <= 0) return;
        await _gate.WaitAsync(ct);
        try
        {
            _notices ??= Load();
            var lags = Find(images, states.Select(s => (s.Server, s.Stages ?? [])), now, TimeSpan.FromHours(o.ImageLagWarnHours));
            var unknown = _notices.Keys.Where(k => IsUnknown(k, states)).ToHashSet(StringComparer.Ordinal);
            var decision = Decide(_notices, lags, now, TimeSpan.FromHours(Math.Max(0, o.ImageLagRemindHours)), unknown);
            if (!decision.Mail) return;
            if (mail.Problem is { } problem || mail.Recipients.Count == 0)
            {
                var why = mail.Problem ?? "keine Empfänger eingestellt";
                if (_offLogged != why) log.LogWarning("{Count} stages lag behind their image, no mail: {Why}", lags.Count, why);
                _offLogged = why;
                return;
            }
            if (now - _failedAt < RetryAfterFailure) return;

            var last = await LastUpdatesAsync(lags, ct);
            var (subject, html, text) = Render(lags, decision, last, o, now);
            var ok = true;
            string? error = null;
            try
            {
                await mail.SendAsync(mail.Recipients, subject, html, text, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ok = false;
                error = ex.Message;
                _failedAt = now;
                log.LogWarning(ex, "image lag mail not sent");
            }
            await using (var scope = scopes.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AuditService>().WriteAsync("image-lag-mail", ok, user: "auto",
                    detail: ok ? $"{subject} → {string.Join(", ", mail.Recipients)}" : $"{subject}: {error}");
            if (!ok) return;

            _failedAt = DateTimeOffset.MinValue;
            var next = new Dictionary<string, LagNotice>(StringComparer.Ordinal);
            foreach (var l in lags)
            {
                var first = _notices.TryGetValue(l.Key, out var known) ? known.FirstMail : now;
                next[l.Key] = new LagNotice(l.Server.Name, l.State.Stage.Name, l.State.Latest?.Version, first, now);
            }
            foreach (var key in unknown) next.TryAdd(key, _notices[key]);
            _notices = next;
            Save(next);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>True when the agent or the registry did not tell how the stage of this notice is.</summary>
    private static bool IsUnknown(string key, IReadOnlyList<(Server Server, IReadOnlyList<StageImageState>? Stages)> states)
    {
        foreach (var (server, stages) in states)
        {
            if (!key.StartsWith($"{server.Id}/", StringComparison.Ordinal)) continue;
            return stages is null || stages.Any(s => s.State == "unknown" && key == $"{server.Id}/{s.Stage.Name}");
        }
        return false;
    }

    private async Task<IReadOnlyDictionary<string, LastImageUpdate>> LastUpdatesAsync(IReadOnlyList<ImageLag> lags, CancellationToken ct)
    {
        var result = new Dictionary<string, LastImageUpdate>(StringComparer.Ordinal);
        if (lags.Count == 0) return result;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
        foreach (var l in lags)
        {
            var row = await db.ImageUpdates.AsNoTracking()
                .Where(h => h.ServerId == l.Server.Id && h.Unit == l.State.Stage.Name && h.Kind == UnitKinds.Dockerweb && h.Result != "running")
                .OrderByDescending(h => h.StartedAt).FirstOrDefaultAsync(ct);
            if (row is not null) result[l.Key] = new LastImageUpdate(row.Result, row.FinishedAt ?? row.StartedAt, row.ToVersion, row.Detail);
        }
        return result;
    }

    private Dictionary<string, LagNotice> Load()
    {
        try
        {
            if (File.Exists(StatePath))
                return JsonSerializer.Deserialize<Dictionary<string, LagNotice>>(File.ReadAllText(StatePath), Json) is { } d
                    ? new Dictionary<string, LagNotice>(d, StringComparer.Ordinal)
                    : new(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "{Path} unreadable, starting without notices", StatePath);
        }
        return new(StringComparer.Ordinal);
    }

    private void Save(Dictionary<string, LagNotice> notices)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            var tmp = StatePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(notices, Json));
            File.Move(tmp, StatePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "{Path} not written", StatePath);
        }
    }

    // ---- the mail ----

    /// <summary>Subject, HTML and text of the warning.</summary>
    public static (string Subject, string Html, string Text) Render(IReadOnlyList<ImageLag> lags, LagDecision decision,
        IReadOnlyDictionary<string, LastImageUpdate> last, HubOptions o, DateTimeOffset now)
    {
        var zone = UpdateWindow.Parse(o.ImageUpdateWindow, o.ImageUpdateTimeZone);
        string Local(DateTimeOffset? t) => t is { } v ? TimeZoneInfo.ConvertTime(v, zone.Zone).ToString("dd.MM.yyyy HH:mm") : "–";
        string Ago(DateTimeOffset t)
        {
            var d = now - t;
            return d.TotalHours < 48 ? $"{Math.Floor(d.TotalHours):0} h" : $"{Math.Floor(d.TotalDays):0} Tagen";
        }
        string Stages(int n) => n == 1 ? "1 Stage" : $"{n} Stages";
        var production = lags.Count(l => l.Production);

        var subject = lags.Count == 0
            ? "HostControl: Image-Updates wieder aktuell"
            : $"HostControl: {(decision.Reminder ? "weiterhin " : "")}{Stages(lags.Count)} bei Image-Updates im Rückstand" +
              (production > 0 ? $" ({production} Produktion)" : "");

        var lead = lags.Count == 0
            ? "Alle Stages, über die HostControl zuletzt gewarnt hat, sind nicht mehr im Rückstand."
            : $"Bei diesen Stages ist das automatische Image-Update seit mindestens {o.ImageLagWarnHours} h fällig, " +
              "ist aber nicht passiert. Sie laufen weiter mit dem alten Image, also ohne die Sicherheits- und Fehlerkorrekturen des neuen.";

        var html = new StringBuilder();
        var text = new StringBuilder();
        html.Append("""
            <!DOCTYPE html><html lang="de"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width">
            <title>HostControl</title></head>
            <body style="margin:0;padding:0;background:#f3f4f6;font-family:-apple-system,'Segoe UI',Roboto,Helvetica,Arial,sans-serif;color:#111827">
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:#f3f4f6"><tr><td align="center" style="padding:24px 12px">
            <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="max-width:760px;background:#ffffff;border-radius:8px;border:1px solid #e5e7eb">
            """);
        var color = lags.Count == 0 ? "#15803d" : production > 0 ? "#b91c1c" : "#b45309";
        html.Append($"""
            <tr><td style="padding:20px 24px;border-bottom:4px solid {color}">
            <div style="font-size:13px;color:#6b7280;letter-spacing:.04em;text-transform:uppercase">HostControl · Image-Updates</div>
            <div style="font-size:20px;font-weight:600;margin-top:4px">{E(subject["HostControl: ".Length..])}</div>
            </td></tr>
            <tr><td style="padding:16px 24px 8px 24px;font-size:14px;line-height:1.5">{E(lead)}</td></tr>
            """);
        text.AppendLine(subject).AppendLine().AppendLine(lead).AppendLine();

        if (lags.Count > 0)
        {
            html.Append("""
                <tr><td style="padding:8px 24px 16px 24px">
                <table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="border-collapse:collapse;font-size:13px">
                <tr style="background:#f9fafb;text-align:left;color:#374151">
                <th style="padding:8px;border-bottom:1px solid #e5e7eb">Server / Stage</th>
                <th style="padding:8px;border-bottom:1px solid #e5e7eb">Läuft</th>
                <th style="padding:8px;border-bottom:1px solid #e5e7eb">Neuestes Image</th>
                <th style="padding:8px;border-bottom:1px solid #e5e7eb">Fällig seit</th>
                </tr>
                """);
            foreach (var l in lags)
            {
                var s = l.State.Stage;
                var link = $"{o.PublicBase}/Units/{l.Server.Id}/{UnitKinds.Dockerweb}/{Uri.EscapeDataString(s.Name)}#image";
                var badges = (l.Production ? Badge("Produktion", "#b91c1c") : Badge("ohne Produktion", "#6b7280")) +
                             (decision.New.Contains(l.Key) ? Badge("neu", "#1d4ed8") : "");
                var why = Reason(l, last.GetValueOrDefault(l.Key), Local);
                html.Append($"""
                    <tr style="vertical-align:top">
                    <td style="padding:8px;border-top:1px solid #e5e7eb"><a href="{E(link)}" style="color:#1d4ed8;font-weight:600;text-decoration:none">{E(l.Server.Name)} / {E(s.Name)}</a><br>{badges}</td>
                    <td style="padding:8px;border-top:1px solid #e5e7eb;font-family:Consolas,Menlo,monospace">{E(s.Version ?? "?")}<br><span style="color:#6b7280;font-family:inherit">gebaut {E(Local(s.Created))}</span></td>
                    <td style="padding:8px;border-top:1px solid #e5e7eb;font-family:Consolas,Menlo,monospace">{E(l.State.Latest?.Version ?? "?")}<br><span style="color:#6b7280">gebaut {E(Local(l.State.Latest?.Created))}</span></td>
                    <td style="padding:8px;border-top:1px solid #e5e7eb;white-space:nowrap">{E(Local(l.DueSince))}<br><span style="color:#6b7280">seit {E(Ago(l.DueSince))}</span></td>
                    </tr>
                    <tr><td colspan="4" style="padding:0 8px 10px 8px;color:#374151">{E(why)}</td></tr>
                    """);
                text.AppendLine($"- {l.Server.Name} / {s.Name}{(l.Production ? " [Produktion]" : "")}{(decision.New.Contains(l.Key) ? " [neu]" : "")}")
                    .AppendLine($"  läuft {s.Version ?? "?"} (gebaut {Local(s.Created)}), neuestes {l.State.Latest?.Version ?? "?"} (gebaut {Local(l.State.Latest?.Created)})")
                    .AppendLine($"  fällig seit {Local(l.DueSince)} ({Ago(l.DueSince)})")
                    .AppendLine($"  {why}")
                    .AppendLine($"  {link}");
            }
            html.Append("</table></td></tr>");
            text.AppendLine();
        }

        if (decision.Resolved.Count > 0)
        {
            var list = string.Join(", ", decision.Resolved.Select(r => $"{r.Server} / {r.Stage}"));
            html.Append($"""
                <tr><td style="padding:0 24px 16px 24px;font-size:13px;line-height:1.5">
                <div style="background:#f0fdf4;border:1px solid #bbf7d0;border-radius:6px;padding:10px 12px">
                <strong style="color:#15803d">Nicht mehr im Rückstand:</strong> {E(list)}<br>
                <span style="color:#6b7280">aktualisiert, ohne automatische Updates, gestoppt oder entfernt</span></div></td></tr>
                """);
            text.AppendLine($"Nicht mehr im Rückstand: {list}").AppendLine();
        }

        var rules = $"Regeln: Updates nachts {zone} ({zone.Zone.Id}). Produktion bekommt nur Images, die auf einem Server ohne Produktion " +
                    $"erfolgreich laufen, und erst {o.ImageProductionDelayHours} h nach dem ersten neueren Image dort. Gewarnt wird {o.ImageLagWarnHours} h " +
                    (o.ImageLagRemindHours > 0 ? $"nach Fälligkeit, Erinnerung alle {o.ImageLagRemindHours} h." : "nach Fälligkeit, ohne Erinnerung.");
        html.Append($"""
            <tr><td style="padding:12px 24px 20px 24px;font-size:12px;line-height:1.5;color:#6b7280;border-top:1px solid #e5e7eb">
            {E(rules)}<br>Von Hand: Stage-Seite → <em>Jetzt aktualisieren</em>, oder Server-Seite → <em>Alle aktualisieren</em>.<br>
            <a href="{E(o.PublicBase)}/" style="color:#1d4ed8">{E(o.PublicBase)}</a> · {E(Local(now))}</td></tr>
            </table></td></tr></table></body></html>
            """);
        text.AppendLine(rules).AppendLine($"{o.PublicBase}/");
        return (subject, html.ToString(), text.ToString());
    }

    /// <summary>The warning with made-up stages, for <c>hostcontrol admin mail-test</c>.</summary>
    public static (string Subject, string Html, string Text) Example(HubOptions o, DateTimeOffset now)
    {
        const string reference = "ghcr.io/cpfaffinger/dockerweb:php85";
        var latest = new RegistryImage(reference, "sha256:" + new string('b', 64), "8.5.14-20261217-d1e771c", now.AddDays(-3), null, now);
        StageImageState State(string name, string profile) =>
            new(new StageImage(name, $"web_{name}", reference, null, "sha256:" + new string('a', 64), "8.5.13-20261203-ae6a2ea",
                now.AddDays(-14), true, null, "running", profile), latest, "update", "");
        var prd = new Server { Id = Guid.Empty, Name = "beispiel-prd", Production = true };
        var dev = new Server { Id = Guid.Empty, Name = "beispiel-dev" };
        ImageLag[] lags =
        [
            new(prd, State("shop_example_com", "prd"), now.AddHours(-31), "wartet, bis dieses Image auf einem Server ohne Produktion erfolgreich läuft", false),
            new(dev, State("dev_example_com", "dev"), now.AddHours(-50), null, true),
        ];
        var decision = new LagDecision(true, false, new HashSet<string>([lags[0].Key]), []);
        var last = new Dictionary<string, LastImageUpdate>
        {
            [lags[1].Key] = new("rolled-back", now.AddHours(-26), "8.5.14-20261217-d1e771c", "container web_dev_example_com did not get healthy within 180 s"),
        };
        var (subject, html, text) = Render(lags, decision, last, o, now);
        const string note = "TESTMAIL – Beispieldaten, nichts davon ist echt. So sieht die Warnung aus, wenn Stages im Rückstand sind.";
        html = html.Replace("<body style=\"", "<body data-example=\"1\" style=\"", StringComparison.Ordinal)
            .Replace("""<tr><td style="padding:16px 24px 8px 24px;""",
                $"""<tr><td style="padding:12px 24px 0 24px"><div style="background:#fef3c7;border:1px solid #fcd34d;border-radius:6px;padding:8px 12px;font-size:13px">{E(note)}</div></td></tr><tr><td style="padding:16px 24px 8px 24px;""", StringComparison.Ordinal);
        return ("[Test] " + subject, html, note + "\n\n" + text);
    }

    /// <summary>Why the stage did not get its update, as far as the hub can tell.</summary>
    internal static string Reason(ImageLag l, LastImageUpdate? last, Func<DateTimeOffset?, string> local)
    {
        var parts = new List<string>();
        if (l.Failed) parts.Add("Das Update auf dieses Image wurde zurückgerollt, der Container wurde damit nicht gesund; automatisch wird es nicht erneut versucht.");
        else if (l.Hold is { } hold) parts.Add($"Automatik: {hold}.");
        else parts.Add("Die Automatik würde jetzt aktualisieren, hat es im letzten Fenster aber nicht getan (Agent erreichbar? Hub lief?).");
        if (last is not null)
            parts.Add($"Letztes Update {local(last.At)}: {last.Result}{(last.ToVersion is { } v ? $" → {v}" : "")}" +
                      (last.Result is "updated" or "current" || string.IsNullOrWhiteSpace(last.Detail) ? "" : $" ({Short(last.Detail)})") + ".");
        else parts.Add("Noch kein Update dieser Stage im Verlauf.");
        return string.Join(" ", parts);
    }

    private static string Short(string s)
    {
        var line = s.ReplaceLineEndings(" ").Trim();
        return line.Length > 200 ? line[..200] + "…" : line;
    }

    private static string Badge(string text, string color) =>
        $"""<span style="display:inline-block;margin:4px 4px 0 0;padding:1px 6px;border-radius:9px;font-size:11px;color:#fff;background:{color}">{E(text)}</span>""";

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
}
