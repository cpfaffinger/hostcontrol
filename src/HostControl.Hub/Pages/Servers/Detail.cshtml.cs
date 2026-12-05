using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HostControl.Hub.Pages.Servers;

public sealed class DetailModel(HubDbContext db, ServerService servers, AgentClient agents, DnsService dns, AuditService audit,
    AgentUpdater updater, UnitCache units, MonitorService monitors, Microsoft.Extensions.Options.IOptions<HubOptions> options) : PageModel
{
    /// <summary>What the hub last learned about the agent's build (null until the first check after a hub start).</summary>
    public AgentBuildStatus? Build => Server is null ? null : updater.StatusOf(Server.Id);
    public bool AutoUpdate => options.Value.AgentAutoUpdate;
    public int UpdateIntervalMinutes => Math.Max(1, options.Value.AgentUpdateIntervalMinutes);
    public int ProductionUpdateDelayMinutes => Math.Max(0, options.Value.AgentProductionUpdateDelayMinutes);

    public Server? Server { get; private set; }
    public AgentInfo? Info { get; private set; }
    public bool DnsResolves { get; private set; }
    public bool DnsAutomatic => dns.CanCreate;
    public string AgentHost => Server is null ? "" : DnsService.HostOf(Server.AgentUrl);
    public string? DnsTarget => Server is null ? null : dns.TargetFor(Server.Name);

    public async Task<IActionResult> OnGetAsync(Guid id)
    {
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        if (!Server.IsEnrolled) DnsResolves = await dns.ResolvesAsync(AgentHost, HttpContext.RequestAborted);
        return Page();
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
            Info = info;
            Server.LastSeenAt = DateTimeOffset.UtcNow;
            Server.LastError = null;
            Server.AgentVersion = info.Version;
            Server.Arch = info.Arch;
            Server.Hostname = info.Hostname;
            updater.Observe(Server, info);
            TempData["Flash"] = $"Agent antwortet: {info.Hostname}, Version {info.Version}, Uhrzeitabweichung {(info.Now - DateTimeOffset.UtcNow).TotalSeconds:0} s.";
        }
        else
        {
            Server.LastError = result.Error;
            TempData["FlashError"] = $"Agent nicht erreichbar: {result.Error}";
        }
        await db.SaveChangesAsync();
        await audit.WriteAsync("server-check", result.Ok, server: Server.Name, detail: result.Error);
        return Page();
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
        var (status, error) = await monitors.GetAsync(Server, HttpContext.RequestAborted);
        if (status is null)
        {
            TempData["FlashError"] = $"Überwachung nicht geändert: {error}";
            return RedirectToPage(new { id });
        }
        var settings = MonitorService.WithServerValues(status.Settings, values);
        var (_, saveError, _) = await monitors.SaveAsync(Server, settings,
            $"{(settings.Enabled ? "an" : "aus")}, alle {settings.IntervalSeconds / 60} min", HttpContext.RequestAborted);
        TempData[saveError is null ? "Flash" : "FlashError"] = saveError is null
            ? settings.Enabled ? "Überwachung gespeichert. Der Agent prüft jetzt nach diesen Einstellungen." : "Überwachung ist aus."
            : $"Überwachung nicht gespeichert: {saveError}";
        return RedirectToPage(new { id });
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
        await audit.WriteAsync("server-delete", true, server: Server.Name);
        TempData["Flash"] = $"Server {Server.Name} entfernt.";
        return RedirectToPage("/Servers/Index");
    }
}
