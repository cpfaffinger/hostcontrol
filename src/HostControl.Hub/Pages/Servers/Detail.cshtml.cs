using HostControl.Hub.Data;
using HostControl.Hub.Services;
using HostControl.Protocol;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HostControl.Hub.Pages.Servers;

public sealed class DetailModel(HubDbContext db, ServerService servers, AgentClient agents, AuditService audit) : PageModel
{
    public Server? Server { get; private set; }
    public AgentInfo? Info { get; private set; }

    public async Task<IActionResult> OnGetAsync(Guid id)
    {
        Server = await db.Servers.FindAsync(id);
        return Server is null ? NotFound() : Page();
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

    public async Task<IActionResult> OnPostTokenAsync(Guid id)
    {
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
        Server = await db.Servers.FindAsync(id);
        if (Server is null) return NotFound();
        if (confirm != Server.Name)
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
