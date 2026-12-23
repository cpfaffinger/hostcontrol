using HostControl.Hub.Data;
using HostControl.Hub.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HostControl.Hub.Pages.Servers;

[Authorize(Policy = Roles.AdminPolicy)]
public sealed class AddModel(ServerService servers, DnsService dns, AuditService audit, IOptions<HubOptions> options) : PageModel
{
    public string AgentUrlTemplate => options.Value.AgentUrlTemplate;
    public bool DnsAutomatic => dns.CanCreate;
    public string Name { get; private set; } = "";
    public string AgentUrl { get; private set; } = "";
    public bool Production { get; private set; }

    public void OnGet() { }

    public async Task<IActionResult> OnPostAsync(string? name, string? agentUrl, bool production)
    {
        Name = ServerService.NormalizeName(name);
        AgentUrl = ServerService.NormalizeAgentUrl(agentUrl);
        Production = production;
        var (server, refusal) = await servers.AddAsync(Name, AgentUrl, production);
        if (server is null)
        {
            TempData["FlashError"] = refusal switch
            {
                ServerService.AddRefusal.InvalidName => "Name: Kleinbuchstaben, Ziffern und Bindestrich, max. 63 Zeichen.",
                ServerService.AddRefusal.InvalidUrl => "Die Agent-Adresse muss eine http(s)-Adresse ohne Pfad sein.",
                _ => $"Server {Name} gibt es schon.",
            };
            return Page();
        }
        await audit.WriteAsync("server-add", true, server: Name, detail: AgentUrl + (production ? ", Produktion" : ""));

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
