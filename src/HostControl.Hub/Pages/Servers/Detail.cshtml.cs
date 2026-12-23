using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HostControl.Hub.Pages.Servers;

public sealed class DetailModel(HubDbContext db, ServerService servers, AgentClient agents, DnsService dns, AuditService audit,
    AgentUpdater updater, UnitCache units, MonitorService monitors, ImageService images, ComposeService compose,
    Microsoft.Extensions.Options.IOptions<HubOptions> options) : PageModel
{
    /// <summary>Compose projects and their images (null for a server without agent answer yet).</summary>
    public ServerCompose? Compose { get; private set; }
    public List<ImageUpdate> ComposeHistory { get; private set; } = [];
    public bool ComposeAutoUpdate => options.Value.ComposeAutoUpdate;
    public bool ComposeDatabaseAutoUpdate => options.Value.ComposeDatabaseAutoUpdate;
    public bool ComposeTakeOverLegacy => options.Value.ComposeTakeOverLegacy;
    public bool ComposeUpdating(string project) => Server is not null && compose.IsRunning(Server.Id, project);
    /// <summary>Waits for its turn in an "Alle aktualisieren" that is under way.</summary>
    public bool ComposeQueued(string project) => Server is not null && compose.IsQueued(Server.Id, project);

    /// <summary>Last finished run per project (for the list).</summary>
    public Dictionary<string, ImageUpdate> ComposeLast { get; private set; } = new(StringComparer.Ordinal);

    /// <summary>Projects "Alle aktualisieren" would update: running (or partly), no update running or waiting.</summary>
    public List<ComposeProjectImages> ComposeCandidates =>
        Compose?.Projects?.Where(p => p.State is "running" or "partial" && !ComposeUpdating(p.Name) && !ComposeQueued(p.Name)).ToList() ?? [];

    /// <summary>Images of the dockerweb stages (null for a server without agent answer yet).</summary>
    public ServerImages? Images { get; private set; }
    public List<ImageUpdate> ImageHistory { get; private set; } = [];
    public bool ImageAutoUpdate => options.Value.ImageAutoUpdate;
    public string ImageWindow => UpdateWindow.Parse(options.Value.ImageUpdateWindow, options.Value.ImageUpdateTimeZone).ToString();
    public int ImageProductionDelayHours => options.Value.ImageProductionDelayHours;
    public bool ImageTakeOverLegacy => options.Value.ImageTakeOverLegacy;

    public string? ImageHold(StageImageState s) => Server is null ? null : images.AutoHold(Server, s, DateTimeOffset.UtcNow);
    public bool ImageUpdating(string stage) => Server is not null && images.IsRunning(Server.Id, stage);
    public bool ImageQueued(string stage) => Server is not null && images.IsQueued(Server.Id, stage);

    /// <summary>Stages "Alle aktualisieren" would update: a newer image exists, the container runs (or tries to), no update is running or waiting.</summary>
    public List<StageImageState> ImageCandidates => Images?.Stages?.Where(s =>
        s.State == "update" && ImageService.IsUp(s.Stage) && !ImageUpdating(s.Stage.Name) && !ImageQueued(s.Stage.Name)).ToList() ?? [];

    public bool CandidatesNeedConfirm => Server is not null && ImageCandidates.Any(s => ProductionRules.IsProduction(Server, s.Stage.Profile));

    /// <summary>What the hub last learned about the agent's build (null until the first check after a hub start).</summary>
    public AgentBuildStatus? Build => Server is null ? null : updater.StatusOf(Server.Id);
    public bool AutoUpdate => options.Value.AgentAutoUpdate;
    public int UpdateIntervalMinutes => Math.Max(1, options.Value.AgentUpdateIntervalMinutes);
    public int ProductionUpdateDelayMinutes => Math.Max(0, options.Value.AgentProductionUpdateDelayMinutes);

    /// <summary>What was typed into the monitor form when saving failed; null: show the saved settings.</summary>
    public MonitorService.ServerValues? MonitorInput { get; private set; }

    /// <summary>Checks of units the server no longer has. They stay in the settings for ever, and no unit page shows them.</summary>
    public static IReadOnlyList<MonitorCheck> OrphanChecks(MonitorSettings settings, IReadOnlyList<UnitSummary>? unitList) =>
        unitList is null ? [] : (settings.Checks ?? []).Where(c => unitList.All(u => $"{u.Kind}/{u.Name}" != c.Unit)).ToList();

    public Server? Server { get; private set; }
    public bool DnsResolves { get; private set; }
    public bool DnsAutomatic => dns.CanCreate;
    public string AgentHost => Server is null ? "" : DnsService.HostOf(Server.AgentUrl);
    public string? DnsTarget => Server is null ? null : dns.TargetFor(Server.Name);

    public async Task<IActionResult> OnGetAsync(Guid id)
    {
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        if (!Server.IsEnrolled) DnsResolves = await dns.ResolvesAsync(AgentHost, HttpContext.RequestAborted);
        else await LoadImagesAsync();
        return Page();
    }

    private async Task LoadImagesAsync()
    {
        Images = await images.GetAsync(Server!, agents, TimeSpan.FromMinutes(2), HttpContext.RequestAborted);
        ImageHistory = await db.ImageUpdates.AsNoTracking().Where(h => h.ServerId == Server!.Id && h.Kind == UnitKinds.Dockerweb)
            .OrderByDescending(h => h.StartedAt).Take(12).ToListAsync(HttpContext.RequestAborted);
        Compose = await compose.GetAsync(Server!, agents, TimeSpan.FromMinutes(2), HttpContext.RequestAborted);
        var recent = await db.ImageUpdates.AsNoTracking().Where(h => h.ServerId == Server!.Id && h.Kind == UnitKinds.Compose)
            .OrderByDescending(h => h.StartedAt).Take(200).ToListAsync(HttpContext.RequestAborted);
        foreach (var h in recent.Where(h => h.Result != "running")) ComposeLast.TryAdd(h.Unit, h);
        // Nightly "nothing new" runs would push everything else out of the list.
        ComposeHistory = recent.Where(h => h.Result != "current").Take(12).ToList();
    }

    /// <summary>Updates every running compose project, one after the other. Production server: the server name confirms them all.</summary>
    public async Task<IActionResult> OnPostComposeUpdateAllAsync(Guid id, string? confirm)
    {
        if (!Roles.CanOperate(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        Compose = await compose.GetAsync(Server, agents, TimeSpan.FromMinutes(2), HttpContext.RequestAborted);
        var todo = ComposeCandidates;
        if (todo.Count == 0)
        {
            var busy = Compose.Projects?.Count(p => ComposeUpdating(p.Name) || ComposeQueued(p.Name)) ?? 0;
            TempData["Flash"] = busy > 0 ? $"Die Updates laufen schon ({busy} {(busy == 1 ? "Projekt" : "Projekte")}); Ergebnis im Verlauf." : "Kein laufendes Compose-Projekt zum Aktualisieren.";
            return Redirect($"/Servers/{id}#compose");
        }
        if (Server.Production && confirm?.Trim() != Server.Name)
        {
            TempData["FlashError"] = "Produktionsserver: zur Bestätigung den Servernamen eingeben.";
            return Redirect($"/Servers/{id}#compose");
        }
        _ = compose.UpdateAllAsync(Server, todo.Select(p => p.Name).ToList(), "manual", User.Identity?.Name);
        TempData["Flash"] = $"Update für {todo.Count} {(todo.Count == 1 ? "Projekt" : "Projekte")} gestartet, eines nach dem anderen. Ergebnis im Verlauf.";
        return Redirect($"/Servers/{id}#compose");
    }

    /// <summary>Switches docker-housekeeping's compose phase off or on again.</summary>
    public async Task<IActionResult> OnPostComposeLegacyAsync(Guid id, bool enable)
    {
        if (!Roles.IsAdmin(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        var (ok, text) = await compose.SetLegacyAsync(Server, enable, agents, audit, User.Identity?.Name, HttpContext.RequestAborted);
        TempData[ok ? "Flash" : "FlashError"] = ok ? $"docker-housekeeping: {text}." : $"docker-housekeeping nicht umgestellt: {text}";
        return Redirect($"/Servers/{id}#compose");
    }

    /// <summary>Updates every stage with a newer image, one after the other. Production stages: the server name confirms them all.</summary>
    public async Task<IActionResult> OnPostImageUpdateAllAsync(Guid id, string? confirm)
    {
        if (!Roles.CanOperate(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        Images = await images.GetAsync(Server, agents, TimeSpan.FromMinutes(2), HttpContext.RequestAborted);
        var todo = ImageCandidates;
        if (todo.Count == 0)
        {
            var busy = Images.Stages?.Count(s => ImageUpdating(s.Stage.Name) || ImageQueued(s.Stage.Name)) ?? 0;
            TempData["Flash"] = busy > 0 ? $"Die Updates laufen schon ({busy} {(busy == 1 ? "Stage" : "Stages")}); Ergebnis im Verlauf." : "Alle Stages haben das neueste Image.";
            return Redirect($"/Servers/{id}#images");
        }
        if (CandidatesNeedConfirm && confirm?.Trim() != Server.Name)
        {
            TempData["FlashError"] = "Darunter sind Produktions-Stages: zur Bestätigung den Servernamen eingeben.";
            return Redirect($"/Servers/{id}#images");
        }
        _ = images.UpdateAllAsync(Server, todo.Select(s => s.Stage.Name).ToList(), "manual", User.Identity?.Name);
        TempData["Flash"] = $"Image-Update für {todo.Count} {(todo.Count == 1 ? "Stage" : "Stages")} gestartet, eine nach der anderen. Ergebnis im Verlauf.";
        return Redirect($"/Servers/{id}#images");
    }

    /// <summary>Switches the host's own image updater (docker-housekeeping's dockerweb phase, dockerweb-update.timer) off or on again.</summary>
    public async Task<IActionResult> OnPostImageLegacyAsync(Guid id, bool enable)
    {
        if (!Roles.IsAdmin(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        var (ok, text) = await images.SetLegacyAsync(Server, enable, agents, audit, User.Identity?.Name, HttpContext.RequestAborted);
        TempData[ok ? "Flash" : "FlashError"] = ok ? $"Alter Updater: {text}." : $"Alter Updater nicht umgestellt: {text}";
        return Redirect($"/Servers/{id}#images");
    }

    /// <summary>Polled by the onboarding page until the agent has enrolled.</summary>
    public async Task<IActionResult> OnGetStatusAsync(Guid id)
    {
        var server = await db.Servers.FindAsync(id);
        return server is null ? NotFound() : new JsonResult(new { enrolled = server.IsEnrolled });
    }

    public async Task<IActionResult> OnPostCheckAsync(Guid id)
    {
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        var result = await agents.GetAsync(Server, "v1/info", ProtocolJson.Default.AgentInfo, HttpContext.RequestAborted);
        if (result.Ok && result.Value is { } info)
        {
            Server.LastSeenAt = DateTimeOffset.UtcNow;
            Server.LastError = null;
            Server.AgentVersion = info.Version;
            Server.Arch = info.Arch;
            Server.Hostname = info.Hostname;
            updater.Observe(Server, info);
            TempData["Flash"] = $"Agent antwortet: {info.Hostname}, Version {info.Version}, Uhrzeitabweichung {(info.Now - DateTimeOffset.UtcNow).TotalSeconds:0} s, " +
                                $"Docker {info.DockerVersion ?? "–"}, Platte {Display.Bytes(info.DiskFreeBytes)} frei von {Display.Bytes(info.DiskTotalBytes)}.";
        }
        else
        {
            Server.LastError = result.Error;
            TempData["FlashError"] = $"Agent nicht erreichbar: {result.Error}";
        }
        await db.SaveChangesAsync();
        await audit.WriteAsync("server-check", result.Ok, server: Server.Name, detail: result.Error);
        return RedirectToPage(new { id });
    }

    /// <summary>Orders the agent to update itself now. The update goes on if it takes longer than this request.</summary>
    public async Task<IActionResult> OnPostUpdateAsync(Guid id)
    {
        if (!Roles.IsAdmin(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        if (!Server.IsEnrolled) return RedirectToPage(new { id });

        var run = updater.StartUpdate(id, User.Identity?.Name);
        if (await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(60))) != run)
        {
            TempData["Flash"] = "Das Update läuft noch. Der Stand steht gleich hier unter „Build“.";
            return RedirectToPage(new { id });
        }
        var status = await run;
        TempData[status.State == AgentBuildState.Current ? "Flash" : "FlashError"] = status.State switch
        {
            AgentBuildState.Current => $"Agent auf {Server.Name} ist aktuell (Build {status.Revision ?? "–"}).",
            _ => $"Agent auf {Server.Name}: {status.Text}",
        };
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostProductionAsync(Guid id, bool production)
    {
        if (!Roles.IsAdmin(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        if (Server.Production != production)
        {
            Server.Production = production;
            await db.SaveChangesAsync();
            await audit.WriteAsync("server-production", true, server: Server.Name, detail: production ? "markiert" : "Markierung aufgehoben");
        }
        TempData["Flash"] = production ? $"{Server.Name} ist als Produktionsserver markiert." : $"{Server.Name} ist nicht mehr als Produktionsserver markiert.";
        return RedirectToPage(new { id });
    }

    /// <summary>New agent address; the page then shows the command that moves the host's nginx vhost to it.</summary>
    public async Task<IActionResult> OnPostAgentUrlAsync(Guid id, string? agentUrl)
    {
        if (!Roles.IsAdmin(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        var old = Server.AgentUrl;
        if (!await servers.SetAgentUrlAsync(Server, agentUrl))
        {
            TempData["FlashError"] = "Die Agent-Adresse muss eine http(s)-Adresse ohne Pfad sein, z. B. https://web1-agent.example.com.";
            return RedirectToPage(new { id });
        }
        if (Server.AgentUrl != old)
        {
            units.Invalidate(Server.Id);
            await audit.WriteAsync("server-url", true, server: Server.Name, detail: $"{old} → {Server.AgentUrl}");
            TempData["Flash"] = $"Agent-Adresse ist jetzt {Server.AgentUrl}.";
            if (Server.IsEnrolled) TempData["AgentUrlCommand"] = servers.AgentUrlCommand(Server);
        }
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostDnsAsync(Guid id)
    {
        if (!Roles.IsAdmin(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        if (dns.TargetFor(Server.Name) is { } target)
        {
            var error = await dns.CreateCnameAsync(AgentHost, target, HttpContext.RequestAborted);
            await audit.WriteAsync("dns-create", error is null, server: Server.Name, detail: error ?? $"{AgentHost} → {target}");
            TempData[error is null ? "Flash" : "FlashError"] = error is null
                ? $"DNS-Eintrag {AgentHost} angelegt. Bis er überall auflösbar ist, kann es eine Minute dauern."
                : $"DNS-Eintrag: {error}";
        }
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostTokenAsync(Guid id)
    {
        if (!Roles.IsAdmin(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        var (token, expires) = await servers.NewEnrollmentTokenAsync(Server);
        await audit.WriteAsync("server-token", true, server: Server.Name);
        TempData["InstallCommand"] = servers.InstallCommand(token);
        TempData["InstallUntil"] = Display.Time(expires);
        return RedirectToPage(new { id });
    }

    /// <summary>What applies to all units of the server (on/off, timing, restart limit, mail); the checks of the units stay.</summary>
    public async Task<IActionResult> OnPostMonitorAsync(Guid id, [FromForm(Name = "Monitor")] MonitorService.ServerValues values)
    {
        if (!Roles.IsAdmin(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        // An emptied number leaves the property at its default, which nobody has asked for.
        if (!ModelState.IsValid) return await FormAgainAsync("alle Zahlen ausfüllen.");
        var saved = await monitors.SaveServerAsync(Server, values, HttpContext.RequestAborted);
        if (saved.Error is not null || saved.Status is null) return await FormAgainAsync(saved.Error);
        TempData["Flash"] = saved.Status.Settings.Enabled ? "Überwachung gespeichert. Der Agent prüft jetzt nach diesen Einstellungen." : "Überwachung ist aus.";
        return RedirectToPage(new { id });

        // Not a redirect: everything typed would be lost.
        async Task<IActionResult> FormAgainAsync(string? why)
        {
            TempData["FlashError"] = $"Überwachung nicht gespeichert: {why}";
            MonitorInput = values;
            await LoadImagesAsync();
            return Page();
        }
    }

    /// <summary>Removes the check of a unit that no longer exists on the server.</summary>
    public async Task<IActionResult> OnPostRemoveCheckAsync(Guid id, string? unit)
    {
        if (!Roles.IsAdmin(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        var unitList = await units.GetAsync(id, TimeSpan.FromMinutes(1), HttpContext.RequestAborted);
        var (status, error) = await monitors.GetAsync(Server, HttpContext.RequestAborted);
        if (status is null || unitList.Units is null)
        {
            TempData["FlashError"] = $"Prüfung nicht entfernt: {error ?? unitList.Error}";
        }
        else if (OrphanChecks(status.Settings, unitList.Units).All(c => c.Unit != unit))
        {
            // The page was old: the unit is back, or its check is gone already.
            TempData["FlashError"] = $"Nichts geändert: {unit} gibt es auf {Server.Name}, oder die Prüfung ist schon entfernt.";
        }
        else
        {
            var settings = status.Settings with { Checks = status.Settings.Checks!.Where(c => c.Unit != unit).ToList() };
            var (_, saveError, _) = await monitors.SaveAsync(Server, settings, $"{unit}: Prüfung entfernt, Unit gibt es nicht mehr", HttpContext.RequestAborted);
            TempData[saveError is null ? "Flash" : "FlashError"] = saveError is null ? $"Prüfung für {unit} entfernt." : $"Prüfung nicht entfernt: {saveError}";
        }
        return Redirect($"/Servers/{id}#monitor");
    }

    /// <summary>Takes the checks of an old monitoring cron script over and switches it off, also when some entries are no unit.</summary>
    public async Task<IActionResult> OnPostTakeOverAsync(Guid id)
    {
        if (!Roles.IsAdmin(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        var (status, error) = await monitors.GetAsync(Server, HttpContext.RequestAborted);
        if (status?.Legacy is null)
        {
            TempData["FlashError"] = error ?? "Auf diesem Server gibt es kein altes Überwachungs-Skript.";
            return RedirectToPage(new { id });
        }
        var (result, text) = await monitors.TakeOverLegacyAsync(Server, status, User.Identity?.Name ?? "admin", HttpContext.RequestAborted, force: true);
        TempData[result == MonitorService.TakeOver.Done ? "Flash" : "FlashError"] = text;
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

    public async Task<IActionResult> OnPostDeleteAsync(Guid id, string? confirm)
    {
        if (!Roles.IsAdmin(User)) return Forbid();
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        if (confirm?.Trim() != Server.Name)
        {
            TempData["FlashError"] = "Zur Bestätigung den Servernamen eingeben.";
            return RedirectToPage(new { id });
        }
        db.Servers.Remove(Server);
        await db.SaveChangesAsync();
        units.Forget(Server.Id);
        monitors.Forget(Server.Id);
        images.Forget(Server.Id);
        compose.Forget(Server.Id);
        await audit.WriteAsync("server-delete", true, server: Server.Name);
        TempData["Flash"] = $"Server {Server.Name} entfernt.";
        return RedirectToPage("/Servers/Index");
    }
}
