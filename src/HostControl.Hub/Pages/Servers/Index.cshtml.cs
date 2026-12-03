using HostControl.Hub.Data;
using HostControl.Hub.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Pages.Servers;

public sealed class IndexModel(HubDbContext db, ServerService servers, AuditService audit, IOptions<HubOptions> options) : PageModel
{
    public List<Server> Servers { get; private set; } = [];
    public string AgentUrlTemplate => options.Value.AgentUrlTemplate;

    public async Task OnGetAsync() => Servers = await db.Servers.OrderBy(s => s.Name).ToListAsync();

    public async Task<IActionResult> OnPostAsync(string name, string agentUrl)
    {
        name = (name ?? "").Trim().ToLowerInvariant();
        agentUrl = (agentUrl ?? "").Trim().TrimEnd('/') + "/";
        if (!ServerService.IsValidName(name))
        {
            TempData["FlashError"] = "Name: Kleinbuchstaben, Ziffern und Bindestrich, max. 63 Zeichen.";
            return RedirectToPage();
        }
        if (!ServerService.IsValidAgentUrl(agentUrl))
        {
            TempData["FlashError"] = "Agent-URL muss eine http(s)-Adresse ohne Pfad sein.";
            return RedirectToPage();
        }
        if (await db.Servers.AnyAsync(s => s.Name == name))
        {
            TempData["FlashError"] = $"Server {name} gibt es schon.";
            return RedirectToPage();
        }
        var server = new Server { Name = name, AgentUrl = agentUrl.TrimEnd('/') };
        db.Servers.Add(server);
        await db.SaveChangesAsync();
        var (token, expires) = await servers.NewEnrollmentTokenAsync(server);
        await audit.WriteAsync("server-add", true, server: name, detail: server.AgentUrl);
        TempData["InstallCommand"] = servers.InstallCommand(token);
        TempData["InstallUntil"] = Display.Time(expires);
        return RedirectToPage("/Servers/Detail", new { id = server.Id });
    }
}
