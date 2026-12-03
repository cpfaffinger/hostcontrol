using HostControl.Hub.Data;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HostControl.Hub.Pages;

public sealed class AuditModel(HubDbContext db) : PageModel
{
    public List<AuditEntry> Entries { get; private set; } = [];

    public async Task OnGetAsync() => Entries = await db.Audit.OrderByDescending(e => e.Id).Take(500).ToListAsync();
}
