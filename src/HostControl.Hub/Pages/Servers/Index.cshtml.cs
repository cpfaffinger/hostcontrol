using HostControl.Hub.Data;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HostControl.Hub.Pages.Servers;

public sealed class IndexModel(HubDbContext db, HostControl.Hub.Services.AgentUpdater updater) : PageModel
{
    public HostControl.Hub.Services.AgentBuildStatus? BuildOf(Server server) => updater.StatusOf(server.Id);

    public List<Server> Servers { get; private set; } = [];

    public async Task OnGetAsync() => Servers = await db.Servers.OrderBy(s => s.Name).ToListAsync();
}
