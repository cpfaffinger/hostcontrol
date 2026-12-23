using System.Net;
using System.Text;
using System.Text.Json;
using HostControl.Hub.Data;
using HostControl.Protocol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Services;

/// <summary>
/// One mail after the nightly window with the automatic updates that failed in it, to the recipients of the lag
/// warnings (<see cref="ImageLagAlerts"/>). Nothing is sent when all went well; a unit that a later attempt or a person
/// brought up to date counts as well.
/// </summary>
internal sealed class UpdateFailureAlerts(MailService mail, IServiceScopeFactory scopes, IOptions<HubOptions> options, ILogger log)
{
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(1);
    // Last night's entries also when the mail could not be sent for some hours, not those of the week before.
    private static readonly TimeSpan LookBack = TimeSpan.FromHours(36);
    private DateTimeOffset _failedAt = DateTimeOffset.MinValue;
    private string? _offLogged;
    // As in the file, which may not be writable: that must not become a mail every ten minutes.
    private long _mailedUpTo;

    // The highest history id that was mailed: a restart of the hub must not mail the same night again.
    private string StatePath => Path.Combine(options.Value.DataPath, "update-failure-mail.json");

    private sealed record State(long MailedUpTo);

    /// <summary>Mails what failed since the last mail. Call it outside the nightly window.</summary>
    public async Task CheckAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (now - _failedAt < RetryAfterFailure) return;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
        var since = now - LookBack;
        var rows = await db.ImageUpdates.AsNoTracking().Where(h => h.StartedAt > since).OrderBy(h => h.Id).ToListAsync(ct);
        // The last updates may still run when the window closes: one mail when all have finished.
        if (rows.Any(h => h is { Trigger: "auto", Result: "running" })) return;
        var mailed = Math.Max(_mailedUpTo, Load());
        var servers = await db.Servers.AsNoTracking().Select(s => s.Id).ToListAsync(ct);
        var failed = rows.GroupBy(h => (h.ServerId, h.Kind, h.Unit))
            .Select(unit => unit.LastOrDefault(h => h.Trigger == "auto" && IsFailure(h.Result)) is { } bad
                            && !unit.Any(h => h.Id > bad.Id && h.Result is "updated" or "current") ? bad : null)
            .OfType<ImageUpdate>().Where(h => h.Id > mailed && servers.Contains(h.ServerId))
            .OrderBy(h => h.Server, StringComparer.Ordinal).ThenBy(h => h.Kind, StringComparer.Ordinal).ThenBy(h => h.Unit, StringComparer.Ordinal).ToList();
        if (failed.Count == 0) return;
        if (mail.Problem is not null || mail.Recipients.Count == 0)
        {
            var why = mail.Problem ?? "keine Empfänger eingestellt";
            if (_offLogged != why) log.LogWarning("{Count} automatic updates failed, no mail: {Why}", failed.Count, why);
            _offLogged = why;
            return;
        }

        var (subject, html, text) = Render(failed, options.Value);
        string? error = null;
        try
        {
            await mail.SendAsync(mail.Recipients, subject, html, text, ct);
            Save(_mailedUpTo = failed.Max(h => h.Id));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = ex.Message;
            _failedAt = now;
            log.LogWarning(ex, "mail about failed updates not sent");
        }
        await scope.ServiceProvider.GetRequiredService<AuditService>().WriteAsync("update-failure-mail", error is null, user: "auto",
            detail: error is null ? $"{subject} → {string.Join(", ", mail.Recipients)}" : $"{subject}: {error}");
    }

    private static bool IsFailure(string result) => result is "failed" or "partial" or "rolled-back" or "rollback-failed";

    private long Load()
    {
        try
        {
            return File.Exists(StatePath) ? JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath))?.MailedUpTo ?? 0 : 0;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "{Path} unreadable", StatePath);
            return 0;
        }
    }

    private void Save(long id)
    {
        try
        {
            Directory.CreateDirectory(options.Value.DataPath);
            var tmp = StatePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new State(id)));
            File.Move(tmp, StatePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "{Path} not written", StatePath);
        }
    }

    /// <summary>Subject, HTML and text of the mail.</summary>
    internal static (string Subject, string Html, string Text) Render(IReadOnlyList<ImageUpdate> failed, HubOptions o)
    {
        var zone = UpdateWindow.Parse(o.ImageUpdateWindow, o.ImageUpdateTimeZone).Zone;
        var subject = failed.Count == 1 ? "HostControl: 1 automatisches Update fehlgeschlagen" : $"HostControl: {failed.Count} automatische Updates fehlgeschlagen";
        const string lead = "Diese automatischen Updates der letzten Nacht sind nicht durchgelaufen:";
        const string rest = "Ein zurückgerolltes Image probiert die Automatik nicht noch einmal; alles andere versucht sie im nächsten Fenster wieder. Von Hand geht es jederzeit auf der Seite der Unit.";
        var html = new StringBuilder($"""
            <!DOCTYPE html><html lang="de"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width"><title>HostControl</title></head>
            <body style="margin:0;padding:24px 12px;background:#f3f4f6;font-family:-apple-system,'Segoe UI',Roboto,Helvetica,Arial,sans-serif;font-size:14px;line-height:1.5;color:#111827">
            <div style="max-width:760px;margin:0 auto;background:#ffffff;border-radius:8px;border:1px solid #e5e7eb;padding:20px 24px">
            <div style="font-size:20px;font-weight:600">{E(subject["HostControl: ".Length..])}</div>
            <p>{lead}</p>
            """);
        var text = new StringBuilder().AppendLine(subject).AppendLine().AppendLine(lead).AppendLine();
        foreach (var h in failed)
        {
            var unit = $"{h.Server} / {(h.Kind == UnitKinds.Compose ? "Compose-Projekt " : "")}{h.Unit}";
            var link = $"{o.PublicBase}/Units/{h.ServerId}/{h.Kind}/{Uri.EscapeDataString(h.Unit)}#image";
            var at = TimeZoneInfo.ConvertTime(h.FinishedAt ?? h.StartedAt, zone).ToString("dd.MM.yyyy HH:mm");
            var cause = Cause(h.Detail);
            html.Append($"""
                <div style="padding:10px 0;border-top:1px solid #e5e7eb"><a href="{E(link)}" style="color:#1d4ed8;font-weight:600;text-decoration:none">{E(unit)}</a>
                <strong style="color:#b91c1c">{Label(h.Result)}</strong> <span style="color:#6b7280">{at}</span><br>{E(cause)}</div>
                """);
            text.AppendLine($"- {unit}: {Label(h.Result)} ({at})").AppendLine($"  {cause}").AppendLine($"  {link}");
        }
        html.Append($"""<p style="font-size:12px;color:#6b7280;border-top:1px solid #e5e7eb;padding-top:12px">{rest}</p></div></body></html>""");
        text.AppendLine().AppendLine(rest);
        return (subject, html.ToString(), text.ToString());
    }

    private static string Label(string result) => result switch
    {
        "rolled-back" => "zurückgerollt",
        "rollback-failed" => "Rollback fehlgeschlagen",
        "partial" => "teilweise fehlgeschlagen",
        _ => "fehlgeschlagen",
    };

    private static string Cause(string? detail)
    {
        var line = (detail ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "ohne Meldung";
        return line.Length > 300 ? line[..300] + "…" : line;
    }

    private static string E(string s) => WebUtility.HtmlEncode(s);
}
