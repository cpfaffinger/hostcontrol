using HostControl.Hub.Data;
using HostControl.Hub.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Pages.Servers;

[Authorize(Policy = Roles.AdminPolicy)]
public sealed class AddModel(HubDbContext db, ServerService servers, DnsService dns, AuditService audit, IOptions<HubOptions> options) : PageModel
{
    public string AgentUrlTemplate => options.Value.AgentUrlTemplate;
    public bool DnsAutomatic => dns.CanCreate;
    public string Name { get; private set; } = "";
    public string AgentUrl { get; private set; } = "";

    public void OnGet() { }

    public async Task<IActionResult> OnPostAsync(string? name, string? agentUrl)
    {
        Name = (name ?? "").Trim().ToLowerInvariant();
        AgentUrl = (agentUrl ?? "").Trim().TrimEnd('/');
        if (!ServerService.IsValidName(Name))
        {
            TempData["FlashError"] = "Name: Kleinbuchstaben, Ziffern und Bindestrich, max. 63 Zeichen.";
            return Page();
        }
        if (!ServerService.IsValidAgentUrl(AgentUrl + "/"))
        {
            TempData["FlashError"] = "Die Agent-Adresse muss eine http(s)-Adresse ohne Pfad sein.";
            return Page();
        }
        if (await db.Servers.AnyAsync(s => s.Name == Name))
        {
            TempData["FlashError"] = $"Server {Name} gibt es schon.";
            return Page();
        }

        var server = new Server { Name = Name, AgentUrl = AgentUrl };
        db.Servers.Add(server);
        await db.SaveChangesAsync();
        await audit.WriteAsync("server-add", true, server: Name, detail: AgentUrl);

        if (dns.CanCreate && dns.TargetFor(Name) is { } target)
        {
            var host = DnsService.HostOf(AgentUrl);
            var error = await dns.CreateCnameAsync(host, target, HttpContext.RequestAborted);
            await audit.WriteAsync("dns-create", error is null, server: Name, detail: error ?? $"{host} → {target}");
            TempData[error is null ? "Flash" : "FlashError"] = error is null ? $"DNS-Eintrag {host} angelegt." : $"DNS-Eintrag: {error}";
        }

        var (token, expires) = await servers.NewEnrollmentTokenAsync(server);
        TempData["InstallCommand"] = servers.InstallCommand(token);
        TempData["InstallUntil"] = Display.Time(expires);
        return RedirectToPage("/Servers/Detail", new { id = server.Id });
    }
}
