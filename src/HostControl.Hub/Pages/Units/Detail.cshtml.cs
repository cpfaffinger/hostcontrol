using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Pages.Units;

public sealed class DetailModel(HubDbContext db, AgentClient agents, AuditService audit, JobFollower follower, UnitCache units, MonitorService monitors,
    ImageService images, ComposeService compose, IOptions<HubOptions> options) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid ServerId { get; set; }
    [BindProperty(SupportsGet = true)] public string Kind { get; set; } = "";
    [BindProperty(SupportsGet = true)] public string Name { get; set; } = "";

    public Server? Server { get; private set; }
    public UnitDetail? Detail { get; private set; }
    public string? Error { get; private set; }
    /// <summary>The agent answered that it has no such unit (as opposed to not answering).</summary>
    public bool UnitGone { get; private set; }
    public string? JobId { get; private set; }

    /// <summary>The stage's image compared with the newest of its tag (dockerweb only); null while unknown.</summary>
    public StageImageState? Image { get; private set; }
    public string? ImageError { get; private set; }
    public List<ImageUpdate> ImageHistory { get; private set; } = [];
    public bool ImageUpdating => Server is not null && images.IsRunning(Server.Id, Name);
    /// <summary>Waits for its turn in an "Alle aktualisieren" of the server.</summary>
    public bool ImageQueued => Server is not null && images.IsQueued(Server.Id, Name);

    /// <summary>When the hub updates this stage on its own, or why not.</summary>
    public string ImageAutoText
    {
        get
        {
            var o = options.Value;
            if (!o.ImageAutoUpdate) return "Automatische Updates sind im Hub aus; aktualisiert wird nur von Hand.";
            if (Image is null) return "";
            if (!Image.Stage.AutoUpdate) return "Diese Stage wird nicht automatisch aktualisiert (DOCKERWEB_AUTOUPDATE=0 in der .env).";
            var window = UpdateWindow.Parse(o.ImageUpdateWindow, o.ImageUpdateTimeZone);
            var hold = images.AutoHold(Server!, Image, DateTimeOffset.UtcNow);
            if (Image.State == "update" && hold is not null) return $"Automatisch: {hold}.";
            return $"Neue Images kommen automatisch nachts ({window})" +
                   (!IsProduction ? "." :
                       ImageService.MinAge(Image.Stage.MinAge) is { } m ? $", als Produktion erst {m.TotalHours:0} h nach dem Build (DOCKERWEB_UPDATE_MIN_AGE)." :
                       $", als Produktion nur Images, die auf einem Server ohne Produktion erfolgreich laufen, und erst {o.ImageProductionDelayHours} h nach dem ersten neueren Image dort.");
        }
    }

    /// <summary>The images of the compose project's containers (compose only); null while unknown.</summary>
    public ComposeProjectImages? Compose { get; private set; }
    public string? ComposeError { get; private set; }
    public bool ComposeUpdating => Server is not null && compose.IsRunning(Server.Id, Name);
    public bool ComposeQueued => Server is not null && compose.IsQueued(Server.Id, Name);

    /// <summary>When the hub updates this project on its own, or why not.</summary>
    public string ComposeAutoText
    {
        get
        {
            var o = options.Value;
            if (!o.ComposeAutoUpdate) return "Automatische Updates sind im Hub aus; aktualisiert wird nur von Hand.";
            if (Compose is { AutoUpdate: false }) return "Dieses Projekt wird nicht automatisch aktualisiert (HOSTCONTROL_AUTOUPDATE=0 in der .env).";
            var window = UpdateWindow.Parse(o.ImageUpdateWindow, o.ImageUpdateTimeZone);
            return $"Nachts ({window}) werden die Images gezogen und gebaut; nur Container mit neuem Image werden neu erstellt." +
                   (Server!.Production && !o.ComposeDatabaseAutoUpdate ? " Neue Datenbank-Images warten auf „Aktualisieren“ von Hand." : "");
        }
    }

    /// <summary>What was typed into the monitor form when saving failed; null: show the saved settings.</summary>
    public sealed record MonitorForm(string Mode, string Urls, bool AutoRestart);
    public MonitorForm? MonitorInput { get; private set; }

    private string UnitPath => $"v1/units/{Uri.EscapeDataString(Kind)}/{Uri.EscapeDataString(Name)}";
    private string UnitLabel => $"{Kind}/{Name}";

    /// <summary>Lowest free backup slot, or null when all ten are used.</summary>
    public int? FreeSlot => Detail is null ? null : Enumerable.Range(0, 10).Cast<int?>().FirstOrDefault(s => Detail.Backups.All(b => b.Slot != s));

    public bool IsProduction => Server is not null && ProductionRules.IsProduction(Server, Detail?.Summary.Profile);

    public bool NeedsConfirm(string action) => action == "backup-restore" || IsProduction && ProductionRules.NeedsConfirmation(action);

    /// <summary>What the agent allows, minus what the hub forbids on a production server.</summary>
    public bool Allows(string action) =>
        Detail is not null && Detail.AllowedActions.Contains(action) && !(Server!.Production && action == "backup-delete");

    /// <summary>German message when the production rules of the server refuse the action, else null.</summary>
    private string? Refused(string action, string? confirm) => ProductionRules.Check(Server!, Name, action, confirm) switch
    {
        ProductionRules.Refusal.DeleteForbidden => $"Auf dem Produktionsserver {Server!.Name} werden keine Backups gelöscht.",
        ProductionRules.Refusal.NeedsConfirmation => "Produktionsserver: zur Bestätigung den Unit-Namen eingeben.",
        _ => null,
    };

    /// <param name="done">Set when the page's script loads the page again after the job: the kept lists are from before it.</param>
    public async Task<IActionResult> OnGetAsync(string? job, string? done)
    {
        if (!await LoadServerAsync()) return NotFound();
        JobId = job is { Length: 32 } && job.All(char.IsAsciiHexDigit) ? job : null;
        await LoadUnitAsync(done is null ? TimeSpan.FromMinutes(1) : TimeSpan.Zero);
        return Page();
    }

    private async Task LoadUnitAsync(TimeSpan maxAge)
    {
        var r = await agents.GetAsync(Server!, UnitPath, ProtocolJson.Default.UnitDetail, HttpContext.RequestAborted);
        if (r.Ok) Detail = r.Value;
        else Error = r.Status == 404 ? "Unit gibt es auf diesem Server nicht." : $"Agent: {r.Error}";
        UnitGone = r.Status == 404;
        if (Detail is not null && Kind == UnitKinds.Dockerweb)
        {
            var state = await images.GetAsync(Server!, agents, maxAge, HttpContext.RequestAborted);
            Image = state.Stage(Name);
            ImageError = state.Error;
        }
        if (Detail is not null && Kind == UnitKinds.Compose)
        {
            var state = await compose.GetAsync(Server!, agents, maxAge, HttpContext.RequestAborted);
            Compose = state.Project(Name);
            ComposeError = state.Error;
        }
        // The hub's own data: also there while the agent does not answer, when it is needed most.
        ImageHistory = await db.ImageUpdates.AsNoTracking().Where(h => h.ServerId == ServerId && h.Kind == Kind && h.Unit == Name)
            .OrderByDescending(h => h.StartedAt).Take(10).ToListAsync(HttpContext.RequestAborted);
    }

    /// <summary>Pulls and builds the project's images; with <paramref name="check"/> false also recreates the changed containers (with rollback).</summary>
    public async Task<IActionResult> OnPostComposeUpdateAsync(string? confirm, bool check)
    {
        if (!await LoadServerAsync()) return NotFound();
        if (!Roles.CanOperate(User)) return Forbid();
        if (Kind != UnitKinds.Compose) return BadRequest();
        var back = $"/Units/{ServerId}/{Uri.EscapeDataString(Kind)}/{Uri.EscapeDataString(Name)}#image";
        if (!check && Server!.Production && confirm?.Trim() != Name)
        {
            TempData["FlashError"] = "Produktionsserver: zur Bestätigung den Unit-Namen eingeben.";
            return Redirect(back);
        }
        var (started, error, _) = await compose.StartAsync(Server!, Name, !check, "manual", User.Identity?.Name, confirm, agents, HttpContext.RequestAborted);
        if (started is null)
        {
            TempData["FlashError"] = $"Update nicht gestartet: {error}";
            return Redirect(back);
        }
        return RedirectToPage(new { serverId = ServerId, kind = Kind, name = Name, job = started.Job.Id });
    }

    /// <summary>Pulls the stage's tag and recreates the container when the image changed (with rollback); the hub writes the history.</summary>
    public async Task<IActionResult> OnPostImageUpdateAsync(string? confirm)
    {
        if (!await LoadServerAsync()) return NotFound();
        if (!Roles.CanOperate(User)) return Forbid();
        if (Kind != UnitKinds.Dockerweb) return BadRequest();
        var stage = (await images.GetAsync(Server!, agents, TimeSpan.FromMinutes(5), HttpContext.RequestAborted)).Stage(Name);
        if ((Server!.Production || stage?.Stage.Profile == "prd") && confirm?.Trim() != Name)
        {
            TempData["FlashError"] = "Produktion: zur Bestätigung den Unit-Namen eingeben.";
            return Redirect($"/Units/{ServerId}/{Uri.EscapeDataString(Kind)}/{Uri.EscapeDataString(Name)}#image");
        }
        var (started, error, _) = await images.StartAsync(Server, Name, "manual", User.Identity?.Name, confirm, agents, HttpContext.RequestAborted);
        if (started is null)
        {
            TempData["FlashError"] = $"Image-Update nicht gestartet: {error}";
            return Redirect($"/Units/{ServerId}/{Uri.EscapeDataString(Kind)}/{Uri.EscapeDataString(Name)}#image");
        }
        return RedirectToPage(new { serverId = ServerId, kind = Kind, name = Name, job = started.Job.Id });
    }

    public async Task<IActionResult> OnGetLogsAsync(int? tail)
    {
        if (!await LoadServerAsync()) return NotFound();
        var t = Math.Clamp(tail ?? 200, 10, 5000);
        var r = await agents.GetAsync(Server!, $"{UnitPath}/logs?tail={t}", ProtocolJson.Default.LogResult, HttpContext.RequestAborted);
        return Content(r.Ok ? r.Value!.Text : $"[Fehler] {r.Error}", "text/plain; charset=utf-8");
    }

    /// <summary>What an update job achieved, for the job banner.</summary>
    public sealed record JobResult(string Tone, string Text, string? Detail);

    /// <summary>
    /// Polled by the page's script while a job runs. The outcome goes into the audit log and the history through the
    /// hub's own followers, whether or not a page watches.
    /// </summary>
    public async Task<IActionResult> OnGetJobAsync(string id)
    {
        if (!await LoadServerAsync()) return NotFound();
        if (id is not { Length: 32 } || !id.All(char.IsAsciiHexDigit)) return BadRequest();
        var r = await agents.GetAsync(Server!, $"v1/jobs/{id}", ProtocolJson.Default.JobInfo, HttpContext.RequestAborted);
        // 404: the job is gone. Everything else may pass: 503 and not 502, which Cloudflare replaces with its own page.
        if (!r.Ok) return new JsonResult(new { error = r.Error }) { StatusCode = r.Status is 404 ? 404 : StatusCodes.Status503ServiceUnavailable };
        var job = r.Value!;
        var finished = job.State != JobStates.Running;
        if (finished) units.Invalidate(ServerId); // the page reloads itself now and must not see the old list
        // The machine-readable outcome line is for the hub.
        var output = string.Join('\n', job.Output.Split('\n').Where(l => !l.StartsWith("[hostcontrol-", StringComparison.Ordinal)));
        return new JsonResult(new
        {
            job.Action, job.State, job.ExitCode, output, job.FinishedAt,
            result = finished ? ResultOf(job) : null,
            // False until the hub has written an update into the history: a page loaded before that still shows it as running.
            settled = Kind == UnitKinds.Dockerweb ? !ImageUpdating : !ComposeUpdating,
        });
    }

    private static JobResult? ResultOf(JobInfo job)
    {
        var (result, detail) = job.Action switch
        {
            "image-update" when ImageService.OutcomeOf(job) is var o =>
                (o.Result, o.Detail ?? (o.Result == "updated" && o.ToVersion is not null ? $"{o.FromVersion ?? "?"} → {o.ToVersion}" : null)),
            "compose-update" or "compose-check" when ComposeService.OutcomeOf(job) is var o => (o.Result, ComposeService.DetailOf(o)),
            _ => (null, null),
        };
        if (result is null) return null;
        var (tone, text) = Display.ImageResult(result);
        return new JobResult(tone, text, detail);
    }

    public async Task<IActionResult> OnPostActionAsync(string action, string? confirm)
    {
        if (!await LoadServerAsync()) return NotFound();
        if (!Roles.CanOperate(User)) return Forbid();
        if (action is not ("start" or "stop" or "restart")) return BadRequest();
        if (Refused(action, confirm) is { } refusedAction)
        {
            TempData["FlashError"] = refusedAction;
            return RedirectToPage(new { serverId = ServerId, kind = Kind, name = Name });
        }
        var r = await agents.SendAsync(Server!, HttpMethod.Post, $"{UnitPath}/{action}", new ActionRequest(confirm?.Trim()),
            ProtocolJson.Default.JobInfo, HttpContext.RequestAborted);
        return await AfterJobAsync(action, r);
    }

    /// <summary>
    /// Saves into or restores from a slot. A save replaces an existing backup only with <paramref name="overwrite"/>
    /// (button "Überschreiben", confirmed); "Neues Backup" leaves it out, as another page may have filled the slot meanwhile.
    /// </summary>
    public async Task<IActionResult> OnPostBackupAsync(int slot, string op, string? confirm, bool overwrite)
    {
        if (!await LoadServerAsync()) return NotFound();
        if (!Roles.CanOperate(User)) return Forbid();
        if (slot is < 0 or > 9 || op is not ("save" or "restore")) return BadRequest();
        if (Refused($"backup-{op}", confirm) is { } refusedBackup)
        {
            TempData["FlashError"] = refusedBackup;
            return RedirectToPage(new { serverId = ServerId, kind = Kind, name = Name });
        }
        if (op == "save" && overwrite)
        {
            // The agent asks for no name here, and only it knows the profile of the stage.
            var unit = await agents.GetAsync(Server!, UnitPath, ProtocolJson.Default.UnitDetail, HttpContext.RequestAborted);
            Detail = unit.Value;
            if (!unit.Ok || IsProduction && confirm?.Trim() != Name)
            {
                TempData["FlashError"] = unit.Ok ? "Produktion: zum Überschreiben eines Backups zur Bestätigung den Unit-Namen eingeben." : $"Agent: {unit.Error}";
                return RedirectToPage(new { serverId = ServerId, kind = Kind, name = Name });
            }
        }
        var r = await agents.SendAsync(Server!, HttpMethod.Post, $"{UnitPath}/backups/{slot}/{op}",
            new ActionRequest(confirm?.Trim(), op == "save" ? overwrite : null), ProtocolJson.Default.JobInfo, HttpContext.RequestAborted);
        return await AfterJobAsync($"backup-{op} {slot}", r, newBackup: op == "save" && !overwrite ? slot : null);
    }

    public async Task<IActionResult> OnPostDeleteBackupAsync(int slot)
    {
        if (!await LoadServerAsync()) return NotFound();
        if (!Roles.CanOperate(User)) return Forbid();
        if (slot is < 0 or > 9) return BadRequest();
        if (Refused("backup-delete", null) is { } refusedDelete)
        {
            TempData["FlashError"] = refusedDelete;
            return RedirectToPage(new { serverId = ServerId, kind = Kind, name = Name });
        }
        var r = await agents.SendAsync(Server!, HttpMethod.Delete, $"{UnitPath}/backups/{slot}", null, ProtocolJson.Default.ErrorResult, HttpContext.RequestAborted);
        await audit.WriteAsync($"backup-delete {slot}", r.Ok, server: Server!.Name, unit: UnitLabel, detail: r.Ok ? r.Value?.Error : r.Error);
        units.Invalidate(ServerId);
        if (r.Ok) TempData["Flash"] = $"Backup {slot}: {r.Value?.Error}";
        else TempData["FlashError"] = r.Error;
        return RedirectToPage(new { serverId = ServerId, kind = Kind, name = Name });
    }

    /// <summary>How the agent watches this unit; the server-wide values (interval, restart limit, mail) stay.</summary>
    public async Task<IActionResult> OnPostMonitorAsync(string? mode, string? urls, bool autoRestart)
    {
        if (!await LoadServerAsync()) return NotFound();
        if (!Roles.IsAdmin(User)) return Forbid();
        if (mode is not ("containers" or "url" or "off")) return BadRequest();
        // One URL per line; spaces, commas and semicolons separate as well.
        var list = (urls ?? "").Split([' ', ',', ';', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var (_, error) = await monitors.SaveUnitAsync(Server!, UnitLabel, new MonitorService.UnitCheck(mode, list, autoRestart), HttpContext.RequestAborted);
        if (error is not null)
        {
            // Not a redirect: the typed addresses would be lost.
            TempData["FlashError"] = $"Überwachung nicht gespeichert: {error}";
            MonitorInput = new MonitorForm(mode, urls ?? "", autoRestart);
            await LoadUnitAsync(TimeSpan.FromMinutes(1));
            return Page();
        }
        TempData["Flash"] = "Überwachung gespeichert.";
        return Redirect($"/Units/{ServerId}/{Uri.EscapeDataString(Kind)}/{Uri.EscapeDataString(Name)}#monitor");
    }

    /// <param name="newBackup">Slot of a save that must not overwrite: the agent refuses it, naming the slot, when it is used meanwhile.</param>
    private async Task<IActionResult> AfterJobAsync(string action, AgentResult<JobInfo> r, int? newBackup = null)
    {
        units.Invalidate(ServerId);
        if (!r.Ok)
        {
            await audit.WriteAsync(action, false, server: Server!.Name, unit: UnitLabel, detail: r.Error);
            TempData["FlashError"] = r.Status != StatusCodes.Status409Conflict ? r.Error
                : r.Error?.Contains("another job", StringComparison.Ordinal) == true
                    ? "Auf dieser Unit läuft noch ein anderer Auftrag, oder der Agent startet gerade nach einem Update neu."
                : newBackup is { } slot && r.Error?.Contains($"slot {slot}", StringComparison.Ordinal) == true
                    ? $"Platz {slot} ist inzwischen belegt; es wurde nichts gespeichert und nichts überschrieben."
                : r.Error;
            return RedirectToPage(new { serverId = ServerId, kind = Kind, name = Name });
        }
        // Writes the outcome into the audit log, also when this page is closed before the job ends or the database does not take its start.
        follower.Follow(Server!, r.Value!, User.Identity?.Name);
        await audit.TryWriteAsync(action, true, server: Server!.Name, unit: UnitLabel, detail: $"job {r.Value!.Id}");
        return RedirectToPage(new { serverId = ServerId, kind = Kind, name = Name, job = r.Value!.Id });
    }

    private async Task<bool> LoadServerAsync()
    {
        if (!UnitKinds.IsValid(Kind) || Name.Length is 0 or > 128) return false;
        Server = await db.Servers.FindAsync(ServerId);
        return Server is not null;
    }
}
