using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HostControl.Hub.Pages.Servers;

/// <summary>
/// The agent's own unit monitor (successor of pulseservice): settings, one row per unit with its check, the
/// current state and the latest events. Changing anything is for admins.
/// </summary>
public sealed class MonitorModel(HubDbContext db, MonitorService monitors, UnitCache units) : PageModel
{
    public Server? Server { get; private set; }
    public MonitorStatus? Status { get; private set; }
    public string? Error { get; private set; }
    public List<Row> Rows { get; private set; } = [];

    /// <summary>One unit: its check (explicit or by the watchAll default) and what the agent last found.</summary>
    public sealed record Row(string Unit, string Kind, string Name, string? Hostname, string Mode, string? Url, bool AutoRestart, MonitorUnitState? State);

    public sealed class SettingsForm
    {
        public bool Enabled { get; set; }
        public int IntervalMinutes { get; set; } = 5;
        public int Attempts { get; set; } = 3;
        public int RetryDelaySeconds { get; set; } = 15;
        public int MaxRestarts { get; set; } = 3;
        public int RestartWindowHours { get; set; } = 6;
        public bool WatchAll { get; set; } = true;
        public string? MailTo { get; set; }
        public string? MailFrom { get; set; }
    }

    public sealed class RowForm
    {
        public string Unit { get; set; } = "";
        public string Mode { get; set; } = "containers";
        public string? Url { get; set; }
        public bool AutoRestart { get; set; }
    }

    [BindProperty] public SettingsForm Form { get; set; } = new();
    [BindProperty] public List<RowForm> Units { get; set; } = [];

    public async Task<IActionResult> OnGetAsync(Guid id)
    {
        if (!await LoadAsync(id)) return NotFound();
        return Page();
    }

    private async Task<bool> LoadAsync(Guid id)
    {
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return false;
        if (!Server.IsEnrolled)
        {
            Error = "Der Server ist noch nicht angebunden.";
            return true;
        }
        (Status, Error) = await monitors.GetAsync(Server, HttpContext.RequestAborted);
        if (Status is null) return true;
        var s = Status.Settings;
        Form = new SettingsForm
        {
            Enabled = s.Enabled,
            IntervalMinutes = Math.Max(1, s.IntervalSeconds / 60),
            Attempts = s.Attempts,
            RetryDelaySeconds = s.RetryDelaySeconds,
            MaxRestarts = s.MaxRestarts,
            RestartWindowHours = Math.Max(1, s.RestartWindowMinutes / 60),
            WatchAll = s.WatchAll,
            MailTo = string.Join(", ", s.MailTo ?? []),
            MailFrom = s.MailFrom,
        };
        var snapshot = await units.GetAsync(Server.Id, TimeSpan.FromSeconds(30), HttpContext.RequestAborted);
        var list = (snapshot.Units ?? []).Select(u => (Key: $"{u.Kind}/{u.Name}", u.Kind, u.Name, u.Hostname)).ToList();
        // Units the agent knows from its own rounds but the list did not have (it could not be read just now).
        foreach (var st in Status.Units.Where(st => list.All(l => l.Key != st.Unit)))
            list.Add((st.Unit, st.Unit.Split('/')[0], st.Unit.Split('/', 2)[1], null));
        var checks = (s.Checks ?? []).ToDictionary(c => c.Unit, StringComparer.Ordinal);
        Rows = list.OrderBy(l => l.Kind).ThenBy(l => l.Name, StringComparer.Ordinal).Select(l =>
        {
            var c = checks.GetValueOrDefault(l.Key);
            var urls = c is null ? [] : MonitorCheck.AllUrls(c);
            var mode = c is null ? (s.WatchAll ? "containers" : "off") : !c.Enabled ? "off" : urls.Count == 0 ? "containers" : "url";
            return new Row(l.Key, l.Kind, l.Name, l.Hostname, mode, urls.Count == 0 ? null : string.Join(" ", urls), c?.AutoRestart ?? true,
                Status.Units.FirstOrDefault(u => u.Unit == l.Key));
        }).ToList();
        return true;
    }

    public async Task<IActionResult> OnPostSaveAsync(Guid id)
    {
        if (!Roles.IsAdmin(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        var (settings, error) = Build(Form, Units);
        if (settings is null)
        {
            TempData["FlashError"] = error;
            return RedirectToPage(new { id });
        }
        var (_, saveError, _) = await monitors.SaveAsync(Server, settings,
            $"{(settings.Enabled ? "an" : "aus")}, eigene Prüfungen: {settings.Checks?.Count ?? 0}", HttpContext.RequestAborted);
        TempData[saveError is null ? "Flash" : "FlashError"] = saveError is null
            ? settings.Enabled ? "Gespeichert. Der Agent prüft jetzt nach diesen Einstellungen." : "Gespeichert. Die Überwachung ist aus."
            : $"Nicht gespeichert: {saveError}";
        return RedirectToPage(new { id });
    }

    /// <summary>Settings from the form. A unit gets its own entry only where it differs from the watchAll default.</summary>
    public static (MonitorSettings? Settings, string? Error) Build(SettingsForm f, IReadOnlyList<RowForm> rows)
    {
        var checks = new List<MonitorCheck>();
        foreach (var r in rows)
        {
            // Several URLs are separated by spaces, commas or line breaks; all of them must answer.
            var urls = (r.Url ?? "").Split([' ', ',', ';', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            switch (r.Mode)
            {
                case "url" when urls.Length == 0:
                    return (null, $"{r.Unit}: für die URL-Prüfung eine Adresse eintragen, z. B. http://127.0.0.1:28001/health.php");
                case "url":
                    checks.Add(new MonitorCheck(r.Unit, urls[0], r.AutoRestart, MoreUrls: urls.Length > 1 ? urls[1..] : null));
                    break;
                case "off":
                    if (f.WatchAll) checks.Add(new MonitorCheck(r.Unit, null, r.AutoRestart, Enabled: false));
                    break;
                default:
                    if (!f.WatchAll || !r.AutoRestart) checks.Add(new MonitorCheck(r.Unit, null, r.AutoRestart));
                    break;
            }
        }
        var mail = (f.MailTo ?? "").Split([',', ';', ' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        return (new MonitorSettings(f.Enabled, Math.Clamp(f.IntervalMinutes, 1, 60) * 60, Math.Clamp(f.Attempts, 1, 10), Math.Clamp(f.RetryDelaySeconds, 5, 120),
            Math.Clamp(f.MaxRestarts, 1, 20), Math.Clamp(f.RestartWindowHours, 1, 24) * 60, f.WatchAll, mail,
            string.IsNullOrWhiteSpace(f.MailFrom) ? null : f.MailFrom.Trim(), checks), null);
    }

    public async Task<IActionResult> OnPostImportAsync(Guid id)
    {
        if (!Roles.IsAdmin(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        var (status, error) = await monitors.GetAsync(Server, HttpContext.RequestAborted);
        if (status?.Pulseservice is not { } pulse)
        {
            TempData["FlashError"] = error ?? "Auf diesem Server gibt es keine /etc/pulseservice.conf.";
            return RedirectToPage(new { id });
        }
        var merged = MonitorService.MergePulseservice(status.Settings, pulse);
        var (_, saveError, _) = await monitors.SaveAsync(Server, merged, $"pulseservice übernommen: {pulse.Checks.Count} {(pulse.Checks.Count == 1 ? "Prüfung" : "Prüfungen")}", HttpContext.RequestAborted);
        TempData[saveError is null ? "Flash" : "FlashError"] = saveError is null
            ? $"{pulse.Checks.Count} {(pulse.Checks.Count == 1 ? "Prüfung" : "Prüfungen")} aus pulseservice übernommen, Überwachung ist an." + (pulse.CronActive ? " Jetzt den pulseservice-Cron abschalten, sonst starten beide neu." : "")
            : $"Nicht übernommen: {saveError}";
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostCronAsync(Guid id, bool enabled)
    {
        if (!Roles.IsAdmin(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        var (ok, text) = await monitors.SetPulseserviceCronAsync(Server, enabled, HttpContext.RequestAborted);
        TempData[ok ? "Flash" : "FlashError"] = ok ? $"pulseservice: {text}" : $"pulseservice-Cron nicht geändert: {text}";
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostTestMailAsync(Guid id, string? to)
    {
        if (!Roles.IsAdmin(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        var (ok, text) = await monitors.TestMailAsync(Server, string.IsNullOrWhiteSpace(to) ? null : to.Trim(), HttpContext.RequestAborted);
        TempData[ok ? "Flash" : "FlashError"] = ok ? $"Testmail verschickt ({text})." : $"Testmail fehlgeschlagen: {text}";
        return RedirectToPage(new { id });
    }
}
