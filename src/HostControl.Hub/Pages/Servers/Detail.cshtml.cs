using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HostControl.Hub.Pages.Servers;

public sealed class DetailModel(HubDbContext db, ServerService servers, AgentClient agents, DnsService dns, AuditService audit) : PageModel
{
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
        await audit.WriteAsync("server-delete", true, server: Server.Name);
        TempData["Flash"] = $"Server {Server.Name} entfernt.";
        return RedirectToPage("/Servers/Index");
    }
}
